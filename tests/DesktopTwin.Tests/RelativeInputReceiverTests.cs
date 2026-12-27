using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.ExceptionServices;
using DesktopTwin.Input;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class RelativeInputReceiverTests
{
    [Fact]
    public async Task ReceiverCannotBecomeReadyWhileItsInputLoopIsStopping()
    {
        using var session = new RelativeInputSession();
        using var releaseGate = new ManualResetEventSlim();
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? receiver = null;
        Task? gateOwner = null;
        var starting = session.StartAsync((uint)Process.GetCurrentProcess().SessionId, default,
            (path, arguments, _) =>
            {
                receiver = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true });
                return launch.Task;
            });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while (session.Status is null) await Task.Delay(20, deadline.Token);
            var transport = GetPrivateField(session, "_transport");
            var io = GetPrivateField(transport, "_io");
            var gate = GetPrivateField(io, "_gate");
            gateOwner = Task.Run(() =>
            {
                lock (gate)
                {
                    gateHeld.TrySetResult();
                    if (!releaseGate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Input cleanup remained blocked.");
                }
            });
            await gateHeld.Task.WaitAsync(deadline.Token);
            var ready = typeof(RelativeInputSession).GetField("_ready", BindingFlags.NonPublic | BindingFlags.Instance)!;
            // Observe the loop entering cleanup while its pipe-disposal lock is held.
            ready.SetValue(session, -1);
            ((InputWakeSignal)GetPrivateField(session, "_signal")).Dispose();
            while ((int)ready.GetValue(session)! == -1) await Task.Delay(20, deadline.Token);
            Assert.False(session.Completion.IsCompleted);
            launch.TrySetResult();
            var disposed = typeof(RelativeInputSession).GetField("_disposed", BindingFlags.NonPublic | BindingFlags.Instance)!;
            while (!starting.IsCompleted && (int)disposed.GetValue(session)! == 0) await Task.Delay(20, deadline.Token);
            Assert.False(session.Ready);
            releaseGate.Set();
            await gateOwner.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<IOException>(() => starting.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            releaseGate.Set();
            try
            {
                if (gateOwner is not null) await gateOwner.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                // gateOwner 超时也不能跳过会话释放和接收端清理。
                session.Dispose();
                launch.TrySetResult();
                if (receiver is not null) { await StopAsync(receiver); receiver.Dispose(); }
            }
        }
    }

    private static object GetPrivateField(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;

    [Fact]
    public async Task CancelledBootstrapDoesNotWaitForANoncooperativeLaunch()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var connecting = RelativeInputSession.ConnectAsync((uint)Process.GetCurrentProcess().SessionId,
            cancellation.Token, (_, _, _) => { started.TrySetResult(); return launch.Task; });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            launch.TrySetResult();
            try { (await connecting.WaitAsync(TimeSpan.FromSeconds(5))).Dispose(); }
            catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task CancellationAfterHandshakeClosesReceiverWithoutWaitingForLaunchReceipt()
    {
        using var session = new RelativeInputSession();
        using var cancellation = new CancellationTokenSource();
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? receiver = null;
        var starting = session.StartAsync((uint)Process.GetCurrentProcess().SessionId, cancellation.Token,
            (path, arguments, _) =>
            {
                receiver = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true });
                return launch.Task;
            });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (session.Status is null) await Task.Delay(20, deadline.Token);
            Assert.False(session.Ready);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.NotNull(receiver);
            await receiver.WaitForExitAsync(deadline.Token);
            Assert.False(session.Ready);
        }
        finally
        {
            session.Dispose();
            launch.TrySetResult();
            if (receiver is not null) { await StopAsync(receiver); receiver.Dispose(); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLaunchIsReportedWithoutWaitingForHandshake(bool connectWithoutHello)
    {
        var failure = new IOException("synthetic launch failure");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        NamedPipeClientStream? client = null;
        try
        {
            var error = await Record.ExceptionAsync(async () =>
            {
                using var session = await RelativeInputSession.ConnectAsync((uint)Process.GetCurrentProcess().SessionId,
                    timeout.Token, async (_, arguments, token) =>
                    {
                        if (connectWithoutHello)
                        {
                            client = new NamedPipeClientStream(".", arguments.Split(' ')[1], PipeDirection.InOut, PipeOptions.Asynchronous);
                            await client.ConnectAsync(token);
                        }
                        throw failure;
                    });
            });
            Assert.Same(failure, error);
            Assert.False(timeout.IsCancellationRequested);
        }
        finally { client?.Dispose(); }
    }

    [Fact]
    public async Task PrivilegeFallbackStartsLimitedReceiverAfterAdminLaunchFailure()
    {
        var receivers = new List<Process>();
        RelativeInputSession? session = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            session = await RelativeInputSession.ConnectAsync(
                    (uint)Process.GetCurrentProcess().SessionId,
                    timeout.Token,
                    (path, arguments, runAsAdministrator, token) => runAsAdministrator
                        ? Task.FromException(new IOException("admin launch rejected"))
                        : LaunchForBootstrapAsync(path, arguments, receivers, _ => null, token))
                .WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(session.Ready);
            Assert.Equal("admin launch rejected", session.LimitedFallbackReason);
            Assert.Single(receivers);
        }
        finally
        {
            session?.Dispose();
            await StopReceiversAsync(receivers);
        }
    }

    [Fact]
    public async Task PrivilegeFallbackRetriesOnFreshPipeAfterAcceptedAdminHandshakeFails()
    {
        var receivers = new List<Process>();
        RelativeInputSession? session = null;
        string? adminPipe = null;
        string? limitedPipe = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            session = await RelativeInputSession.ConnectAsync(
                    (uint)Process.GetCurrentProcess().SessionId,
                    timeout.Token,
                    async (path, arguments, runAsAdministrator, token) =>
                    {
                        var pipeName = arguments.Split(' ')[1];
                        if (runAsAdministrator)
                        {
                            adminPipe = pipeName;
                            // 管理员任务已受理并连上旧管道，但握手身份不匹配。
                            using var client = new NamedPipeClientStream(
                                ".",
                                pipeName,
                                PipeDirection.InOut,
                                PipeOptions.Asynchronous);
                            await client.ConnectAsync(token);
                            await client.WriteAsync(new byte[12], token);
                            await Task.Delay(500, token);
                            return;
                        }

                        limitedPipe = pipeName;
                        await LaunchForBootstrapAsync(path, arguments, receivers, _ => null, token);
                    })
                .WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(session.Ready);
            Assert.NotNull(adminPipe);
            Assert.NotNull(limitedPipe);
            Assert.NotEqual(adminPipe, limitedPipe);
            Assert.Contains("Input receiver", session.LimitedFallbackReason ?? string.Empty);
            Assert.Single(receivers);
        }
        finally
        {
            session?.Dispose();
            await StopReceiversAsync(receivers);
        }
    }

    [Fact]
    public async Task BootstrapClosesFailedReceiverAndRetriesItsCreationReceiptOnlyOnce()
    {
        var receivers = new List<Process>();
        RelativeInputSession? session = null;
        try
        {
            session = await RelativeInputSession.ConnectAsync((uint)Process.GetCurrentProcess().SessionId, default,
                (path, arguments, token) => LaunchForBootstrapAsync(path, arguments, receivers,
                    attempt => attempt == 1 ? new SessionLaunchReceiptMismatchException("test receipt") : null, token));
            Assert.True(session.Ready);
            Assert.Equal(2, receivers.Count);
            await receivers[0].WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(receivers[0].HasExited);
            Assert.False(receivers[1].HasExited);
        }
        finally
        {
            session?.Dispose();
            await StopReceiversAsync(receivers);
        }
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task BootstrapHasABoundedRetryAndDoesNotRetryOtherLaunchFailures(bool receiptFailure, int expectedLaunches)
    {
        var receivers = new List<Process>();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var error = await Record.ExceptionAsync(async () =>
            {
                using var session = await RelativeInputSession.ConnectAsync((uint)Process.GetCurrentProcess().SessionId,
                    timeout.Token,
                    (path, arguments, token) => LaunchForBootstrapAsync(path, arguments, receivers,
                        _ => receiptFailure ? new SessionLaunchReceiptMismatchException("test receipt") : new IOException("test IO failure"), token))
                    .WaitAsync(TimeSpan.FromSeconds(20));
            });
            if (receiptFailure) Assert.IsType<SessionLaunchReceiptMismatchException>(error);
            else Assert.IsType<IOException>(error);
            Assert.Equal(expectedLaunches, receivers.Count);
            foreach (var receiver in receivers) await receiver.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await StopReceiversAsync(receivers); }
    }

    private static async Task LaunchForBootstrapAsync(string path, string arguments,
        List<Process> receivers, Func<int, Exception?> failure, CancellationToken token)
    {
        // 独立于产品重试逻辑的上限：重试回归时测试会失败而不是无限拉起进程。
        if (receivers.Count >= 3) throw new IOException("Retry limit not enforced.");
        var receiver = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true })
            ?? throw new IOException("Receiver did not start.");
        receivers.Add(receiver);
        var attempt = receivers.Count;
        await Task.Delay(500, token);
        if (failure(attempt) is { } error) throw error;
    }

    [Fact]
    public async Task RealReceiverReportsItsSessionAndExitsWhenHostDisconnects()
    {
        RelativeInputSession? session = null;
        Process? receiver = null;
        try
        {
            session = await RelativeInputSession.ConnectAsync((uint)Process.GetCurrentProcess().SessionId, default, (path, arguments, token) =>
            {
                receiver = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true });
                return Task.Delay(2500, token);
            });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (session.Status is null) await Task.Delay(20, deadline.Token);
            Assert.True(session.Ready);
            var initialStatus = session.Status ?? throw new InvalidOperationException("Missing receiver status.");
            Assert.Equal(Process.GetCurrentProcess().SessionId, initialStatus.SessionId);
            Assert.Equal(0, initialStatus.InjectedMoves);
            Assert.Equal(0, initialStatus.HeldCount);
            Assert.True(initialStatus.Sequence > 0);
            await Task.Delay(1800, deadline.Token);
            Assert.Equal(initialStatus, session.Status);
            Assert.NotNull(receiver);
            Assert.False(receiver.HasExited);
            session.Dispose();
            Assert.NotNull(receiver);
            await receiver.WaitForExitAsync(deadline.Token);
            Assert.False(session.Ready);
        }
        finally
        {
            session?.Dispose();
            if (receiver is not null)
            {
                await StopAsync(receiver);
                receiver.Dispose();
            }
        }
    }

    [Fact]
    public async Task PassiveStatusRefreshDoesNotStartHeartbeatsAndCaptureRevocationReturnsToIdle()
    {
        RelativeInputSession? session = null;
        Process? receiver = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            session = await RelativeInputSession.ConnectAsync((uint)Process.GetCurrentProcess().SessionId, timeout.Token,
                (path, arguments, _) =>
                {
                    receiver = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true });
                    return Task.CompletedTask;
                });
            while (session.Status is null) await Task.Delay(10, timeout.Token);
            var beforeRefresh = session.Status ?? throw new InvalidOperationException("Missing receiver status.");
            session.RequestStatus();
            await WaitForStatusChangeAsync(session, beforeRefresh, timeout.Token);
            var passive = session.Status ?? throw new InvalidOperationException("Missing receiver status.");
            Assert.Equal(beforeRefresh.Sequence + 1, passive.Sequence);
            await Task.Delay(1800, timeout.Token);
            Assert.Equal(passive, session.Status);
            Assert.True(session.Ready);

            session.SetForegroundLease(true);
            await WaitForStatusChangeAsync(session, passive, timeout.Token);
            var active = session.Status;
            await WaitForStatusChangeAsync(session, active, timeout.Token);
            var beforeRevocation = session.Status ?? throw new InvalidOperationException("Missing receiver status.");
            session.SetForegroundLease(false);
            // 先等到撤销回复（以及可能迟到的授予回复）都到齐，再测静默：
            // 只比较一次序号变化无法区分是撤销回复还是上一条心跳回复。
            var revoked = await WaitForStableStatusAsync(session, beforeRevocation, timeout.Token);
            await Task.Delay(1800, timeout.Token);
            var idle = session.Status ?? throw new InvalidOperationException("Missing receiver status.");
            Assert.Equal(revoked.Sequence, idle.Sequence);
            Assert.True(session.Ready);
            Assert.Equal(0, idle.HeldCount);
            Assert.Equal(0, idle.InjectedMoves);
            Assert.NotNull(receiver);
            Assert.False(receiver.HasExited);
        }
        finally
        {
            session?.Dispose();
            if (receiver is not null) { await StopAsync(receiver); receiver.Dispose(); }
        }
    }

    private static async Task WaitForStatusChangeAsync(RelativeInputSession session,
        RelativeInputStatus? previous, CancellationToken cancellationToken)
    {
        while (previous == session.Status) await Task.Delay(5, cancellationToken);
    }

    private static async Task WaitForSequenceAsync(RelativeInputSession session,
        long minimumSequence, CancellationToken cancellationToken)
    {
        while ((session.Status?.Sequence ?? 0) < minimumSequence)
        {
            await Task.Delay(5, cancellationToken);
        }
    }

    private static async Task<RelativeInputStatus> WaitForStableStatusAsync(
        RelativeInputSession session, RelativeInputStatus? previous, CancellationToken cancellationToken)
    {
        await WaitForStatusChangeAsync(session, previous, cancellationToken);
        var stable = session.Status ?? throw new InvalidOperationException("Missing receiver status.");
        while (true)
        {
            await Task.Delay(250, cancellationToken);
            var current = session.Status ?? throw new InvalidOperationException("Missing receiver status.");
            if (current.Sequence == stable.Sequence)
            {
                return stable;
            }

            stable = current;
        }
    }

    [Fact]
    public async Task BurstRequestsAndQueuedControlsCoalesceWithoutThrowingSignalExceptions()
    {
        Process? receiver = null;
        RelativeInputSession? session = null;
        var signalExceptions = 0;
        EventHandler<FirstChanceExceptionEventArgs> handler = (_, e) =>
        {
            if (e.Exception is SemaphoreFullException
                && e.Exception.StackTrace?.Contains("RelativeInputSession.Signal", StringComparison.Ordinal) == true)
                Interlocked.Increment(ref signalExceptions);
        };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            session = await RelativeInputSession.ConnectAsync((uint)Process.GetCurrentProcess().SessionId, timeout.Token,
                (path, arguments, _) =>
                {
                    receiver = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true });
                    return Task.CompletedTask;
                });
            while (session.Status is null) await Task.Delay(5, timeout.Token);
            AppDomain.CurrentDomain.FirstChanceException += handler;
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 2500; i++) session.RequestStatus();
            }, timeout.Token)));
            for (var i = 0; i < 64; i++) Assert.True(session.TrySend(new(InputOperation.ReleasePointer)));
            AppDomain.CurrentDomain.FirstChanceException -= handler;
            Assert.Equal(0, Volatile.Read(ref signalExceptions));
            var previous = session.Status;
            session.RequestStatus();
            await WaitForStatusChangeAsync(session, previous, timeout.Token);
            Assert.True(session.Ready);
            Assert.Equal(0, session.Status?.HeldCount);
            Assert.Equal(0, session.Status?.InjectedMoves);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= handler;
            session?.Dispose();
            try
            {
                if (session is not null) await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (receiver is not null)
                {
                    try { await StopAsync(receiver); }
                    finally { receiver.Dispose(); }
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeWakesIdleOrActiveLoopWithoutAnotherStatusRequest(bool armed)
    {
        Process? receiver = null;
        RelativeInputSession? session = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            session = await RelativeInputSession.ConnectAsync((uint)Process.GetCurrentProcess().SessionId, timeout.Token,
                (path, arguments, _) =>
                {
                    receiver = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true });
                    return Task.CompletedTask;
                });
            while (session.Status is null) await Task.Delay(5, timeout.Token);
            var previous = session.Status
                           ?? throw new InvalidOperationException("Missing receiver status.");
            if (armed)
            {
                session.SetForegroundLease(true);
                // 先等撤销/授权的两次状态回复都到齐，再关闭通道；
                // 只等一次状态变化可能被第一条 Heartbeat(0) 回复满足。
                await WaitForSequenceAsync(
                    session,
                    previous.Sequence + 2,
                    timeout.Token);
            }
            await Task.Delay(100, timeout.Token);
            session.Dispose();
            await session.Completion.WaitAsync(timeout.Token);
            Assert.False(session.Ready);
            Assert.Null(session.Failure);
            Assert.NotNull(receiver);
            await receiver.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            session?.Dispose();
            if (receiver is not null) { await StopAsync(receiver); receiver.Dispose(); }
        }
    }

    [Fact]
    public async Task ReceiverStopsWhenTheHostLeaseExpiresEvenIfTheHostProcessIsAlive()
    {
        using var pipe = NewPipe(out var name);
        using var receiver = Start(name, Environment.ProcessId, Process.GetCurrentProcess().SessionId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            var hello = new byte[12];
            await pipe.ReadExactlyAsync(hello, timeout.Token);
            var request = new byte[RelativeInputProtocol.PacketBytes];
            RelativeInputProtocol.WritePacket(request, new(InputOperation.Heartbeat, 1));
            await pipe.WriteAsync(request, timeout.Token);
            var status = new byte[RelativeInputProtocol.StatusBytes];
            await pipe.ReadExactlyAsync(status, timeout.Token);
            await receiver.WaitForExitAsync(timeout.Token);
            Assert.Equal(1, receiver.ExitCode);
        }
        finally { await StopAsync(receiver); }
    }

    [Fact]
    public async Task ReceiverRejectsWrongParentAndWrongSessionBeforeAcceptingInput()
    {
        using var pipe = NewPipe(out var name);
        Process? wrongSession = null;
        Process? wrongParent = null;
        try
        {
            wrongSession = Start(name, Environment.ProcessId, Process.GetCurrentProcess().SessionId + 1);
            await wrongSession.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, wrongSession.ExitCode);
            wrongParent = Start(name, Environment.ProcessId + 1, Process.GetCurrentProcess().SessionId);
            await wrongParent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, wrongParent.ExitCode);
        }
        finally
        {
            // 等待超时也要杀掉可能卡住的接收端。
            if (wrongSession is not null) { await StopAsync(wrongSession); wrongSession.Dispose(); }
            if (wrongParent is not null) { await StopAsync(wrongParent); wrongParent.Dispose(); }
        }
    }

    [Fact]
    public async Task RealFrameworkReceiverCancelsATruncatedFrameWhenItsLeaseExpires()
    {
        using var pipe = NewPipe(out var name);
        using var receiver = Start(name, Environment.ProcessId, Process.GetCurrentProcess().SessionId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            await pipe.ReadExactlyAsync(new byte[12], timeout.Token);
            var request = new byte[RelativeInputProtocol.PacketBytes];
            RelativeInputProtocol.WritePacket(request, new(InputOperation.Heartbeat, 1));
            var grantedAt = Stopwatch.GetTimestamp();
            await pipe.WriteAsync(request, timeout.Token);
            await pipe.ReadExactlyAsync(new byte[RelativeInputProtocol.StatusBytes], timeout.Token);
            await pipe.WriteAsync(new byte[] { (byte)InputOperation.Move }, timeout.Token);
            await receiver.WaitForExitAsync(timeout.Token);
            var elapsed = Stopwatch.GetElapsedTime(grantedAt);
            Assert.True(elapsed >= TimeSpan.FromSeconds(1),
                $"receiver exited before the lease could expire: {elapsed}");
            Assert.Equal(1, receiver.ExitCode);
        }
        finally { await StopAsync(receiver); }
    }

    private static NamedPipeServerStream NewPipe(out string name)
    {
        name = "DesktopTwin.Input." + Guid.NewGuid().ToString("N");
        return new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }
    private static Process Start(string name, int parent, int session)
    {
        var path = EmbeddedProgram.Ensure("DesktopTwin.InputReceiver.exe");
        return Process.Start(new ProcessStartInfo(path, $"--relative-input {name} {parent} {session}")
            { UseShellExecute = false, CreateNoWindow = true }) ?? throw new IOException("Receiver did not start.");
    }
    private static async Task StopAsync(Process receiver)
    {
        try { if (!receiver.HasExited) receiver.Kill(); }
        catch (InvalidOperationException) when (receiver.HasExited) { }
        catch (System.ComponentModel.Win32Exception) when (receiver.HasExited) { }
        await receiver.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task StopReceiversAsync(List<Process> receivers)
    {
        Exception? firstFailure = null;
        foreach (var receiver in receivers)
        {
            try { await StopAsync(receiver); }
            catch (Exception error) { firstFailure ??= error; }
            finally { receiver.Dispose(); }
        }
        if (firstFailure is not null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }
}

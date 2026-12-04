using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Input;

namespace DesktopTwin.Services;

internal sealed class RelativeInputSession : IDisposable
{
    private const int Starting = 0;
    private const int ReadyState = 1;
    private const int Stopped = 2;
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _stop = new();
    private readonly InputPacketQueue _queue = new();
    private readonly InputWakeSignal _signal;
    private readonly RelativeInputTransport _transport;
    private Task _loop = Task.CompletedTask;
    private readonly TaskCompletionSource _startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _started;
    private long _armedUntil;
    private int _statusRequested;
    private int _disposed;
    private readonly object _statusGate = new();
    private RelativeInputStatus? _status;
    internal RelativeInputStatus? Status { get { lock (_statusGate) return _status; } }
    private int _ready;
    internal bool Ready => Volatile.Read(ref _ready) == ReadyState;
    internal Task Completion => _loop;
    internal string? Failure { get; private set; }
    internal string PipeName { get; } = "DesktopTwin.Input." + Guid.NewGuid().ToString("N");

    internal RelativeInputSession() : this(null) { }

    internal RelativeInputSession(TimeProvider? clock)
    {
        _signal = new InputWakeSignal(clock);
        _pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        _transport = new RelativeInputTransport(_pipe, _stop.Token);
    }

    internal static async Task<RelativeInputSession> ConnectAsync(uint sessionId, CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task>? launch = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var session = new RelativeInputSession();
            try
            {
                await session.StartAsync(sessionId, cancellationToken, launch).ConfigureAwait(false);
                return session;
            }
            catch (SessionLaunchReceiptMismatchException error) when (attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                session.Dispose();
                AppLog.Warn("内部输入接收端创建校验失败，关闭旧通道后仅重试一次。", error);
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
            catch { session.Dispose(); throw; }
        }
    }

    internal async Task StartAsync(uint sessionId, CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task>? launch = null)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Input receiver already started.");
        try { await StartCoreAsync(sessionId, launch, cancellationToken).ConfigureAwait(false); }
        finally { _startup.TrySetResult(); }
    }

    private async Task StartCoreAsync(uint sessionId, Func<string, string, CancellationToken, Task>? launch,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        // 先链接会话停止令牌，Dispose 时即使调用方传了 None 也能取消解压等待。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        // Task.Run 的 token 只阻止启动，不能中断已在解压的任务；这里改用
        // WaitAsync 让等待本身可取消。Ensure 的临时文件名唯一且移动失败时
        // 会校验现有文件，后台继续完成不会产生并发写坏。
        var path = await Task.Run(() => EmbeddedProgram.Ensure("DesktopTwin.InputReceiver.exe"))
            .WaitAsync(budget.Token).ConfigureAwait(false);
        // 20 秒预算从解压完成后开始，只约束启动和握手。
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var arguments = $"--relative-input {PipeName} {Environment.ProcessId} {sessionId}";
        // 解压期间用户可能已关闭相对输入；不要在预算已取消时再启动接收端。
        budget.Token.ThrowIfCancellationRequested();
        var launchTask = launch is null
            ? ChildSessionProcessLauncher.LaunchInputReceiverAsync(sessionId, path, arguments, budget.Token)
            : launch(path, arguments, budget.Token);
        var handshake = AcceptPeerAsync(path, sessionId, budget.Token);
        try
        {
            await Task.WhenAny(launchTask, handshake).WaitAsync(budget.Token).ConfigureAwait(false);
            if (launchTask.IsCompleted) await launchTask.ConfigureAwait(false);
            await handshake.WaitAsync(budget.Token).ConfigureAwait(false);
            _loop = RunAsync(sessionId);
            await launchTask.WaitAsync(budget.Token).ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _ready, ReadyState, Starting) != Starting)
                throw new IOException(Failure ?? "Input receiver disconnected during startup.");
            AppLog.Info($"会话内相对输入通道就绪：session={sessionId}。");
        }
        catch
        {
            Dispose();
            _ = ObserveFailureAsync(handshake, "输入接收端握手未完成。");
            _ = ObserveFailureAsync(launchTask, "输入接收端启动未完成。");
            throw;
        }
    }

    private static async Task ObserveFailureAsync(Task task, string message)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error) { AppLog.Warn(message, error); }
    }

    private async Task AcceptPeerAsync(string path, uint sessionId, CancellationToken cancellationToken)
    {
        await _pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        var hello = new byte[12];
        await _pipe.ReadExactlyAsync(hello, cancellationToken).ConfigureAwait(false);
        ValidatePeer(path, sessionId);
        if (RelativeInputProtocol.ReadInt32(hello, 0) != RelativeInputProtocol.Version
            || RelativeInputProtocol.ReadInt32(hello, 4) != sessionId
            || unchecked((uint)RelativeInputProtocol.ReadInt32(hello, 8)) != PeerProcessId())
            throw new IOException("Input receiver handshake mismatch.");
    }

    private uint PeerProcessId()
    {
        if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle.DangerousGetHandle(), out var pid))
            throw new IOException("Cannot identify input receiver.");
        return pid;
    }
    private void ValidatePeer(string path, uint sessionId)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(checked((int)PeerProcessId()));
        }
        catch (ArgumentException error)
        {
            // 接收端在拿到 PID 后已经退出：按启动/握手失败处理，
            // 让控制器进入失败状态，而不是反复重启。
            throw new IOException("Input receiver exited during validation.", error);
        }

        using (process)
        {
            var imagePath = process.MainModule?.FileName;
            if (process.SessionId != sessionId || process.HasExited
                || !string.Equals(imagePath, path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Input receiver process/session does not match.");
        }

        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? peer = null;
        _pipe.RunAsClient(() => { using var client = WindowsIdentity.GetCurrent(); peer = client.User; });
        if (identity.User is null || identity.User != peer) throw new IOException("Input receiver user does not match.");
    }

    internal void SetForegroundLease(bool allowed)
    {
        var now = _signal.Milliseconds;
        var previous = Interlocked.Exchange(ref _armedUntil, allowed ? now + 250 : 0);
        if (previous != 0 && (!allowed || previous <= now)) _queue.Revoke();
        if (allowed ? previous <= now : previous != 0) Signal();
    }

    internal void RequestStatus()
    {
        if (!Ready || Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _statusRequested, 1) == 0) Signal();
    }
    internal bool TrySend(InputPacket packet)
    {
        if (!Ready || Volatile.Read(ref _disposed) != 0) return false;
        if (!_queue.TryAdd(packet, out var requiresWake)) { Failure = "Input queue overflow; receiver disconnected."; Dispose(); return false; }
        if (requiresWake) Signal();
        return true;
    }

    private void Signal() => _signal.Set();
    private bool TakeStatusRequest() => Volatile.Read(ref _statusRequested) != 0
        && Interlocked.Exchange(ref _statusRequested, 0) != 0;

    private async Task RunAsync(uint sessionId)
    {
        try
        {
            var pump = new RelativeInputPump(_transport, _queue, _signal,
                () => Interlocked.Read(ref _armedUntil), TakeStatusRequest, PublishStatus);
            await pump.RunAsync(sessionId, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException or Win32Exception)
        {
            if (!_stop.IsCancellationRequested) { Failure = error.Message; AppLog.Warn("相对输入通道已断开。", error); }
        }
        finally
        {
            Interlocked.Exchange(ref _ready, Stopped);
            try { _transport.Dispose(); }
            finally { _pipe.Dispose(); }
        }
    }
    private void PublishStatus(RelativeInputStatus status)
    {
        lock (_statusGate) _status = status with { Sequence = (_status?.Sequence ?? 0) + 1 };
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Exchange(ref _ready, Stopped);
        _stop.Cancel();
        Signal();
        _pipe.Dispose();
        if (Volatile.Read(ref _started) == 0) _startup.TrySetResult();
        _ = _startup.Task.ContinueWith(async _ =>
        {
            await _loop.ConfigureAwait(false);
            _transport.Dispose();
            _signal.Dispose();
            _stop.Dispose();
        }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);
}

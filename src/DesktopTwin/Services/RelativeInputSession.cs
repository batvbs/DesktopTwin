using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Input;
using DesktopTwin.Interop;
using Microsoft.Win32.SafeHandles;

namespace DesktopTwin.Services;

internal readonly record struct InputLeaseSnapshot(long Deadline, long Revocation);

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
    private readonly object _leaseGate = new();
    private long _armedUntil;
    private int _statusRequested;
    private long _exchangeSequence;
    private int _disposed;
    private readonly object _statusGate = new();
    private RelativeInputStatus? _status;
    internal RelativeInputStatus? Status { get { lock (_statusGate) return _status; } }

    /// <summary>
    /// 即将开始或已经开始的交换序号。前台恢复时记录水位，
    /// 只有之后发起的交换回复才包含新的焦点状态。
    /// </summary>
    internal long ExchangeSequence => Interlocked.Read(ref _exchangeSequence);
    private int _ready;
    internal bool Ready => Volatile.Read(ref _ready) == ReadyState;
    internal Task Completion => _loop;
    internal string? Failure { get; private set; }
    internal string? LimitedFallbackReason { get; private set; }
    internal string PipeName { get; } = "DesktopTwin.Input." + Guid.NewGuid().ToString("N");

    internal RelativeInputSession() : this(null) { }

    internal RelativeInputSession(TimeProvider? clock)
    {
        _signal = new InputWakeSignal(clock);
        // CurrentUserOnly 在 Windows 上还会校验完整性级别；主程序提权、
        // 接收端普通权限时会拒绝连接。这里改为显式 ACL，只授权当前用户 SID。
        var user = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("无法确定当前用户 SID。");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            user,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        _pipe = NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            0,
            0,
            security,
            HandleInheritability.None,
            PipeAccessRights.TakeOwnership);

        // 主程序可能以高完整性运行，而接收端以普通权限运行。
        // 命名管道默认继承创建者的完整性级别；给管道写一个 Medium + NW
        // 的强制完整性标签，允许同用户的普通权限接收端读写，同时保留
        // 上面的用户 SID DACL 限制。
        try
        {
            ApplyMediumIntegrityLabel(_pipe.SafePipeHandle);
            _transport = new RelativeInputTransport(_pipe, _stop.Token);
        }
        catch
        {
            _pipe.Dispose();
            _signal.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    internal static async Task<RelativeInputSession> ConnectAsync(uint sessionId, CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task>? launch = null)
    {
        // 登录身份只在请求时固定一次；重试也不能重新采样，否则同一会话号
        // 被注销并重新登录后，第二次尝试会启动到新的登录里。
        var expectedLogonTimeUtc = TryGetExpectedLogonTime(sessionId);
        if (launch is not null)
        {
            return await ConnectInjectedAsync(sessionId, expectedLogonTimeUtc, launch, cancellationToken)
                .ConfigureAwait(false);
        }

        return await ConnectWithPrivilegeFallbackAsync(
            (runAsAdministrator, token) => ConnectWithReceiptRetryAsync(
                sessionId, expectedLogonTimeUtc, runAsAdministrator, launch: null, token),
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<RelativeInputSession> ConnectAsync(uint sessionId, CancellationToken cancellationToken,
        Func<string, string, bool, CancellationToken, Task> launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var expectedLogonTimeUtc = TryGetExpectedLogonTime(sessionId);
        return await ConnectWithPrivilegeFallbackAsync(
            (runAsAdministrator, token) => ConnectWithReceiptRetryAsync(
                sessionId, expectedLogonTimeUtc, runAsAdministrator, launch, token),
            cancellationToken).ConfigureAwait(false);
    }

    private static DateTime TryGetExpectedLogonTime(uint sessionId) =>
        ChildSessionNativeMethods.TryGetSessionLogonTime(sessionId)
        ?? throw new InvalidOperationException("无法确认目标分身会话的登录身份。");

    private static async Task<RelativeInputSession> ConnectInjectedAsync(
        uint sessionId,
        DateTime expectedLogonTimeUtc,
        Func<string, string, CancellationToken, Task> launch,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var session = new RelativeInputSession();
            try
            {
                await session.StartAsync(sessionId, expectedLogonTimeUtc, cancellationToken, launch)
                    .ConfigureAwait(false);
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

    /// <summary>
    /// 先以管理员权限启动并完成握手，失败后结束旧尝试、换新管道再以普通权限重试。
    /// 只有调用方已取消或会话身份变化不触发回退；启动预算超时视为本次权限尝试失败。
    /// </summary>
    internal static async Task<RelativeInputSession> ConnectWithPrivilegeFallbackAsync(
        Func<bool, CancellationToken, Task<RelativeInputSession>> connectAttempt,
        CancellationToken cancellationToken,
        Action<string, Exception>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(connectAttempt);
        warn ??= (message, error) => AppLog.Warn(message, error);

        Exception adminFailure;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await connectAttempt(true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SessionLaunchReceiptMismatchException)
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // 本次管理员启动或握手的预算超时（调用方未取消）同样视为尝试失败并回退。
            adminFailure = error;
        }

        warn("以管理员权限启动输入接收端失败，回退为普通权限。", adminFailure);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var session = await connectAttempt(false, cancellationToken).ConfigureAwait(false);
            session.LimitedFallbackReason = DescribeFailure(adminFailure);
            return session;
        }
        catch (SessionLaunchReceiptMismatchException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception fallbackError) when (fallbackError is not OutOfMemoryException)
        {
            throw new InputReceiverLaunchFallbackException(
                "输入接收端以管理员权限启动失败，回退普通权限也失败。"
                + $"管理员失败：{DescribeFailure(adminFailure)}；"
                + $"回退失败：{DescribeFailure(fallbackError)}",
                fallbackError);
        }
    }

    private static string DescribeFailure(Exception error) =>
        error.GetBaseException() is OperationCanceledException
            ? "启动或握手超时"
            : error.GetBaseException().Message;

    private static async Task<RelativeInputSession> ConnectWithReceiptRetryAsync(
        uint sessionId,
        DateTime expectedLogonTimeUtc,
        bool runAsAdministrator,
        Func<string, string, bool, CancellationToken, Task>? launch,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var session = new RelativeInputSession();
            try
            {
                await session.StartWithPrivilegeAsync(
                    sessionId, expectedLogonTimeUtc, runAsAdministrator, launch, cancellationToken)
                    .ConfigureAwait(false);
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

    internal Task StartAsync(uint sessionId, CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task>? launch = null)
    {
        var expectedLogonTimeUtc = TryGetExpectedLogonTime(sessionId);
        return StartAsync(sessionId, expectedLogonTimeUtc, cancellationToken, launch);
    }

    internal async Task StartAsync(uint sessionId, DateTime expectedLogonTimeUtc,
        CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task>? launch = null)
    {
        Func<string, string, bool, CancellationToken, Task>? wrapped = launch is null
            ? null
            : (path, arguments, _, token) => launch(path, arguments, token);
        await StartWithPrivilegeAsync(
            sessionId, expectedLogonTimeUtc, runAsAdministrator: false, wrapped, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task StartWithPrivilegeAsync(uint sessionId, DateTime expectedLogonTimeUtc,
        bool runAsAdministrator,
        Func<string, string, bool, CancellationToken, Task>? launch,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Input receiver already started.");
        try
        {
            await StartCoreAsync(sessionId, expectedLogonTimeUtc, launch, runAsAdministrator, cancellationToken)
                .ConfigureAwait(false);
        }
        finally { _startup.TrySetResult(); }
    }

    private async Task StartCoreAsync(uint sessionId, DateTime expectedLogonTimeUtc,
        Func<string, string, bool, CancellationToken, Task>? launch,
        bool runAsAdministrator,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        // 先链接会话停止令牌，Dispose 时即使调用方传了 None 也能取消解压等待。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        // Task.Run 的 token 只阻止启动，不能中断已在解压的任务；这里改用
        // WaitAsync 让等待本身可取消。生产路径释放到受保护的 ProgramData 目录，
        // 提权执行时普通权限进程无法在计划任务打开文件前替换它。
        var path = await Task.Run(() => launch is null
                ? EmbeddedProgram.EnsureProtected("DesktopTwin.InputReceiver.exe")
                : EmbeddedProgram.Ensure("DesktopTwin.InputReceiver.exe"))
            .WaitAsync(budget.Token).ConfigureAwait(false);
        // 20 秒预算从解压完成后开始，只约束启动和握手。
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var arguments = $"--relative-input {PipeName} {Environment.ProcessId} {sessionId}";
        // 解压期间用户可能已关闭相对输入；不要在预算已取消时再启动接收端。
        budget.Token.ThrowIfCancellationRequested();
        Task launchTask = launch is null
            ? ChildSessionProcessLauncher.LaunchInputReceiverAsync(
                sessionId, path, arguments, runAsAdministrator, budget.Token, expectedLogonTimeUtc)
            : launch(path, arguments, runAsAdministrator, budget.Token);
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
        if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out var pid))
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
        const long SafetyMarginMilliseconds = 5;
        lock (_leaseGate)
        {
            var now = _signal.Milliseconds;
            var previous = _armedUntil;
            var wasActive = previous > now + SafetyMarginMilliseconds;

            if (allowed && wasActive)
            {
                // 旧租约仍然有效：只延长期限，队列代次不变。检查与发布
                // 都在锁内完成，泵不会看到“延长后的期限 + 旧队列”。
                _armedUntil = now + 250;
                Signal();
                return;
            }

            // 从没有租约/已过期状态进入：先撤销旧队列并递增代次，
            // 再发布新期限。顺序反了会让泵用新期限取到旧输入的包。
            if (previous != 0 || allowed)
            {
                _queue.Revoke();
            }

            _armedUntil = allowed ? now + 250 : 0;
            if (allowed || previous != 0)
            {
                Signal();
            }
        }
    }

    /// <summary>
    /// 释放游戏鼠标时先撤销旧队列，再短暂放行一个 ReleasePointer 包，
    /// 让接收端释放仍按住的按钮；旧移动/按键不会再被发送。
    /// </summary>
    internal void ReleaseForegroundLease()
    {
        if (!Ready || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_leaseGate)
        {
            _queue.Revoke();
            var now = _signal.Milliseconds;
            // 只给释放包一个很短的有效窗口；泵发完心跳/释放后会自然过期。
            _armedUntil = now + 250;
            _queue.TryAdd(new InputPacket(InputOperation.ReleasePointer), out _);
            Signal();
        }
    }

    internal InputLeaseSnapshot ReadLease()
    {
        lock (_leaseGate)
        {
            // 期限与队列代次在同一把锁下读取，泵拿到的是一致快照。
            return new InputLeaseSnapshot(_armedUntil, _queue.RevocationVersion);
        }
    }

    internal bool IsLeaseLive(long revocation)
    {
        lock (_leaseGate)
        {
            return _queue.RevocationVersion == revocation
                   && _armedUntil > _signal.Milliseconds;
        }
    }

    internal bool ClearIfLeaseExpired(long revocation)
    {
        lock (_leaseGate)
        {
            if (_queue.RevocationVersion != revocation)
            {
                return false;
            }

            if (_armedUntil > _signal.Milliseconds)
            {
                // 期间已经续期：保留队列，包仍可按同一代次发送。
                return false;
            }

            _queue.Clear(revocation);
            return true;
        }
    }

    /// <summary>
    /// 在写入开始前持有租约锁；返回的 guard 由传输层在写入启动后释放。
    /// 这样撤销/续期不会与“检查代次后、真正写包”的瞬间交错。
    /// </summary>
    internal IDisposable? TryBeginSubmission(long revocation)
    {
        Monitor.Enter(_leaseGate);
        if (_queue.RevocationVersion != revocation
            || _armedUntil <= _signal.Milliseconds)
        {
            Monitor.Exit(_leaseGate);
            return null;
        }

        return new SubmissionGuard(this);
    }

    private sealed class SubmissionGuard(RelativeInputSession owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Monitor.Exit(owner._leaseGate);
            }
        }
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
                ReadLease, IsLeaseLive, ClearIfLeaseExpired, TakeStatusRequest,
                () => Interlocked.Increment(ref _exchangeSequence), PublishStatus,
                beginSubmission: TryBeginSubmission);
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
    private void PublishStatus(RelativeInputStatus status, long exchange)
    {
        lock (_statusGate)
        {
            _status = status with
            {
                Sequence = (_status?.Sequence ?? 0) + 1,
                Exchange = exchange
            };
        }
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
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                AppLog.Warn("相对输入停止超时，继续释放会话资源。");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                AppLog.Warn("相对输入循环异常结束。", error);
            }

            _transport.Dispose();
            _signal.Dispose();
            _stop.Dispose();
        }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    private static void ApplyMediumIntegrityLabel(SafePipeHandle pipe)
    {
        const uint SddlRevision1 = 1;
        const int SeKernelObject = 6;
        const uint LabelSecurityInformation = 0x00000010;

        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                "S:(ML;;NW;;;ME)",
                SddlRevision1,
                out var descriptor,
                out _))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            if (!GetSecurityDescriptorSacl(
                    descriptor,
                    out var saclPresent,
                    out var sacl,
                    out _)
                || !saclPresent)
            {
                throw new Win32Exception("无法创建命名管道的完整性标签。");
            }

            var error = SetSecurityInfo(
                pipe,
                SeKernelObject,
                LabelSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                sacl);
            if (error != 0)
            {
                throw new Win32Exception((int)error);
            }
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string sddl,
        uint revision,
        out IntPtr descriptor,
        out uint size);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorSacl(
        IntPtr descriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool present,
        out IntPtr sacl,
        [MarshalAs(UnmanagedType.Bool)] out bool defaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetSecurityInfo(
        SafePipeHandle handle,
        int objectType,
        uint securityInfo,
        IntPtr owner,
        IntPtr group,
        IntPtr dacl,
        IntPtr sacl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}

using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.Win32.SafeHandles;

namespace DesktopTwin.Services;

internal sealed class InputPipeStream : Stream, IValueTaskSource<int>, IValueTaskSource
{
    private readonly object _gate = new();
    private readonly ManualResetEvent _completion = new(false);
    private readonly byte[] _request, _status;
    private readonly CancellationToken _stop;
    private readonly SafePipeHandle _pipeHandle;
    private static readonly NativeWaitCallback Callback = OnCompleted;
    [ThreadStatic] private static bool _completingIo;
    private CancellationTokenRegistration _cancellation;
    private ManualResetValueTaskSourceCore<int> _source;
    private GCHandle _requestPin, _statusPin, _context, _root;
    private IntPtr _handle, _overlapped, _wait, _requestAddress, _statusAddress;
    private bool _handleOwned, _disposed, _inOperation, _awaitingResult, _writing;
    private bool _deferredCleanup, _cleanupStarted, _cleanedUp, _managedCompleted;
    private readonly TimeSpan _pendingShutdownTimeout;
    private int _length;
    private static readonly TimeSpan DefaultPendingShutdownTimeout = TimeSpan.FromSeconds(2);

    internal InputPipeStream(PipeStream pipe, byte[] request, byte[] status, CancellationToken stop,
        Func<IntPtr, IntPtr, IntPtr>? createWait = null, TimeSpan? pendingShutdownTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(status);
        _request = request; _status = status; _stop = stop;
        _pendingShutdownTimeout = pendingShutdownTimeout ?? DefaultPendingShutdownTimeout;
        _pipeHandle = pipe.SafePipeHandle;
        try
        {
            if (!pipe.IsConnected || !pipe.IsAsync) throw new ArgumentException("A connected overlapped pipe is required.", nameof(pipe));
            _pipeHandle.DangerousAddRef(ref _handleOwned);
            _handle = _pipeHandle.DangerousGetHandle();
            _requestPin = GCHandle.Alloc(request, GCHandleType.Pinned);
            _statusPin = GCHandle.Alloc(status, GCHandleType.Pinned);
            _requestAddress = _requestPin.AddrOfPinnedObject();
            _statusAddress = _statusPin.AddrOfPinnedObject();
            _overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<OverlappedData>());
            Marshal.StructureToPtr(new OverlappedData
            {
                Event = new IntPtr(_completion.SafeWaitHandle.DangerousGetHandle().ToInt64() | 1)
            }, _overlapped, false);
            // 回调上下文保持弱句柄，避免空闲流被永久根住而无法终结。
            // I/O 在途期间由 _root 单独强引用自身，保证完成回调能找到实例；
            // 操作完成或进入延迟清理后再放开。
            _context = GCHandle.Alloc(this, GCHandleType.Weak);
            _root = GCHandle.Alloc(null, GCHandleType.Normal);
            _wait = (createWait ?? CreateWait)(Marshal.GetFunctionPointerForDelegate(Callback), GCHandle.ToIntPtr(_context));
            if (_wait == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            _cancellation = stop.UnsafeRegister(static state =>
            {
                if (state is IntPtr handle
                    && GCHandle.FromIntPtr(handle).Target is InputPipeStream owner)
                {
                    owner.CancelPending();
                }
            }, GCHandle.ToIntPtr(_context));
        }
        catch { Dispose(false); throw; }
    }

    ~InputPipeStream() { Dispose(false); }
    internal static bool IsIoWorker => _completingIo || Thread.CurrentThread.IsThreadPoolThread;
    internal bool IsIoPending { get { lock (_gate) return _inOperation && !_managedCompleted; } }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var pending = Begin(buffer, false, cancellationToken, out var bytes, out var version);
        return pending ? new ValueTask<int>(this, version) : ValueTask.FromResult(bytes);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var pending = Begin(buffer, true, cancellationToken, out _, out var version);
        return pending ? new ValueTask(this, version) : ValueTask.CompletedTask;
    }

    private bool Begin(ReadOnlyMemory<byte> buffer, bool writing, CancellationToken token, out int bytes, out short version)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _stop.ThrowIfCancellationRequested();
            if (_inOperation || _awaitingResult) throw new InvalidOperationException("Input IO must be serialized and consumed once.");
            if (token.CanBeCanceled && token != _stop) throw new ArgumentException("IO must use the transport token.", nameof(token));
            if (!MemoryMarshal.TryGetArray(buffer, out var segment) || segment.Array != (writing ? _request : _status))
                throw new ArgumentException("IO requires transport-owned buffers.", nameof(buffer));
            bytes = 0; version = 0;
            if (buffer.Length == 0) return false;
            _writing = writing; _length = buffer.Length;
            _inOperation = true;
            _managedCompleted = false;
            // 在途 I/O 期间强引用自身，完成回调才能通过弱上下文找回实例。
            _root.Target = this;
            Marshal.WriteIntPtr(_overlapped, 0, IntPtr.Zero);
            Marshal.WriteIntPtr(_overlapped, IntPtr.Size, IntPtr.Zero);
            var address = IntPtr.Add(writing ? _requestAddress : _statusAddress, segment.Offset);
            var success = writing ? WriteFile(_handle, address, _length, IntPtr.Zero, _overlapped)
                : ReadFile(_handle, address, _length, IntPtr.Zero, _overlapped);
            var error = success ? 0 : Marshal.GetLastWin32Error();
            if (error == 997)
            {
                _source.Reset();
                _awaitingResult = true;
                version = _source.Version;
                SetThreadpoolWait(_wait, _completion.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero);
                return true;
            }
            _inOperation = false;
            _root.Target = null;
            if (error == 0 && !GetOverlappedResult(_handle, _overlapped, out bytes, false)) error = Marshal.GetLastWin32Error();
            bytes = Result(bytes, error);
            return false;
        }
    }

    private int Result(int bytes, int error)
    {
        if (error == 995 && _stop.IsCancellationRequested) throw new OperationCanceledException(_stop);
        if (!_writing && (error == 109 || error == 232 || error == 233)) return 0;
        if (error != 0) throw new IOException("Input pipe IO failed.", new Win32Exception(error));
        if (_writing) ValidateWrite(bytes, _length);
        return bytes;
    }

    internal static void ValidateWrite(int bytes, int expected)
    {
        if (bytes != expected) throw new IOException("Input pipe write did not complete its frame.");
    }

    private void CompletePending(bool signal)
    {
        int bytes;
        Exception? failure = null;
        lock (_gate)
        {
            if (!_inOperation) return;
            var error = GetOverlappedResult(_handle, _overlapped, out bytes, false) ? 0 : Marshal.GetLastWin32Error();
            _inOperation = false;
            _root.Target = null;
            if (signal)
            {
                try { bytes = Result(bytes, error); }
                catch (Exception errorResult) when (errorResult is IOException or OperationCanceledException) { failure = errorResult; }
            }
        }
        if (!signal) return;
        // 原生完成、取消和 Dispose 三者竞争唯一的完成权；认领必须和
        // 发布决定在同一把锁里，否则两个 SetResult/SetException 会撞车。
        lock (_gate)
        {
            if (_managedCompleted) return;
            _managedCompleted = true;
        }

        if (failure is null) _source.SetResult(bytes);
        else _source.SetException(failure);
    }

    private void CancelPending()
    {
        var completeManaged = false;
        lock (_gate)
        {
            if (!_inOperation)
            {
                return;
            }

            CancelIoEx(_handle, _overlapped);
            if (_awaitingResult && !_managedCompleted)
            {
                // 原生 CancelIoEx 不保证回调及时到达；先把托管等待完成，
                // 让泵/会话可以立即退出。缓冲区仍由延迟清理保活到回调。
                _managedCompleted = true;
                completeManaged = true;
            }
        }

        if (completeManaged)
        {
            _source.RunContinuationsAsynchronously = true;
            try { _source.SetException(new OperationCanceledException(_stop)); }
            catch (InvalidOperationException) { }
        }
    }

    protected override void Dispose(bool disposing)
    {
        bool pending;
        var completeManaged = false;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = _inOperation;
            if (pending) CancelIoEx(_handle, _overlapped);
            if (_awaitingResult && !_managedCompleted)
            {
                _managedCompleted = true;
                completeManaged = true;
            }
        }
        _cancellation.Dispose();
        if (pending && !_completion.WaitOne(_pendingShutdownTimeout))
        {
            lock (_gate)
            {
                if (_inOperation)
                {
                    // CancelIoEx 不保证驱动真的完成取消。此时内核仍可能写入
                    // pinned 缓冲和 OVERLAPPED，不能在这里释放它们；把清理
                    // 推迟到完成回调。_root 已强引用自身，回调仍能找到实例。
                    _deferredCleanup = true;
                }
            }
        }
        if (completeManaged)
        {
            _source.RunContinuationsAsynchronously = true;
            try { _source.SetException(new IOException("Input pipe disposed.")); }
            catch (InvalidOperationException) { }
        }
        if (_deferredCleanup) return;
        if (pending) CompletePending(disposing);
        FinishDispose(disposing);
    }

    private void FinishDeferredCleanup()
    {
        lock (_gate)
        {
            // 早期完成回调可能先于本轮关闭返回；若还有 I/O 在途，
            // 必须留给它的完成回调来释放，不能提前拆掉 pinned 缓冲。
            if (!_deferredCleanup || _inOperation) return;
            _deferredCleanup = false;
        }
        // 当前仍在完成回调里：关闭 wait 对象/等待回调不能在自身回调内做，
        // 交给线程池在回调返回后清理。_root 保证实例活到那时。
        ThreadPool.QueueUserWorkItem(_ => FinishDispose(true));
    }

    internal bool CleanedUp { get { lock (_gate) return _cleanedUp; } }

    private void FinishDispose(bool disposing)
    {
        lock (_gate)
        {
            if (_cleanupStarted) return;
            _cleanupStarted = true;
        }
        if (_wait != IntPtr.Zero)
        {
            SetThreadpoolWait(_wait, IntPtr.Zero, IntPtr.Zero);
            WaitForThreadpoolWaitCallbacks(_wait, true);
            CloseThreadpoolWait(_wait);
            _wait = IntPtr.Zero;
        }
        if (_root.IsAllocated)
        {
            _root.Target = null;
            _root.Free();
        }
        if (_context.IsAllocated) _context.Free();
        if (_overlapped != IntPtr.Zero) { Marshal.FreeHGlobal(_overlapped); _overlapped = IntPtr.Zero; }
        if (_requestPin.IsAllocated) _requestPin.Free();
        if (_statusPin.IsAllocated) _statusPin.Free();
        if (_handleOwned) { _pipeHandle.DangerousRelease(); _handleOwned = false; }
        _completion.Dispose();
        base.Dispose(disposing);
        lock (_gate) { _cleanedUp = true; }
    }

    private static IntPtr CreateWait(IntPtr callback, IntPtr context) => CreateThreadpoolWait(callback, context, IntPtr.Zero);
    private static void OnCompleted(IntPtr instance, IntPtr context, IntPtr wait, uint result)
    {
        if (GCHandle.FromIntPtr(context).Target is not InputPipeStream owner) return;
        DisassociateCurrentThreadFromCallback(instance);
        var wasCompleting = _completingIo;
        _completingIo = true;
        try { owner.CompletePending(true); }
        finally
        {
            _completingIo = wasCompleting;
            owner.FinishDeferredCleanup();
        }
    }

    private int Consume(short token)
    {
        lock (_gate)
        {
            if (!_awaitingResult || _source.GetStatus(token) == ValueTaskSourceStatus.Pending)
                throw new InvalidOperationException("Input IO result is not ready or was already consumed.");
            try { return _source.GetResult(token); }
            finally { _awaitingResult = false; }
        }
    }
    int IValueTaskSource<int>.GetResult(short token) => Consume(token);
    void IValueTaskSource.GetResult(short token) => Consume(token);
    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _source.GetStatus(token);
    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _source.GetStatus(token);
    void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _source.OnCompleted(continuation, state, token, flags);
    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _source.OnCompleted(continuation, state, token, flags);

    public override bool CanRead => !_disposed;
    public override bool CanWrite => !_disposed;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    [StructLayout(LayoutKind.Sequential)]
    private struct OverlappedData { internal IntPtr Internal, InternalHigh; internal uint Offset, OffsetHigh; internal IntPtr Event; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void NativeWaitCallback(IntPtr instance, IntPtr context, IntPtr wait, uint result);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateThreadpoolWait(IntPtr callback, IntPtr context, IntPtr environment);
    [DllImport("kernel32.dll")]
    private static extern void SetThreadpoolWait(IntPtr wait, IntPtr handle, IntPtr timeout);
    [DllImport("kernel32.dll")]
    private static extern void WaitForThreadpoolWaitCallbacks(IntPtr wait, [MarshalAs(UnmanagedType.Bool)] bool cancelPending);
    [DllImport("kernel32.dll")]
    private static extern void CloseThreadpoolWait(IntPtr wait);
    [DllImport("kernel32.dll")]
    private static extern void DisassociateCurrentThreadFromCallback(IntPtr instance);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(IntPtr file, IntPtr bytes, int count, IntPtr read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(IntPtr file, IntPtr bytes, int count, IntPtr written, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(IntPtr file, IntPtr overlapped, out int transferred, [MarshalAs(UnmanagedType.Bool)] bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(IntPtr file, IntPtr overlapped);
}

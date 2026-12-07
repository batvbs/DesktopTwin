using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace DesktopTwin.Services;

internal sealed class InputExchangeDeadline : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _source;
    private readonly NativeTimer _timer;
    private readonly int _milliseconds;
    private long _expiresAt;
    private bool _expired, _disposed;
    private int _cancelling;
    private int _cancellingThread;
    internal CancellationToken Token => _source.Token;

    internal InputExchangeDeadline(CancellationToken stop, int milliseconds = 1000,
        Func<IntPtr, IntPtr, IntPtr>? createTimer = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(milliseconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(milliseconds, 60000);
        _milliseconds = milliseconds;
        _source = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try { _timer = new NativeTimer(this, createTimer ?? CreateTimer); }
        catch { _source.Dispose(); throw; }
    }

    internal void Begin()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_expired) throw new OperationCanceledException(Token);
            Token.ThrowIfCancellationRequested();
            _expiresAt = Stopwatch.GetTimestamp() + _milliseconds * Stopwatch.Frequency / 1000;
            var due = -_milliseconds * 10000L;
            _timer.RetainPendingOwner(this);
            SetThreadpoolTimer(_timer, ref due, 0, 0);
        }
    }

    internal void End()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _expiresAt = 0;
            StopTimer(_timer, IntPtr.Zero, 0, 0);
            _timer.ReleasePendingOwner();
        }
    }

    /// <summary>
    /// 在返回结果前原子确认本次交换成功；如果计时器已经先判定过期，
    /// 本次交换必须失败，不能把成功结果留给下一次交换去发现超时。
    /// </summary>
    internal bool TryComplete()
    {
        lock (_gate)
        {
            if (_disposed || _expired)
            {
                return false;
            }

            if (_expiresAt != 0 && Stopwatch.GetTimestamp() >= _expiresAt)
            {
                // 计时器回调可能还没被调度；完成时间已经越过截止时间，
                // 仍按超时处理，避免把本次过期留给下一次交换。
                _expired = true;
                _expiresAt = 0;
                StopTimer(_timer, IntPtr.Zero, 0, 0);
                _timer.ReleasePendingOwner();
                return false;
            }

            _expiresAt = 0;
            StopTimer(_timer, IntPtr.Zero, 0, 0);
            _timer.ReleasePendingOwner();
            return true;
        }
    }

    internal void Observe()
    {
        lock (_gate)
        {
            if (_disposed || _expiresAt == 0) return;
            var remaining = _expiresAt - Stopwatch.GetTimestamp();
            if (remaining > 0)
            {
                var due = -(remaining * 10000000 / Stopwatch.Frequency + 1);
                SetThreadpoolTimer(_timer, ref due, 0, 0);
                return;
            }
            _expiresAt = 0;
            _expired = true;
            _timer.ReleasePendingOwner();
            _cancelling++;
            _cancellingThread = Environment.CurrentManagedThreadId;
        }
        try { _source.Cancel(); }
        catch (ObjectDisposedException) { }
        finally
        {
            lock (_gate)
            {
                _cancelling--;
                if (_cancelling == 0) Monitor.PulseAll(_gate);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _expiresAt = 0;
            _timer.ReleasePendingOwner();
            // 另一个线程可能仍在 _source.Cancel() 里派发回调，不能提前释放
            // CancellationTokenSource。取消回调自身调用 Dispose 时要跳过等待。
            while (_cancelling != 0
                   && _cancellingThread != Environment.CurrentManagedThreadId)
            {
                Monitor.Wait(_gate);
            }
        }
        _timer.Dispose();
        _source.Dispose();
    }

    private static IntPtr CreateTimer(IntPtr callback, IntPtr context)
        => CreateThreadpoolTimer(callback, context, IntPtr.Zero);

    private sealed class NativeTimer : SafeHandle
    {
        private static readonly NativeCallback Callback = Invoke;
        private GCHandle _context;
        private GCHandle _pendingOwner;
        internal NativeTimer(InputExchangeDeadline owner, Func<IntPtr, IntPtr, IntPtr> create) : base(IntPtr.Zero, true)
        {
            _context = GCHandle.Alloc(owner, GCHandleType.Weak);
            try
            {
                _pendingOwner = GCHandle.Alloc(null);
                SetHandle(create(Marshal.GetFunctionPointerForDelegate(Callback), GCHandle.ToIntPtr(_context)));
                if (IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            catch
            {
                if (_pendingOwner.IsAllocated) _pendingOwner.Free();
                _context.Free();
                throw;
            }
        }
        internal void RetainPendingOwner(InputExchangeDeadline owner) => _pendingOwner.Target = owner;
        internal void ReleasePendingOwner() => _pendingOwner.Target = null;
        public override bool IsInvalid => handle == IntPtr.Zero;
        private static void Invoke(IntPtr instance, IntPtr context, IntPtr timer)
        {
            if (GCHandle.FromIntPtr(context).Target is not InputExchangeDeadline owner) return;
            DisassociateCurrentThreadFromCallback(instance);
            owner.Observe();
        }
        protected override bool ReleaseHandle()
        {
            StopNativeTimer(handle, IntPtr.Zero, 0, 0);
            WaitForThreadpoolTimerCallbacks(handle, true);
            CloseThreadpoolTimer(handle);
            _context.Free();
            _pendingOwner.Free();
            return true;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void NativeCallback(IntPtr instance, IntPtr context, IntPtr timer);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateThreadpoolTimer(IntPtr callback, IntPtr context, IntPtr environment);
    [DllImport("kernel32.dll")]
    private static extern void SetThreadpoolTimer(NativeTimer timer, ref long due, uint period, uint window);
    [DllImport("kernel32.dll", EntryPoint = "SetThreadpoolTimer")]
    private static extern void StopTimer(NativeTimer timer, IntPtr due, uint period, uint window);
    [DllImport("kernel32.dll", EntryPoint = "SetThreadpoolTimer")]
    private static extern void StopNativeTimer(IntPtr timer, IntPtr due, uint period, uint window);
    [DllImport("kernel32.dll")]
    private static extern void WaitForThreadpoolTimerCallbacks(IntPtr timer, [MarshalAs(UnmanagedType.Bool)] bool cancelPending);
    [DllImport("kernel32.dll")]
    private static extern void CloseThreadpoolTimer(IntPtr timer);
    [DllImport("kernel32.dll")]
    private static extern void DisassociateCurrentThreadFromCallback(IntPtr instance);
}

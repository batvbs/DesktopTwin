using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace DesktopTwin.Input;

/// <summary>Coalesces notifications for one reader; one reusable timer replaces per-wait timeout tasks.</summary>
internal sealed class InputWakeSignal : IDisposable
{
    // Only wake tokens coalesce; InputPacketQueue retains the ordered input transitions.
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
        AllowSynchronousContinuations = false
    });
    private readonly object _gate = new();
    private readonly ITimer _timer;
    private readonly TimeProvider _clock;
    private bool _timerArmed;
    private bool _disposed;
    private long _wakeAt;

    internal InputWakeSignal() : this(null) { }

    internal InputWakeSignal(TimeProvider? clock)
    {
        _clock = clock ?? TimeProvider.System;
        _timer = _clock.CreateTimer(static state => ((InputWakeSignal)state!).OnTimer(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    // GetTickCount64 advances in 10-16 ms steps on .NET 10/Windows. Share a high-resolution
    // monotonic clock for grants and heartbeat deadlines, avoiding repeated short remainder waits.
    internal long Milliseconds => (long)_clock.GetElapsedTime(0).TotalMilliseconds;

    internal void Set()
    {
        lock (_gate)
        {
            if (_disposed) return;
            StopTimer();
            _wake.Writer.TryWrite(0);
        }
    }

    /// <summary>The single reader clears one old token before rechecking durable queue, lease and request state.</summary>
    internal bool ClearPending() => _wake.Reader.TryRead(out _);

    /// <summary>The single owner consumes each result once; its shutdown must signal the pending read.</summary>
    internal ValueTask<byte> WaitAsync(int milliseconds)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfLessThan(milliseconds, Timeout.Infinite);
            if (milliseconds == 0) return new ValueTask<byte>(0);
            if (_wake.Reader.TryRead(out var notified)) return new ValueTask<byte>(notified);
            if (milliseconds == Timeout.Infinite) StopTimer();
            else
            {
                _wakeAt = Milliseconds + milliseconds;
                _timerArmed = true;
                _timer.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
            }
            return _wake.Reader.ReadAsync();
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_disposed || !_timerArmed) return;
            var remaining = _wakeAt - Milliseconds;
            if (remaining > 0)
            {
                // A queued callback belongs to an old wait; do not turn it into a new wake token.
                _timer.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
                return;
            }
            _timerArmed = false;
            _wake.Writer.TryWrite(0);
        }
    }

    private void StopTimer()
    {
        if (!_timerArmed) return;
        _timerArmed = false;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
            _wake.Writer.TryWrite(0);
        }
    }
}

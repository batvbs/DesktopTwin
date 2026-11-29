using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace DesktopTwin.Input;

/// <summary>Coalesces producer notifications; timed waits resume directly on their existing pool worker.</summary>
internal sealed class InputWakeSignal : IDisposable, IValueTaskSource<byte>
{
    private enum WakeState { Idle, Waiting, Ready }
    private readonly object _gate = new();
    private readonly ITimer _timer;
    private readonly TimeProvider _clock;
    private readonly long _origin;
    private bool _timerArmed;
    private bool _disposed;
    private bool _notified;
    private WakeState _state;
    private ManualResetValueTaskSourceCore<byte> _source;
    private long _wakeAt;

    internal InputWakeSignal() : this(null) { }

    internal InputWakeSignal(TimeProvider? clock)
    {
        _clock = clock ?? TimeProvider.System;
        _origin = _clock.GetTimestamp();
        _timer = _clock.CreateTimer(static state => ((InputWakeSignal)state!).OnTimer(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    // GetTickCount64 advances in 10-16 ms steps on .NET 10/Windows. Share a high-resolution
    // monotonic clock for grants and heartbeat deadlines, avoiding repeated short remainder waits.
    internal long Milliseconds => (long)_clock.GetElapsedTime(_origin).TotalMilliseconds;

    internal void Set()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_state != WakeState.Waiting) { _notified = true; return; }
            PrepareCompletion(runAsynchronously: true);
        }
        // Producers only publish; input IO never runs on the notifying thread.
        _source.SetResult(0);
    }

    /// <summary>The single reader clears one old token before rechecking durable queue, lease and request state.</summary>
    internal bool ClearPending()
    {
        lock (_gate)
        {
            var notified = _notified;
            _notified = false;
            return notified;
        }
    }

    /// <summary>The single owner consumes each result once; its shutdown must signal the pending read.</summary>
    internal ValueTask<byte> WaitAsync(int milliseconds)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfLessThan(milliseconds, Timeout.Infinite);
            if (_state != WakeState.Idle) throw new InvalidOperationException("Consume the previous input wake before waiting again.");
            if (milliseconds == 0) return new ValueTask<byte>(0);
            if (_notified) { _notified = false; return new ValueTask<byte>(0); }
            _source.Reset();
            _state = WakeState.Waiting;
            if (milliseconds != Timeout.Infinite)
            {
                _wakeAt = Milliseconds + milliseconds;
                _timerArmed = true;
                _timer.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
            }
            return new ValueTask<byte>(this, _source.Version);
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_disposed || _state != WakeState.Waiting || !_timerArmed) return;
            var remaining = _wakeAt - Milliseconds;
            if (remaining > 0)
            {
                // A queued callback belongs to an old wait; do not turn it into a new wake token.
                _timer.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
                return;
            }
            PrepareCompletion(runAsynchronously: false);
        }
        // Already on a managed timer worker. An inline continuation may consume this result,
        // rearm or dispose the signal; nothing may touch the old operation after publishing.
        _source.SetResult(0);
    }

    private void PrepareCompletion(bool runAsynchronously)
    {
        _state = WakeState.Ready;
        StopTimer();
        _source.RunContinuationsAsynchronously = runAsynchronously;
    }

    private void StopTimer()
    {
        if (!_timerArmed) return;
        _timerArmed = false;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        bool complete;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            complete = _state == WakeState.Waiting;
            if (complete) PrepareCompletion(runAsynchronously: true);
        }
        _timer.Dispose();
        if (complete) _source.SetResult(0);
    }

    byte IValueTaskSource<byte>.GetResult(short token)
    {
        lock (_gate)
        {
            if (_state != WakeState.Ready || _source.GetStatus(token) == ValueTaskSourceStatus.Pending)
                throw new InvalidOperationException("Input wake is not ready or was already consumed.");
            try { return _source.GetResult(token); }
            finally { _state = WakeState.Idle; }
        }
    }
    ValueTaskSourceStatus IValueTaskSource<byte>.GetStatus(short token) => _source.GetStatus(token);
    void IValueTaskSource<byte>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _source.OnCompleted(continuation, state, token, flags);
}

namespace DesktopTwin.Tests;

/// <summary>
/// 可手动推进的 <see cref="TimeProvider"/>，用于验证相对输入的活动/发现节流。
/// </summary>
internal sealed class ManualSessionTime : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private long _timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _timestamp;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_timestamp);

    internal int TimerCount => _timers.Count(timer => !timer.Disposed && timer.Due != long.MaxValue);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    internal void Advance(TimeSpan amount)
    {
        var target = _timestamp + amount.Ticks;
        while (true)
        {
            var next = _timers.Where(timer => !timer.Disposed && timer.Due <= target)
                .MinBy(timer => timer.Due);
            if (next is null) break;
            _timestamp = next.Due;
            next.Due = next.Period > 0 ? _timestamp + next.Period : long.MaxValue;
            next.Fire();
        }

        _timestamp = target;
    }

    private sealed class ManualTimer(ManualSessionTime owner, TimerCallback callback, object? state) : ITimer
    {
        internal long Due { get; set; }
        internal long Period { get; private set; }
        internal bool Disposed { get; private set; }
        internal void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (Disposed) return false;
            Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : owner._timestamp + dueTime.Ticks;
            Period = period.Ticks;
            return true;
        }

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

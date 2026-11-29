namespace DesktopTwin.Tests;

/// <summary>Fires callbacks explicitly, including callbacks already queued before a timer was stopped.</summary>
internal sealed class ManualInputClock : TimeProvider
{
    private long _milliseconds;
    internal ControlledTimer Timer { get; private set; } = null!;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Interlocked.Read(ref _milliseconds);
    internal void Advance(long milliseconds) => Interlocked.Add(ref _milliseconds, milliseconds);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => Timer = new ControlledTimer(callback, state);

    internal sealed class ControlledTimer(TimerCallback callback, object? state) : ITimer
    {
        private bool _disposed;
        internal bool Scheduled { get; private set; }
        internal int Arms { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Scheduled = dueTime != Timeout.InfiniteTimeSpan;
            if (Scheduled) Arms++;
            return true;
        }
        internal void FireQueued() { Scheduled = false; callback(state); }
        public void Dispose() { _disposed = true; Scheduled = false; }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

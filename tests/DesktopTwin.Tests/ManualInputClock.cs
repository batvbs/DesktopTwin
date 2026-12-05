namespace DesktopTwin.Tests;

internal sealed class ManualInputClock : TimeProvider
{
    private long _milliseconds;
    internal ControlledTimer Timer { get; private set; } = null!;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Interlocked.Read(ref _milliseconds);
    internal void Advance(long milliseconds) => Interlocked.Add(ref _milliseconds, milliseconds);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => Timer = new ControlledTimer(callback, state, dueTime);

    internal sealed class ControlledTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private bool _disposed;
        internal bool Scheduled { get; private set; } = dueTime != Timeout.InfiniteTimeSpan;
        internal int Arms { get; private set; } = dueTime != Timeout.InfiniteTimeSpan ? 1 : 0;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Scheduled = dueTime != Timeout.InfiniteTimeSpan;
            if (Scheduled) Arms++;
            return true;
        }
        internal void FireQueued() { Scheduled = false; callback(state); }
        internal void FireStale() { callback(state); }
        public void Dispose() { _disposed = true; Scheduled = false; }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

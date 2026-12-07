using DesktopTwin.Input;
using System.Diagnostics;

namespace DesktopTwin.Tests;

public sealed class InputWakeSignalTests
{
    [Fact]
    public Task TimedWakeResumesOnItsWorkerAndCanDisposeInline() => CheckTimedContinuationAsync();

    private static async Task CheckTimedContinuationAsync()
    {
        var clock = new ManualInputClock();
        using var signal = new InputWakeSignal(clock);
        var pending = signal.WaitAsync(50);
        Assert.False(pending.IsCompleted);
        var finished = new TaskCompletionSource<(int Thread, bool Inline)>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
        {
            try
            {
                Assert.True(Thread.CurrentThread.IsThreadPoolThread);
                Assert.Equal(0, Completed(pending));
                var inline = new StackTrace().GetFrames().Any(f => f.GetMethod()?.DeclaringType == typeof(InputWakeSignal));
                signal.Dispose();
                finished.SetResult((Environment.CurrentManagedThreadId, inline));
            }
            catch (Exception error) { finished.SetException(error); }
        });
        clock.Advance(50);
        var worker = 0;
        await Task.Run(() => { worker = Environment.CurrentManagedThreadId; clock.Timer.FireQueued(); })
            .WaitAsync(TimeSpan.FromSeconds(5));
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(worker, result.Thread);
        Assert.True(result.Inline);
    }

    [Fact]
    public void PendingWakeResultsMustBeReadyAndConsumedBeforeReuse()
    {
        using var signal = new InputWakeSignal();
#pragma warning disable CA2012
        var first = signal.WaitAsync(Timeout.Infinite);
        Assert.Throws<InvalidOperationException>(() => first.GetAwaiter().GetResult());
        Assert.Throws<InvalidOperationException>(() => { _ = signal.WaitAsync(10); });
        signal.Set();
        Assert.Throws<InvalidOperationException>(() => { _ = signal.WaitAsync(10); });
        Assert.Equal(0, Completed(first));
        Assert.Throws<InvalidOperationException>(() => first.GetAwaiter().GetResult());
        var second = signal.WaitAsync(Timeout.Infinite);
        Assert.Throws<InvalidOperationException>(() => first.GetAwaiter().GetResult());
        signal.Set();
        Assert.Equal(0, Completed(second));
#pragma warning restore CA2012
    }

    [Fact]
    public void BufferedNotificationsDoNotScheduleTimeoutWork()
    {
        var clock = new ManualInputClock();
        clock.Advance(1000000);
        using var signal = new InputWakeSignal(clock);
        Assert.Equal(0, signal.Milliseconds);
        clock.Advance(7);
        Assert.Equal(7, signal.Milliseconds);
        signal.Set();
        Assert.Equal(0, Completed(signal.WaitAsync(60000)));
        Assert.Equal(0, clock.Timer.Arms);
        Assert.False(clock.Timer.Scheduled);
        Assert.Throws<ArgumentOutOfRangeException>(() => Completed(signal.WaitAsync(-2)));
    }

    [Fact]
    public void QueuedTimeoutCannotWakeIdleOrCompleteANewerWaitEarly()
    {
        var clock = new ManualInputClock();
        using var signal = new InputWakeSignal(clock);
        var first = signal.WaitAsync(10);
        signal.Set();
        Assert.False(clock.Timer.Scheduled);
        Assert.Equal(0, Completed(first));
        var idle = signal.WaitAsync(Timeout.Infinite);
        clock.Advance(100);
        clock.Timer.FireStale();
        Assert.False(idle.IsCompleted);
        signal.Set();
        Assert.Equal(0, Completed(idle));
        var fresh = signal.WaitAsync(100);
        clock.Advance(40);
        clock.Timer.FireStale();
        Assert.True(clock.Timer.Scheduled);
        Assert.False(fresh.IsCompleted);
        clock.Advance(60);
        Assert.True(clock.Timer.Scheduled);
        clock.Timer.FireQueued();
        Assert.Equal(0, Completed(fresh));
        clock.Timer.FireQueued();
        Assert.False(signal.ClearPending());
    }

    [Fact]
    public void DisposalDrainsTheReaderAndIgnoresAnAlreadyQueuedTimeout()
    {
        var clock = new ManualInputClock();
        var signal = new InputWakeSignal(clock);
        var pending = signal.WaitAsync(10);
        signal.Dispose();
        Assert.Equal(0, Completed(pending));
        clock.Advance(10);
        clock.Timer.FireQueued();
        signal.Set();
        signal.Dispose();
        Assert.Throws<ObjectDisposedException>(() => Completed(signal.WaitAsync(1)));
    }

    [Fact]
    public Task ProducerSignalsNeverRunTheReaderOnTheProducerThread() => CheckProducerContinuationAsync();

    private static async Task CheckProducerContinuationAsync()
    {
        using var signal = new InputWakeSignal();
        var pending = signal.WaitAsync(60000);
        Assert.False(pending.IsCompleted);
        var finished = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
        {
            try { Assert.Equal(0, Completed(pending)); finished.SetResult(Environment.CurrentManagedThreadId); }
            catch (Exception error) { finished.SetException(error); }
        });
        var producerId = 0;
        var producer = new Thread(() => { producerId = Environment.CurrentManagedThreadId; signal.Set(); })
        {
            IsBackground = true
        };
        producer.Start();
        Assert.True(producer.Join(TimeSpan.FromSeconds(5)));
        Assert.NotEqual(producerId, await finished.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task TimeoutFirstThenSetLeavesNotificationForNextWait()
    {
        var clock = new ManualInputClock();
        using var signal = new InputWakeSignal(clock);
        var pending = signal.WaitAsync(1);
        clock.Advance(1);
        clock.Timer.FireQueued();
        Assert.Equal(0, await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        signal.Set();
        var next = signal.WaitAsync(Timeout.Infinite);
        Assert.True(next.IsCompleted);
        Assert.Equal(0, await next.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ClearingAnOldNotificationPreservesTheNextRacingSignal()
    {
        using var signal = new InputWakeSignal();
        signal.Set();
        Assert.True(signal.ClearPending());
        Assert.False(signal.ClearPending());
        var pending = signal.WaitAsync(Timeout.Infinite);
        Assert.False(pending.IsCompleted);
        signal.Set();
        Assert.Equal(0, Completed(pending));
    }

    [Fact]
    public void BurstsCoalesceAndNewSignalsAndDisposalStillCompleteAPendingWait()
    {
        using var signal = new InputWakeSignal();
        for (var i = 0; i < 10000; i++) signal.Set();
        Assert.Equal(0, Completed(signal.WaitAsync(Timeout.Infinite)));
        var pending = signal.WaitAsync(Timeout.Infinite);
        Assert.False(pending.IsCompleted);
        for (var i = 0; i < 10000; i++) signal.Set();
        Assert.Equal(0, Completed(pending));
        Assert.Equal(0, Completed(signal.WaitAsync(Timeout.Infinite)));
        var next = signal.WaitAsync(Timeout.Infinite);
        Assert.False(next.IsCompleted);
        signal.Set();
        Assert.Equal(0, Completed(next));
        var last = signal.WaitAsync(Timeout.Infinite);
        Assert.False(last.IsCompleted);
        signal.Dispose();
        Assert.Equal(0, Completed(last));
        Assert.Throws<ObjectDisposedException>(() => Completed(signal.WaitAsync(Timeout.Infinite)));
    }

    [Fact]
    public void WarmBufferedPendingAndTimedWaitsDoNotAllocatePerNotification()
    {
        using var signal = new InputWakeSignal();
        for (var i = 0; i < 1000; i++) RoundTrip(signal);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var checksum = 0;
        for (var i = 0; i < 10000; i++) checksum += RoundTrip(signal);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, checksum);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task DeadlineCanBeRearmedAndIsDisabledWhenTheReaderReturnsToIdle()
    {
        var clock = new ManualInputClock();
        using var signal = new InputWakeSignal(clock);
        Assert.Equal(0, Completed(signal.WaitAsync(0)));
        var timed = signal.WaitAsync(10);
        clock.Advance(10);
        clock.Timer.FireQueued();
        await timed.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var idle = signal.WaitAsync(Timeout.Infinite);
        Assert.False(clock.Timer.Scheduled);
        Assert.False(idle.IsCompleted);
        signal.Set();
        Assert.Equal(0, Completed(idle));
        var rearmed = signal.WaitAsync(10);
        Assert.True(clock.Timer.Scheduled);
        clock.Advance(10);
        clock.Timer.FireQueued();
        await rearmed.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static int RoundTrip(InputWakeSignal signal)
    {
        signal.Set();
        var buffered = Completed(signal.WaitAsync(Timeout.Infinite));
        var pending = signal.WaitAsync(60000);
        if (pending.IsCompleted) throw new InvalidOperationException("Unexpected notification.");
        signal.Set();
        return buffered + Completed(pending);
    }

    private static byte Completed(ValueTask<byte> value)
    {
        if (!value.IsCompletedSuccessfully) throw new InvalidOperationException("Notification did not complete.");
        return value.Result;
    }
}

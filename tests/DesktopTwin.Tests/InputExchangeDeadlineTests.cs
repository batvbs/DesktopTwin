using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class InputExchangeDeadlineTests
{
    [Fact]
    public void ExpiredExchangeCannotBeCompleted()
    {
        using var deadline = new InputExchangeDeadline(default, 60000);
        deadline.Begin();
        // 计时器回调可能还没被调度，但完成时间已经越过截止时间。
        Field(typeof(InputExchangeDeadline), "_expiresAt").SetValue(deadline, 1L);
        Assert.False(deadline.TryComplete());
        deadline.End();
    }

    [Fact]
    public void DisposedExchangeCannotBeCompleted()
    {
        var deadline = new InputExchangeDeadline(default, 60000);
        deadline.Dispose();
        Assert.False(deadline.TryComplete());
    }

    [Fact]
    public void ObserveAfterSourceDisposalSwallowsObjectDisposed()
    {
        var deadline = new InputExchangeDeadline(default, 60000);
        try
        {
            deadline.Begin();
            var source = Assert.IsType<CancellationTokenSource>(
                Field(typeof(InputExchangeDeadline), "_source").GetValue(deadline));
            source.Dispose();
            Field(typeof(InputExchangeDeadline), "_expiresAt").SetValue(deadline, 1L);
            deadline.Observe();
        }
        finally
        {
            deadline.Dispose();
        }
    }

    [Fact]
    public void NativeAllocationFailuresAreReportedWithoutRetainingTheOwner()
    {
        using var stop = new CancellationTokenSource();
        var failure = Assert.Throws<Win32Exception>(() => new InputExchangeDeadline(stop.Token, 1000,
            (_, _) => { Marshal.SetLastPInvokeError(8); return IntPtr.Zero; }));
        Assert.Equal(8, failure.NativeErrorCode);
        var expected = new IOException("synthetic allocation failure");
        Assert.Same(expected, Assert.Throws<IOException>(() =>
            new InputExchangeDeadline(stop.Token, 1000, (_, _) => throw expected)));
        stop.Cancel();
    }

    [Fact]
    public void NativeContextDoesNotRootAnAbandonedOwnerAndItsCallbackIsHarmless()
    {
        var abandoned = AbandonOwner();
        using var handle = abandoned.Handle;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(abandoned.Owner.IsAlive);
        var context = Assert.IsType<GCHandle>(Field(handle.GetType(), "_context").GetValue(handle));
        var callback = Assert.IsAssignableFrom<Delegate>(Field(handle.GetType(), "Callback", true).GetValue(null));
        callback.DynamicInvoke(IntPtr.Zero, GCHandle.ToIntPtr(context), handle.DangerousGetHandle());
        GC.KeepAlive(handle);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Owner, SafeHandle Handle) AbandonOwner(bool completedExchange = false)
    {
        var deadline = new InputExchangeDeadline(default);
        if (completedExchange) { deadline.Begin(); deadline.End(); }
        var timer = Assert.IsAssignableFrom<SafeHandle>(Field(typeof(InputExchangeDeadline), "_timer").GetValue(deadline));
        return (new WeakReference(deadline), timer);
    }

    private static FieldInfo Field(Type type, string name, bool isStatic = false)
        => Assert.IsAssignableFrom<FieldInfo>(type.GetField(name, BindingFlags.NonPublic | (isStatic ? BindingFlags.Static : BindingFlags.Instance)));

    [Fact]
    public async Task ArmedDeadlineSurvivesCollectionUntilItCancelsThePendingOperation()
    {
        var pending = ArmWithoutCallerRoot();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.True(pending.Owner.IsAlive, "An armed deadline must keep its cancellation callback reachable.");
        ExpireWithoutCallerRoot(pending.Owner);
        await pending.Cancelled.WaitAsync(TimeSpan.FromSeconds(5));
        for (var attempt = 0; attempt < 100 && pending.Owner.IsAlive; attempt++)
        {
            await Task.Delay(10);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(pending.Owner.IsAlive, "Expiration must release the callback root.");
    }

    [Fact]
    public void CompletedExchangeReleasesItsOwnerWithoutRequiringDisposal()
    {
        var abandoned = AbandonOwner(completedExchange: true);
        using var handle = abandoned.Handle;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(abandoned.Owner.IsAlive);
        GC.KeepAlive(handle);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Owner, Task Cancelled) ArmWithoutCallerRoot()
    {
        var deadline = new InputExchangeDeadline(default, 60000);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        deadline.Token.Register(() => cancelled.TrySetResult());
        deadline.Begin();
        return (new WeakReference(deadline), cancelled.Task);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExpireWithoutCallerRoot(WeakReference owner)
    {
        var deadline = Assert.IsType<InputExchangeDeadline>(owner.Target);
        Field(typeof(InputExchangeDeadline), "_expiresAt").SetValue(deadline, 1L);
        deadline.Observe();
    }

    [Fact]
    public async Task CompletedExchangesDisarmTheDeadlineAndLeaveIdleUncancelled()
    {
        // 频繁 Begin/End 用长窗口，避免线程调度停顿本身被当成超时。
        using var deadline = new InputExchangeDeadline(default, 60000);
        for (var i = 0; i < 1000; i++) { deadline.Begin(); deadline.End(); }
        // End 必须清掉截止时间，迟到的回调才不会把空闲期误判为超时。
        Assert.Equal(0L, (long)Field(typeof(InputExchangeDeadline), "_expiresAt").GetValue(deadline)!);
        deadline.Observe();
        await Task.Delay(150);
        Assert.False(deadline.Token.IsCancellationRequested);
        deadline.Begin();
        // 再显式把截止时间推到过去，验证过期路径。
        Field(typeof(InputExchangeDeadline), "_expiresAt").SetValue(deadline, 1L);
        deadline.Observe();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.Delay(Timeout.Infinite, deadline.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        deadline.End();
        Assert.ThrowsAny<OperationCanceledException>(deadline.Begin);
    }

    [Fact]
    public void RenewalSurvivesTheOldDeadlineButStillExpires()
    {
        using var deadline = new InputExchangeDeadline(default, 60000);
        var expiresAt = Field(typeof(InputExchangeDeadline), "_expiresAt");
        deadline.Begin();
        expiresAt.SetValue(deadline, 1L);
        deadline.End();
        deadline.Begin();
        deadline.Observe();
        Assert.False(deadline.Token.IsCancellationRequested);
        expiresAt.SetValue(deadline, 1L);
        deadline.Observe();
        Assert.True(deadline.Token.IsCancellationRequested);
        Assert.ThrowsAny<OperationCanceledException>(deadline.Begin);
    }

    [Fact]
    public void QueuedCallbacksCannotExpireANewerOrIdleExchange()
    {
        using var deadline = new InputExchangeDeadline(default, 60000);
        deadline.Begin();
        deadline.End();
        deadline.Observe();
        Assert.False(deadline.Token.IsCancellationRequested);
        deadline.Begin();
        deadline.Observe();
        Assert.False(deadline.Token.IsCancellationRequested);
        deadline.End();
        deadline.Dispose();
        deadline.Observe();
    }

    [Fact]
    public async Task DisposingFromTheCancellationCallbackDoesNotWaitOnItself()
    {
        using var deadline = new InputExchangeDeadline(default, 20);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = deadline.Token.Register(() => { deadline.Dispose(); completed.SetResult(); });
        deadline.Begin();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        deadline.End();
        Assert.Throws<ObjectDisposedException>(deadline.Begin);
    }

    [Fact]
    public async Task DisposeWaitsForInFlightCancellationCallback()
    {
        using var deadline = new InputExchangeDeadline(default, 60000);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = deadline.Token.Register(() =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        });
        deadline.Begin();
        Field(typeof(InputExchangeDeadline), "_expiresAt").SetValue(deadline, 1L);

        var observeTask = Task.Run(deadline.Observe);
        Task? disposeTask = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            disposeTask = Task.Run(deadline.Dispose);
            var disposeStarted = SpinWait.SpinUntil(
                () => (bool)Field(typeof(InputExchangeDeadline), "_disposed").GetValue(deadline)!,
                TimeSpan.FromSeconds(5));
            Assert.True(disposeStarted, "Dispose did not start within the test timeout.");
            // 只看到 _disposed 变 true 不足以证明 Dispose 真的在等回调；
            // 给它一个完整的调度窗口，若它先完成就说明没有等待阻塞中的回调。
            var completed = await Task.WhenAny(
                disposeTask,
                Task.Delay(TimeSpan.FromMilliseconds(250)));
            Assert.NotSame(disposeTask, completed);
        }
        finally
        {
            // 断言或等待超时也必须释放回调，否则 registration.Dispose
            // 会等待一个永远阻塞的 CancellationToken 回调。
            release.TrySetResult();
        }

        await observeTask.WaitAsync(TimeSpan.FromSeconds(5));
        if (disposeTask is not null)
        {
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task DisposalAndExpirationCanRaceWithoutTouchingFreedContext()
    {
        for (var i = 0; i < 32; i++)
        {
            using var deadline = new InputExchangeDeadline(default, 10);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = deadline.Token.Register(() => entered.TrySetResult());
            deadline.Begin();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(deadline.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
            deadline.End();
        }
    }

    [Fact]
    public void CancelledParentsAndInvalidDurationsCannotStartAnExchange()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        using var deadline = new InputExchangeDeadline(stop.Token);
        Assert.ThrowsAny<OperationCanceledException>(deadline.Begin);
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputExchangeDeadline(default, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputExchangeDeadline(default, 60001));
    }
}

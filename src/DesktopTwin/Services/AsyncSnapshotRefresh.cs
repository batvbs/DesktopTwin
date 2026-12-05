using System;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

/// <summary>
/// 把「采集快照」和「发布快照」分开：采集在后台执行，发布留在调用线程。
/// 同一时间只跑一次；采集期间的新请求会合并成一次后续刷新。
/// </summary>
internal sealed class AsyncSnapshotRefresh<T>(
    Func<Task<T>> collect, Action<T> publish, Action<Exception> failed) : IDisposable
{
    private Task _operation = Task.CompletedTask;
    private bool _running;
    private bool _pending;
    private bool _disposed;

    internal Task RequestAsync() => Enqueue(force: true);

    /// <summary>
    /// 定时轮询：已有采集时只复用当前任务，不标记为“需要补扫”，
    /// 避免持续轮询把每一轮结果都丢弃。
    /// </summary>
    internal Task PollAsync() => Enqueue(force: false);

    private Task Enqueue(bool force)
    {
        if (_disposed) return Task.CompletedTask;
        if (!_running)
        {
            _running = true;
            _pending = true;
            // 先挂出完成任务再开始采集。collect/publish 可能在首个 await
            // 之前同步回调 RequestAsync，此时调用方必须拿到仍在进行的任务，
            // 而不是上一轮已经完成的任务。
            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _operation = completion.Task;
            _ = RunAsync(completion);
            return _operation;
        }

        if (force)
        {
            _pending = true;
        }

        return _operation;
    }

    private async Task RunAsync(TaskCompletionSource completion)
    {
        Exception? callbackFailure = null;
        try
        {
            while (_pending && !_disposed)
            {
                _pending = false;
                T snapshot;
                try
                {
                    snapshot = await collect();
                }
                catch (Exception exception)
                {
                    if (!_disposed && !_pending)
                    {
                        try { failed(exception); }
                        catch (Exception callbackError) { callbackFailure ??= callbackError; }
                    }
                    continue;
                }
                if (!_disposed && !_pending)
                {
                    try { publish(snapshot); }
                    catch (Exception callbackError) { callbackFailure ??= callbackError; }
                }
            }

            // 回调异常要交给调用方，但不能中断已经排队的刷新。
            if (callbackFailure is null) completion.TrySetResult();
            else completion.TrySetException(callbackFailure);
        }
        finally
        {
            _running = false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _pending = false;
    }
}

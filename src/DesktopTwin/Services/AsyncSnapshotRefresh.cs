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

    internal Task RequestAsync()
    {
        if (_disposed) return Task.CompletedTask;
        _pending = true;
        if (!_running)
        {
            _running = true;
            // 先挂出完成任务再开始采集。collect/publish 可能在首个 await
            // 之前同步回调 RequestAsync，此时调用方必须拿到仍在进行的任务，
            // 而不是上一轮已经完成的任务。
            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _operation = completion.Task;
            _ = RunAsync(completion);
        }
        return _operation;
    }

    private async Task RunAsync(TaskCompletionSource completion)
    {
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
                    if (!_disposed && !_pending) failed(exception);
                    continue;
                }
                if (!_disposed && !_pending) publish(snapshot);
            }
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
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

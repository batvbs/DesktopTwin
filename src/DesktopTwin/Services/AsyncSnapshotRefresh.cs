using System;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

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
            _operation = RunAsync();
        }
        return _operation;
    }

    private async Task RunAsync()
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

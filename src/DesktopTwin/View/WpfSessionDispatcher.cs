using System;
using System.Threading.Tasks;
using System.Windows.Threading;
using DesktopTwin.Contracts;

namespace DesktopTwin.View;

internal sealed class WpfSessionDispatcher(Dispatcher dispatcher) : ISessionDispatcher
{
    public bool CheckAccess() => dispatcher.CheckAccess();
    public Task InvokeAsync(Func<Task> action) => CheckAccess()
        ? action() : dispatcher.InvokeAsync(action).Task.Unwrap();
    public Task InvokeAsync(Action action)
    {
        if (!CheckAccess()) return dispatcher.InvokeAsync(action).Task;
        action();
        return Task.CompletedTask;
    }
    public void Post(Action action)
    {
        if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            dispatcher.BeginInvoke(action, DispatcherPriority.Background);
    }
}

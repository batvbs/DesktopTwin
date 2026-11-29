using System;
using System.Threading.Tasks;

namespace DesktopTwin.Contracts;

internal interface ISessionDispatcher
{
    bool CheckAccess();
    Task InvokeAsync(Func<Task> action);
    Task InvokeAsync(Action action);
    void Post(Action action);
}

using System;
using System.Threading.Tasks;

namespace DesktopTwin.Contracts;

/// <summary>Serializes session state and native control commands on their owning thread.</summary>
internal interface ISessionDispatcher
{
    bool CheckAccess();
    Task InvokeAsync(Func<Task> action);
    Task InvokeAsync(Action action);
    void Post(Action action);
}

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

internal interface ISessionAutoLogin
{
    bool IsEnabled { get; }
    (string UserName, string Domain, string Password)? GetCredential();
    void StartWatching();
    void StopWatching();
}

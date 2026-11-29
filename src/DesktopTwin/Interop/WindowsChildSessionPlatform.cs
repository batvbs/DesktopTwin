using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Contracts;
using DesktopTwin.Services;
using Microsoft.Win32;

namespace DesktopTwin.Interop;

internal sealed class WindowsChildSessionPlatform : IChildSessionPlatform
{
    public bool IsChildSessionsEnabled() => ChildSessionNativeMethods.IsChildSessionsEnabled();
    public uint? TryGetChildSessionId() => ChildSessionNativeMethods.TryGetChildSessionId();
    public bool IsSessionActive(uint sessionId) => ChildSessionNativeMethods.IsSessionActive(sessionId);
    public void EnableChildSessions() => ChildSessionNativeMethods.EnableChildSessions();
    public void DisableChildSessions() => ChildSessionNativeMethods.DisableChildSessions();
    public (string State, string StartType) QueryTermService() => ChildSessionEnvironmentCheck.QueryTermService();
    public Task<uint?> RequestLogoffAsync(uint sessionId) => Task.Run(() =>
        ChildSessionNativeMethods.TerminateChildSession(sessionId, wait: false));
    public Task LaunchAsync(uint sessionId, string path, string arguments, bool elevated, CancellationToken cancellationToken) =>
        ChildSessionProcessLauncher.LaunchAsync(sessionId, path, arguments, elevated, cancellationToken);
    public void RecordConnectionFailure(int error, int? extendedError, string message) =>
        ChildSessionEnvironmentCheck.RecordConnectionFailure(error, extendedError, message);
    public void ClearConnectionFailure() => ChildSessionEnvironmentCheck.ClearConnectionFailure();

    public bool IsLeastPrivilegeEnforced()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
            return key?.GetValue("EnableLUA") is int enableLua && enableLua != 0;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}

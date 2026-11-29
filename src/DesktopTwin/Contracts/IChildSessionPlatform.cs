using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Contracts;

internal interface IChildSessionPlatform
{
    bool IsChildSessionsEnabled();
    uint? TryGetChildSessionId();
    bool IsSessionActive(uint sessionId);
    void EnableChildSessions();
    void DisableChildSessions();
    (string State, string StartType) QueryTermService();
    Task<uint?> RequestLogoffAsync(uint sessionId);
    Task LaunchAsync(uint sessionId, string path, string arguments, bool elevated, CancellationToken cancellationToken);
    bool IsLeastPrivilegeEnforced();
    void RecordConnectionFailure(int error, int? extendedError, string message);
    void ClearConnectionFailure();
}

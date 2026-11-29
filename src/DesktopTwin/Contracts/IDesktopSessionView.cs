using System;
using System.Drawing;
using DesktopTwin.Models;

namespace DesktopTwin.Contracts;

internal interface IDesktopSessionView
{
    bool IsVisible { get; }
    Size? AvailableDesktopSize { get; }
    Size? ReportedDesktopSize { get; }
    IRdpSessionClient RdpHost { get; }
    event EventHandler? VisibilityChanged;
    event EventHandler? DesktopSizeChanged;
    void ShowAndActivate();
    void Hide();
    void Close();
}

internal interface IRdpSessionClient
{
    int ConnectedState { get; }
    ChildSessionConnectionFailedEventArgs? LastConnectionDiagnostic { get; }
    event EventHandler<ChildSessionConnectionFailedEventArgs>? ConnectionFailed;
    event EventHandler? ConnectionStateChanged;
    event EventHandler? LoginCompleted;
    void SetCredentialProvider(Func<(string UserName, string Domain, string Password)?>? provider);
    void SetSmartSizing(bool enabled);
    void SetSendSystemShortcutsToRemote(bool enabled);
    void SetAudioMuted(bool muted);
    void SetInputBlocked(bool enabled);
    void ConnectToChildSession(Size size);
    void DisconnectSession();
    void SendShowDesktopShortcut();
    void SendTaskViewShortcut();
}

using System;
using Size = System.Drawing.Size;
using System.Windows;
using DesktopTwin.Contracts;
using DesktopTwin.Interop;
using DesktopTwin.Models;

namespace DesktopTwin.View;

internal sealed class WpfDesktopSessionView : IDesktopSessionView
{
    private readonly MainWindow _window;

    internal WpfDesktopSessionView(MainWindow window)
    {
        _window = window;
        RdpHost = new RdpSessionClient(window.RdpHost);
        window.IsVisibleChanged += OnVisibilityChanged;
        window.RdpHost.DesktopSizeChanged += OnDesktopSizeChanged;
    }

    public bool IsVisible => _window.IsVisible;
    public Size? AvailableDesktopSize => _window.IsLoaded ? _window.GetWindowDisplaySettings().DesktopSize : null;
    public Size? ReportedDesktopSize => _window.RdpHost.ReportedDesktopSize;
    public IRdpSessionClient RdpHost { get; }
    public event EventHandler? VisibilityChanged;
    public event EventHandler? DesktopSizeChanged;
    private void OnDesktopSizeChanged(object? sender, EventArgs e) => DesktopSizeChanged?.Invoke(this, e);
    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        VisibilityChanged?.Invoke(this, EventArgs.Empty);

    public void ShowAndActivate()
    {
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void Hide() => _window.Hide();
    public void Close()
    {
        _window.IsVisibleChanged -= OnVisibilityChanged;
        _window.RdpHost.DesktopSizeChanged -= OnDesktopSizeChanged;
        _window.AllowClose = true;
        _window.Close();
    }
}

internal sealed class RdpSessionClient(RdpActiveXHost host) : IRdpSessionClient
{
    public int ConnectedState => host.ConnectedState;
    public ChildSessionConnectionFailedEventArgs? LastConnectionDiagnostic => host.LastConnectionDiagnostic;
    public event EventHandler? LoginCompleted
    {
        add => host.LoginCompleted += value;
        remove => host.LoginCompleted -= value;
    }
    public event EventHandler? ConnectionStateChanged
    {
        add => host.ConnectionStateChanged += value;
        remove => host.ConnectionStateChanged -= value;
    }
    public event EventHandler<ChildSessionConnectionFailedEventArgs>? ConnectionFailed
    {
        add => host.ConnectionFailed += value;
        remove => host.ConnectionFailed -= value;
    }
    public void SetCredentialProvider(Func<(string UserName, string Domain, string Password)?>? provider) => host.SetCredentialProvider(provider);
    public void SetSmartSizing(bool enabled) => host.SetSmartSizing(enabled);
    public void SetSendSystemShortcutsToRemote(bool enabled) => host.SetSendSystemShortcutsToRemote(enabled);
    public void SetAudioMuted(bool muted) => host.SetAudioMuted(muted);
    public void SetInputBlocked(bool enabled) => host.SetInputBlocked(enabled);
    public void ConnectToChildSession(Size size) => host.ConnectToChildSession(size);
    public void DisconnectSession() => host.DisconnectSession();
    public void SendShowDesktopShortcut() => host.SendShowDesktopShortcut();
    public void SendTaskViewShortcut() => host.SendTaskViewShortcut();
}

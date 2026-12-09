using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using DesktopTwin.View;
using Size = System.Drawing.Size;
using DesktopTwin.Interop;
using DesktopTwin.Localization;
using DesktopTwin.Models;

namespace DesktopTwin.Services;

public sealed partial class ChildSessionService
{
    private CancellationTokenSource? _workspaceRecovery;
    private bool _workspaceAttemptFailed;
    private bool _workspaceCredentialFailure;
    private bool _workspaceReconnectSuppressed;
    private uint? _workspaceSession;
    private DateTime? _workspaceLogon;
    private readonly Queue<string> _workspaceHistory = new();
    private long _nextWorkspaceVolumeProbe;
    private Task<AudioSessionMuteOutcome>? _workspaceVolumeProbe;
    private bool _workspaceVolumeApplied;
    private string? _workspaceCaptureObservation;

    internal WorkspaceSettings Workspace => _settings.Current.Workspace;
    internal SessionResourceMonitor ResourceMonitor { get; } = new();
    internal IReadOnlyCollection<string> WorkspaceHistory => _workspaceHistory;
    internal DateTime? WorkspaceLogon => ChildSessionId == _workspaceSession ? _workspaceLogon : null;
    internal Size? WorkspacePhysicalSize =>
        _desktopWindow?.RdpHost is { ReportedDesktopSizeIsLive: true } host ? host.ReportedDesktopSize : null;
    internal bool WorkspaceRecovering => _workspaceRecovery is not null;
    internal bool WorkspaceGraphicsEnabled => LocalGraphicsAccelerationEnabled
        || Workspace.Performance == WorkspacePerformance.High;
    internal float WorkspaceVolume => Math.Clamp(Workspace.Volume, 0, 100) / 100f;

    internal void ChangeWorkspaceRedirection(bool clipboard, bool drives, bool printers)
    {
        if (Workspace.ClipboardSharing == clipboard && Workspace.RedirectDrives == drives
            && Workspace.RedirectPrinters == printers)
            return;

        Workspace.ClipboardSharing = clipboard;
        Workspace.RedirectDrives = drives;
        Workspace.RedirectPrinters = printers;
        _settings.SaveSoon();
        if (_desktopWindow is { } window && (window.RdpHost.ConnectedState != 0 || IsConnectionAttemptInProgress()))
            ReconnectForRdpSettingChange(window, RdpSettingChange.WorkspaceRedirection,
                Locale.Get("Workspace.Redirection"));
    }

    internal void SetWorkspacePerformance(WorkspacePerformance performance)
    {
        var hadGraphics = WorkspaceGraphicsEnabled;
        Workspace.Performance = performance;
        _settings.SaveSoon();
        if (!_settings.Current.Mcp.Enabled)
            RdpWgcCapture.ResetAll();
        if (_desktopWindow is { } window && hadGraphics != WorkspaceGraphicsEnabled)
        {
            window.RdpHost.SetLocalGraphicsEnabled(WorkspaceGraphicsEnabled);
            if (window.RdpHost.ConnectedState == 1)
                ReconnectForRdpSettingChange(window, RdpSettingChange.LocalGraphics,
                    Locale.Get("Workspace.Performance"));
        }
    }

    internal void SetWorkspaceVolume(int value)
    {
        Workspace.Volume = Math.Clamp(value, 0, 100);
        _nextWorkspaceVolumeProbe = 0;
        _workspaceVolumeApplied = false;
        _settings.SaveSoon();
        if (ConnectedState == 1 && !AudioMuted)
            QueueWorkspaceVolumeProbe();
    }

    internal string DescribeWorkspaceTransport()
    {
        var graphics = _desktopWindow?.RdpHost.GraphicsOptionsAccepted;
        var result = graphics is { } options
            ? $" / {Locale.Get("Workspace.GraphicsAccepted")} {options.FrameBuffer}/{options.HardwareDecoding}"
            : string.Empty;
        var output = ConnectedState != 1 ? Locale.Get("Svc.Conn.None")
            : IsDesktopVisible ? Locale.Get("Workspace.VisibleOutput") : Locale.Get("Workspace.HiddenOutput");
        return $"{output}\n{Locale.Get("Workspace.Graphics")} {(WorkspaceGraphicsEnabled ? "On" : "Off")}{result}"
            + (_workspaceCaptureObservation is { } observation ? $"\n{observation}" : string.Empty);
    }

    private void WarmUpScreenshotForBackground(MainWindow window)
    {
        if (!_settings.Current.Mcp.Enabled || Workspace.Performance == WorkspacePerformance.Saver
            || !window.IsVisible || window.WindowState == WindowState.Minimized || !window.RdpHost.LoginComplete)
            return;

        var handle = new WindowInteropHelper(window).Handle;
        RdpWgcCapture.WarmUp(handle);
        if (TryGetRdpControlCrop(window.RdpHost, handle, out var crop))
            RdpWgcCapture.SetControlCrop(handle, crop);
    }

    private void UpdateWorkspaceStatus()
    {
        if (WorkspaceGraphicsEnabled && _desktopWindow is { IsVisible: true } visible
            && visible.WindowState != WindowState.Minimized)
            RdpWgcCapture.RetireIdleCapture(new WindowInteropHelper(visible).Handle);
        var interactive = IsDesktopVisible || IsConnectionAttemptInProgress();
        _statusTimer.Interval = TimeSpan.FromMilliseconds(interactive ? 500
            : Workspace.Performance == WorkspacePerformance.Saver ? 5000 : 2500);

        if (!_workspaceReconnectSuppressed && Workspace.AutoReconnect && ConnectedState == 0
            && Volatile.Read(ref _sessionEstablished) != 0 && ChildSessionId == _workspaceSession
            && _workspaceSession.HasValue && !IsConnectionAttemptInProgress() && _workspaceRecovery is null)
        {
            Volatile.Write(ref _sessionEstablished, 0);
            _ = RecoverWorkspaceAsync(automatic: true);
        }

        if (ConnectedState == 1 && !AudioMuted && !_workspaceVolumeApplied
            && (Workspace.Volume != 100 || _workspaceVolumeProbe is not null))
            QueueWorkspaceVolumeProbe();
    }

    private void QueueWorkspaceVolumeProbe()
    {
        if (_workspaceVolumeProbe is { IsCompleted: false }
            || Environment.TickCount64 < _nextWorkspaceVolumeProbe)
            return;

        _nextWorkspaceVolumeProbe = Environment.TickCount64 + 15000;
        var level = WorkspaceVolume;
        _workspaceVolumeProbe = Task.Run(() => AudioSessionMute.TrySetVolumeForCurrentProcess(level));
        _ = ConfirmVolumeAsync(_workspaceVolumeProbe, level);
    }

    private async Task ConfirmVolumeAsync(Task<AudioSessionMuteOutcome> probe, float level)
    {
        _workspaceVolumeApplied = await probe == AudioSessionMuteOutcome.Applied
            && level == WorkspaceVolume && ConnectedState == 1;
    }

    private void StopWorkspaceRecovery()
    {
        _workspaceReconnectSuppressed = true;
        _workspaceRecovery?.Cancel();
    }

    private void RecordWorkspaceEvent(string message, bool balloon = false)
    {
        if (_workspaceHistory.Count == 12)
            _workspaceHistory.Dequeue();
        _workspaceHistory.Enqueue($"{DateTime.Now:T} {message}");
        AppLog.Info(message);
        if (balloon)
            App.ShowTrayBalloon(Locale.Get("Main.Title"), message);
    }

    internal async Task RecoverWorkspaceAsync(bool automatic = false)
    {
        if (_disposed || SessionStartsSuspended || _workspaceRecovery is not null || IsConnectionAttemptInProgress())
            return;

        var session = automatic ? _workspaceSession : ChildSessionNativeMethods.TryGetChildSessionId();
        var logon = automatic ? _workspaceLogon
            : session is { } current ? ChildSessionNativeMethods.TryGetSessionLogonTime(current) : null;

        bool SameSession() => session is { } expected && logon.HasValue
            && ChildSessionNativeMethods.TryGetChildSessionId() == expected
            && ChildSessionNativeMethods.TryGetSessionLogonTime(expected) == logon;

        if (!SameSession() || _desktopWindow is not { } window)
        {
            var missing = Locale.Get("Workspace.NoRecoverableSession");
            RecordWorkspaceEvent(missing, balloon: true);
            RefreshState(missing);
            return;
        }

        if (automatic && (_workspaceReconnectSuppressed || !Workspace.AutoReconnect))
            return;

        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(_disposeCancellationTokenSource.Token);
        _workspaceRecovery = recovery;
        _workspaceReconnectSuppressed = false;
        _workspaceCredentialFailure = false;
        var host = window.RdpHost;
        host.WorkspaceRecoveryGate = () => !recovery.IsCancellationRequested && SameSession();
        try
        {
            var delays = automatic ? new[] { 2, 6, 15 } : new[] { 0 };
            foreach (var delay in delays)
            {
                if (!SameSession() || _workspaceCredentialFailure || (automatic && !Workspace.AutoReconnect))
                    break;

                var reconnecting = Locale.Get("Workspace.Reconnecting");
                RecordWorkspaceEvent(reconnecting, balloon: delay == delays[0]);
                RefreshState(reconnecting);
                await Task.Delay(TimeSpan.FromSeconds(delay), recovery.Token);
                if (!SameSession())
                    break;

                _workspaceAttemptFailed = false;
                try
                {
                    host.ResetDisconnectState();
                    Volatile.Write(ref _sessionEstablished, 0);
                    host.ReconnectToChildSession(DesktopSize, exactDesktopSize: !AutomaticDesktopSizeEnabled);
                    var deadline = Environment.TickCount64 + 12000;
                    while (!_workspaceAttemptFailed && Environment.TickCount64 < deadline && SameSession())
                    {
                        if (host.ConnectedState == 1 && Volatile.Read(ref _sessionEstablished) == 1)
                        {
                            var restored = Locale.Get("Workspace.Recovered");
                            RecordWorkspaceEvent(restored, balloon: true);
                            RefreshState(restored);
                            return;
                        }
                        await Task.Delay(400, recovery.Token);
                    }
                }
                catch (Exception exception) when (IsExpectedChildSessionException(exception))
                {
                    RecordWorkspaceEvent(exception.GetBaseException().Message);
                }

                host.CancelPendingReconnect();
            }

            if (!_workspaceCredentialFailure && host.ConnectedState != 0)
                host.DisconnectSession();
            var failed = Locale.Get("Workspace.RecoveryFailed");
            RecordWorkspaceEvent(failed, balloon: true);
            RefreshState(failed);
        }
        catch (OperationCanceledException) when (recovery.IsCancellationRequested)
        {
        }
        finally
        {
            host.WorkspaceRecoveryGate = null;
            _workspaceRecovery = null;
        }
    }
}

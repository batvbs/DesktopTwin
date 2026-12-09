using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using DesktopTwin.Localization;
using DesktopTwin.Models;
using DesktopTwin.Services;
using DesktopTwin.ViewModel;
using Forms = System.Windows.Forms;

namespace DesktopTwin.View;

public partial class MainWindow
{
    private readonly List<GlobalHotkeyService> _workspaceHotkeys = [];
    private DispatcherTimer? _workspaceResourceTimer;
    private WorkspacePreferencesWindow? _workspacePreferences;
    private bool _workspaceResourcesBusy;
    private bool _workspaceViewClosed;

    private static readonly string[] WorkspaceHotkeyLabels =
        ["Tray.Show", "Tray.Fullscreen", "Workspace.Switch", "Workspace.Mute", "Workspace.Reconnect"];

    internal static string[] WorkspaceHotkeys(WorkspaceSettings settings) =>
        [settings.ShowHotkey, settings.FullscreenHotkey, settings.SwitchHotkey, settings.MuteHotkey, settings.ReconnectHotkey];

    private void InitializeWorkspaceView()
    {
        _workspaceResourceTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _workspaceResourceTimer.Tick += OnWorkspaceResourceTick;
        Loaded += (_, _) =>
        {
            if (_workspaceHotkeys.Count == 0)
            {
                foreach (Action action in new Action[]
                {
                    () => ToggleWorkspaceVisibility(useFocus: false),
                    () => { _childSessionService.ShowWindow(); if (_isFullscreen) ExitFullscreen(); else EnterFullscreen(); },
                    () => ToggleWorkspaceVisibility(useFocus: true),
                    ToggleWorkspaceMute,
                    () => _ = _childSessionService.RecoverWorkspaceAsync()
                })
                {
                    var hotkey = new GlobalHotkeyService();
                    hotkey.Pressed += (_, _) => action();
                    _workspaceHotkeys.Add(hotkey);
                }
                var errors = ApplyWorkspaceHotkeys(WorkspaceHotkeys(_childSessionService.Workspace), initializing: true);
                if (errors.Length != 0)
                    AppLog.Warn(errors);
            }

            RefreshWorkspaceResources();
        };

        WorkspaceResourceButton.IsVisibleChanged += (_, _) => RefreshWorkspaceResources();
        StateChanged += (_, _) => RefreshWorkspaceResources();
        Closed += (_, _) =>
        {
            _workspaceViewClosed = true;
            _workspaceResourceTimer.Stop();
            foreach (var hotkey in _workspaceHotkeys)
                hotkey.Dispose();
        };
    }

    internal void ToggleWorkspaceMute()
    {
        if (ViewModel?.ToggleAudioMutedCommand is { } command && command.CanExecute(null))
            command.Execute(null);
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    private void ToggleWorkspaceVisibility(bool useFocus)
    {
        if (IsVisible && WindowState != WindowState.Minimized && (!useFocus || IsActive))
            _childSessionService.HideWindow();
        else
            _childSessionService.ShowWindow();
    }

    internal string ApplyWorkspaceHotkeys(string[] shortcuts, bool initializing = false)
    {
        var settings = _childSessionService.Workspace;
        var previous = WorkspaceHotkeys(settings);
        var errors = new List<string>();
        for (var i = 0; i < _workspaceHotkeys.Count; i++)
        {
            var shortcut = shortcuts[i]?.Trim() ?? string.Empty;
            if (!initializing && shortcut == previous[i] && _workspaceHotkeys[i].IsRegistered)
                continue;

            if (shortcut.Length != 0 && !_workspaceHotkeys[i].TryRegister(this, shortcut, out var error))
            {
                errors.Add($"{Locale.Get(WorkspaceHotkeyLabels[i])} · {error}");
                if (!initializing && !string.IsNullOrWhiteSpace(previous[i]))
                    _workspaceHotkeys[i].TryRegister(this, previous[i], out _);
                continue;
            }

            if (shortcut.Length == 0)
                _workspaceHotkeys[i].Unregister();
            switch (i)
            {
                case 0: settings.ShowHotkey = shortcut; break;
                case 1: settings.FullscreenHotkey = shortcut; break;
                case 2: settings.SwitchHotkey = shortcut; break;
                case 3: settings.MuteHotkey = shortcut; break;
                case 4: settings.ReconnectHotkey = shortcut; break;
            }
        }
        return string.Join(Environment.NewLine, errors);
    }

    private void OnWorkspaceSettingsClicked(object sender, RoutedEventArgs args) => ShowWorkspaceSettings();

    internal void ShowWorkspaceSettings()
    {
        if (_workspacePreferences is { IsLoaded: true })
        {
            _workspacePreferences.Activate();
            return;
        }

        _workspacePreferences = new WorkspacePreferencesWindow(this, _childSessionService, _settings, WorkspaceHotkeyLabels);
        _workspacePreferences.Closed += (_, _) => _workspacePreferences = null;
        Dialogs.Show(_workspacePreferences);
    }

    private void OnWorkspaceResourcesClicked(object sender, RoutedEventArgs args) => ViewModel?.ShowDiagnostics(showAll: false);

    internal void RefreshWorkspaceResources()
    {
        if (_workspaceViewClosed || _workspaceResourceTimer is null)
            return;

        WorkspaceResourceButton.Visibility = _childSessionService.Workspace.ShowResources
            ? Visibility.Visible : Visibility.Collapsed;
        if (!WorkspaceResourceButton.IsVisible || WindowState == WindowState.Minimized)
        {
            _workspaceResourceTimer.Stop();
            return;
        }

        _workspaceResourceTimer.Start();
        if (string.IsNullOrEmpty(WorkspaceResourceText.Text))
            WorkspaceResourceText.Text = Locale.Get("Workspace.Resources");
    }

    private async void OnWorkspaceResourceTick(object? sender, EventArgs args)
    {
        if (_workspaceResourcesBusy || _workspaceViewClosed || !WorkspaceResourceButton.IsVisible
            || WindowState == WindowState.Minimized)
            return;

        var performance = _childSessionService.Workspace.Performance;
        _workspaceResourceTimer!.Interval = TimeSpan.FromSeconds(performance switch
        {
            WorkspacePerformance.High => 2,
            WorkspacePerformance.Saver => 12,
            WorkspacePerformance.Automatic => IsActive
                && Forms.SystemInformation.PowerStatus.PowerLineStatus != Forms.PowerLineStatus.Offline ? 3 : 10,
            _ => 5
        });
        var session = _childSessionService.ChildSessionId;
        _workspaceResourcesBusy = true;
        try
        {
            var sample = await _childSessionService.ResourceMonitor.ReadAsync(session);
            if (_workspaceViewClosed || session != _childSessionService.ChildSessionId)
                return;

            var size = _childSessionService.WorkspacePhysicalSize;
            var duration = _childSessionService.WorkspaceLogon is { } logon && session.HasValue
                ? $"{DateTime.UtcNow - logon.ToUniversalTime():d\\.hh\\:mm}" : "—";
            var state = _childSessionService.WorkspaceRecovering ? Locale.Get("Workspace.Reconnecting")
                : _childSessionService.ConnectedState == 1 ? Locale.Get("Svc.Conn.Connected")
                : Locale.Get("Svc.Conn.None");
            WorkspaceResourceText.Text = $"{FormatWorkspaceUsage(sample.Session)}  {duration}  "
                + $"{(size.HasValue ? $"{size.Value.Width}×{size.Value.Height}" : "—")}  {state}";
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            WorkspaceResourceText.Text = Locale.Get("Workspace.ResourceUnavailable");
        }
        finally
        {
            _workspaceResourcesBusy = false;
        }
    }

    internal static string FormatWorkspaceUsage(SessionResourceMonitor.Usage usage)
    {
        string Percent(double? value) => value is { } percent ? $"{percent:F0}%" : "—";
        string Memory(double? bytes) => bytes is { } count
            ? count >= 1024d * 1024 * 1024 ? $"{count / (1024d * 1024 * 1024):F1} GiB" : $"{count / (1024 * 1024):F0} MiB"
            : "—";

        return $"CPU {Percent(usage.CpuPercent)}  GPU {Percent(usage.GpuPercent)}  "
            + $"RAM {Memory(usage.PrivateBytes)}  VRAM {Memory(usage.DedicatedVideoBytes)}";
    }
}

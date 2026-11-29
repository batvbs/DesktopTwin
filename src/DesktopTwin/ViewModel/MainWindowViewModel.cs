using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DesktopTwin.Localization;
using DesktopTwin.Models;
using DesktopTwin.Services;
using DesktopTwin.View;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace DesktopTwin.ViewModel;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private const double DefaultWindowWidth = 1280d;
    private const double SmallWindowWidth = 750d;

    private readonly ChildSessionService _childSessionService;
    private readonly SettingsService _settings;
    private readonly AutoLoginService? _autoLogin;
    private readonly DispatcherTimer _notificationTimer;
    private DiagnosticsWindow? _diagnosticsWindow;
    private bool _startRequested;
    private bool _disposed;

    [ObservableProperty]
    private Brush _connectionStatusBrush = Brushes.Red;

    [ObservableProperty]
    private string _connectionStatusToolTip = Locale.Get("Main.Status.ToolTip");

    [ObservableProperty]
    private string _connectionStatusTitle = Locale.Get("Main.Status.NotStarted");

    [ObservableProperty]
    private string _connectionStatusDescription =
        Locale.Get("Main.Status.Description");

    [ObservableProperty]
    private string _rdpStatusText = Locale.Get("Main.Rdp.NotConnected");

    [ObservableProperty]
    private string _childSessionStatusText = Locale.Get("Main.Session.None");

    [ObservableProperty]
    private bool _isRdpConnected;

    [ObservableProperty]
    private bool _isConnectionPromptVisible = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionInteractionEnabled))]
    private bool _isSessionClosing;

    [ObservableProperty]
    private bool _isTopmost;

    [ObservableProperty]
    private bool _isAdaptive = true;

    [ObservableProperty]
    private WindowPosition? _normalWindowPosition;

    [ObservableProperty]
    private WindowPosition? _smallWindowPosition;

    [ObservableProperty]
    private int _smallWindowResizeRequest;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowSizeModeMenuHeader))]
    [NotifyPropertyChangedFor(nameof(WindowSizeModeMenuToolTip))]
    [NotifyPropertyChangedFor(nameof(WindowResizeTargetWidth))]
    private bool _isSmallWindowMode;

    [ObservableProperty]
    private bool _sendSystemShortcutsToRemote = true;

    [ObservableProperty]
    private bool _isRelativeMouseModeEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WatchModeButtonText))]
    [NotifyPropertyChangedFor(nameof(WatchModeButtonToolTip))]
    private bool _isWatchModeEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AudioButtonToolTip))]
    private bool _isAudioMuted;

    [ObservableProperty]
    private string _targetProgramText = Locale.Get("Menu.TargetProgram.None");

    [ObservableProperty]
    private bool _autoLaunchOnConnect = true;

    [ObservableProperty]
    private bool _runAsAdministrator;

    [ObservableProperty]
    private bool _isNotificationOpen;

    [ObservableProperty]
    private string _notificationTitle = string.Empty;

    [ObservableProperty]
    private string _notificationMessage = string.Empty;

    [ObservableProperty]
    private InfoBarSeverity _notificationSeverity = InfoBarSeverity.Informational;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleSendSystemShortcutsToRemoteCommand))]
    private bool _isSystemShortcutsReconnectPending;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleAudioMutedCommand))]
    private bool _isAudioReconnectPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoLoginMenuHeader))]
    private bool _autoLoginEnabled;

    [ObservableProperty]
    private bool _hasAutoLoginPassword;

    public MainWindowViewModel(ChildSessionService childSessionService, SettingsService settings)
        : this(childSessionService, settings, null) { }

    internal MainWindowViewModel(ChildSessionService childSessionService, SettingsService settings, AutoLoginService? autoLogin)
    {
        _autoLogin = autoLogin;
        using var timing = new PerformanceTrace("界面服务组装（ViewModel）");
        _childSessionService = childSessionService;
        _settings = settings;

        _isTopmost = childSessionService.TopmostEnabled;
        _isAdaptive = childSessionService.SmartSizingEnabled;
        _normalWindowPosition = childSessionService.NormalWindowPosition;
        _smallWindowPosition = childSessionService.SmallWindowPosition;
        _sendSystemShortcutsToRemote = childSessionService.SendSystemShortcutsToRemote;
        _isAudioMuted = childSessionService.AudioMuted;
        _isRelativeMouseModeEnabled = childSessionService.RelativeMouseModeEnabled;
        _isWatchModeEnabled = childSessionService.WatchModeEnabled;
        _autoLaunchOnConnect = settings.Current.Launch.AutoLaunchOnConnect;
        _runAsAdministrator = settings.Current.Launch.RunAsAdministrator;
        _targetProgramText = BuildTargetProgramText(settings.Current.Launch.TargetPath);
        _isSmallWindowMode = settings.Current.Window.SmallWindowMode;

        _autoLoginEnabled = settings.Current.Automation.AutoLoginEnabled;
        _hasAutoLoginPassword = _autoLogin?.HasStoredPassword == true;

        _notificationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _notificationTimer.Tick += OnNotificationTimerTick;

        _childSessionService.StateChanged += OnChildSessionStateChanged;
        _childSessionService.ConnectionFailed += OnChildSessionConnectionFailed;
        _childSessionService.SystemShortcutsReconnectCompleted += OnSystemShortcutsReconnectCompleted;
        _childSessionService.AudioReconnectCompleted += OnAudioReconnectCompleted;
        _childSessionService.AutoLaunchSkipped += OnAutoLaunchSkipped;
        _childSessionService.DesktopSizeChanged += OnDesktopSizeChanged;
        UpdateConnectionStatus();
    }

    public string TopmostButtonToolTip => IsTopmost ? Locale.Get("Main.Topmost.Off") : Locale.Get("Main.Topmost.On");

    public string AudioButtonToolTip => IsAudioMuted
        ? Locale.Get("Main.Audio.Unmute")
        : Locale.Get("Main.Audio.Mute");

    public string WindowSizeModeMenuHeader => IsSmallWindowMode ? Locale.Get("Main.SmallWindow.Restore") : Locale.Get("Main.SmallWindow.Enable");

    public string WindowSizeModeMenuToolTip => IsSmallWindowMode
        ? Locale.Get("Main.SmallWindow.Restore.ToolTip")
        : Locale.Get("Main.SmallWindow.Enable.ToolTip");

    public string WatchModeButtonText => IsWatchModeEnabled
        ? Locale.Get("Main.WatchMode.Watch")
        : Locale.Get("Main.WatchMode.Control");

    public string WatchModeButtonToolTip => IsWatchModeEnabled
        ? Locale.Get("Main.WatchMode.Button.Watch.ToolTip")
        : Locale.Get("Main.WatchMode.Button.Control.ToolTip");

    public double WindowResizeTargetWidth => IsSmallWindowMode ? SmallWindowWidth : DefaultWindowWidth;

    public bool IsSessionInteractionEnabled => !IsSessionClosing;

    public bool IsDefaultResolutionSelected =>
        IsFixedResolution && _settings.Current.Session.DesktopWidth == 1920
        && _settings.Current.Session.DesktopHeight == 1080;

    public bool IsQuadHdResolutionSelected =>
        IsFixedResolution && _settings.Current.Session.DesktopWidth == 2560
        && _settings.Current.Session.DesktopHeight == 1440;

    public bool IsHdPlusResolutionSelected =>
        IsFixedResolution && _settings.Current.Session.DesktopWidth == 1600
        && _settings.Current.Session.DesktopHeight == 900;

    public bool IsHdResolutionSelected =>
        IsFixedResolution && _settings.Current.Session.DesktopWidth == 1280
        && _settings.Current.Session.DesktopHeight == 720;

    public bool IsCustomResolutionSelected =>
        IsFixedResolution && !IsDefaultResolutionSelected
        && !IsQuadHdResolutionSelected
        && !IsHdPlusResolutionSelected
        && !IsHdResolutionSelected;

    public string CurrentResolutionText => IsAutomaticResolution
        ? Locale.Get("Menu.Resolution.Automatic")
        : $"{_settings.Current.Session.DesktopWidth} × {_settings.Current.Session.DesktopHeight}";

    public bool IsAutomaticResolution => _settings.Current.Session.AutomaticDesktopSize;

    public bool IsFixedResolution => !IsAutomaticResolution;

    public double DesktopAspectRatio
    {
        get
        {
            var size = _childSessionService.RenderedDesktopSize;
            return size.Height > 0
                ? (double)size.Width / size.Height
                : 16d / 9d;
        }
    }

    public async Task LogoffAndHideAsync()
    {
        if (IsSessionClosing)
        {
            return;
        }

        IsSessionClosing = true;
        UpdateConnectionStatus();

        try
        {
            await Dispatcher.Yield(DispatcherPriority.Render);
            await _childSessionService.LogoffAndHideAsync();
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            IsSessionClosing = false;
            UpdateConnectionStatus();
        }
    }

    partial void OnNormalWindowPositionChanged(WindowPosition? value)
    {
        _childSessionService.NormalWindowPosition = value;
    }

    partial void OnSmallWindowPositionChanged(WindowPosition? value)
    {
        _childSessionService.SmallWindowPosition = value;
    }

    partial void OnIsTopmostChanged(bool value)
    {
        OnPropertyChanged(nameof(TopmostButtonToolTip));
    }

    partial void OnIsSmallWindowModeChanged(bool value)
    {
        _settings.Update(s => s with { Window = s.Window with { SmallWindowMode = value } });
    }

    partial void OnAutoLaunchOnConnectChanged(bool value)
    {
        _settings.Update(s => s with { Launch = s.Launch with { AutoLaunchOnConnect = value } });

        if (value && _settings.Current.Launch.RunAsAdministrator)
        {
            _ = EnsureElevatedAutoLaunchConsentAsync(revertAutoLaunch: true);
        }
    }

    partial void OnRunAsAdministratorChanged(bool value)
    {
        _settings.Update(s => s with { Launch = s.Launch with { RunAsAdministrator = value } });

        if (value && _settings.Current.Launch.AutoLaunchOnConnect)
        {
            _ = EnsureElevatedAutoLaunchConsentAsync(revertAutoLaunch: false);
        }
        else if (!value)
        {
            _settings.Update(s => s with { Launch = s.Launch with { ElevatedAutoLaunchConsent = null } });
        }
    }

    private async Task EnsureElevatedAutoLaunchConsentAsync(
        bool revertAutoLaunch,
        bool launchImmediately = false)
    {
        var launch = _settings.Current.Launch;
        if (string.IsNullOrWhiteSpace(launch.TargetPath))
        {
            ShowNotification(
                Locale.Get("Startup.NeedTarget.Title"),
                Locale.Get("Startup.NeedTarget.Message"),
                InfoBarSeverity.Informational);
            return;
        }

        if (ElevatedLaunchConsent.IsValid(
                launch.ElevatedAutoLaunchConsent,
                launch.TargetPath,
                launch.TargetArguments))
        {
            return;
        }

        var confirmed = await Dialogs.ConfirmAsync(
            Locale.Format(
                "Startup.ElevatedConfirm.Message",
                launch.TargetPath,
                string.IsNullOrWhiteSpace(launch.TargetArguments)
                    ? string.Empty
                    : Locale.Format("Startup.ElevatedConfirm.Arguments", launch.TargetArguments)),
            Locale.Get("Startup.ElevatedConfirm.Title"));

        if (!confirmed)
        {
            if (revertAutoLaunch)
            {
                AutoLaunchOnConnect = false;
            }
            else
            {
                RunAsAdministrator = false;
            }

            return;
        }

        var consent = ElevatedLaunchConsent.Issue(
            launch.TargetPath,
            launch.TargetArguments);
        _settings.Update(s => s.Launch.TargetPath == launch.TargetPath && s.Launch.TargetArguments == launch.TargetArguments
            ? s with { Launch = s.Launch with { ElevatedAutoLaunchConsent = consent } } : s);
        AppLog.Info($"已授权「自动以管理员权限启动」：{launch.TargetPath}");

        if (launchImmediately)
        {
            try
            {
                await _childSessionService.LaunchTargetAsync();
            }
            catch (Exception exception) when (exception is InvalidOperationException
                                                  or System.ComponentModel.Win32Exception
                                                  or ObjectDisposedException)
            {
                AppLog.Warn("授权后立刻启动目标程序失败。", exception);
                ShowNotification(
                    Locale.Get("Startup.LaunchFailed.Title"),
                    Locale.Format("Startup.LaunchFailed.Message", exception.GetBaseException().Message),
                    InfoBarSeverity.Warning);
            }
        }
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        var startGeneration = _childSessionService.StartGeneration;

        if (!await EnsureSystemChangeDisclosedAsync())
        {
            return;
        }

        if (_childSessionService.ConnectedState != 1)
        {
            await _childSessionService.RefreshEnvironmentCheckAsync();

            if (_childSessionService.HasBlockingEnvironmentIssue
                && await _childSessionService.TryStartTermServiceIfStoppedAsync())
            {
                await _childSessionService.RefreshEnvironmentCheckAsync();
                _childSessionService.RefreshState();
            }

            if (_childSessionService.HasBlockingEnvironmentIssue)
            {
                ShowDiagnostics(showAll: false, startupFailure: true);
                return;
            }

            if (_childSessionService.HasEnvironmentIssue)
            {
                var confirmed = await Dialogs.ConfirmAsync(
                    _childSessionService.EnvironmentIssueSummary
                    + Locale.Get("Startup.IssueConfirm.Suffix"),
                    Locale.Get("Startup.IssueConfirm.Title"));
                if (!confirmed)
                {
                    return;
                }
            }
        }

        _startRequested = true;
        IsConnectionPromptVisible = false;

        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);

            await _childSessionService.StartAsync(startGeneration);
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            _startRequested = false;
            UpdateConnectionStatus();
        }
    }

    private async Task<bool> EnsureSystemChangeDisclosedAsync()
    {
        if (_settings.Current.ChildSessionNoticeAccepted)
        {
            return true;
        }

        var accepted = await Dialogs.ConfirmAsync(
            Locale.Get("Startup.FirstRun.Message"),
            Locale.Get("Startup.FirstRun.Title"));
        if (!accepted)
        {
            return false;
        }

        _settings.Update(s => s with { ChildSessionNoticeAccepted = true });
        return true;
    }

    [RelayCommand]
    private void Hide()
    {
        Execute(_childSessionService.HideWindow);
    }

    [RelayCommand]
    private void SwitchWindow()
    {
        Execute(_childSessionService.ShowChildSessionTaskView);
    }

    [RelayCommand]
    private void SelectTargetProgram()
    {
        var fileDialog = new OpenFileDialog
        {
            Title = Locale.Get("Dialog.SelectProgram.Title"),
            Filter = Locale.Get("Dialog.SelectProgram.Filter"),
            CheckFileExists = true,
            CheckPathExists = true,
            DereferenceLinks = true,
            Multiselect = false
        };

        if (fileDialog.ShowDialog() != true)
        {
            return;
        }

        var path = Path.GetFullPath(fileDialog.FileName);
        _settings.Update(s =>
        {
            var recent = s.Launch.RecentTargets.RemoveAll(item =>
                string.Equals(item, path, StringComparison.OrdinalIgnoreCase)).Insert(0, path);
            if (recent.Count > LaunchSettings.MaxRecentTargets)
                recent = recent.RemoveRange(LaunchSettings.MaxRecentTargets, recent.Count - LaunchSettings.MaxRecentTargets);
            return s with { Launch = s.Launch with { TargetPath = path, RecentTargets = recent, ElevatedAutoLaunchConsent = null } };
        });
        TargetProgramText = BuildTargetProgramText(path);
        ShowNotification(
                Locale.Get("Notify.TargetSelected.Title"),
                Locale.Format("Notify.TargetSelected.Message", Path.GetFileName(path)),
            InfoBarSeverity.Success);

        var launch = _settings.Current.Launch;
        if (launch.RunAsAdministrator && launch.AutoLaunchOnConnect)
        {
            _ = EnsureElevatedAutoLaunchConsentAsync(revertAutoLaunch: false);
        }
    }

    [RelayCommand]
    private async Task LaunchTargetAsync()
    {
        var launch = _settings.Current.Launch;
        if (launch.RunAsAdministrator && !string.IsNullOrWhiteSpace(launch.TargetPath))
        {
            var confirmed = await Dialogs.ConfirmAsync(
            Locale.Format(
                "Startup.ElevatedLaunch.Message",
                launch.TargetPath,
                string.IsNullOrWhiteSpace(launch.TargetArguments)
                    ? string.Empty
                    : Locale.Format("Startup.ElevatedConfirm.Arguments", launch.TargetArguments)),
            Locale.Get("Startup.ElevatedLaunch.Title"));
            if (!confirmed)
            {
                return;
            }
        }

        await ExecuteAsync(_childSessionService.LaunchTargetAsync);
    }

    [RelayCommand]
    private void ToggleAutoLaunch()
    {
        AutoLaunchOnConnect = !AutoLaunchOnConnect;
    }

    [RelayCommand]
    private void ToggleRunAsAdministrator()
    {
        RunAsAdministrator = !RunAsAdministrator;
    }

    public string AutoLoginMenuHeader => AutoLoginEnabled
        ? Locale.Get("Menu.AutoLogin.Enabled")
        : Locale.Get("Menu.AutoLogin.Disabled");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notificationTimer.Stop();
        _notificationTimer.Tick -= OnNotificationTimerTick;
        _childSessionService.StateChanged -= OnChildSessionStateChanged;
        _childSessionService.ConnectionFailed -= OnChildSessionConnectionFailed;
        _childSessionService.SystemShortcutsReconnectCompleted -= OnSystemShortcutsReconnectCompleted;
        _childSessionService.AudioReconnectCompleted -= OnAudioReconnectCompleted;
        _childSessionService.AutoLaunchSkipped -= OnAutoLaunchSkipped;
        _childSessionService.DesktopSizeChanged -= OnDesktopSizeChanged;
    }

    internal void NotifyFullscreenResolution(int screenWidth, int screenHeight)
    {
        var session = _settings.Current.Session;
        if (session.DesktopWidth == screenWidth && session.DesktopHeight == screenHeight)
        {
            return;
        }

        ShowNotification(
                Locale.Get("Notify.ResolutionMismatch.Title"),
                Locale.Format(
                    "Notify.ResolutionMismatch.Message",
                    session.DesktopWidth,
                    session.DesktopHeight,
                    screenWidth,
                    screenHeight),
            InfoBarSeverity.Warning,
            TimeSpan.FromSeconds(12));
    }

    private void OnDesktopSizeChanged(object? sender, EventArgs e)
    {
        NotifyResolutionChanged();
    }

    [RelayCommand]
    private void OpenDiagnostics() => ShowDiagnostics(showAll: false);

    internal void ShowDiagnostics(
        bool showAll,
        bool startupFailure = false,
        bool credentialHint = false)
    {
        if (_diagnosticsWindow is { IsLoaded: true } existing)
        {
            if (startupFailure)
            {
                existing.MarkStartupFailure();
            }

            existing.SetCredentialHint(credentialHint);
            existing.RefreshNow();
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new DiagnosticsWindow(showAll, startupFailure, credentialHint);
        window.PasswordSetupRequested += OnPasswordSetupRequested;
        window.Closed += (_, _) => _diagnosticsWindow = null;
        _diagnosticsWindow = window;
        Dialogs.Show(window);
    }

    [RelayCommand]
    private async Task ShowAutoLoginOptionsAsync()
    {
        var autoLogin = _autoLogin;
        if (autoLogin is null)
        {
            ShowNotification(Locale.Get("AutoLogin.Unavailable.Title"), Locale.Get("AutoLogin.Unavailable.Message"), InfoBarSeverity.Warning);
            return;
        }

        if (AutoLoginEnabled)
        {
            await TrySaveAndVerifyPasswordAsync();
            return;
        }

        var systemEnabled = AutoLoginService.IsSystemAutoLoginEnabled(out var systemUser);
        var choice = await AutoLoginDialog.ShowAsync(
            AutoLoginEnabled,
            HasAutoLoginPassword,
            autoLogin.UserName,
            systemEnabled,
            systemUser);

        switch (choice)
        {
            case AutoLoginDialog.Choice.EnableAppAutoLogin:
                if (!HasAutoLoginPassword && !await TrySaveAndVerifyPasswordAsync())
                {
                    return;
                }

                EnableAppAutoLogin();
                break;

            case AutoLoginDialog.Choice.OpenSystemAutoLogin:
                OpenSystemAutoLoginSettings();
                break;
        }
    }

    [RelayCommand]
    private void OpenSystemAutoLoginSettings()
    {
        var autoLogin = _autoLogin;
        if (autoLogin is null)
        {
            return;
        }

        if (!AutoLoginService.TryOpenSystemAutoLoginSettings(out var error))
        {
            ShowNotification(Locale.Get("AutoLogin.OpenFailed.Title"), error, InfoBarSeverity.Warning, TimeSpan.FromSeconds(7));
            return;
        }

        ShowNotification(
                Locale.Get("AutoLogin.SystemOpened.Title"),
                Locale.Get("AutoLogin.SystemOpened.Message"),
            InfoBarSeverity.Informational,
            TimeSpan.FromSeconds(12));
    }

    private void EnableAppAutoLogin()
    {
        var autoLogin = _autoLogin;
        AutoLoginEnabled = true;
        _childSessionService.SetAutoLoginEnabled(true);
        ShowNotification(
                Locale.Get("AutoLogin.Enabled.Title"),
                Locale.Format("AutoLogin.Enabled.Message", autoLogin?.UserName),
            InfoBarSeverity.Success,
            TimeSpan.FromSeconds(7));
    }

    [RelayCommand]
    private async Task ToggleAutoLoginAsync()
    {
        var autoLogin = _autoLogin;
        if (autoLogin is null)
        {
            ShowNotification(Locale.Get("AutoLogin.Unavailable.Title"), Locale.Get("AutoLogin.Unavailable.Message"), InfoBarSeverity.Warning);
            return;
        }

        if (AutoLoginEnabled)
        {
            AutoLoginEnabled = false;
            _childSessionService.SetAutoLoginEnabled(false);
            ShowNotification(
                Locale.Get("AutoLogin.Disabled.Title"),
                Locale.Get("AutoLogin.Disabled.Message"),
                InfoBarSeverity.Informational);
            return;
        }

        if (!autoLogin.HasStoredPassword && !await TrySaveAndVerifyPasswordAsync())
        {
            return;
        }

        EnableAppAutoLogin();
    }

    [RelayCommand]
    private async Task SetAutoLoginPasswordAsync()
    {
        _ = await TrySaveAndVerifyPasswordAsync();
    }

    [RelayCommand]
    private void ClearAutoLoginPassword()
    {
        AutoLoginEnabled = false;
        _childSessionService.SetAutoLoginEnabled(false);
        _autoLogin?.ClearPassword();
        HasAutoLoginPassword = false;
        ShowNotification(
                Locale.Get("AutoLogin.Cleared.Title"),
                Locale.Get("AutoLogin.Cleared.Message"),
            InfoBarSeverity.Informational);
    }

    private async Task<bool> TrySaveAndVerifyPasswordAsync()
    {
        var autoLogin = _autoLogin;
        if (autoLogin is null)
        {
            return false;
        }

        var result = await PasswordDialog.ShowAsync(
            autoLogin.UserName,
            confirmText: null,
            autoLogin.StoredAccountNames,
            async password =>
            {
                var (check, errorCode) = await Task.Run(() =>
                {
                    var outcome = autoLogin.VerifyPassword(password, out var code);
                    return (outcome, code);
                });

                if (check != AutoLoginService.PasswordCheckResult.Valid)
                {
                    return PasswordValidationResult.Fail(BuildVerifyFailureMessage(check, errorCode));
                }

                return autoLogin.SavePassword(password)
                    ? PasswordValidationResult.Ok()
                    : PasswordValidationResult.Fail(Locale.Get("AutoLogin.SaveFailed.Message"));
            });

        if (result is null)
        {
            return false;
        }

        HasAutoLoginPassword = true;

        ShowNotification(
            Locale.Get("AutoLogin.VerifyOk.Title"),
            Locale.Get("AutoLogin.VerifyOk.Message"),
            InfoBarSeverity.Success,
            TimeSpan.FromSeconds(7));
        return true;
    }

    private static string BuildVerifyFailureMessage(
        AutoLoginService.PasswordCheckResult result,
        int errorCode)
    {
        return result switch
        {
            AutoLoginService.PasswordCheckResult.AccountDisabled =>
                        Locale.Get("AutoLogin.Verify.AccountDisabled"),
            AutoLoginService.PasswordCheckResult.AccountLocked =>
                        Locale.Get("AutoLogin.Verify.AccountLocked"),
            AutoLoginService.PasswordCheckResult.PasswordMustChange =>
                        Locale.Get("AutoLogin.Verify.MustChangePassword"),
            AutoLoginService.PasswordCheckResult.PasswordExpired =>
                        Locale.Get("AutoLogin.Verify.PasswordExpired"),
            AutoLoginService.PasswordCheckResult.AccountRestricted =>
                        Locale.Get("AutoLogin.Verify.AccountRestricted"),
            AutoLoginService.PasswordCheckResult.InvalidPassword =>
                        Locale.Get("AutoLogin.Verify.BadPassword"),
            _ =>
                        Locale.Format("AutoLogin.Verify.Unknown", errorCode)
        };
    }

    [RelayCommand]
    private void SelectResolution(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return;
        }

        var parts = resolution.Split('x', 'X');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
        {
            return;
        }

        if (!Execute(() => _childSessionService.SetDesktopSize(width, height)))
        {
            return;
        }

        NotifyResolutionChanged();
    }

    [RelayCommand]
    private async Task CustomResolutionAsync()
    {
        var session = _settings.Current.Session;
        if (await ResolutionDialog.ShowAsync(session.DesktopWidth, session.DesktopHeight) is not { } size)
        {
            return;
        }

        if (!Execute(() => _childSessionService.SetDesktopSize(size.Width, size.Height)))
        {
            return;
        }

        NotifyResolutionChanged();
    }

    private void NotifyResolutionChanged()
    {
        OnPropertyChanged(nameof(IsAutomaticResolution));
        OnPropertyChanged(nameof(IsFixedResolution));
        OnPropertyChanged(nameof(IsDefaultResolutionSelected));
        OnPropertyChanged(nameof(IsQuadHdResolutionSelected));
        OnPropertyChanged(nameof(IsHdPlusResolutionSelected));
        OnPropertyChanged(nameof(IsHdResolutionSelected));
        OnPropertyChanged(nameof(IsCustomResolutionSelected));
        OnPropertyChanged(nameof(CurrentResolutionText));
        OnPropertyChanged(nameof(DesktopAspectRatio));
    }

    [RelayCommand]
    private void UseAutomaticResolution()
    {
        if (Execute(_childSessionService.UseAutomaticDesktopSize)) NotifyResolutionChanged();
    }

    internal void NotifyAutomaticResolutionUnavailable() => ShowNotification(
        Locale.Get("Notify.AutomaticResolution.Title"), Locale.Get("Notify.AutomaticResolution.Message"),
        InfoBarSeverity.Warning, TimeSpan.FromSeconds(12));

    [RelayCommand]
    private void UseAdaptive()
    {
        var useAdaptive = !IsAdaptive;
        if (!Execute(() => _childSessionService.SetSmartSizing(useAdaptive)))
        {
            OnPropertyChanged(nameof(IsAdaptive));
            return;
        }

        IsAdaptive = useAdaptive;
    }

    [RelayCommand]
    private void ToggleSmallWindowMode()
    {
        IsSmallWindowMode = !IsSmallWindowMode;
        SmallWindowResizeRequest++;
    }

    [RelayCommand(CanExecute = nameof(CanToggleSendSystemShortcutsToRemote))]
    private void ToggleSendSystemShortcutsToRemote()
    {
        try
        {
            var reconnectStarted = _childSessionService.SetSendSystemShortcutsToRemote(
                !SendSystemShortcutsToRemote);
            SendSystemShortcutsToRemote = _childSessionService.SendSystemShortcutsToRemote;
            IsSystemShortcutsReconnectPending = reconnectStarted;
            UpdateConnectionStatus();

            ShowNotification(
            reconnectStarted ? Locale.Get("Notify.SettingsApplying") : Locale.Get("Notify.SettingsSaved"),
                reconnectStarted
                ? Locale.Get("Notify.SystemShortcuts.Applying")
                : Locale.Get("Notify.SystemShortcuts.NextConnect"),
                InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            IsSystemShortcutsReconnectPending = false;
            SendSystemShortcutsToRemote = _childSessionService.SendSystemShortcutsToRemote;
            ShowNotification(
                Locale.Get("Notify.SettingsSwitchFailed.Title"),
                exception.GetBaseException().Message,
                InfoBarSeverity.Error,
                TimeSpan.FromSeconds(8));
            UpdateConnectionStatus();
        }
    }

    private bool CanToggleSendSystemShortcutsToRemote()
    {
        return !IsSystemShortcutsReconnectPending;
    }

    [RelayCommand]
    private void ToggleRelativeMouseMode()
    {
        try
        {
            _childSessionService.SetRelativeMouseMode(!IsRelativeMouseModeEnabled);
            UpdateConnectionStatus();
            if (!IsRelativeMouseModeEnabled || _childSessionService.ConnectedState != 1)
                ShowNotification(Locale.Get("Menu.RelativeMouseMode"),
                    Locale.Get(IsRelativeMouseModeEnabled ? "Notify.RelativeMouse.NextConnect" : "Notify.RelativeMouse.Disabled"),
                    InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            UpdateConnectionStatus();
            ShowNotification(
                Locale.Get("Notify.SettingsSwitchFailed.Title"),
                exception.GetBaseException().Message,
                InfoBarSeverity.Error,
                TimeSpan.FromSeconds(8));
        }
    }

    [RelayCommand]
    private void ToggleWatchMode()
    {
        var enabled = !IsWatchModeEnabled;
        if (!Execute(() => _childSessionService.SetWatchModeEnabled(enabled)))
        {
            IsWatchModeEnabled = _childSessionService.WatchModeEnabled;
            return;
        }

        IsWatchModeEnabled = _childSessionService.WatchModeEnabled;
        ShowNotification(
            enabled ? Locale.Get("Notify.WatchMode.On") : Locale.Get("Notify.WatchMode.Off"),
            enabled
                ? Locale.Get("Notify.WatchMode.On.Message")
                : Locale.Get("Notify.WatchMode.Off.Message"),
            enabled ? InfoBarSeverity.Informational : InfoBarSeverity.Success);
    }

    [RelayCommand(CanExecute = nameof(CanToggleAudioMuted))]
    private void ToggleAudioMuted()
    {
        try
        {
            var reconnectStarted = _childSessionService.SetAudioMuted(!IsAudioMuted);
            IsAudioMuted = _childSessionService.AudioMuted;
            IsAudioReconnectPending = reconnectStarted;
            UpdateConnectionStatus();

            ShowNotification(
            reconnectStarted ? Locale.Get("Notify.AudioApplying") : Locale.Get("Notify.AudioSaved"),
                reconnectStarted
                ? Locale.Get("Notify.Audio.Applying")
                : IsAudioMuted
                    ? Locale.Get("Notify.Audio.NextConnect.Muted")
                    : Locale.Get("Notify.Audio.NextConnect.On"),
                InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            IsAudioReconnectPending = false;
            IsAudioMuted = _childSessionService.AudioMuted;
            ShowNotification(
                Locale.Get("Notify.AudioSwitchFailed.Title"),
                exception.GetBaseException().Message,
                InfoBarSeverity.Error,
                TimeSpan.FromSeconds(8));
            UpdateConnectionStatus();
        }
    }

    private bool CanToggleAudioMuted()
    {
        return !IsAudioReconnectPending;
    }

    [RelayCommand]
    private void ShowDesktop()
    {
        Execute(_childSessionService.ShowChildSessionDesktop);
    }

    [RelayCommand]
    private void ShowTaskView()
    {
        Execute(_childSessionService.ShowChildSessionTaskView);
    }

    [RelayCommand]
    private void ToggleTopmost()
    {
        if (!Execute(() => _childSessionService.SetTopmost(!IsTopmost)))
        {
            return;
        }

        IsTopmost = _childSessionService.TopmostEnabled;
    }

    [RelayCommand]
    private void CopyDiagnostics()
    {
        try
        {
            var snapshot = ChildSessionEnvironmentCheck.BuildDiagnosticSnapshot();
            Clipboard.SetText(snapshot);
            ShowNotification(
                Locale.Get("Notify.EnvCopied.Title"),
                Locale.Get("Notify.EnvCopied.Message"),
                InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        Execute(() => OpenDirectory(AppLog.LogDirectory));
    }

    [RelayCommand]
    private void OpenSettingsFolder()
    {
        Execute(() => OpenDirectory(_settings.SettingsDirectory));
    }

    private static void OpenDirectory(string directory)
    {
        Directory.CreateDirectory(directory);

        var explorerPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "explorer.exe");
        var startInfo = new ProcessStartInfo(explorerPath)
        {
            UseShellExecute = false
        };

        startInfo.ArgumentList.Add(directory);
        _ = Process.Start(startInfo);
    }

    [RelayCommand]
    private async Task DisableChildSessionsAsync()
    {
        var confirmed = await Dialogs.ConfirmAsync(
                Locale.Get("Diag.DisableChildSessions.Message"),
                Locale.Get("Menu.Diagnostics.DisableChildSessions"));
        if (!confirmed)
        {
            return;
        }

        try
        {
            await _childSessionService.LogoffAndHideAsync();
            _childSessionService.DisableChildSessionsFeature();
            ShowNotification(
                Locale.Get("Notify.ChildSessionsOff.Title"),
                Locale.Get("Notify.ChildSessionsOff.Message"),
                InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            UpdateConnectionStatus();
        }
    }

    private bool Execute(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception exception)
        {
            ShowError(exception);
            return false;
        }
        finally
        {
            UpdateConnectionStatus();
        }
    }

    private void OnChildSessionStateChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (Application.Current.Dispatcher.CheckAccess())
        {
            UpdateConnectionStatus();
            return;
        }

        _ = Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed) UpdateConnectionStatus();
        });
    }

    private void OnChildSessionConnectionFailed(
        object? sender,
        ChildSessionConnectionFailedEventArgs e)
    {
        if (_disposed) return;
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                if (_disposed) return;
                IsSystemShortcutsReconnectPending = false;
                IsAudioReconnectPending = false;
                UpdateConnectionStatus();
                ShowNotification(
                Locale.Get("Notify.RdpFailed.Title"),
                e.Message + Locale.Get("Notify.RdpFailed.Suffix"),
                    InfoBarSeverity.Error,
                    TimeSpan.FromSeconds(10));

                ShowDiagnostics(
                    showAll: false,
                    startupFailure: true,
                    credentialHint: _childSessionService.CredentialFailureSuspected);
            }));
    }

    private async void OnPasswordSetupRequested(object? sender, EventArgs e)
    {
        if (!await TrySaveAndVerifyPasswordAsync())
        {
            return;
        }

        if (!AutoLoginEnabled)
        {
            EnableAppAutoLogin();
        }

        _childSessionService.ClearCredentialFailureSuspected();
        _diagnosticsWindow?.SetCredentialHint(false);
    }

    private void OnSystemShortcutsReconnectCompleted(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                if (_disposed) return;
                IsSystemShortcutsReconnectPending = false;
                UpdateConnectionStatus();
                ShowNotification(
                Locale.Get("Notify.Applied.Title"),
                SendSystemShortcutsToRemote
                    ? Locale.Get("Notify.Applied.ToChild")
                    : Locale.Get("Notify.Applied.ToLocal"),
                    InfoBarSeverity.Success);
            }));
    }

    private void OnAutoLaunchSkipped(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                if (_disposed) return;
                var launch = _settings.Current.Launch;

                if (launch.RunAsAdministrator
                    && launch.AutoLaunchOnConnect
                    && !string.IsNullOrWhiteSpace(launch.TargetPath)
                    && !ElevatedLaunchConsent.IsValid(
                        launch.ElevatedAutoLaunchConsent,
                        launch.TargetPath,
                        launch.TargetArguments))
                {
                    _ = EnsureElevatedAutoLaunchConsentAsync(
                        revertAutoLaunch: false,
                        launchImmediately: true);
                    return;
                }

                ShowNotification(
                Locale.Get("Startup.AutoLaunchSkipped.Title"),
                Locale.Get("Startup.AutoLaunchSkipped.Message"),
                    InfoBarSeverity.Warning,
                    TimeSpan.FromSeconds(12));
            }));
    }

    private void OnAudioReconnectCompleted(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _ = Application.Current.Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                if (_disposed) return;
                IsAudioReconnectPending = false;
                IsAudioMuted = _childSessionService.AudioMuted;
                UpdateConnectionStatus();
                ShowNotification(
            IsAudioMuted ? Locale.Get("Notify.Muted.Title") : Locale.Get("Notify.SoundOn.Title"),
                    IsAudioMuted
                ? Locale.Get("Notify.Muted.Message")
                : Locale.Get("Notify.SoundOn.Message"),
                    InfoBarSeverity.Success);
            }));
    }

    internal void NotifyRelativeInputFailure(string error) => ShowNotification(
        Locale.Get("Menu.RelativeMouseMode"), Locale.Format("Notify.RelativeMouse.ChannelFailed", error),
        InfoBarSeverity.Warning, TimeSpan.FromSeconds(8));

    internal void NotifyRelativeInputReady() => ShowNotification(Locale.Get("Menu.RelativeMouseMode"),
        Locale.Get("Notify.RelativeMouse.Requested"), InfoBarSeverity.Informational, TimeSpan.FromSeconds(8));

    private void ShowNotification(
        string title,
        string message,
        InfoBarSeverity severity,
        TimeSpan? duration = null)
    {
        _notificationTimer.Stop();
        NotificationTitle = title;
        NotificationMessage = message;
        NotificationSeverity = severity;
        IsNotificationOpen = true;
        _notificationTimer.Interval = duration ?? TimeSpan.FromSeconds(5);
        _notificationTimer.Start();
    }

    public bool IsNotificationActive => _notificationTimer.IsEnabled;

    private void OnNotificationTimerTick(object? sender, EventArgs e)
    {
        _notificationTimer.Stop();
        IsNotificationOpen = false;
    }

    private void UpdateConnectionStatus()
    {
        var connectedState = _childSessionService.ConnectedState;
        var childSessionId = _childSessionService.ChildSessionId;
        IsTopmost = _childSessionService.TopmostEnabled;
        IsAdaptive = _childSessionService.SmartSizingEnabled;
        SendSystemShortcutsToRemote = _childSessionService.SendSystemShortcutsToRemote;
        IsWatchModeEnabled = _childSessionService.WatchModeEnabled;
        IsAudioMuted = _childSessionService.AudioMuted;
        IsRelativeMouseModeEnabled = _childSessionService.RelativeMouseModeEnabled;
        IsRdpConnected = connectedState == 1;
        IsConnectionPromptVisible = IsSessionClosing || (connectedState == 0 && !_startRequested);

        if (IsRdpConnected && _childSessionService.CredentialFailureSuspected)
        {
            _childSessionService.ClearCredentialFailureSuspected();
            _diagnosticsWindow?.SetCredentialHint(false);
        }

        if (IsSessionClosing)
        {
            ConnectionStatusBrush = Brushes.Orange;
            ConnectionStatusTitle = Locale.Get("Main.Status.Closing");
            ConnectionStatusDescription = Locale.Get("Main.Status.Closing.Description");
            RdpStatusText = connectedState == 0 ? Locale.Get("Main.Rdp.Disconnected") : Locale.Get("Main.Rdp.Disconnecting");
            ChildSessionStatusText = childSessionId is null
                ? Locale.Get("Main.Status.Closing.Confirming")
                : Locale.Format("Main.Status.Closing.LoggingOff", childSessionId.Value);
            ConnectionStatusToolTip = Locale.Get("Main.Status.Closing.ToolTip");
            return;
        }

        if (IsRdpConnected)
        {
            ConnectionStatusBrush = Brushes.LimeGreen;
            ConnectionStatusTitle = Locale.Get("Main.Status.Connected");
            ConnectionStatusDescription = Locale.Get("Main.Status.Connected.Description");
        }
        else if (connectedState == 2)
        {
            ConnectionStatusBrush = childSessionId is null ? Brushes.Red : Brushes.DodgerBlue;
            ConnectionStatusTitle = Locale.Get("Main.Status.Connecting");
            ConnectionStatusDescription = Locale.Get("Main.Status.Connecting.Description");
        }
        else if (childSessionId is not null)
        {
            ConnectionStatusBrush = Brushes.DodgerBlue;
            ConnectionStatusTitle = Locale.Get("Main.Status.Started");
            ConnectionStatusDescription = Locale.Get("Main.Status.Started.Description");
        }
        else
        {
            ConnectionStatusBrush = Brushes.Red;
            ConnectionStatusTitle = Locale.Get("Main.Status.NotStarted");
            ConnectionStatusDescription =
            Locale.Get("Main.Status.Description");
        }

        RdpStatusText = connectedState switch
        {
                0 => Locale.Get("Main.Rdp.NotConnected"),
                1 => Locale.Get("Main.Rdp.Connected"),
                2 => Locale.Get("Main.Rdp.Connecting"),
                _ => Locale.Format("Main.Rdp.Unknown", connectedState)
        };
        ChildSessionStatusText = childSessionId is null
                ? Locale.Get("Main.Session.None")
                : Locale.Format("Main.Session.Number", childSessionId.Value);
        ConnectionStatusToolTip = _childSessionService.StatusText;
    }

    private static string BuildTargetProgramText(string? path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? Locale.Get("Menu.TargetProgram.None")
            : Path.GetFileName(path);
    }

    private static void ShowError(Exception exception)
    {
        var actualException = exception.GetBaseException();
        var suggestion = actualException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 }
                ? Locale.Get("Error.AccessDenied.Suffix")
            : string.Empty;

        AppLog.Error("界面操作失败。", actualException);
        Dialogs.ShowError(
            $"{actualException.Message}{suggestion}",
                Locale.Get("Main.Title"));
    }
}

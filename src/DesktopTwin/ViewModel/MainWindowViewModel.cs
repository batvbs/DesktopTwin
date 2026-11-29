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

/// <summary>
/// 主窗口 ViewModel：把 <see cref="ChildSessionService"/> 的状态映射为界面可绑定的属性与命令。
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private const double DefaultWindowWidth = 1280d;
    private const double SmallWindowWidth = 750d;

    private readonly ChildSessionService _childSessionService;
    private readonly SettingsService _settings;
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

    /// <summary>
    /// 创建 ViewModel 并订阅服务事件。
    /// </summary>
    public MainWindowViewModel(ChildSessionService childSessionService, SettingsService settings)
    {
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

    /// <summary>
    /// 置顶按钮提示文本。
    /// </summary>
    public string TopmostButtonToolTip => IsTopmost ? Locale.Get("Main.Topmost.Off") : Locale.Get("Main.Topmost.On");

    /// <summary>
    /// 音频按钮提示文本。
    /// </summary>
    public string AudioButtonToolTip => IsAudioMuted
        ? Locale.Get("Main.Audio.Unmute")
        : Locale.Get("Main.Audio.Mute");

    /// <summary>
    /// 小窗模式菜单文本。
    /// </summary>
    public string WindowSizeModeMenuHeader => IsSmallWindowMode ? Locale.Get("Main.SmallWindow.Restore") : Locale.Get("Main.SmallWindow.Enable");

    /// <summary>
    /// 小窗模式菜单提示。
    /// </summary>
    public string WindowSizeModeMenuToolTip => IsSmallWindowMode
        ? Locale.Get("Main.SmallWindow.Restore.ToolTip")
        : Locale.Get("Main.SmallWindow.Enable.ToolTip");

    /// <summary>
    /// 标题栏上观看/控制切换按钮显示的文字：显示**当前**所处的模式。
    /// </summary>
    public string WatchModeButtonText => IsWatchModeEnabled
        ? Locale.Get("Main.WatchMode.Watch")
        : Locale.Get("Main.WatchMode.Control");

    /// <summary>
    /// 观看/控制切换按钮的提示：说明当前模式，并告知点击后的去向。
    /// </summary>
    public string WatchModeButtonToolTip => IsWatchModeEnabled
        ? Locale.Get("Main.WatchMode.Button.Watch.ToolTip")
        : Locale.Get("Main.WatchMode.Button.Control.ToolTip");

    /// <summary>
    /// 尺寸切换目标宽度。
    /// </summary>
    public double WindowResizeTargetWidth => IsSmallWindowMode ? SmallWindowWidth : DefaultWindowWidth;

    /// <summary>
    /// 当前是否已连接。
    /// </summary>
    public bool IsSessionInteractionEnabled => !IsSessionClosing;

    /// <summary>
    /// 当前分辨率是否为 1920 × 1080。
    /// </summary>
    public bool IsDefaultResolutionSelected =>
        IsFixedResolution && _settings.Current.Session.DesktopWidth == 1920
        && _settings.Current.Session.DesktopHeight == 1080;

    /// <summary>
    /// 当前分辨率是否为 2560 × 1440。
    /// </summary>
    public bool IsQuadHdResolutionSelected =>
        IsFixedResolution && _settings.Current.Session.DesktopWidth == 2560
        && _settings.Current.Session.DesktopHeight == 1440;

    /// <summary>
    /// 当前分辨率是否为 1600 × 900。
    /// </summary>
    public bool IsHdPlusResolutionSelected =>
        IsFixedResolution && _settings.Current.Session.DesktopWidth == 1600
        && _settings.Current.Session.DesktopHeight == 900;

    /// <summary>
    /// 当前分辨率是否为 1280 × 720。
    /// </summary>
    public bool IsHdResolutionSelected =>
        IsFixedResolution && _settings.Current.Session.DesktopWidth == 1280
        && _settings.Current.Session.DesktopHeight == 720;

    /// <summary>
    /// 当前分辨率不在预设列表里，也就是用户自定义的尺寸。
    /// </summary>
    public bool IsCustomResolutionSelected =>
        IsFixedResolution && !IsDefaultResolutionSelected
        && !IsQuadHdResolutionSelected
        && !IsHdPlusResolutionSelected
        && !IsHdResolutionSelected;

    /// <summary>
    /// 当前分辨率的显示文本，形如 <c>1920 × 1080</c>。
    /// </summary>
    public string CurrentResolutionText => IsAutomaticResolution
        ? Locale.Get("Menu.Resolution.Automatic")
        : $"{_settings.Current.Session.DesktopWidth} × {_settings.Current.Session.DesktopHeight}";

    /// <summary>是否按窗口空间调整分身桌面。</summary>
    public bool IsAutomaticResolution => _settings.Current.Session.AutomaticDesktopSize;

    /// <summary>是否选用了固定分辨率。</summary>
    public bool IsFixedResolution => !IsAutomaticResolution;

    /// <summary>
    /// 分身桌面的宽高比。画面布局与小窗尺寸都按设定分辨率计算。
    /// </summary>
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

    /// <summary>
    /// 断开 RDP 并注销分身会话，用于关闭窗口前的确认流程。
    /// </summary>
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
            // 先让「正在关闭」状态完成渲染，再执行可能耗时的注销操作。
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

        // 打开自动启动时如果已经开着「管理员权限」，要补一次明确授权
        // （用户可能是先勾了提权、再勾自动启动）。
        if (value && _settings.Current.Launch.RunAsAdministrator)
        {
            _ = EnsureElevatedAutoLaunchConsentAsync(revertAutoLaunch: true);
        }
    }

    partial void OnRunAsAdministratorChanged(bool value)
    {
        _settings.Update(s => s with { Launch = s.Launch with { RunAsAdministrator = value } });

        // 「自动启动 + 提权」= 每次连上分身都会以管理员权限跑这个程序。
        // 这是一条需要用户明确点头的路径，所以在这里要一次确认，
        // 确认结果与目标程序绑定后存下来，后面就不再拦。
        if (value && _settings.Current.Launch.AutoLaunchOnConnect)
        {
            _ = EnsureElevatedAutoLaunchConsentAsync(revertAutoLaunch: false);
        }
        else if (!value)
        {
            // 关掉提权就不需要这份授权了，顺手清掉，避免以后误用。
            _settings.Update(s => s with { Launch = s.Launch with { ElevatedAutoLaunchConsent = null } });
        }
    }

    /// <summary>
    /// 为「自动启动 + 管理员权限」取得一次性授权。
    ///
    /// 授权与当前目标程序的路径、参数绑定：之后换了目标程序就要重新确认。
    /// 没选过目标程序时先不弹（等选了目标再说），避免弹一个没有对象的确认框。
    /// </summary>
    /// <param name="revertAutoLaunch">用户拒绝时，是否把「自动启动」开关退回关闭。</param>
    /// <param name="launchImmediately">授权成功后立刻启动一次（用于「连接时被跳过」的补救）。</param>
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
            // 这次连接时因为没授权被跳过了：现在补上，立刻启动一次，
            // 用户不必再去菜单里点「立即在分身中启动」。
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

    /// <summary>
    /// 启动桌面分身。启动前依次检查环境阻塞项与风险项，用户选择不继续则中止。
    /// </summary>
    [RelayCommand]
    private async Task StartAsync()
    {
        // 记下代际要放在最前面：下面这个说明框不是模态的，用户完全可能在它开着的时候
        // 从诊断面板关掉桌面分身，随后「同意」接着把会话又建回来。
        var startGeneration = _childSessionService.StartGeneration;

        if (!await EnsureSystemChangeDisclosedAsync())
        {
            return;
        }

        if (_childSessionService.ConnectedState != 1)
        {
            // 连接只等必要检查；完整扫描由诊断面板按需运行。
            await _childSessionService.RefreshEnvironmentCheckAsync();

            // 服务只是「没启动」时先替用户拉一次：状态栏已经写着「TermService：未启动」，
            // 用户点「启动」即视为同意。被禁用或启动失败的情况不在这里处理，
            // 照常走下面的拦截提示，由用户到诊断面板里修。
            if (_childSessionService.HasBlockingEnvironmentIssue
                && await _childSessionService.TryStartTermServiceIfStoppedAsync())
            {
                await _childSessionService.RefreshEnvironmentCheckAsync();
                _childSessionService.RefreshState();
            }

            // 阻塞项（例如缺少 RDP 主机）直接拒绝，避免用户白等 60 秒超时。
            // 不再弹一个只有「我知道了」的框——那是个死胡同；直接把诊断面板推到用户面前，
            // 他下一步要做的事（修复）就在那里。
            if (_childSessionService.HasBlockingEnvironmentIssue)
            {
                ShowDiagnostics(showAll: false, startupFailure: true);
                return;
            }

            if (_childSessionService.HasEnvironmentIssue)
            {
                // 风险项只是提示，不应该挡住本来可以连上的用户。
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

            // 带上代际：等待期间被注销的启动由服务侧直接放弃。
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

    /// <summary>
    /// 首次启动前，把「会修改系统级设置」这件事明确告诉用户。
    ///
    /// 这一步不能省：`WTSEnableChildSessions(true)` 是持久设置，重启后依然生效，
    /// 用户有权在第一次动手之前就知道，而不是事后从 README 里读到。
    /// </summary>
    /// <returns>用户是否同意继续。</returns>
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

    /// <summary>
    /// 选择要在分身中启动的程序。选择后立即保存，下次连接时自动启动。
    /// </summary>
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
            // Build and publish the target and its bounded history as one snapshot.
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

        // 换了目标程序，之前那份「自动以管理员权限启动」的授权就作废了
        // （它是和路径绑定的），这里重新确认一次；不确认就退化成「跳过并提示」。
        var launch = _settings.Current.Launch;
        if (launch.RunAsAdministrator && launch.AutoLaunchOnConnect)
        {
            _ = EnsureElevatedAutoLaunchConsentAsync(revertAutoLaunch: false);
        }
    }

    /// <summary>
    /// 在分身中立即启动当前目标程序。
    /// </summary>
    [RelayCommand]
    private async Task LaunchTargetAsync()
    {
        var launch = _settings.Current.Launch;
        if (launch.RunAsAdministrator && !string.IsNullOrWhiteSpace(launch.TargetPath))
        {
            // 提权启动等于在本机管理员上下文里执行这个文件，必须让用户看清目标再确认一次。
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

    /// <summary>
    /// 切换「连接成功后自动启动目标程序」。
    /// </summary>
    [RelayCommand]
    private void ToggleAutoLaunch()
    {
        AutoLaunchOnConnect = !AutoLaunchOnConnect;
    }

    /// <summary>
    /// 切换「以管理员权限启动目标程序」。
    /// </summary>
    [RelayCommand]
    private void ToggleRunAsAdministrator()
    {
        RunAsAdministrator = !RunAsAdministrator;
    }

    /// <summary>窗口关闭时释放服务事件订阅。</summary>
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

    /// <summary>
    /// 全屏时提示「分身分辨率与屏幕分辨率不一致」。
    /// </summary>
    /// <param name="screenWidth">屏幕物理宽度。</param>
    /// <param name="screenHeight">屏幕物理高度。</param>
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

    /// <summary>
    /// 分身分辨率被改动（菜单里改的，或检测到分身内部自己改的）。
    /// 刷新分辨率菜单的勾选状态与状态栏文本。
    /// </summary>
    private void OnDesktopSizeChanged(object? sender, EventArgs e)
    {
        NotifyResolutionChanged();
    }

    /// <summary>
    /// 打开诊断与修复面板。已经打开时把它叫到前面并刷新一次。
    /// </summary>
    [RelayCommand]
    private void OpenDiagnostics() => ShowDiagnostics(showAll: false);

    /// <summary>
    /// 打开「全部检查项」视图：把当前没有触发的检查也列出来。
    ///
    /// 入口是「按住 Shift 点诊断与修复」。正常视图只列当前存在的问题，
    /// 想核对某条文案（尤其是改翻译）时根本看不到它——这个视图补上这一块。
    /// 不带 [RelayCommand]：它需要参数，由菜单项的 Click 事件直接调用。
    /// </summary>
    /// <param name="showAll">是否列出未触发的检查项。</param>
    /// <param name="startupFailure">
    /// true 表示这次是被「启动失败」带进来的：面板顶部会显示「启动失败」与下一步引导。
    /// </param>
    internal void ShowDiagnostics(bool showAll, bool startupFailure = false)
    {
        if (_diagnosticsWindow is { IsLoaded: true } existing)
        {
            if (startupFailure)
            {
                existing.MarkStartupFailure();
            }

            existing.RefreshNow();
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new DiagnosticsWindow(showAll, startupFailure);
        window.Closed += (_, _) => _diagnosticsWindow = null;
        _diagnosticsWindow = window;
        Dialogs.Show(window);
    }

    /// <summary>
    /// 切换分辨率。参数形如 <c>1920x1080</c>。
    /// </summary>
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

    /// <summary>
    /// 打开对话框输入自定义分辨率。
    /// </summary>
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

    /// <summary>原生控件拒绝联机尺寸更新时给出可操作的提示。</summary>
    internal void NotifyAutomaticResolutionUnavailable() => ShowNotification(
        Locale.Get("Notify.AutomaticResolution.Title"), Locale.Get("Notify.AutomaticResolution.Message"),
        InfoBarSeverity.Warning, TimeSpan.FromSeconds(12));

    [RelayCommand]
    private void UseAdaptive()
    {
        // 菜单项是勾选框：勾上 = 自适应缩放，取消勾选 = 1:1 原始像素。
        var useAdaptive = !IsAdaptive;
        if (!Execute(() => _childSessionService.SetSmartSizing(useAdaptive)))
        {
            // WPF 已在命令执行前把勾选拨过去了，切换失败要把勾选状态拉回真实值。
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

    /// <summary>
    /// 把环境快照复制到剪贴板，方便用户在反馈问题时直接粘贴。
    /// </summary>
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

    /// <summary>
    /// 打开日志目录。
    /// </summary>
    [RelayCommand]
    private void OpenLogFolder()
    {
        Execute(() => OpenDirectory(AppLog.LogDirectory));
    }

    /// <summary>
    /// 打开设置文件所在目录。
    /// </summary>
    [RelayCommand]
    private void OpenSettingsFolder()
    {
        Execute(() => OpenDirectory(_settings.SettingsDirectory));
    }

    /// <summary>
    /// 用资源管理器打开目录。
    ///
    /// 这里刻意不直接 ShellExecute 目录路径：本程序以管理员权限运行，
    /// 对用户可写目录做 ShellExecute 会执行该目录下的 autorun 类处理程序。
    /// </summary>
    private static void OpenDirectory(string directory)
    {
        Directory.CreateDirectory(directory);

        // 必须给出 explorer.exe 的完整路径：UseShellExecute=false 走 CreateProcess 的搜索顺序，
        // 第一站是「本程序所在目录」。本程序以管理员权限运行，如果被解压到 Downloads 这类
        // 用户可写目录，同目录放一个 explorer.exe 就能在管理员上下文里执行。
        var explorerPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "explorer.exe");
        var startInfo = new ProcessStartInfo(explorerPath)
        {
            UseShellExecute = false
        };

        // 用 ArgumentList 而不是手工拼引号，避免目录名含引号时参数被截断。
        startInfo.ArgumentList.Add(directory);
        _ = Process.Start(startInfo);
    }

    /// <summary>
    /// 关闭 Windows 的 Child Sessions 功能，恢复系统原状。
    /// </summary>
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

                ShowDiagnostics(showAll: false, startupFailure: true);
            }));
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

                // 用户其实早就把两个开关都勾上了（比如从旧版本带过来的设置），
                // 但「确认一次」这个动作没发生过——这里当场问，别让它一直跳过。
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

    /// <summary>
    /// 通知是否仍在有效期内（超时定时器还没走完）。
    ///
    /// 窗口隐藏时通知条会被临时关掉，而它是两向绑定的，一关就把 IsNotificationOpen
    /// 写回 false。所以恢复窗口时不能看那个值，只能看定时器还在不在跑。
    /// </summary>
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

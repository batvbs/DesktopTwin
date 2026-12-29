using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using DesktopTwin.Interop;
using DesktopTwin.Services;
using DesktopTwin.ViewModel;
using Wpf.Ui.Controls;
using DesktopTwin.Localization;
using DrawingSize = System.Drawing.Size;

namespace DesktopTwin.View;

/// <summary>
/// 桌面分身主窗口：标题栏放控制入口，内容区承载 RDP 画面。
/// </summary>
public partial class MainWindow : FluentWindow
{
    private const double FullscreenBarAutoHideSeconds = 6;

    /// <summary>
    /// 全屏浮层工具栏距屏幕顶端的位置。
    /// </summary>
    private const double FullscreenBarTopOffset = 10;

    /// <summary>
    /// 全屏浮层工具栏自身高度：Border 上下内边距 6×2 + 按钮 30 + 边框 1×2。
    /// 改工具栏样式时要一起调，通知条的位置依赖它。
    /// </summary>
    private const double FullscreenBarHeight = 44;

    /// <summary>
    /// 鼠标进入窗口顶部这个高度（DIP）内就唤出工具栏。
    /// </summary>
    private const double FullscreenBarHotZone = 6;

    /// <summary>
    /// 通知条在正常模式下距窗口顶端的位置（让开 32px 的标题栏）。
    /// </summary>
    private const double NormalNotificationOffset = 32;

    /// <summary>
    /// 通知条在全屏模式下距屏幕顶端的位置。
    ///
    /// 必须让开全屏浮层工具栏（VerticalOffset 10 + 自身高约 44），否则两者重叠：
    /// 切观看/控制模式的提示正好会在工具栏唤出时弹出来，会被工具栏压住。
    /// </summary>
    private const double FullscreenNotificationOffset = FullscreenBarTopOffset + FullscreenBarHeight + 10;

    private readonly ChildSessionService _childSessionService;
    private readonly SettingsService _settings;
    private bool _closeRequestInProgress;

    private volatile bool _isFullscreen;
    private bool _suppressStateChange;
    private bool _barPinned;
    private bool _wasMinimized;
    private WindowState _stateBeforeFullscreen = WindowState.Normal;
    private Rect _boundsBeforeFullscreen;
    private WindowStyle _styleBeforeFullscreen = WindowStyle.SingleBorderWindow;
    private ResizeMode _resizeBeforeFullscreen = ResizeMode.CanResize;
    private WindowCornerPreference _cornerPreferenceBeforeFullscreen;
    private WindowBackdropType _backdropTypeBeforeFullscreen;
    private WindowChrome? _windowChromeBeforeFullscreen;
    private int _nativeStyleBeforeFullscreen;
    private bool _nativeStyleSaved;
    private Brush _backgroundBeforeFullscreen = Brushes.Black;
    private Thickness _borderThicknessBeforeFullscreen;
    private Brush _borderBrushBeforeFullscreen = Brushes.Transparent;
    private double _minWidthBeforeFullscreen;
    private double _maxWidthBeforeFullscreen;
    private double _minHeightBeforeFullscreen;
    private double _maxHeightBeforeFullscreen;
    private bool _smartSizingBeforeFullscreen;
    private DispatcherTimer? _barAutoHideTimer;
    private DispatcherTimer? _cursorWatchTimer;
    private readonly DispatcherTimer _displayResizeTimer;
    private readonly DispatcherTimer _displayConfirmationTimer;
    private RdpDisplaySettings? _pendingDisplaySettings;
    private RdpDisplaySettings? _supersededDisplaySettings;
    private int _displayRetryCount;
    private bool _displayRequestRejected;
    private long _displayRequestReportVersion;
    private bool _displayRequireFreshReport;
    private int _displayStateReadFailureCount;
    private bool _displayResizeFailureNotified;
    private const int MaxAutomaticResolutionReconnects = 2;
    private DrawingSize? _automaticResolutionTarget;
    private int _automaticResolutionReconnectCount;
    private bool _automaticResolutionGaveUp;
    private bool _wasAutomaticResolution;

    /// <summary>
    /// 凭据框轮询间隔。取 400ms：比 AutoLoginService 的 600ms 略快，
    /// 但足够避免无谓的 CPU 占用；凭据框出现到被拉到前台最多差这一拍。
    /// </summary>
    private const int CredentialDialogPollMilliseconds = 400;
    private const int CredentialDialogRevealCooldownMilliseconds = 1000;

    private readonly object _credentialDialogWatchGate = new();
    private System.Threading.Timer? _credentialDialogWatchTimer;
    private IntPtr _windowHandle;
    private IntPtr _revealedCredentialDialog;
    private long _lastCredentialRevealTick;
    private bool _topmostSuppressedForCredential;
    private int _credentialSuppressionGeneration;
    private bool _credentialDialogWatchEnabled;

    /// <summary>
    /// 窗口当前是否前台。UI 线程在 Activate/Deactivate 里更新，轮询线程读取——
    /// 读写都走 <see cref="_credentialDialogWatchGate"/>，保证线程间可见。
    /// </summary>
    private volatile bool _windowIsActive;
    private volatile bool _windowTopmost;

    /// <summary>
    /// 有一条通知因为窗口隐藏没能重新打开，等可见时补上。
    /// 排队回调里窗口若正好被隐藏，这个状态不能丢，否则通知就没了。
    /// </summary>
    private bool _notificationReopenPending;
    private HwndSource? _windowSource;

    /// <summary>
    /// 是否处于全屏。供 WindowResizeBehavior 暂停记录窗口位置。
    /// </summary>
    public static readonly DependencyProperty IsFullscreenProperty =
        DependencyProperty.Register(
            nameof(IsFullscreen),
            typeof(bool),
            typeof(MainWindow),
            new PropertyMetadata(false));

    public bool IsFullscreen
    {
        get => (bool)GetValue(IsFullscreenProperty);
        private set => SetValue(IsFullscreenProperty, value);
    }

    /// <summary>
    /// 承载 RDP ActiveX 的宿主控件。
    /// </summary>
    internal RdpActiveXHost RdpHost { get; private set; } = new();

    /// <summary>游戏鼠标/相对输入控制器；随窗口创建，关闭时释放。</summary>
    internal RelativeInputController RelativeInput { get; }

    /// <summary>
    /// 重建 RDP ActiveX 控件。用于控件内部状态卡死、重连多次仍失败的情况。
    /// 只替换控件，不重建主窗口。
    /// </summary>
    internal void RecreateRdpHost()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(RecreateRdpHost);
            return;
        }

        // 先构造新控件：构造失败时旧控件还挂在窗口上，下一次启动仍能继续用，
        // 不会留下「RdpHost 指向已释放实例、Child 为空」的死状态。
        var replacement = new RdpActiveXHost();

        var old = RdpHost;
        RdpFormsHost.Child = null;
        RelativeInput.StopForHostRebind();
        old.LoginCompleted -= OnDisplayLoginCompleted;
        old.Dispose();
        RdpHost = replacement;
        RdpFormsHost.Child = RdpHost;
        RdpHost.LoginCompleted += OnDisplayLoginCompleted;
        // 旧控件的确认计时器对新控件没有意义，登录后重新开始。
        _displayConfirmationTimer.Stop();
        _pendingDisplaySettings = null;
        _displayStateReadFailureCount = 0;
        _displayRetryCount = 0;
        // 相对输入控制器也订阅了旧实例的登录事件，必须一起迁移，
        // 否则新实例登录后无法清除失败状态/重新拉起接收端。
        RelativeInput.RebindRdpHost(old);
    }

    /// <summary>
    /// 是否允许直接关闭窗口（应用退出或服务主动关闭时为 true）。
    /// </summary>
    internal bool AllowClose { get; set; }

    /// <summary>
    /// 创建主窗口。
    /// </summary>
    public MainWindow(ChildSessionService childSessionService, SettingsService settings)
        : this(childSessionService, settings, new MainWindowViewModel(childSessionService, settings))
    {
    }

    /// <summary>
    /// 创建主窗口并绑定指定 ViewModel。
    /// </summary>
    public MainWindow(
        ChildSessionService childSessionService,
        SettingsService settings,
        MainWindowViewModel viewModel)
    {
        _childSessionService = childSessionService;
        _settings = settings;
        _barPinned = settings.Current.Window.FullscreenBarPinned;
        DataContext = viewModel;
        InitializeComponent();
        _windowTopmost = viewModel.IsTopmost;
        RdpFormsHost.Child = RdpHost;
        UpdateViewportContentLimit();
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        RelativeInput = new RelativeInputController(this, settings, childSessionService);

        _displayResizeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _displayResizeTimer.Tick += OnDisplayResizeTick;
        _displayConfirmationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _displayConfirmationTimer.Tick += OnDisplayConfirmationTick;
        RdpHost.LoginCompleted += OnDisplayLoginCompleted;
        DesktopArea.SizeChanged += OnDesktopAreaSizeChanged;

        // Topmost 由 XAML 里的 OneWay 绑定驱动（MainWindow.xaml:20），
        // ViewModel 构造时已用设置里的值初始化 IsTopmost。
        // 这里绝不能再给 Topmost 赋值：对已有绑定的依赖属性调用 SetValue 会清掉绑定，
        // 置顶按钮从此失效（要保留绑定只能用 SetCurrentValue）。
        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));

        // 全局热键需要窗口句柄，构造阶段还拿不到，等 Loaded 之后再注册。
        Loaded += OnWindowLoaded;

        // 点最大化按钮 → 进入全屏，而不是普通的「最大化到工作区」。
        StateChanged += OnWindowStateChanged;

        // 全屏下窗口失焦（切到别的程序、弹出凭据框等）时把浮层收起；
        // 固定状态下不动，那是用户明确要求常驻的。
        Deactivated += OnWindowDeactivated;

        // 焦点回到窗口时恢复全屏置顶（见 OnWindowActivated 的说明）。
        Activated += OnWindowActivated;

        // 窗口从「隐藏」恢复显示（托盘唤回）时，Popup 的定位同样会失效。
        IsVisibleChanged += OnWindowVisibilityChanged;

        // 分身分辨率被改时，全屏下的「1:1 / 自适应」判定前提也变了。
        _childSessionService.DesktopSizeChanged += OnDesktopSizeChanged;

        // 通知条的 IsOpen 是两向绑定的：窗口隐藏期间任何一次 ShowNotification
        // （例如 UU 串流已恢复）都会把它重新打开，而它是独立 HWND，会孤零零浮在桌面上。
        NotificationPopup.Opened += OnNotificationPopupOpened;
    }

    /// <summary>窗口视口对应的远端桌面尺寸；自动分辨率下由服务在连接前读取。</summary>
    internal DrawingSize AvailableDesktopSize
    {
        get
        {
            if (DesktopArea.ActualWidth <= 0 || DesktopArea.ActualHeight <= 0)
            {
                return new DrawingSize(
                    _settings.Current.Session.DesktopWidth,
                    _settings.Current.Session.DesktopHeight);
            }

            return GetWindowDisplaySettings().DesktopSize;
        }
    }

    internal void RequestAutomaticDesktopSize() => QueueDisplayResize();

    /// <summary>
    /// 当前窗口所在显示器（主桌面）的物理分辨率。
    /// 取不到时返回 null，由服务退回上次分辨率或 1920×1080。
    /// </summary>
    internal DrawingSize? MainDesktopSize
    {
        get
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero
                && WindowNativeMethods.TryGetMonitorRect(handle, out var monitor))
            {
                return new DrawingSize(
                    monitor.Right - monitor.Left,
                    monitor.Bottom - monitor.Top);
            }

            var screen = System.Windows.Forms.Screen.PrimaryScreen;
            if (screen is not null && screen.Bounds.Width > 0 && screen.Bounds.Height > 0)
            {
                return new DrawingSize(screen.Bounds.Width, screen.Bounds.Height);
            }

            return null;
        }
    }

    /// <summary>
    /// 1:1 显示（未开自适应缩放）时，把视口内容限制在桌面原生尺寸，
    /// 窗口更大就居中留黑边，避免 RDP 控件内部露出灰色空白区。
    /// </summary>
    private void UpdateViewportContentLimit()
    {
        if (RdpViewport is null)
        {
            return;
        }

        if (_isFullscreen || _settings.Current.Session.SmartSizing)
        {
            RdpViewport.MaxContentWidth = double.PositiveInfinity;
            RdpViewport.MaxContentHeight = double.PositiveInfinity;
            return;
        }

        // 用 RDP 实际回报的尺寸做上限：切换固定分辨率时，远端确认前
        // 不要把控件提前放大，否则会短暂露出灰色/滚动条。
        var desktop = _childSessionService.RenderedDesktopSize;
        if (desktop.Width <= 0 || desktop.Height <= 0)
        {
            RdpViewport.MaxContentWidth = double.PositiveInfinity;
            RdpViewport.MaxContentHeight = double.PositiveInfinity;
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var margin = RdpViewport.Margin;
        var viewportWidthDip = Math.Max(0, DesktopArea.ActualWidth - margin.Left - margin.Right);
        var viewportHeightDip = Math.Max(0, DesktopArea.ActualHeight - margin.Top - margin.Bottom);
        var dpiX = (uint)Math.Max(96, Math.Round(dpi.DpiScaleX * 96));
        var dpiY = (uint)Math.Max(96, Math.Round(dpi.DpiScaleY * 96));
        var fit = WindowViewportContentFit.Calculate(
            desktop.Width,
            desktop.Height,
            viewportWidthDip,
            viewportHeightDip,
            dpi.DpiScaleX,
            dpi.DpiScaleY,
            WindowNativeMethods.GetHorizontalScrollBarHeightPixels(dpiY),
            WindowNativeMethods.GetVerticalScrollBarWidthPixels(dpiX));

        RdpViewport.MaxContentWidth = Math.Max(1, fit.WidthDip);
        RdpViewport.MaxContentHeight = Math.Max(1, fit.HeightDip);
    }

    internal RdpDisplaySettings GetWindowDisplaySettings()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var session = _settings.Current.Session;

        // 自动（全屏）：跟随当前显示器的物理分辨率；
        // 取不到时由服务退回上次分辨率或 1920×1080。
        if (session.UsesMainDesktopAutomaticSize)
        {
            var main = _childSessionService.DesktopSize;
            return RdpDisplaySettings.FromClientPixels(
                main.Width,
                main.Height,
                dpi.DpiScaleX);
        }

        // 自动（跟随窗口）一律按视口可用区域算目标，不能拿 RDP 控件客户区：
        // 自适应留边会让控件小于视口，拿控件尺寸当目标会把远端分辨率锁在旧比例上。
        // 全屏时视口就是整屏，自动分辨率同样按它算。
        if (session.AutomaticDesktopSize)
        {
            if (RdpViewport.ActualWidth > 0 && RdpViewport.ActualHeight > 0)
            {
                return RdpDisplaySettings.FromViewport(
                    RdpViewport.ActualWidth,
                    RdpViewport.ActualHeight,
                    dpi.DpiScaleX);
            }
        }

        // 自适应开启时用控件真实客户区，和实际显示区域保持一致。
        var client = RdpHost.ClientSize;
        if (client.Width > 0 && client.Height > 0)
        {
            return RdpDisplaySettings.FromClientPixels(
                client.Width,
                client.Height,
                dpi.DpiScaleX);
        }

        // 控件尚未布局时回退到 DIP 计算；FromViewport 内部同样只向下取整。
        // 视口样式在最大化/全屏时把 3px 命中区边距归零，这里也按同样条件扣减。
        var chromeInset = _isFullscreen || WindowState == WindowState.Maximized;
        return RdpDisplaySettings.FromViewport(
            Math.Max(0, DesktopArea.ActualWidth - (chromeInset ? 0 : 6)),
            Math.Max(0, DesktopArea.ActualHeight - (chromeInset ? 0 : 3)),
            dpi.DpiScaleX);
    }

    private void OnDesktopAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        QueueDisplayResize();
        UpdateViewportContentLimit();
    }

    private void OnDisplayLoginCompleted(object? sender, EventArgs e)
    {
        _displayResizeFailureNotified = false;
        QueueDisplayResize();
    }

    /// <summary>
    /// 同一个自动分辨率目标跨登录保留重连次数；目标变化时才重置。
    /// </summary>
    private void TrackAutomaticResolutionTarget(DrawingSize target)
    {
        if (_automaticResolutionTarget == target)
        {
            return;
        }

        _automaticResolutionTarget = target;
        _automaticResolutionReconnectCount = 0;
        _automaticResolutionGaveUp = false;
        _displayResizeFailureNotified = false;
    }

    private void ResetAutomaticResolutionRecovery()
    {
        _automaticResolutionReconnectCount = 0;
        _automaticResolutionGaveUp = false;
        _displayResizeFailureNotified = false;
    }

    /// <summary>
    /// 显示模式切换（固定 ↔ 自动）时作废窗口层的待确认请求。
    /// 固定请求产生的尺寸报告不能用来确认切换前留下的自动请求，
    /// 否则切回自动后可能跳过带当前 DPI 的首次提交。
    /// </summary>
    internal void ResetDisplayConfirmation()
    {
        _displayResizeTimer.Stop();
        _displayConfirmationTimer.Stop();
        _pendingDisplaySettings = null;
        _supersededDisplaySettings = null;
        _displayRetryCount = 0;
        _displayStateReadFailureCount = 0;
        _displayRequestRejected = false;
        _displayRequireFreshReport = false;
        _displayRequestReportVersion = 0;
        ResetAutomaticResolutionRecovery();
    }

    private void QueueDisplayResize()
    {
        var settings = GetWindowDisplaySettings();
        if (_settings.Current.Session.AutomaticDesktopSize)
        {
            RdpHost.UpdatePendingReconnectDesktopSize(settings.DesktopSize);
        }
        RdpHost.DesktopScaleFactor = settings.ScaleFactor;
        _displayResizeTimer.Stop();
        // 新目标已经明确不同，旧目标的兜底确认立即作废；
        // 目标未变时保留原确认窗口。
        if (_pendingDisplaySettings is { } pending && pending != settings)
        {
            _displayConfirmationTimer.Stop();
            _supersededDisplaySettings = pending;
            _pendingDisplaySettings = null;
            _displayRetryCount = 0;
            _displayStateReadFailureCount = 0;
            _displayRequestRejected = false;
        }
        if (_settings.Current.Session.AutomaticDesktopSize)
        {
            TrackAutomaticResolutionTarget(settings.DesktopSize);
        }
        if (_settings.Current.Session.AutomaticDesktopSize
            && !_automaticResolutionGaveUp
            && IsVisible
            && WindowState != WindowState.Minimized)
        {
            _displayResizeTimer.Start();
        }
    }

    private void OnDisplayResizeTick(object? sender, EventArgs e)
    {
        _displayResizeTimer.Stop();
        if (!_settings.Current.Session.AutomaticDesktopSize
            || !IsVisible
            || WindowState == WindowState.Minimized)
        {
            return;
        }

        var settings = GetWindowDisplaySettings();
        if (!RdpHost.LoginComplete)
        {
            // 登录尚未完成时请求不会真正发送，不能进入失败/重连判定。
            // 登录完成回调会重新排队当前目标。
            _displayConfirmationTimer.Stop();
            _pendingDisplaySettings = null;
            _displayRetryCount = 0;
            _displayRequestRejected = false;
            return;
        }

        TrackAutomaticResolutionTarget(settings.DesktopSize);
        if (_automaticResolutionGaveUp)
        {
            // 同一目标已经用尽重连预算，等目标变化或用户改设置后再试。
            _displayConfirmationTimer.Stop();
            _pendingDisplaySettings = null;
            _displayRetryCount = 0;
            _displayRequestRejected = false;
            return;
        }

        // 同一目标的确认窗口和重试预算必须保留；窗口持续调整时不能
        // 每次 tick 都把 3 秒截止时间和重试次数清零。
        if (_pendingDisplaySettings is { } pendingTarget
            && pendingTarget == settings
            && _displayConfirmationTimer.IsEnabled)
        {
            if (!_displayRequestRejected
                && SizeMatches(RdpHost.ReportedDesktopSize, settings.DesktopSize)
                && (!_displayRequireFreshReport
                    || RdpHost.DesktopSizeReportVersion > _displayRequestReportVersion))
            {
                _displayConfirmationTimer.Stop();
                _pendingDisplaySettings = null;
                _displayRetryCount = 0;
                ResetAutomaticResolutionRecovery();
                if (_isFullscreen) ReapplyFullscreenScaling();
            }

            return;
        }

        var client = RdpHost.ClientSize;
        if (!_settings.Current.Session.UsesMainDesktopAutomaticSize
            && client.Width > 0
            && (settings.DesktopSize.Width > client.Width
                || settings.DesktopSize.Height > client.Height))
        {
            AppLog.Warn(
                $"自动分辨率请求 {settings.DesktopSize.Width}×{settings.DesktopSize.Height} "
                + $"超过 RDP 控件客户区 {client.Width}×{client.Height}，可能被最小尺寸约束。");
        }

        AppLog.Info(
            $"自动分辨率：客户区 {client.Width}×{client.Height}，"
            + $"请求 {settings.DesktopSize.Width}×{settings.DesktopSize.Height}，"
            + $"全屏={_isFullscreen}，视口保持宽高比={RdpViewport.KeepAspectRatio}。");

        var previousPending = _pendingDisplaySettings ?? _supersededDisplaySettings;
        _supersededDisplaySettings = null;
        var reportVersionBeforeRequest = RdpHost.DesktopSizeReportVersion;
        var update = RdpHost.RequestDesktopDisplay(settings);
        if (update is RdpActiveXHost.RdpDisplayUpdateResult.NotConnected
            or RdpActiveXHost.RdpDisplayUpdateResult.NotReady)
        {
            // 第一次被拒也进入确认流程：确认超时后会再试一次，仍失败才重连。
            _displayConfirmationTimer.Stop();
            _pendingDisplaySettings = settings;
            _displayStateReadFailureCount = 0;
            _displayRetryCount = 0;
            _displayRequestRejected = true;
            _displayRequireFreshReport = false;
            // 连接状态读取失败时也要保留确认任务，交给定时器下一拍重试，
            // 不能在这里直接中断恢复流程。
            if (!TryGetRdpConnectedState(out var rejectedState) || rejectedState == 1)
            {
                _displayConfirmationTimer.Start();
            }
            return;
        }

        // 新请求已受理，旧请求的兜底确认必须作废：例如先请求 1600×900，
        // 确认前又缩回主机已报告的 1920×1080，旧定时器不能误报失败。
        _displayConfirmationTimer.Stop();
        _pendingDisplaySettings = null;
        _displayRetryCount = 0;
        _displayRequestRejected = false;
        // 只有在“替换了一个不同目标”时才要求新报告。否则切回当前尺寸
        // 会被旧报告立刻确认，而旧的 1600×900 可能随后才生效。
        _displayRequireFreshReport = update == RdpActiveXHost.RdpDisplayUpdateResult.Sent
                                     && previousPending is { } pending
                                     && !SizeMatches(pending.DesktopSize, settings.DesktopSize);
        _displayRequestReportVersion = reportVersionBeforeRequest;

        if (!TryGetRdpConnectedState(out var connectedState) || connectedState != 1)
        {
            if (connectedState < 0)
            {
                // 状态暂时读不到：请求可能已经发出，保留确认任务继续观察。
                _pendingDisplaySettings = settings;
                _displayStateReadFailureCount = 0;
                _displayConfirmationTimer.Start();
            }
            return;
        }

        if (!RdpHost.LoginComplete)
        {
            _pendingDisplaySettings = settings;
            _displayStateReadFailureCount = 0;
            _displayConfirmationTimer.Start();
            return;
        }

        if (SizeMatches(RdpHost.ReportedDesktopSize, settings.DesktopSize))
        {
            if (_displayRequireFreshReport
                && RdpHost.DesktopSizeReportVersion <= _displayRequestReportVersion)
            {
                _pendingDisplaySettings = settings;
                _displayStateReadFailureCount = 0;
                _displayConfirmationTimer.Start();
                return;
            }

            _displayRequireFreshReport = false;
            ResetAutomaticResolutionRecovery();
            if (_isFullscreen) ReapplyFullscreenScaling();
            return;
        }

        _pendingDisplaySettings = settings;
        _displayStateReadFailureCount = 0;
        _displayConfirmationTimer.Start();
    }

    /// <summary>
    /// 读取 RDP 连接状态并隔离 COM 瞬时失败：分辨率恢复不能因为一次
    /// 状态读取异常就退出，否则待确认目标会永远悬着。
    /// </summary>
    private bool TryGetRdpConnectedState(out int state)
    {
        try
        {
            state = RdpHost.ConnectedState;
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException
                                          and not StackOverflowException)
        {
            AppLog.Warn("读取 RDP 连接状态失败，保留分辨率确认状态稍后重试。", error);
            state = -1;
            return false;
        }
    }

    private void OnDisplayConfirmationTick(object? sender, EventArgs e)
    {
        _displayConfirmationTimer.Stop();
        if (!_settings.Current.Session.AutomaticDesktopSize
            || !IsVisible
            || WindowState == WindowState.Minimized
            || _pendingDisplaySettings is not { } pending)
        {
            _pendingDisplaySettings = null;
            _displayRetryCount = 0;
            _displayStateReadFailureCount = 0;
            _displayRequestRejected = false;
            return;
        }

        if (!TryGetRdpConnectedState(out var connectedState))
        {
            // 连接状态读取瞬时失败时允许重试，但不能无限延续同一个确认任务。
            _displayStateReadFailureCount++;
            if (_displayStateReadFailureCount >= 10)
            {
                AppLog.Warn("读取 RDP 连接状态连续失败，放弃本次自动分辨率确认。");
                _displayStateReadFailureCount = 0;
                _pendingDisplaySettings = null;
                _displayRetryCount = 0;
                _displayRequestRejected = false;
                _displayRequireFreshReport = false;
                // 不要静默丢弃：用户需要知道自动分辨率这次没有生效。
                if (DataContext is MainWindowViewModel viewModel)
                {
                    viewModel.NotifyAutomaticResolutionUnavailable();
                }

                return;
            }

            _displayConfirmationTimer.Start();
            return;
        }

        _displayStateReadFailureCount = 0;

        if (connectedState != 1)
        {
            _pendingDisplaySettings = null;
            _displayRetryCount = 0;
            _displayStateReadFailureCount = 0;
            _displayRequestRejected = false;
            _displayRequireFreshReport = false;
            return;
        }

        if (!RdpHost.LoginComplete)
        {
            // 登录还没完成，请求尚未提交；保留目标，登录后再确认。
            _displayConfirmationTimer.Start();
            return;
        }

        // 有的服务端不会及时触发尺寸回调，确认前主动读回一次。
        RdpHost.RefreshReportedDesktopSize();
        var reportedMatches = SizeMatches(RdpHost.ReportedDesktopSize, pending.DesktopSize);
        var hasFreshReport = !_displayRequireFreshReport
                             || RdpHost.DesktopSizeReportVersion > _displayRequestReportVersion;
        if (!_displayRequestRejected && reportedMatches && hasFreshReport)
        {
            _pendingDisplaySettings = null;
            _displayRetryCount = 0;
            _displayStateReadFailureCount = 0;
            _displayRequestRejected = false;
            _displayRequireFreshReport = false;
            ResetAutomaticResolutionRecovery();
            if (_isFullscreen) ReapplyFullscreenScaling();
            return;
        }

        var targetBeforeRetry = GetWindowDisplaySettings();
        if (!SizeMatches(targetBeforeRetry.DesktopSize, pending.DesktopSize))
        {
            // 目标已经改变：这次失败属于旧目标，不能消耗新目标的重试次数，
            // 旧目标的读取失败次数也不能带过去。旧目标交给 QueueDisplayResize
            // 的替换路径保存，避免新请求用旧缓存直接确认成功。
            _supersededDisplaySettings = pending;
            _pendingDisplaySettings = null;
            _displayRetryCount = 0;
            _displayStateReadFailureCount = 0;
            _displayRequestRejected = false;
            _displayRequireFreshReport = false;
            QueueDisplayResize();
            return;
        }

        if (_displayRetryCount == 0)
        {
            // 第一次失败：按当前视口再请求一次，不打扰用户。
            _displayRetryCount = 1;
            var retry = GetWindowDisplaySettings();
            var retryReportVersion = RdpHost.DesktopSizeReportVersion;
            var retryUpdate = RdpHost.RequestDesktopDisplay(retry);
            if (retryUpdate is not RdpActiveXHost.RdpDisplayUpdateResult.NotConnected
                and not RdpActiveXHost.RdpDisplayUpdateResult.NotReady)
            {
                _pendingDisplaySettings = retry;
                _displayRequestRejected = false;
                _displayRequireFreshReport =
                    retryUpdate == RdpActiveXHost.RdpDisplayUpdateResult.Sent;
                _displayRequestReportVersion = retryReportVersion;
                _displayConfirmationTimer.Start();
                return;
            }

            _displayRequestRejected = true;
        }

        // 确认窗口结束时窗口目标可能已经变化（例如拖到另一块显示器）。
        // 先按新目标在线提交，不能拿旧目标的失败直接重连新目标。
        var currentSettings = GetWindowDisplaySettings();
        if (!SizeMatches(currentSettings.DesktopSize, pending.DesktopSize))
        {
            _pendingDisplaySettings = null;
            _displayRetryCount = 0;
            _displayRequestRejected = false;
            _displayRequireFreshReport = false;
            QueueDisplayResize();
            return;
        }

        // 重试仍失败：重连 RDP，用连接的初始桌面尺寸强制切换。
        TryReconnectForAutomaticResolution();
    }

    private void TryReconnectForAutomaticResolution()
    {
        _pendingDisplaySettings = null;
        _displayRetryCount = 0;
        if (!_settings.Current.Session.AutomaticDesktopSize)
        {
            return;
        }

        var target = GetWindowDisplaySettings().DesktopSize;
        TrackAutomaticResolutionTarget(target);
        if (_automaticResolutionReconnectCount >= MaxAutomaticResolutionReconnects)
        {
            _automaticResolutionGaveUp = true;
            AppLog.Warn(
                $"自动分辨率目标 {target.Width}×{target.Height} 已重连 "
                + $"{_automaticResolutionReconnectCount} 次仍未确认，停止自动重连。");
            NotifyDisplayResizeFailure();
            return;
        }

        _automaticResolutionReconnectCount++;

        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.NotifyAutomaticResolutionReconnecting();
        }

        try
        {
            if (!_childSessionService.ReconnectForAutomaticResolution())
            {
                NotifyDisplayResizeFailure();
            }
        }
        catch (Exception error) when (error is COMException
                                          or InvalidOperationException
                                          or Win32Exception
                                          or IOException)
        {
            // 定时器回调里不能让重连异常冒出去；记录并提示自动分辨率不可用。
            AppLog.Warn("自动分辨率重连失败。", error);
            NotifyDisplayResizeFailure();
        }
    }

    private static bool SizeMatches(DrawingSize? reported, DrawingSize requested) =>
        reported is { } size
        && Math.Abs(size.Width - requested.Width) <= 2
        && Math.Abs(size.Height - requested.Height) <= 2;

    private void NotifyDisplayResizeFailure()
    {
        if (_displayResizeFailureNotified)
        {
            return;
        }

        _displayResizeFailureNotified = true;
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.NotifyAutomaticResolutionUnavailable();
        }
    }

    /// <inheritdoc />
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateViewportContentLimit();

        if (_isFullscreen)
        {
            // 可见的 Popup 会忽略 WM_DPICHANGED（WPF Popup.OnDpiChanged 直接 Handled），
            // HWND 会一直用旧 DPI；全屏窗口的 min/max 也还锁在旧 DPI 的 DIP 尺寸上。
            // 先收起顶栏，等主窗口按新 DPI 完成布局后重新贴合显示器并以新 DPI 重建。
            var barWasOpen = false;
            if (FullscreenBarPopup is { IsOpen: true } bar)
            {
                bar.IsOpen = false;
                barWasOpen = true;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isFullscreen)
                {
                    return;
                }

                ApplyFullscreenBounds();
                UpdateLayout();
                if (barWasOpen && IsVisible && WindowState != WindowState.Minimized
                    && (_barPinned || IsActive))
                {
                    ShowFullscreenBar(keepOpen: _barPinned);
                }
            }), DispatcherPriority.Background);
        }

        // DPI 变化会改变同一 DIP 尺寸对应的物理像素；等布局完成后按新
        // DPI 重新计算自动分辨率目标。
        if (_settings.Current.Session.AutomaticDesktopSize)
        {
            Dispatcher.BeginInvoke(new Action(QueueDisplayResize), DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// 是否把这次关闭请求转成隐藏窗口（而不是注销分身并退出）。
    /// 仅当 MCP 已开启且不是应用真正退出/系统关机时生效。
    /// </summary>
    internal static bool ShouldHideOnClose(bool allowClose, bool shutdownStarted, bool mcpEnabled) =>
        !allowClose && !shutdownStarted && mcpEnabled;

    /// <inheritdoc />
    protected override void OnClosing(CancelEventArgs e)
    {
        if (AllowClose || Dispatcher.HasShutdownStarted)
        {
            // 确认要关了才收浮层：它是独立窗口，不跟着主窗口一起消失。
            // 放在最前面的话，用户点「取消」后窗口还在全屏，工具栏却已经收起来了。
            HideFullscreenBar();
            base.OnClosing(e);
            return;
        }

        if (ShouldHideOnClose(
                AllowClose,
                Dispatcher.HasShutdownStarted,
                DataContext is MainWindowViewModel { McpEnabled: true }))
        {
            // MCP 已开启时关闭标题栏 X/Alt+F4 等同「隐藏」：保留 RDP 与 MCP 服务，
            // 真正退出只能走托盘菜单。系统关机/应用自身退出已在上面的分支放行。
            e.Cancel = true;
            base.OnClosing(e);
            try
            {
                _childSessionService.HideWindow();
            }
            catch (Exception exception) when (exception is ObjectDisposedException
                                                  or InvalidOperationException)
            {
                AppLog.Warn("MCP 运行时关闭窗口转为隐藏失败。", exception);
            }

            return;
        }

        // 关闭动作要等用户确认，而 Closing 是同步事件，因此先取消关闭再异步询问。
        e.Cancel = true;
        base.OnClosing(e);

        if (_closeRequestInProgress)
        {
            return;
        }

        _ = ConfirmAndLogoffAsync();
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.Detach();
        }

        if (_windowSource is not null)
        {
            _windowSource.RemoveHook(OnWindowMessage);
            _windowSource = null;
        }

        StopCredentialDialogWatch();
        _credentialDialogWatchTimer?.Dispose();
        _credentialDialogWatchTimer = null;

        _childSessionService.DesktopSizeChanged -= OnDesktopSizeChanged;
        _displayResizeTimer.Stop();
        _displayResizeTimer.Tick -= OnDisplayResizeTick;
        _displayConfirmationTimer.Stop();
        _displayConfirmationTimer.Tick -= OnDisplayConfirmationTick;
        RdpHost.LoginCompleted -= OnDisplayLoginCompleted;
        DesktopArea.SizeChanged -= OnDesktopAreaSizeChanged;

        RelativeInput.Dispose();
        RdpFormsHost.Child = null;
        RdpHost.Dispose();
        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsTopmost)
            && DataContext is MainWindowViewModel topmostViewModel)
        {
            _windowTopmost = topmostViewModel.IsTopmost;
        }

        if (e.PropertyName is nameof(MainWindowViewModel.IsAdaptive)
            or nameof(MainWindowViewModel.IsAutomaticResolution)
            or nameof(MainWindowViewModel.IsAutomaticFullscreenResolution)
            or nameof(MainWindowViewModel.DesktopAspectRatio))
        {
            if (e.PropertyName is nameof(MainWindowViewModel.IsAutomaticResolution)
                or nameof(MainWindowViewModel.IsAutomaticFullscreenResolution))
            {
                // 只有用户显式从固定分辨率切到自动分辨率时才重置预算；
                // DesktopSizeChanged 引发的绑定刷新不能清空重连上限。
                if (DataContext is MainWindowViewModel viewModel)
                {
                    if (viewModel.IsAutomaticResolution && !_wasAutomaticResolution)
                    {
                        ResetAutomaticResolutionRecovery();
                    }

                    _wasAutomaticResolution = viewModel.IsAutomaticResolution;
                }
            }

            UpdateViewportContentLimit();
        }
    }

    private bool _removeBlackBarsScheduled;
    private int _removeBlackBarsGeneration;
    private bool _allowOversizeWindowForFit;
    private bool _nativeCaptureOversizeAllowed;
    private const int MaxRemoveBlackBarsFitAttempts = 4;
    private const int RemoveBlackBarsViewportSafetyPixels = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public int ReservedX;
        public int ReservedY;
        public int MaxSizeX;
        public int MaxSizeY;
        public int MaxPositionX;
        public int MaxPositionY;
        public int MinTrackX;
        public int MinTrackY;
        public int MaxTrackX;
        public int MaxTrackY;
    }

    /// <summary>
    /// 去除黑边菜单：只调整当前窗口尺寸一次，不建立后续同步。
    /// </summary>
    private void OnRemoveBlackBarsMenuClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel
            || _isFullscreen
            || !viewModel.IsRdpConnected
            || !RdpHost.LoginComplete)
        {
            return;
        }

        if (WindowState != WindowState.Normal)
        {
            if (_removeBlackBarsScheduled)
            {
                return;
            }

            _removeBlackBarsScheduled = true;
            WindowState = WindowState.Normal;
            _ = Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    _removeBlackBarsScheduled = false;
                    ApplyRemoveBlackBars(viewModel);
                }),
                DispatcherPriority.Loaded);
            return;
        }

        ApplyRemoveBlackBars(viewModel);
    }

    /// <summary>
    /// MCP native 截图会像“去除黑边”一样临时放大窗口；桌面大于屏幕时
    /// 同样需要放宽 WM_GETMINMAXINFO 的最大跟踪尺寸。
    /// </summary>
    internal void SetNativeCaptureOversizeAllowed(bool allowed) =>
        _nativeCaptureOversizeAllowed = allowed;

    private void ApplyRemoveBlackBars(MainWindowViewModel viewModel)
    {
        var generation = ++_removeBlackBarsGeneration;
        _allowOversizeWindowForFit = false;
        if (_isFullscreen
            || WindowState != WindowState.Normal
            || !viewModel.IsRdpConnected
            || !RdpHost.LoginComplete
            || RdpViewport.ActualWidth <= 0
            || RdpViewport.ActualHeight <= 0
            || ActualWidth <= 0
            || ActualHeight <= 0)
        {
            return;
        }

        var desktopSize = RdpHost.ReadReportedDesktopSize()
                          ?? _childSessionService.RenderedDesktopSize;
        var result = viewModel.IsAdaptive
            ? WindowFitCalculator.CalculateAdaptive(
                RdpViewport.AspectRatio,
                ActualWidth,
                ActualHeight,
                RdpViewport.ActualWidth,
                RdpViewport.ActualHeight,
                MinWidth,
                MinHeight,
                MaxWidth,
                MaxHeight)
            : WindowFitCalculator.CalculateOneToOne(
                desktopSize,
                VisualTreeHelper.GetDpi(this),
                ActualWidth,
                ActualHeight,
                RdpViewport.ActualWidth,
                RdpViewport.ActualHeight,
                MinWidth,
                MinHeight,
                MaxWidth,
                MaxHeight);

        if (result.Changed)
        {
            AppLog.Info(
                $"去除黑边：模式={(viewModel.IsAdaptive ? "自适应" : "1:1")}，"
                + $"窗口 {ActualWidth:0.#}×{ActualHeight:0.#} -> "
                + $"{result.Width:0.#}×{result.Height:0.#}，变化轴={result.ChangedAxis}。");
        }

        if (viewModel.IsAdaptive)
        {
            if (result.Changed)
            {
                Width = result.Width;
                Height = result.Height;
            }

            return;
        }

        // 1:1 下先按公式调整，布局完成后用实际物理像素复验并按差额补齐。
        // 任意 DPI 下 WPF 外框/边距取整都可能让一次计算的结果差 1~2px。
        // 远端桌面大于屏幕时允许窗口超出屏幕，避免被系统最大尺寸 clamp。
        _allowOversizeWindowForFit = true;
        if (result.Changed)
        {
            Width = result.Width;
            Height = result.Height;
        }

        ScheduleRemoveBlackBarsFitCheck(viewModel, desktopSize, generation, 0);
    }

    private void ScheduleRemoveBlackBarsFitCheck(
        MainWindowViewModel viewModel,
        DrawingSize desktopSize,
        int generation,
        int attempt)
    {
        _ = Dispatcher.BeginInvoke(
            new Action(() => VerifyRemoveBlackBarsFit(viewModel, desktopSize, generation, attempt)),
            DispatcherPriority.Loaded);
    }

    private void VerifyRemoveBlackBarsFit(
        MainWindowViewModel viewModel,
        DrawingSize desktopSize,
        int generation,
        int attempt)
    {
        if (generation != _removeBlackBarsGeneration)
        {
            return;
        }

        if (_isFullscreen
            || !IsLoaded
            || viewModel.IsAdaptive
            || !viewModel.IsRdpConnected
            || !RdpHost.LoginComplete)
        {
            _allowOversizeWindowForFit = false;
            return;
        }

        var currentDesktop = RdpHost.ReadReportedDesktopSize()
                             ?? _childSessionService.RenderedDesktopSize;
        if (currentDesktop != desktopSize)
        {
            _allowOversizeWindowForFit = false;
            return;
        }

        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        var margin = RdpViewport.Margin;
        var viewportWidthDip = Math.Max(0, DesktopArea.ActualWidth - margin.Left - margin.Right);
        var viewportHeightDip = Math.Max(0, DesktopArea.ActualHeight - margin.Top - margin.Bottom);
        var viewportWidthPx = (int)Math.Floor(viewportWidthDip * dpi.DpiScaleX + 1e-6);
        var viewportHeightPx = (int)Math.Floor(viewportHeightDip * dpi.DpiScaleY + 1e-6);
        var desiredWidthPx = desktopSize.Width + RemoveBlackBarsViewportSafetyPixels;
        var desiredHeightPx = desktopSize.Height + RemoveBlackBarsViewportSafetyPixels;
        var shortfallWidth = Math.Max(0, desiredWidthPx - viewportWidthPx);
        var shortfallHeight = Math.Max(0, desiredHeightPx - viewportHeightPx);

        if (shortfallWidth == 0 && shortfallHeight == 0)
        {
            _allowOversizeWindowForFit = false;
            AppLog.Info(
                $"去除黑边完成：视口 {viewportWidthPx}×{viewportHeightPx}px，"
                + $"桌面 {desktopSize.Width}×{desktopSize.Height}px。");
            return;
        }

        if (attempt >= MaxRemoveBlackBarsFitAttempts)
        {
            _allowOversizeWindowForFit = false;
            AppLog.Warn(
                $"去除黑边未能补足视口：当前视口 {viewportWidthPx}×{viewportHeightPx}px，"
                + $"需要至少 {desiredWidthPx}×{desiredHeightPx}px。");
            return;
        }

        var growWidth = shortfallWidth > 0
            ? (shortfallWidth + 0.5d) / dpi.DpiScaleX
            : 0;
        var growHeight = shortfallHeight > 0
            ? (shortfallHeight + 0.5d) / dpi.DpiScaleY
            : 0;
        AppLog.Info(
            $"去除黑边校正：视口 {viewportWidthPx}×{viewportHeightPx}px，"
            + $"目标至少 {desiredWidthPx}×{desiredHeightPx}px，"
            + $"窗口增加 {growWidth:0.##}×{growHeight:0.##}。");
        Width += growWidth;
        Height += growHeight;
        ScheduleRemoveBlackBarsFitCheck(viewModel, desktopSize, generation, attempt + 1);
    }

    /// <summary>
    /// 「诊断与修复」菜单项被点击。
    ///
    /// 按住 Shift 时打开「全部检查项」视图（含当前没触发的条目），
    /// 用于核对文案。这是隐藏入口，所以菜单项的提示语里写了——不写没人会发现。
    /// </summary>
    private void OnOpenDiagnosticsMenuClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var showAll = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        viewModel.ShowDiagnostics(showAll);
    }

    /// <summary>
    /// 在不可见状态下完成一次窗口加载，让 MCP、热键和消息钩子完成初始化。
    /// 用于开机自启的托盘静默启动；完成后窗口保持隐藏，不占任务栏。
    /// </summary>
    internal async Task PrepareHiddenAsync()
    {
        if (IsLoaded)
        {
            return;
        }

        var loadedCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHiddenLoaded(object? sender, RoutedEventArgs e)
        {
            Loaded -= OnHiddenLoaded;
            // OnWindowLoaded（构造函数中先订阅）已在同一个 Loaded 事件里执行完。
            // 再等一次 Loaded 优先级，让布局和宿主控件完成首次加载后立即隐藏。
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                try
                {
                    Hide();
                }
                finally
                {
                    ShowInTaskbar = true;
                    ShowActivated = true;
                    Opacity = 1;
                    loadedCompletion.TrySetResult();
                }
            }));
        }

        Loaded += OnHiddenLoaded;
        try
        {
            ShowInTaskbar = false;
            ShowActivated = false;
            Opacity = 0;
            Show();
        }
        catch
        {
            Loaded -= OnHiddenLoaded;
            ShowInTaskbar = true;
            ShowActivated = true;
            Opacity = 1;
            throw;
        }

        await loadedCompletion.Task;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        // 只需要句柄，重复触发（窗口重新显示）时重复调用也无副作用：
        // 内部会先注销再按当前设置重新注册。
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.AttachWindow(this);
        }

        // 监听 WM_DISPLAYCHANGE：全屏时用户改了分辨率或换了显示器，
        // 窗口要重新贴合新尺寸，缩放模式也要重新判定。
        if (_windowSource is null)
        {
            _windowHandle = new WindowInteropHelper(this).Handle;
            _windowSource = HwndSource.FromHwnd(_windowHandle);
            _windowSource?.AddHook(OnWindowMessage);
        }

        // 登录/重连期间主动发现凭据框并拉到前台；不依赖全屏。
        StartCredentialDialogWatch();
    }

    /// <summary>
    /// 用户点最大化按钮（或双击标题栏、Win+Up）时进入全屏，而不是普通最大化。
    ///
    /// 普通最大化只铺满「工作区」，任务栏还在；全屏要铺满整个显示器。
    /// </summary>
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            _wasMinimized = true;
        }
        else if (WindowState == WindowState.Normal && _wasMinimized)
        {
            _wasMinimized = false;
            ReopenPopupsAfterRestore();
            // 最小化期间跳过的自动分辨率请求在这里补发。
            QueueDisplayResize();
        }

        if (_isFullscreen)
        {
            // 全屏期间只关心最小化/还原。
            // 最小化时必须收起浮层：Popup 是独立窗口且 StaysOpen=True，
            // 不管它的话会一直飘在桌面上，看着像程序没关干净。
            if (WindowState == WindowState.Minimized)
            {
                AppLog.Info("全屏窗口被最小化（视角切换挂后台的收尾）。");
                HideFullscreenBar();
            }
            else if (WindowState == WindowState.Normal)
            {
                AppLog.Info("全屏窗口从最小化还原。");
                ShowFullscreenBar();
                QueueDisplayResize();
            }

            return;
        }

        if (_suppressStateChange || WindowState != WindowState.Maximized)
        {
            return;
        }

        // 先退回普通状态，再按全屏方式重新摆放；否则会和系统最大化的布局打架。
        _suppressStateChange = true;
        try
        {
            WindowState = WindowState.Normal;
        }
        finally
        {
            _suppressStateChange = false;
        }

        EnterFullscreen();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        // 轮询线程恢复置顶前会看这个标记：窗口失焦后绝不能再被顶上去盖住别的程序。
        lock (_credentialDialogWatchGate)
        {
            _windowIsActive = false;
        }

        if (!_isFullscreen)
        {
            return;
        }

        // 全屏期间窗口失焦（切到别的程序、弹出凭据框等）时临时放下置顶：
        // 置顶窗口会盖住「Windows 安全中心」凭据框这类非置顶窗口，
        // 即使它抢到了前台焦点也露不出来。放下置顶后，非置顶的前台窗口就能显示。
        // 用 SetCurrentValue 而不是直接赋值，避免清掉 XAML 里的 OneWay 绑定。
        SetCurrentValue(TopmostProperty, false);

        if (!_barPinned)
        {
            HideFullscreenBar();
        }
    }

    /// <summary>
    /// 焦点回到全屏窗口时恢复置顶，重新盖住任务栏。
    /// 只在全屏期间生效：窗口模式下的置顶完全由 ViewModel 的 IsTopmost 绑定驱动。
    /// </summary>
    private void OnWindowActivated(object? sender, EventArgs e)
    {
        lock (_credentialDialogWatchGate)
        {
            _windowIsActive = true;
        }

        if (!_isFullscreen)
        {
            return;
        }

        SetCurrentValue(TopmostProperty, true);

        // 凭据框场景里，置顶是用 Win32 直接放下的（当时 UI 线程被模态弹窗卡住，
        // WPF 的 Topmost 属性没变过，SetCurrentValue(true) 是 no-op）。
        // 焦点回到全屏窗时再显式把 WS_EX_TOPMOST 加回去，确保一定盖住任务栏。
        RestoreTopmostAfterCredentialDialog();
    }

    /// <summary>
    /// 窗口隐藏时又被通知打开：先收掉，等窗口回来再按有效期补开。
    /// </summary>
    private void OnNotificationPopupOpened(object? sender, EventArgs e)
    {
        if (IsVisible)
        {
            return;
        }

        _notificationReopenPending = true;
        NotificationPopup.IsOpen = false;
    }

    private void OnWindowVisibilityChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            // 隐藏时把轮询停了，回来要接上：全屏下工具栏只能靠光标轮询唤出。
            if (_isFullscreen)
            {
                StartCursorWatch();
            }

            ReopenPopupsAfterRestore();
            // 隐藏期间跳过的自动分辨率请求在这里补发。
            QueueDisplayResize();
            return;
        }

        // 窗口被隐藏（切视角时挂后台）：Popup 是独立 HWND，不会跟着宿主一起隐藏。
        // 一个 pin 住的工具栏会孤零零留在屏幕上，而光标轮询还会按隐藏窗口的原坐标
        // 把它重新唤出来。这里一并收掉，等窗口回来时由 ReopenPopupsAfterRestore 重开。
        FullscreenBarPopup.IsOpen = false;
        StopCursorWatch();

        // 通知条也要收掉，否则它作为独立 HWND 会留在屏幕上。但「有通知」这件事要记住：
        // 它的 IsOpen 是两向绑定，一关就把状态清掉了，窗口回来时只能靠这个标记补开
        // （到期与否由视图模型的定时器判断）。
        if (NotificationPopup.IsOpen)
        {
            _notificationReopenPending = true;
        }

        NotificationPopup.IsOpen = false;
    }

    /// <summary>
    /// 进入全屏。
    /// </summary>
    internal void EnterFullscreen()
    {
        if (_isFullscreen)
        {
            return;
        }

        _stateBeforeFullscreen = WindowState;
        _boundsBeforeFullscreen = new Rect(Left, Top, ActualWidth, ActualHeight);
        _styleBeforeFullscreen = WindowStyle;
        _resizeBeforeFullscreen = ResizeMode;
        _cornerPreferenceBeforeFullscreen = WindowCornerPreference;
        _backdropTypeBeforeFullscreen = WindowBackdropType;
        _backgroundBeforeFullscreen = Background;
        _borderThicknessBeforeFullscreen = BorderThickness;
        _borderBrushBeforeFullscreen = BorderBrush;
        _minWidthBeforeFullscreen = MinWidth;
        _maxWidthBeforeFullscreen = MaxWidth;
        _minHeightBeforeFullscreen = MinHeight;
        _maxHeightBeforeFullscreen = MaxHeight;
        _smartSizingBeforeFullscreen = _settings.Current.Session.SmartSizing;

        // 必须在修改 WindowStyle/ResizeMode 之前保存原生样式：
        // WPF 会随托管属性同步改写 WS_CAPTION/WS_THICKFRAME，之后再读就晚了。
        var nativeHandle = new WindowInteropHelper(this).Handle;
        if (nativeHandle != IntPtr.Zero && !_nativeStyleSaved)
        {
            _nativeStyleBeforeFullscreen = WindowNativeMethods.GetWindowStyle(nativeHandle);
            _nativeStyleSaved = true;
        }

        _isFullscreen = true;
        IsFullscreen = true;
        UpdateViewportContentLimit();

        _suppressStateChange = true;
        try
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;

            // 任务栏是 topmost 的，普通窗口压不住它，全屏期间必须临时置顶。
            // 用 SetCurrentValue 而不是直接赋值：直接赋值会清掉 XAML 的 OneWay 绑定。
            SetCurrentValue(TopmostProperty, true);
        }
        finally
        {
            _suppressStateChange = false;
        }

        // FluentWindow 默认的 WindowChrome worker 会参与非客户区命中测试，
        // 即使把 ResizeBorderThickness 设 0，边缘仍可能显示缩放光标。
        // 全屏期间换成一个零边框 WindowChrome，退出时再还原。
        _windowChromeBeforeFullscreen = WindowChrome.GetWindowChrome(this);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            NonClientFrameEdges = NonClientFrameEdges.None,
            UseAeroCaptionButtons = false
        });

        // 重新挂 hook，让它排在 WindowChrome/其他内部 hook 之后，
        // 避免我们返回 HTCLIENT 后被后面的 hook 覆盖。
        if (_windowSource is not null)
        {
            _windowSource.RemoveHook(OnWindowMessage);
            _windowSource.AddHook(OnWindowMessage);
        }

        ApplyFullscreenNativeFrame();

        // 全屏必须是一整块不透明黑。FluentWindow 默认挂着会在全屏露馅的东西：
        // ① DWM 圆角（WindowCornerPreference=Round）→ 四个角是圆的；
        // ② 背景材质会让窗口背景变透明 → 边缘 1px 能看到背后的窗口；
        // ③ 窗口背景在浅色主题下是白的 → 缩放取整留 1px 缝时会露白边。
        // 三者都压掉，退出时再逐项还原。
        WindowCornerPreference = WindowCornerPreference.DoNotRound;
        WindowBackdropType = WindowBackdropType.None;
        Background = Brushes.Black;

        // WPF-UI 的 ClientAreaBorder 在 Windows 10 / Server 2022 上会把
        // 窗口 BorderBrush 改成 #3A3A3A、BorderThickness 改成 1，全屏时
        // 四边就会露出一圈灰线（225% DPI 下是 2px）。这里临时清掉。
        BorderThickness = new Thickness(0);
        BorderBrush = Brushes.Transparent;
        if (PresentationSource.FromVisual(this) is HwndSource { CompositionTarget: HwndTarget target })
        {
            target.BackgroundColor = Colors.Black;
        }

        // 标题栏让位给画面。
        WindowTitleBar.Visibility = Visibility.Collapsed;
        TitleRow.Height = new GridLength(0);

        // 去掉视口的 3px 边距。
        //
        // 那 3px 是给窗口边缘拖拽留的命中区（样式里只在 Maximized 时才归零），
        // 而全屏时窗口状态是 Normal，样式给的仍是 3,0,3,3——
        // 于是画面比屏幕窄 6px、矮 3px。此时就算分辨率完全一致，
        // 自适应缩放也会做一次非整数重采样（例如 2560 → 2554），画面必然发虚。
        // 全屏下没有边框可拖，这个边距只会帮倒忙。
        RdpViewport.ClearValue(FrameworkElement.MarginProperty);
        RdpViewport.Margin = new Thickness(0);

        // 全屏的 1:1/黑边由既有 margin 逻辑控制，视口先退回铺满模式，
        // 避免两层同时做 letterbox。
        RdpViewport.SetCurrentValue(DesktopViewport.KeepAspectRatioProperty, false);
        RdpViewport.ForceNoAspectRatio = true;
        RdpFormsHost.ClearValue(FrameworkElement.MarginProperty);
        RdpFormsHost.Margin = new Thickness(0);

        // 通知条贴在画面顶端（正常模式下在标题栏下方）。
        NotificationPopup.VerticalOffset = FullscreenNotificationOffset;

        ApplyFullscreenBounds();
        if (_settings.Current.Session.AutomaticDesktopSize)
        {
            RequestAutomaticDesktopSize();
        }

        UpdatePinButtons();
        ShowFullscreenBar();
        StartCursorWatch();
    }

    /// <summary>
    /// 全屏时去掉原生非客户区缩放边框。WPF 或 WindowChrome 可能在某些
    /// 状态变化后把样式加回来，所以布局完成后还要再调用一次。
    /// </summary>
    private void ApplyFullscreenNativeFrame()
    {
        if (!_isFullscreen)
        {
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var nativeStyle = WindowNativeMethods.GetWindowStyle(handle)
            & ~(WindowNativeMethods.WsCaption
                | WindowNativeMethods.WsThickFrame
                | WindowNativeMethods.WsBorder);
        WindowNativeMethods.SetWindowStyle(handle, nativeStyle);
        WindowNativeMethods.SetDwmBorderColor(
            handle,
            WindowNativeMethods.DwmColorNone);
        WindowNativeMethods.ApplyWindowFrame(handle);

        // 主题切换时 WPF-UI 可能重新写回 1px 边框，这里再压一次。
        if (BorderThickness != default)
        {
            BorderThickness = default;
        }

        if (!Equals(BorderBrush, Brushes.Transparent))
        {
            BorderBrush = Brushes.Transparent;
        }
    }

    /// <summary>
    /// 退出全屏，恢复原来的窗口状态。
    /// </summary>
    internal void ExitFullscreen()
    {
        if (!_isFullscreen)
        {
            return;
        }

        _isFullscreen = false;
        UpdateViewportContentLimit();
        StopCursorWatch();
        HideFullscreenBar();

        NotificationPopup.VerticalOffset = NormalNotificationOffset;

        _suppressStateChange = true;
        try
        {
            WindowStyle = _styleBeforeFullscreen;
            ResizeMode = _resizeBeforeFullscreen;
            WindowChrome.SetWindowChrome(this, _windowChromeBeforeFullscreen);
            _windowChromeBeforeFullscreen = null;

            var restoreHandle = new WindowInteropHelper(this).Handle;
            if (restoreHandle != IntPtr.Zero)
            {
                if (_nativeStyleSaved)
                {
                    var borderMask = WindowNativeMethods.WsCaption
                                     | WindowNativeMethods.WsThickFrame
                                     | WindowNativeMethods.WsBorder;
                    var currentStyle = WindowNativeMethods.GetWindowStyle(restoreHandle);
                    WindowNativeMethods.SetWindowStyle(
                        restoreHandle,
                        (currentStyle & ~borderMask)
                        | (_nativeStyleBeforeFullscreen & borderMask));
                }

                WindowNativeMethods.SetDwmBorderColor(
                    restoreHandle,
                    WindowNativeMethods.DwmColorDefault);
                WindowNativeMethods.ApplyWindowFrame(restoreHandle);
                _nativeStyleSaved = false;
            }
            else
            {
                _nativeStyleSaved = false;
            }

            // 还原 DWM 圆角与背景材质，并恢复窗口自己的背景。
            WindowCornerPreference = _cornerPreferenceBeforeFullscreen;
            WindowBackdropType = _backdropTypeBeforeFullscreen;
            Background = _backgroundBeforeFullscreen;
            BorderThickness = _borderThicknessBeforeFullscreen;
            BorderBrush = _borderBrushBeforeFullscreen;

            WindowTitleBar.Visibility = Visibility.Visible;
            TitleRow.Height = GridLength.Auto;

            // 还原视口的 3px 命中区，并恢复窗口模式的等比 letterbox：
            // 只在开启自适应缩放时生效；1:1 时不缩放，避免把内容缩到窗口里。
            RdpViewport.ClearValue(FrameworkElement.MarginProperty);
            RdpViewport.ForceNoAspectRatio = false;
            var keepAspectRatio = DataContext is MainWindowViewModel viewModel
                ? viewModel.IsAdaptive
                : _settings.Current.Session.SmartSizing;
            RdpViewport.SetCurrentValue(
                DesktopViewport.KeepAspectRatioProperty,
                keepAspectRatio);
            RdpFormsHost.ClearValue(FrameworkElement.MarginProperty);

            SetCurrentValue(TopmostProperty, _settings.Current.Session.Topmost);
            _windowTopmost = _settings.Current.Session.Topmost;

            // 先还掉尺寸锁，再恢复边界：否则下面的 Width/Height 会被全屏锁掉的 min/max 夹住。
            MinWidth = _minWidthBeforeFullscreen;
            MaxWidth = _maxWidthBeforeFullscreen;
            MinHeight = _minHeightBeforeFullscreen;
            MaxHeight = _maxHeightBeforeFullscreen;

            WindowState = WindowState.Normal;
            Left = _boundsBeforeFullscreen.Left;
            Top = _boundsBeforeFullscreen.Top;
            Width = _boundsBeforeFullscreen.Width;
            Height = _boundsBeforeFullscreen.Height;

            if (_stateBeforeFullscreen == WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        finally
        {
            _suppressStateChange = false;
        }

        _childSessionService.SetSmartSizing(_smartSizingBeforeFullscreen, persist: false);
        IsFullscreen = false;
    }

    /// <summary>
    /// 把窗口贴合到当前显示器，并按最新屏幕尺寸决定缩放模式。
    ///
    /// 进入全屏、以及显示器分辨率变化时都会调用，所以不能依赖进入时的缓存值。
    /// </summary>
    private void ApplyFullscreenBounds()
    {
        // 这里也会被排队的回调调用（OnDesktopSizeChanged 用 Background 优先级排队），
        // 排队期间用户可能已经退出全屏：那时再摆尺寸、锁 min==max 会把窗口模式也锁死。
        if (!_isFullscreen)
        {
            return;
        }

        if (!WindowNativeMethods.TryGetMonitorRect(new WindowInteropHelper(this).Handle, out var monitor))
        {
            return;
        }

        var monitorWidth = monitor.Right - monitor.Left;
        var monitorHeight = monitor.Bottom - monitor.Top;
        var dpi = VisualTreeHelper.GetDpi(this);

        // 先定缩放模式，再改窗口尺寸：控件是在尺寸变化时按 SmartSizing 重排的，
        // 反过来做的话，这次 resize 用的还是上一档设置，画面要等下一次尺寸变化才跟上。
        // 此时控件客户区还是窗口模式的旧值，先用显示器尺寸判断。
        UpdateFullscreenScaling(
            monitorWidth,
            monitorHeight,
            notifyResolutionMismatch: true,
            useMeasuredClient: false);

        Left = monitor.Left / dpi.DpiScaleX;
        Top = monitor.Top / dpi.DpiScaleY;

        // 显示器分辨率/DPI 变化时这里会被再次调用（WM_DISPLAYCHANGE）。进全屏时锁死的
        // min==max 会先于 Width/Height 生效，把新尺寸夹在旧值上，窗口就贴不上新显示器。
        // 所以每次都要先释放再改尺寸，改完再按新尺寸锁死。
        MinWidth = _minWidthBeforeFullscreen;
        MaxWidth = _maxWidthBeforeFullscreen;
        MinHeight = _minHeightBeforeFullscreen;
        MaxHeight = _maxHeightBeforeFullscreen;

        Width = monitorWidth / dpi.DpiScaleX;
        Height = monitorHeight / dpi.DpiScaleY;

        // 尺寸锁死是兜底：WindowBackdropType=None 会让 WindowChrome 按 NoResize 重算
        // （缩放命中区归零），这里 min==max 再确保任何路径都缩不动，
        // 避免把「全屏」拖成别的尺寸却还停在 IsFullscreen 状态。
        MinWidth = MaxWidth = Width;
        MinHeight = MaxHeight = Height;

        // 窗口尺寸改完后重新用真实客户区判定一次：
        // 之前用的是窗口模式的旧客户区，不能拿它决定全屏缩放/黑边。
        var handle = new WindowInteropHelper(this).Handle;
        _ = Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (!_isFullscreen) return;
                if (!WindowNativeMethods.TryGetMonitorRect(handle, out var monitor))
                {
                    return;
                }

                var currentMonitorWidth = monitor.Right - monitor.Left;
                var currentMonitorHeight = monitor.Bottom - monitor.Top;
                ApplyFullscreenNativeFrame();
                UpdateFullscreenScaling(
                    currentMonitorWidth,
                    currentMonitorHeight,
                    notifyResolutionMismatch: false,
                    useMeasuredClient: true);

                var c = RdpHost.ClientSize;
                AppLog.Info($"全屏客户区：{c.Width}×{c.Height}，"
                    + $"显示器 {currentMonitorWidth}×{currentMonitorHeight}。");

                if (_settings.Current.Session.AutomaticDesktopSize)
                {
                    RequestAutomaticDesktopSize();
                }
            }),
            DispatcherPriority.Render);
    }

    /// <summary>
    /// 重建 RDP 控件后重新应用当前全屏缩放规则。
    ///
    /// AttachRdpHost 会按持久设置恢复 SmartSizing，而全屏时这里可能被临时改成别的值；
    /// 不重算的话，重建后会退回 1:1，画面显示不全。
    /// </summary>
    internal void ReapplyFullscreenScaling()
    {
        if (!_isFullscreen)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(ReapplyFullscreenScaling);
            return;
        }

        if (!WindowNativeMethods.TryGetMonitorRect(new WindowInteropHelper(this).Handle, out var monitor))
        {
            return;
        }

        UpdateFullscreenScaling(
            monitor.Right - monitor.Left,
            monitor.Bottom - monitor.Top,
            notifyResolutionMismatch: false);
    }

    /// <summary>
    /// 全屏时决定缩放模式与黑边，三条规则按顺序判定：
    ///
    /// 1. 屏幕正好等于分身分辨率 → 1:1 铺满；
    /// 2. 屏幕长宽都 ≥ 分身分辨率，且用户关掉了「自适应缩放」→ 1:1 居中，四周黑边；
    /// 3. 其余 → 自适应等比缩放，始终留黑边，不拉伸。
    ///
    /// 自动分辨率下直接读 RDP 当前实际尺寸，避免缓存过期把「分身大于屏幕」
    /// 误判成 1:1 而出现右侧/底部滚动条。
    ///
    /// 都只改运行时行为，不写设置，退出全屏时还原用户原本的选择。
    /// 这里用传进来的显示器尺寸算，不读窗口的 Width/Height——调用方是先定缩放再改窗口尺寸的。
    /// </summary>
    private void UpdateFullscreenScaling(
        int monitorWidth,
        int monitorHeight,
        bool notifyResolutionMismatch = true,
        bool useMeasuredClient = true)
    {
        if (monitorWidth <= 0 || monitorHeight <= 0)
        {
            return;
        }

        var session = _settings.Current.Session;
        var desktopSize = RdpHost.ReadReportedDesktopSize()
            ?? (session.AutomaticDesktopSize
                ? _childSessionService.RenderedDesktopSize
                : new DrawingSize(session.DesktopWidth, session.DesktopHeight));
        var desktopWidth = desktopSize.Width;
        var desktopHeight = desktopSize.Height;
        var client = RdpHost.ClientSize;
        var dpi = VisualTreeHelper.GetDpi(this);
        var areaWidth = monitorWidth / dpi.DpiScaleX;
        var areaHeight = monitorHeight / dpi.DpiScaleY;
        // 刚进全屏时控件还没重新布局，ClientSize 仍是窗口模式的大小；
        // 这时先用显示器尺寸判断，布局完成后再用真实客户区复核。
        var fitWidth = useMeasuredClient && client.Width > 0 ? client.Width : monitorWidth;
        var fitHeight = useMeasuredClient && client.Height > 0 ? client.Height : monitorHeight;
        var desktopFitsTarget = desktopWidth <= fitWidth && desktopHeight <= fitHeight;
        // 全屏可用区域取视口尺寸，而不是已经扩展过的控件尺寸：
        // 1:1 裁剪会给控件加负边距，控件 ClientSize 会变大，不能拿它反过来判断
        // “已经铺满”而把裁剪撤销。
        var availableWidth = useMeasuredClient && RdpViewport.ActualWidth > 0
            ? (int)Math.Round(RdpViewport.ActualWidth * dpi.DpiScaleX)
            : fitWidth;
        var availableHeight = useMeasuredClient && RdpViewport.ActualHeight > 0
            ? (int)Math.Round(RdpViewport.ActualHeight * dpi.DpiScaleY)
            : fitHeight;
        var hostWidth = RdpFormsHost.ActualWidth > 0
            ? (int)Math.Round(RdpFormsHost.ActualWidth * dpi.DpiScaleX)
            : availableWidth;
        var hostHeight = RdpFormsHost.ActualHeight > 0
            ? (int)Math.Round(RdpFormsHost.ActualHeight * dpi.DpiScaleY)
            : availableHeight;
        var effectiveClientWidth = useMeasuredClient && client.Width > 0
            ? ComputeEffectiveFullscreenClientPixels(availableWidth, hostWidth, client.Width)
            : fitWidth;
        var effectiveClientHeight = useMeasuredClient && client.Height > 0
            ? ComputeEffectiveFullscreenClientPixels(availableHeight, hostHeight, client.Height)
            : fitHeight;
        AppLog.Info(
            $"全屏缩放：monitor={monitorWidth}×{monitorHeight}，"
            + $"client={client.Width}×{client.Height}，"
            + $"desktop={desktopWidth}×{desktopHeight}，"
            + $"smartSetting={session.SmartSizing}，"
            + $"视口保持宽高比={RdpViewport.KeepAspectRatio}。");

        // 自动分辨率还停留在旧尺寸时，直接按 1:1 居中/裁剪，不启用 SmartSizing：
        // 旧桌面和新显示器比例可能不同，缩放会让画面在切换瞬间被拉伸。
        // 比较的是实际请求/确认的归一化目标（含偶数宽度和限幅），不能拿原始
        // monitorWidth 比较——否则奇数宽度显示器会永远差 1px，卡在等待分支。
        if (session.AutomaticDesktopSize)
        {
            var mainDesktop = session.UsesMainDesktopAutomaticSize
                ? _childSessionService.DesktopSize
                : (DrawingSize?)null;
            var expected = ResolveFullscreenAutomaticTarget(
                session.UsesMainDesktopAutomaticSize,
                monitorWidth,
                monitorHeight,
                dpi,
                mainDesktop);
            if (desktopWidth != expected.Width || desktopHeight != expected.Height)
            {
                _childSessionService.SetSmartSizing(false, persist: false);
                RdpFormsHost.Margin = ComputeFullscreenOneToOneMargin(
                    desktopWidth,
                    desktopHeight,
                    effectiveClientWidth,
                    effectiveClientHeight,
                    dpi);
                AppLog.Info(
                    $"全屏缩放选择：自动分辨率等待切换 → 1:1 居中/裁剪，不缩放"
                    + $"（当前 {desktopWidth}×{desktopHeight}，目标 {expected.Width}×{expected.Height}）。");
                return;
            }
        }

        // 规则 1：分辨率与客户区都完全一致，1:1 铺满。
        if (desktopWidth == monitorWidth
            && desktopHeight == monitorHeight
            && effectiveClientWidth == desktopWidth
            && effectiveClientHeight == desktopHeight)
        {
            _childSessionService.SetSmartSizing(false, persist: false);
            RdpFormsHost.Margin = new Thickness(0);
            AppLog.Info("全屏缩放选择：完全一致 → 1:1。");
            return;
        }

        // 桌面和显示器分辨率相同，但 RDP 控件客户区可能因边框/DPI 取整少几像素。
        // 只把 8px 内的差异当作取整误差；更大的差异通常是布局过渡，交给下面的
        // 自适应/1:1 规则处理，避免裁掉一大块画面。
        var cropWidth = desktopWidth - effectiveClientWidth;
        var cropHeight = desktopHeight - effectiveClientHeight;
        var isRoundingCrop = useMeasuredClient && client.Width > 0 && client.Height > 0
            && cropWidth >= 0 && cropHeight >= 0
            && (cropWidth > 0 || cropHeight > 0)
            && cropWidth <= 8 && cropHeight <= 8;
        if (desktopWidth == monitorWidth && desktopHeight == monitorHeight
            && isRoundingCrop)
        {
            _childSessionService.SetSmartSizing(false, persist: false);
            ApplyFullscreenOneToOneCrop(
                desktopWidth,
                desktopHeight,
                effectiveClientWidth,
                effectiveClientHeight);
            AppLog.Info(
                $"全屏缩放选择：桌面={desktopWidth}×{desktopHeight}，"
                + $"可用={availableWidth}×{availableHeight}，"
                + $"有效客户区={effectiveClientWidth}×{effectiveClientHeight} → 1:1 裁剪。");
            return;
        }

        // 规则 2：实际客户区能完整容纳桌面，且用户没有要求自适应 → 1:1 原样居中。
        // 不能只看显示器尺寸：客户区少 1px 时 1:1 会让控件出现滚动条。
        if (desktopFitsTarget && !session.SmartSizing)
        {
            _childSessionService.SetSmartSizing(false, persist: false);
            RdpFormsHost.Margin = ComputeFullscreenOneToOneMargin(
                desktopWidth,
                desktopHeight,
                effectiveClientWidth,
                effectiveClientHeight,
                dpi);
            AppLog.Info("全屏缩放选择：屏幕覆盖且自适应关闭 → 1:1 居中。");
            return;
        }

        // 规则 3：自适应缩放。只做等比缩放，始终按桌面比例居中留边，不拉伸。
        _childSessionService.SetSmartSizing(true, persist: false);
        AppLog.Info(desktopFitsTarget
            ? "全屏缩放选择：自适应缩放。"
            : "全屏缩放选择：桌面超出客户区 → 等比缩放留黑边。");
        ApplyLetterbox(areaWidth, areaHeight, (double)desktopWidth / desktopHeight);

        // 只有真的退到自适应缩放时才提示模糊——这是唯一会让人察觉画面变差的场景。
        // 提示走 Popup（独立窗口），所以画在外层桌面、浮在分身画面之上，不会被 RDP 画面盖住。
        // 重建控件后的重算不再重复弹提示。
        if (notifyResolutionMismatch)
        {
            NotifyResolutionMismatch();
        }
    }

    /// <summary>
    /// 全屏 1:1：可用区域大于桌面时居中留黑边；可用区域小于桌面时把控件
    /// 向右/下撑出，由窗口裁掉。不缩放，也不会出现 ActiveX 滚动条。
    /// </summary>
    private void ApplyFullscreenOneToOneCrop(
        int desktopWidth,
        int desktopHeight,
        int clientWidth,
        int clientHeight)
    {
        RdpFormsHost.Margin = ComputeFullscreenOneToOneMargin(
            desktopWidth,
            desktopHeight,
            clientWidth,
            clientHeight,
            VisualTreeHelper.GetDpi(this));
    }

    /// <summary>
    /// 计算控件在“未加裁剪负边距”时的有效客户区（物理像素）。
    /// host 与 control 的差值是控件非客户区边框；可用区域减去边框就是
    /// 未扩展时控件真正的客户区。这样裁剪后再次计算仍得到同一个值，不会抖动。
    /// </summary>
    internal static int ComputeEffectiveFullscreenClientPixels(
        int availablePixels,
        int hostPixels,
        int controlPixels)
    {
        var chrome = Math.Max(0, hostPixels - controlPixels);
        return Math.Max(0, availablePixels - chrome);
    }

    /// <summary>
    /// 计算 1:1 布局的边距（DIP）。可用区域更大时两侧/上下平分黑边；
    /// 更小时右侧/下边使用负边距扩展控件，由窗口裁剪。
    /// </summary>
    internal static Thickness ComputeFullscreenOneToOneMargin(
        int desktopWidth,
        int desktopHeight,
        int availableWidth,
        int availableHeight,
        DpiScale dpi)
    {
        if (desktopWidth <= 0
            || desktopHeight <= 0
            || availableWidth <= 0
            || availableHeight <= 0
            || dpi.DpiScaleX <= 0
            || dpi.DpiScaleY <= 0)
        {
            return new Thickness(0);
        }

        var (left, right) = ComputeAxisMargin(desktopWidth, availableWidth, dpi.DpiScaleX);
        var (top, bottom) = ComputeAxisMargin(desktopHeight, availableHeight, dpi.DpiScaleY);
        return new Thickness(left, top, right, bottom);
    }

    internal static DrawingSize ResolveFullscreenAutomaticTarget(
        bool usesMainDesktopAutomaticSize,
        int monitorWidth,
        int monitorHeight,
        DpiScale dpi,
        DrawingSize? mainDesktopSize = null)
    {
        if (usesMainDesktopAutomaticSize)
        {
            var main = mainDesktopSize is { Width: > 0, Height: > 0 } size
                ? size
                : new DrawingSize(monitorWidth, monitorHeight);
            return RdpDisplaySettings.FromClientPixels(
                main.Width,
                main.Height,
                dpi.DpiScaleX).DesktopSize;
        }

        var widthDip = dpi.DpiScaleX > 0 ? monitorWidth / dpi.DpiScaleX : monitorWidth;
        var heightDip = dpi.DpiScaleY > 0 ? monitorHeight / dpi.DpiScaleY : monitorHeight;
        return RdpDisplaySettings.FromViewport(widthDip, heightDip, dpi.DpiScaleX).DesktopSize;
    }

    private static (double Start, double End) ComputeAxisMargin(
        int desktop,
        int available,
        double scale)
    {
        // 多留 1 物理像素：WindowsFormsHost 把 DIP 乘 DPI 后向下取整，
        // 按桌面原尺寸设 margin 可能刚好少 1px，触发 ActiveX 原生滚动条。
        const int roundSafetyPixels = 1;
        var targetContent = desktop + roundSafetyPixels;
        var delta = available - targetContent;
        if (delta >= 0)
        {
            var inset = delta / 2d / scale;
            return (inset, inset);
        }

        // 桌面比可用区域大（或只差取整余量）：只裁右侧/下边，避免滚动条。
        return (0, delta / scale);
    }

    /// <summary>
    /// 按目标比例居中留边，保证画面只做等比缩放，不拉伸。
    /// </summary>
    private void ApplyLetterbox(double areaWidth, double areaHeight, double targetRatio)
    {
        if (areaWidth <= 0
            || areaHeight <= 0
            || !double.IsFinite(targetRatio)
            || targetRatio <= 0)
        {
            RdpFormsHost.Margin = new Thickness(0);
            return;
        }

        var areaRatio = areaWidth / areaHeight;
        if (Math.Abs(areaRatio - targetRatio) < 0.001)
        {
            RdpFormsHost.Margin = new Thickness(0);
            return;
        }

        if (areaRatio > targetRatio)
        {
            // 显示器比目标比例宽：左右留黑边。
            var contentWidth = areaHeight * targetRatio;
            var sideInset = (areaWidth - contentWidth) / 2;
            RdpFormsHost.Margin = new Thickness(sideInset, 0, sideInset, 0);
        }
        else
        {
            // 显示器比目标比例高：上下留黑边。
            var contentHeight = areaWidth / targetRatio;
            var verticalInset = (areaHeight - contentHeight) / 2;
            RdpFormsHost.Margin = new Thickness(0, verticalInset, 0, verticalInset);
        }
    }

    private IntPtr OnWindowMessage(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        const int WmSetCursor = 0x0020;
        const int WmGetMinMaxInfo = 0x0024;
        const int WmDisplayChange = 0x007E;
        const int WmExitSizeMove = 0x0232;
        const int WmNcCalcSize = 0x0083;
        const int WmNcHitTest = 0x0084;
        const int HtClient = 1;

        if (message == WmGetMinMaxInfo
            && (_allowOversizeWindowForFit || _nativeCaptureOversizeAllowed)
            && !_isFullscreen
            && lParam != IntPtr.Zero)
        {
            // 1:1 去除黑边需要窗口在物理像素上容纳远端桌面；桌面大于屏幕时
            // 允许窗口超出屏幕，避免被系统默认 MaxTrackSize 夹回屏幕内。
            var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            const int OversizeLimit = 32767;
            info.MaxTrackX = Math.Max(info.MaxTrackX, OversizeLimit);
            info.MaxTrackY = Math.Max(info.MaxTrackY, OversizeLimit);
            Marshal.StructureToPtr(info, lParam, false);
        }

        if (_isFullscreen)
        {
            // 非客户区命中/WindowChrome worker 可能仍会设置缩放光标；
            // 全屏下直接把系统光标压回标准箭头。
            if (message == WmSetCursor)
            {
                WindowNativeMethods.SetArrowCursor();
                handled = true;
                return new IntPtr(1);
            }

            // 全屏客户区直接等于窗口矩形，去掉任何非客户区。
            if (message == WmNcCalcSize && wParam != IntPtr.Zero)
            {
                handled = true;
                return IntPtr.Zero;
            }

            // 全屏下所有边缘都按客户区处理：即使系统仍保留 1px 非客户区，
            // 也不会出现缩放光标或无效拖拽。
            if (message == WmNcHitTest)
            {
                handled = true;
                return new IntPtr(HtClient);
            }
        }

        if (message == WmDisplayChange)
        {
            // 等系统把新的显示信息落定再重新贴合：在消息处理里立刻读
            // monitor rect，拿到的可能还是旧的尺寸。
            _ = Dispatcher.BeginInvoke(
                new Action(OnDisplaySettingsChanged),
                DispatcherPriority.Background);
        }

        // 拖动/缩放结束时校正一次位置：用户把窗口推到屏幕顶部以外时，标题栏会被挡住、
        // 窗口再也抓不回来。放在 EXITSIZEMOVE 而不是 MOVE，避免和拖动过程抢位置。
        if (message == WmExitSizeMove && !_isFullscreen)
        {
            EnsureTitleBarVisible();
            // 自动（全屏）跟随窗口所在显示器；普通窗口移到另一台显示器后
            // 尺寸可能没变，不会触发放大/缩小回调，需要显式重新提交。
            if (_settings.Current.Session.AutomaticDesktopSize
                && _settings.Current.Session.UsesMainDesktopAutomaticSize)
            {
                RequestAutomaticDesktopSize();
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 把窗口顶边压回所在显示器工作区的顶部，保证标题栏始终露得出来。
    ///
    /// 只处理「上边缘跑出屏幕」这一种：左右超出时系统会留一部分可见，用户还能拖回来；
    /// 上边缘一旦越过工作区顶部，标题栏整条看不见，只能靠任务栏或 Alt+Space 找回来。
    /// </summary>
    private void EnsureTitleBarVisible()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var screen = System.Windows.Forms.Screen.FromHandle(handle);
        var dpi = VisualTreeHelper.GetDpi(this);
        var workAreaTop = screen.WorkingArea.Top / (dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1);

        if (Top < workAreaTop)
        {
            Top = workAreaTop;
        }
    }

    private void OnDisplaySettingsChanged()
    {
        if (!IsLoaded)
        {
            return;
        }

        // 全屏需要按新的显示器尺寸重新摆放；普通窗口的自动（全屏）
        // 也需要重新提交当前显示器分辨率。
        if (_isFullscreen)
        {
            ApplyFullscreenBounds();
        }

        if (_settings.Current.Session.AutomaticDesktopSize
            && (_isFullscreen || _settings.Current.Session.UsesMainDesktopAutomaticSize))
        {
            RequestAutomaticDesktopSize();
        }
    }

    /// <summary>
    /// 分身分辨率被修改（菜单里的「桌面分辨率」）。
    /// 全屏下要立刻重新判断该用 1:1 还是自适应，否则画面会停在旧的缩放方式上。
    /// </summary>
    private void OnDesktopSizeChanged(object? sender, EventArgs e)
    {
        UpdateViewportContentLimit();
        if (!_isFullscreen)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(
            new Action(ApplyFullscreenBounds),
            DispatcherPriority.Background);
    }

    private void OnFullscreenMinimizeClicked(object sender, RoutedEventArgs e)
    {
        // 先收浮层再最小化：Popup 不随窗口最小化一起隐藏。
        HideFullscreenBar();
        WindowState = WindowState.Minimized;
    }

    /// <summary>
    /// 全屏工具栏里的「切换窗口」：和非全屏标题栏那个按钮走同一个命令。
    ///
    /// 全屏时标题栏不可见，没有别的地方能切窗口；这里不额外加逻辑，
    /// 只是把同一个入口搬到浮层上。
    /// </summary>
    private void OnFullscreenSwitchWindowClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.SwitchWindowCommand.Execute(null);
        }
    }

    private void OnFullscreenRestoreClicked(object sender, RoutedEventArgs e)
    {
        ExitFullscreen();
    }

    private void OnFullscreenCloseClicked(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnFullscreenTogglePinClicked(object sender, RoutedEventArgs e)
    {
        _barPinned = !_barPinned;
        _settings.Current.Window.FullscreenBarPinned = _barPinned;
        _settings.SaveSoon();

        UpdatePinButtons();

        if (_barPinned)
        {
            _barAutoHideTimer?.Stop();
            ShowFullscreenBar(keepOpen: true);
        }
        else
        {
            // 取消固定后按普通规则处理：再显示几秒，然后自动收起。
            ShowFullscreenBar();
        }
    }

    private void UpdatePinButtons()
    {
        FullscreenPinOnButton.Visibility = _barPinned ? Visibility.Collapsed : Visibility.Visible;
        FullscreenPinOffButton.Visibility = _barPinned ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 通知是否还没过期。窗口隐藏期间它可能已经到时，那就别再翻出来了。
    /// </summary>
    private bool IsNotificationStillActive()
    {
        return DataContext is MainWindowViewModel viewModel && viewModel.IsNotificationActive;
    }

    /// <summary>
    /// 窗口从最小化还原后，把还开着的 Popup 关掉重开。
    ///
    /// Popup 在 WPF 里是独立 HWND，按 PlacementTarget 计算一次坐标后就不再跟随宿主。
    /// 视角切换的收尾会把窗口最小化（挂后台），此时「正在切换视角」的通知条
    /// 可能已经打开——它记下的是最小化窗口在屏幕外（约 -32000）的位置，
    /// 窗口还原后它不会自己回来，用户看到的就是「切回时没有任何提示」。
    /// 同理，全屏工具栏在最小化期间被收起/打开的坐标也会失效，
    /// 表现成「鼠标移到顶部也唤不出按钮」。关掉再在布局完成后重开即可重新定位。
    /// </summary>
    private void ReopenPopupsAfterRestore()
    {
        if (!NotificationPopup.IsOpen && !FullscreenBarPopup.IsOpen && !_isFullscreen
            && !_notificationReopenPending)
        {
            // 什么都没开着，也没有全屏工具栏要恢复：不用折腾。
            return;
        }

        var notificationWasOpen = NotificationPopup.IsOpen || _notificationReopenPending;
        var barWasOpen = FullscreenBarPopup.IsOpen;

        NotificationPopup.IsOpen = false;
        FullscreenBarPopup.IsOpen = false;

        AppLog.Info(
            $"窗口还原：通知条原状态={notificationWasOpen}，全屏工具栏原状态={barWasOpen}，重新定位。");

        _ = Dispatcher.BeginInvoke(
            new Action(() =>
            {
                // 排队期间窗口可能又被隐藏（切视角时很常见）：这时候重开会把 Popup
                // 留在屏幕外或盖在隐藏窗口上。记下待重开状态，等下次可见时补。
                if (!IsVisible)
                {
                    // 用 |=：期间可能又有新通知打开、又被隐藏置位了，
                    // 直接赋值会把它清掉，恢复窗口时那条就没了。
                    _notificationReopenPending |= notificationWasOpen;
                    return;
                }

                _notificationReopenPending = false;

                if (barWasOpen || _isFullscreen)
                {
                    ShowFullscreenBar();
                }

                if (notificationWasOpen && IsNotificationStillActive())
                {
                    NotificationPopup.IsOpen = true;
                }
            }),
            DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 显示顶栏。固定状态下不会自动收起。
    /// </summary>
    private void ShowFullscreenBar(bool keepOpen = false)
    {
        if (!_isFullscreen)
        {
            return;
        }

        // 只在「关→开」的边沿记日志：光标停留在顶部热区时这里每 180ms 都会进来，
        // 不加边沿判断日志会被刷爆。
        if (!FullscreenBarPopup.IsOpen)
        {
            AppLog.Info($"全屏工具栏显示（固定={_barPinned}，来源：{(keepOpen ? "手动" : "自动/热区")}）。");
        }

        FullscreenBarPopup.IsOpen = true;

        // 水平居中由 XAML 负责：Popup 宽度绑定 RootGrid.ActualWidth，Border 在弹出窗里居中。
        // 不再用窗口 ActualWidth 手算 HorizontalOffset——改分辨率/DPI 后那个值可能还是旧的，
        // 工具栏会停在按旧宽度算出的位置（甚至 0）。这里只固定距顶端的位置。
        FullscreenBarPopup.VerticalOffset = FullscreenBarTopOffset;

        _barAutoHideTimer ??= new DispatcherTimer(DispatcherPriority.Background);
        _barAutoHideTimer.Stop();

        if (_barPinned || keepOpen)
        {
            return;
        }

        _barAutoHideTimer.Interval = TimeSpan.FromSeconds(FullscreenBarAutoHideSeconds);
        _barAutoHideTimer.Tick -= OnBarAutoHideTick;
        _barAutoHideTimer.Tick += OnBarAutoHideTick;
        _barAutoHideTimer.Start();
    }

    private void OnBarAutoHideTick(object? sender, EventArgs e)
    {
        _barAutoHideTimer?.Stop();

        if (!_barPinned)
        {
            HideFullscreenBar();
        }
    }

    private void HideFullscreenBar()
    {
        _barAutoHideTimer?.Stop();
        if (FullscreenBarPopup.IsOpen)
        {
            AppLog.Info("全屏工具栏收起。");
        }

        FullscreenBarPopup.IsOpen = false;
    }

    /// <summary>
    /// 监听鼠标是否移到屏幕顶端。
    ///
    /// 不能用 WPF 的 MouseMove：全屏时整个画面被 WindowsFormsHost 盖住，
    /// 鼠标消息进不到 WPF 这一层。只能轮询光标位置。
    /// </summary>
    private void StartCursorWatch()
    {
        _cursorWatchTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };

        _cursorWatchTimer.Tick -= OnCursorWatchTick;
        _cursorWatchTimer.Tick += OnCursorWatchTick;
        _cursorWatchTimer.Start();
    }

    private void StopCursorWatch()
    {
        _cursorWatchTimer?.Stop();
    }

    /// <summary>
    /// 登录/重连期间启动后台轮询，主动发现「Windows 安全中心」凭据框。
    ///
    /// 不能用 DispatcherTimer：凭据框是模态的，UI 线程会卡在它的消息循环里，
    /// DispatcherTimer 跟着停摆（这正是「启动过程中工具栏唤不出」的原因）。
    /// System.Threading.Timer 跑在线程池上，不依赖 UI 线程泵消息。
    /// </summary>
    private void StartCredentialDialogWatch()
    {
        _windowHandle = new WindowInteropHelper(this).Handle;

        lock (_credentialDialogWatchGate)
        {
            if (!_credentialDialogWatchEnabled)
            {
                _revealedCredentialDialog = IntPtr.Zero;
                _lastCredentialRevealTick = 0;
                _topmostSuppressedForCredential = false;
                _windowIsActive = IsActive;
            }

            _credentialDialogWatchEnabled = true;
        }

        if (_credentialDialogWatchTimer is null)
        {
            _credentialDialogWatchTimer = new System.Threading.Timer(
                OnCredentialDialogWatchTick,
                null,
                CredentialDialogPollMilliseconds,
                CredentialDialogPollMilliseconds);
        }
        else
        {
            _credentialDialogWatchTimer.Change(
                CredentialDialogPollMilliseconds,
                CredentialDialogPollMilliseconds);
        }
    }

    /// <summary>
    /// 停止凭据框轮询，并把可能还挂着「放下置顶」的状态收干净。
    /// </summary>
    private void StopCredentialDialogWatch()
    {
        _credentialDialogWatchTimer?.Change(Timeout.Infinite, Timeout.Infinite);

        lock (_credentialDialogWatchGate)
        {
            _credentialDialogWatchEnabled = false;
            _revealedCredentialDialog = IntPtr.Zero;
            _lastCredentialRevealTick = 0;
        }

        RestoreTopmostAfterCredentialDialog();
    }

    /// <summary>
    /// 凭据框轮询回调（线程池线程）。只做 Win32 调用与字段读写，
    /// 不碰任何 WPF 对象——WPF 对象只认创建它的 UI 线程。
    /// </summary>
    private void OnCredentialDialogWatchTick(object? state)
    {
        try
        {
            IntPtr handle;
            lock (_credentialDialogWatchGate)
            {
                if (!_credentialDialogWatchEnabled)
                {
                    return;
                }

                handle = _windowHandle;
            }

            if (handle == IntPtr.Zero || !WindowNativeMethods.IsWindow(handle))
            {
                return;
            }

            if (!_childSessionService.IsLoginInProgress)
            {
                // 登录已经完成：不再拉前台，只收尾可能放下的置顶。
                MaybeRestoreCredentialTopmost();
                return;
            }

            if (!ChildSessionNativeMethods.IsVisibleWindow(handle)
                || ChildSessionNativeMethods.IsMinimized(handle))
            {
                return;
            }

            var dialog = AutoLoginService.FindCredentialDialog();
            if (dialog != IntPtr.Zero)
            {
                // 凭据框出现时主窗口会失焦，不能只看 _windowIsActive。
                // 前台是主窗口/凭据框，或窗口本来就是全屏/置顶时，才允许拉前台；
                // 前台是别的程序时不抢焦点。
                var foreground = ChildSessionNativeMethods.GetForegroundWindow();
                var eligible = _isFullscreen
                               || _windowIsActive
                               || _windowTopmost
                               || foreground == handle
                               || foreground == dialog;
                if (!eligible)
                {
                    return;
                }

                var now = Environment.TickCount64;
                lock (_credentialDialogWatchGate)
                {
                    if (!_credentialDialogWatchEnabled)
                    {
                        return;
                    }

                    // 凭据框已经在前台时通常不必再置前；但如果主窗口仍是
                    // 置顶状态，它仍可能盖住这个非置顶的凭据框，此时必须
                    // 继续走一次降置顶，不能因为焦点已在凭据框就提前返回。
                    var needsLower = (_isFullscreen || _windowTopmost)
                                     && !_topmostSuppressedForCredential;
                    if (foreground == dialog && !needsLower)
                    {
                        _revealedCredentialDialog = dialog;
                        return;
                    }

                    // 同一个句柄允许重新拉，但加冷却，避免 400ms 轮询反复
                    // SetForegroundWindow 和用户抢焦点。
                    if (dialog == _revealedCredentialDialog
                        && now - _lastCredentialRevealTick
                        < CredentialDialogRevealCooldownMilliseconds)
                    {
                        return;
                    }

                    _revealedCredentialDialog = dialog;
                    _lastCredentialRevealTick = now;
                }

                RevealCredentialDialog(handle, dialog);
                return;
            }

            // 凭据框已经消失（用户提交/取消了），尝试恢复置顶。
            MaybeRestoreCredentialTopmost();
        }
        catch (Exception exception)
        {
            // 轮询跑在后台线程上，任何异常都不能把进程带崩。这一轮没拉到，
            // 下一轮还会再试。
            AppLog.Warn("凭据框前台轮询失败，跳过本轮。", exception);
        }
    }

    private void MaybeRestoreCredentialTopmost()
    {
        bool marshalRestore;
        int suppressionGeneration;
        lock (_credentialDialogWatchGate)
        {
            suppressionGeneration = _credentialSuppressionGeneration;
            // 全屏时窗口不在前台就不恢复，等 OnWindowActivated 再处理；
            // 普通窗口的置顶是用户保存的偏好，凭据框消失后即使焦点在
            // 别的程序，也应恢复原生置顶（但不要激活本窗口）。
            marshalRestore = _topmostSuppressedForCredential
                             && _credentialDialogWatchEnabled
                             && (_windowIsActive || !_isFullscreen);
            _revealedCredentialDialog = IntPtr.Zero;
            _lastCredentialRevealTick = 0;
        }

        if (marshalRestore)
        {
            // 恢复置顶必须回到 UI 线程做：在线程池里直接 SetWindowPos，用的是
            // 「查完状态就过期」的判断，UI 线程这期间可能又失焦/退全屏了。
            // 带上抑制代次：如果排队期间又出现了新的凭据框，旧恢复必须作废。
            _ = Dispatcher.BeginInvoke(new Action(
                () => RestoreTopmostAfterCredentialDialog(suppressionGeneration)));
        }
    }

    /// <summary>
    /// 把刚出现的凭据框拉到前台。只有主窗口本来就在置顶带（全屏或用户置顶）
    /// 时才先放下原生置顶；普通窗口不需要，也避免以后误把它恢复成置顶。
    /// </summary>
    private void RevealCredentialDialog(IntPtr handle, IntPtr dialog)
    {
        // 只有窗口本来就在置顶带（全屏或用户置顶）时才需要临时放下，
        // 否则普通窗口恢复置顶会把它错误地顶到别的程序上面。
        var suppressTopmost = _isFullscreen || _windowTopmost;

        // 先把「为凭据框放下置顶」的标记记下，再放下原生置顶：万一这期间退全屏/停轮询，
        // StopCredentialDialogWatch 的 RestoreTopmostAfterCredentialDialog 能看到标记、
        // 把原生置顶收回来，不会留成「标记还没记、置顶已经放下」的死态。
        lock (_credentialDialogWatchGate)
        {
            if (!_credentialDialogWatchEnabled)
            {
                _revealedCredentialDialog = IntPtr.Zero;
                return;
            }

            // 查找对话框可能耗时，这期间登录可能已经完成；登录结束后
            // 不能再把凭据框拉到前台。
            if (!_childSessionService.IsLoginInProgress)
            {
                _revealedCredentialDialog = IntPtr.Zero;
                return;
            }

            if (suppressTopmost)
            {
                // 每出现一次需要降置顶的凭据框就换代，已排队的旧恢复
                // 不能清掉新对话框的抑制标记。
                _credentialSuppressionGeneration++;
                _topmostSuppressedForCredential = true;
                // 记录标记和真正放下置顶必须在同一临界区：恢复逻辑也会
                // 拿这把锁，否则它可能先清标记恢复置顶，随后这里又把
                // 窗口降下去，最终没有标记触发再次恢复。
                // 这里在后台轮询线程上，且持有凭据框锁。同步 SetWindowPos
                // 会等待 UI 线程处理窗口消息，而 UI 线程失焦时又在等同一把锁，
                // 可能互相卡死；用异步投递保证锁内调用不阻塞。
                if (!WindowNativeMethods.SetWindowTopmost(handle, false, async: true))
                {
                    // 放下失败（窗口可能正在销毁）：回滚标记，下一轮再试。
                    _topmostSuppressedForCredential = false;
                    _revealedCredentialDialog = IntPtr.Zero;
                    return;
                }
            }
        }

        // 只有前台仍是主窗口或凭据框时才拉起焦点。用户已经切到别的程序时，
        // SW_RESTORE 也会激活窗口，不能把焦点从用户正在用的程序抢回来；
        // 此时只放下主窗口置顶，让凭据框不再被盖住即可。
        var foreground = ChildSessionNativeMethods.GetForegroundWindow();
        var canActivate = foreground == handle || foreground == dialog;
        if (!canActivate)
        {
            AppLog.Info(
                $"检测到凭据框（句柄 0x{dialog.ToInt64():X}），用户已切换到其他程序，"
                + (suppressTopmost ? "仅放下主窗口置顶。" : "不改变前台窗口。"));
            return;
        }

        // 顺序：先还原（防最小化）→ 提到本带顶部 → 抢前台焦点。
        // 我们进程此刻就是前台进程，SetForegroundWindow 通常能成功；
        // 即便被前台锁挡住，前两步已经让弹窗可见了。
        _ = WindowNativeMethods.ShowWindow(dialog, WindowNativeMethods.SwRestore);
        _ = WindowNativeMethods.BringWindowToTop(dialog);
        _ = WindowNativeMethods.SetForegroundWindow(dialog);

        AppLog.Info(
            $"检测到凭据框（句柄 0x{dialog.ToInt64():X}），已把它拉到前台"
            + (suppressTopmost ? "（临时放下主窗口置顶）。" : "。"));
    }

    /// <summary>
    /// 把「为凭据框放下置顶」的状态还原。只会在 UI 线程被调用：焦点回到全屏窗
    /// （<see cref="OnWindowActivated"/>）、退全屏收尾（<see cref="StopCredentialDialogWatch"/>）、
    /// 或凭据框消失后由轮询线程 <c>Dispatcher.BeginInvoke</c> 回来。
    /// 在这里统一重新检查「仍全屏 + 窗口是前台」，避免用过期判断改 Z 序。
    /// </summary>
    private void RestoreTopmostAfterCredentialDialog(int? suppressionGeneration = null)
    {
        lock (_credentialDialogWatchGate)
        {
            // 这个恢复是为更早的凭据框排队的；期间又出现了新对话框时，
            // 不能清掉新对话框的抑制标记。
            if (suppressionGeneration is { } expected
                && expected != _credentialSuppressionGeneration)
            {
                return;
            }

            // 排队期间可能又出现了新的凭据框；登录仍在进行且能找对话框时
            // 保留抑制，不能恢复置顶把它盖住。
            if (_childSessionService.IsLoginInProgress
                && AutoLoginService.FindCredentialDialog() != IntPtr.Zero)
            {
                return;
            }

            // 仍在全屏时，只有窗口是前台才恢复（否则会把本窗顶上去盖住别的程序）；
            // 退出全屏时（_isFullscreen 已置 false）必须按当前用户偏好决定是否恢复。
            var needsTopmost = _isFullscreen || _windowTopmost;
            var shouldRestore = _topmostSuppressedForCredential
                                && needsTopmost
                                && (_windowIsActive || !_isFullscreen);
            var clearSuppression = _topmostSuppressedForCredential && !needsTopmost;
            if (shouldRestore || clearSuppression)
            {
                _topmostSuppressedForCredential = false;
                _revealedCredentialDialog = IntPtr.Zero;
            }

            // 清标记和恢复原生置顶放在同一临界区，避免并发的
            // RevealCredentialDialog 在清标记之后又放下窗口。
            if (shouldRestore && _windowHandle != IntPtr.Zero)
            {
                WindowNativeMethods.SetWindowTopmost(_windowHandle, true);
            }
        }
    }

    private void OnCursorWatchTick(object? sender, EventArgs e)
    {
        if (!_isFullscreen)
        {
            return;
        }

        if (!WindowNativeMethods.TryGetCursorPosition(out var x, out var y))
        {
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (!WindowNativeMethods.TryGetWindowRect(handle, out var rect))
        {
            return;
        }

        var insideHorizontally = x >= rect.Left && x <= rect.Right;
        var nearTop = y >= rect.Top && y <= rect.Top + FullscreenBarHotZone * 3;

        if (!insideHorizontally || !nearTop)
        {
            return;
        }

        if (!FullscreenBarPopup.IsOpen)
        {
            ShowFullscreenBar();
        }
        else if (!_barPinned)
        {
            // 已经在热区里，重置自动收起计时，避免鼠标还没离开就收起来。
            ShowFullscreenBar();
        }
    }

    /// <summary>
    /// 全屏时如果分身分辨率和屏幕分辨率不一致，提示可能模糊。
    /// </summary>
    private void NotifyResolutionMismatch()
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (!WindowNativeMethods.TryGetMonitorRect(handle, out var monitor))
        {
            return;
        }

        viewModel.NotifyFullscreenResolution(monitor.Right - monitor.Left, monitor.Bottom - monitor.Top);
    }

    private async Task ConfirmAndLogoffAsync()    {
        _closeRequestInProgress = true;
        try
        {
            if (!_childSessionService.HasActiveChildSession())
            {
                ExitApplication();
                return;
            }

            var confirmed = await Dialogs.ConfirmAsync(
                Locale.Get("Main.ConfirmClose.Message"),
                Locale.Get("Main.ConfirmClose.Title"));
            if (!confirmed)
            {
                return;
            }

            if (DataContext is MainWindowViewModel viewModel)
            {
                await viewModel.LogoffAndHideAsync();
            }
            else
            {
                await _childSessionService.LogoffAndHideAsync();
            }

            ExitApplication();
        }
        finally
        {
            _closeRequestInProgress = false;
        }
    }

    /// <summary>
    /// 立即退出，不弹确认框。供托盘「退出」使用。
    ///
    /// 仍然会注销分身会话——不注销的话会话会残留在系统里，
    /// 下次启动还得先处理它。只是省掉了那一问。
    /// </summary>
    internal async Task ExitImmediatelyAsync()
    {
        AllowClose = true;

        try
        {
            await _childSessionService.LogoffAndHideAsync();
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or ObjectDisposedException)
        {
            AppLog.Warn("退出时注销分身会话失败，仍继续退出。", exception);
        }

        if (Application.Current is { } application)
        {
            application.Shutdown();
            return;
        }

        Close();
    }

    /// <summary>
    /// 结束进程。
    ///
    /// 这里必须是「退出」而不是「隐藏」：单实例互斥体还握在手上，
    /// 只隐藏窗口的话用户再次双击只会看到「已经在运行了」，
    /// 而任务栏里又没有这个窗口——只能靠托盘图标或再启动一次唤回。
    /// 点 X 的语义就是退出，不该把进程留在后台。
    /// </summary>
    private void ExitApplication()
    {
        // 放行 OnClosing 里的拦截，否则 Shutdown 关闭窗口时又会被当成用户点 X，再次弹确认框。
        AllowClose = true;

        if (Application.Current is { } application)
        {
            application.Shutdown();
            return;
        }

        Close();
    }

    /// <summary>
    /// 控制中心菜单打开时生成「启动程序」动态项。
    ///
    /// 4 个以内直接平铺在选择程序下面，超过 4 个收进子菜单；菜单项文字由
    /// <see cref="LaunchTargetItem.MenuHeader"/> 决定（管理员启动时带前缀）。
    /// </summary>
    private void OnControlCenterMenuOpened(object? sender, RoutedEventArgs e)
    {
        for (var index = ControlCenterMenu.Items.Count - 1; index >= 0; index--)
        {
            if (ControlCenterMenu.Items[index] is FrameworkElement { Tag: "launch-target" })
            {
                ControlCenterMenu.Items.RemoveAt(index);
            }
        }

        LaunchProgramsMenu.Items.Clear();
        if (DataContext is not MainWindowViewModel viewModel)
        {
            LaunchProgramsMenu.Visibility = Visibility.Collapsed;
            return;
        }

        var targets = viewModel.LaunchTargets;
        if (targets.Count == 0)
        {
            LaunchProgramsMenu.Visibility = Visibility.Collapsed;
            return;
        }

        if (targets.Count <= 4)
        {
            LaunchProgramsMenu.Visibility = Visibility.Collapsed;
            var insertAt = ControlCenterMenu.Items.IndexOf(SelectTargetMenuItem) + 1;
            foreach (var target in targets)
            {
                ControlCenterMenu.Items.Insert(insertAt++, CreateLaunchMenuItem(viewModel, target));
            }

            return;
        }

        LaunchProgramsMenu.Visibility = Visibility.Visible;
        foreach (var target in targets)
        {
            LaunchProgramsMenu.Items.Add(CreateLaunchMenuItem(viewModel, target));
        }
    }

    private static MenuItem CreateLaunchMenuItem(
        MainWindowViewModel viewModel,
        LaunchTargetItem target) =>
        new()
        {
            Header = target.MenuHeader,
            Tag = "launch-target",
            Command = viewModel.LaunchConfiguredTargetCommand,
            CommandParameter = target
        };
}

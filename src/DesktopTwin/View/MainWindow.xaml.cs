using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopTwin.Interop;
using DesktopTwin.Services;
using DesktopTwin.ViewModel;
using Wpf.Ui.Controls;
using DesktopTwin.Localization;

namespace DesktopTwin.View;

/// <summary>
/// 桌面分身主窗口：标题栏放控制入口，内容区承载 RDP 画面。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "WPF owns the window lifetime; OnClosed disposes the timer, view model and RDP host.")]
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
    private readonly RdpControlContainer _rdpContainer;
    private bool _closeRequestInProgress;

    private bool _isFullscreen;
    private bool _suppressStateChange;
    private bool _barPinned;
    private bool _wasMinimized;
    private WindowState _stateBeforeFullscreen = WindowState.Normal;
    private Rect _boundsBeforeFullscreen;
    private WindowStyle _styleBeforeFullscreen = WindowStyle.SingleBorderWindow;
    private ResizeMode _resizeBeforeFullscreen = ResizeMode.CanResize;
    private WindowCornerPreference _cornerPreferenceBeforeFullscreen;
    private WindowBackdropType _backdropTypeBeforeFullscreen;
    private Brush _backgroundBeforeFullscreen = Brushes.Black;
    private double _minWidthBeforeFullscreen;
    private double _maxWidthBeforeFullscreen;
    private double _minHeightBeforeFullscreen;
    private double _maxHeightBeforeFullscreen;
    private bool _smartSizingBeforeFullscreen;
    private DispatcherTimer? _barAutoHideTimer;
    private DispatcherTimer? _cursorWatchTimer;
    private DispatcherTimer? _displayResizeTimer;
    private bool _displayResizeFailureNotified;
    private DispatcherTimer? _displayConfirmationTimer;
    private System.Drawing.Size? _pendingDisplaySize;

    /// <summary>
    /// 有一条通知因为窗口隐藏没能重新打开，等可见时补上。
    /// 排队回调里窗口若正好被隐藏，这个状态不能丢，否则通知就没了。
    /// </summary>
    private bool _notificationReopenPending;
    private HwndSource? _windowSource;

    /// <summary>
    /// 承载 RDP ActiveX 的宿主控件。
    /// </summary>
    internal RdpActiveXHost RdpHost { get; } = new();
    internal RelativeInputController RelativeInput { get; }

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
        using (new PerformanceTrace("主窗口 XAML 加载"))
            InitializeComponent();
        using (new PerformanceTrace("RDP 宿主挂载"))
        {
            _rdpContainer = new RdpControlContainer(RdpHost);
            RdpFormsHost.Child = _rdpContainer;
        }
        _displayResizeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _displayResizeTimer.Tick += OnDisplayResizeTick;
        _displayConfirmationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = RdpDisplayRequestController.ConfirmationTimeout
        };
        _displayConfirmationTimer.Tick += OnDisplayConfirmationTick;
        DesktopArea.SizeChanged += OnDesktopAreaSizeChanged;
        RdpHost.LoginCompleted += OnDisplayLoginCompleted;
        RdpHost.ConnectionStateChanged += OnRdpConnectionStateChanged;
        RelativeInput = new RelativeInputController(this, settings, childSessionService);

        // Topmost 由 XAML 里的 OneWay 绑定驱动（MainWindow.xaml:20），
        // ViewModel 构造时已用设置里的值初始化 IsTopmost。
        // 这里绝不能再给 Topmost 赋值：对已有绑定的依赖属性调用 SetValue 会清掉绑定，
        // 置顶按钮从此失效（要保留绑定只能用 SetCurrentValue）。
        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));

        // 显示器与全屏监听需要窗口句柄，等 Loaded 后初始化。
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
        // （例如连接状态更新）都会把它重新打开，而它是独立 HWND，会孤零零浮在桌面上。
        NotificationPopup.Opened += OnNotificationPopupOpened;
    }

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
        using var timing = new PerformanceTrace("主窗口释放（事件订阅与 ActiveX）");
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.Dispose();
        }

        if (_windowSource is not null)
        {
            _windowSource.RemoveHook(OnWindowMessage);
            _windowSource = null;
        }

        _childSessionService.DesktopSizeChanged -= OnDesktopSizeChanged;
        _displayResizeTimer?.Stop();
        _displayConfirmationTimer?.Stop();
        DesktopArea.SizeChanged -= OnDesktopAreaSizeChanged;
        RdpHost.LoginCompleted -= OnDisplayLoginCompleted;
        RdpHost.ConnectionStateChanged -= OnRdpConnectionStateChanged;
        RelativeInput.Dispose();

        RdpFormsHost.Child = null;
        _rdpContainer.Dispose();
        base.OnClosed(e);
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

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        // 监听 WM_DISPLAYCHANGE：全屏时用户改了分辨率或换了显示器，
        // 窗口要重新贴合新尺寸，缩放模式也要重新判定。
        if (_windowSource is null)
        {
            var handle = new WindowInteropHelper(this).Handle;
            _windowSource = HwndSource.FromHwnd(handle);
            _windowSource?.AddHook(OnWindowMessage);
        }
        QueueDisplayResize();
    }

    /// <summary>窗口内容区转换为物理像素；窗口边框和标题栏不计入远端桌面。</summary>
    internal RdpDisplaySettings GetWindowDisplaySettings()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return RdpDisplaySettings.FromViewport(
            Math.Max(0, DesktopArea.ActualWidth - (_isFullscreen ? 0 : 6)),
            Math.Max(0, DesktopArea.ActualHeight - (_isFullscreen ? 0 : 3)), dpi.DpiScaleX);
    }

    private void OnDesktopAreaSizeChanged(object sender, SizeChangedEventArgs e) => QueueDisplayResize();

    private void OnDisplayLoginCompleted(object? sender, EventArgs e)
    {
        if (_isFullscreen && IsActive) SetCurrentValue(TopmostProperty, true);
        _displayResizeFailureNotified = false;
        QueueDisplayResize();
    }

    private void QueueDisplayResize()
    {
        RdpHost.DesktopScaleFactor = GetWindowDisplaySettings().ScaleFactor;
        if (_displayResizeTimer is null) return;
        _displayResizeTimer.Stop();
        if (_settings.Current.Session.AutomaticDesktopSize && IsVisible && WindowState != WindowState.Minimized)
            _displayResizeTimer.Start();
    }

    private void OnDisplayResizeTick(object? sender, EventArgs e)
    {
        _displayResizeTimer?.Stop();
        if (!_settings.Current.Session.AutomaticDesktopSize || !IsVisible || WindowState == WindowState.Minimized) return;
        RdpHost.SetSmartSizing(true);
        var settings = GetWindowDisplaySettings();
        if (!RdpHost.UpdateDesktopDisplay(settings))
        {
            NotifyDisplayResizeFailure();
            return;
        }
        if (RdpHost.ConnectedState != 1 || RdpHost.ReportedDesktopSize == settings.DesktopSize) return;
        _pendingDisplaySize = settings.DesktopSize;
        _displayConfirmationTimer?.Stop();
        _displayConfirmationTimer?.Start();
    }

    private void OnDisplayConfirmationTick(object? sender, EventArgs e)
    {
        _displayConfirmationTimer?.Stop();
        if (_settings.Current.Session.AutomaticDesktopSize && RdpHost.ConnectedState == 1
            && _pendingDisplaySize is { } size && RdpHost.ReportedDesktopSize != size)
            NotifyDisplayResizeFailure();
        _pendingDisplaySize = null;
    }

    private void NotifyDisplayResizeFailure()
    {
        if (_displayResizeFailureNotified) return;
        _displayResizeFailureNotified = true;
        if (DataContext is MainWindowViewModel viewModel) viewModel.NotifyAutomaticResolutionUnavailable();
    }

    /// <summary>
    /// 用户点最大化按钮（或双击标题栏、Win+Up）时进入全屏，而不是普通最大化。
    ///
    /// 普通最大化只铺满「工作区」，任务栏还在；全屏要铺满整个显示器。
    /// </summary>
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized) StopCursorWatch();
        else if (_isFullscreen && IsVisible) StartCursorWatch();
        if (WindowState == WindowState.Minimized)
        {
            _wasMinimized = true;
        }
        else if (WindowState == WindowState.Normal && _wasMinimized)
        {
            _wasMinimized = false;
            ReopenPopupsAfterRestore();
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
        if (!_isFullscreen)
        {
            return;
        }

        StopCursorWatch();
        SetCurrentValue(TopmostProperty, false);

        if (!_barPinned)
        {
            HideFullscreenBar();
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (!_isFullscreen)
        {
            return;
        }

        SetCurrentValue(TopmostProperty, RdpHost.LoginComplete);
        StartCursorWatch();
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
        _minWidthBeforeFullscreen = MinWidth;
        _maxWidthBeforeFullscreen = MaxWidth;
        _minHeightBeforeFullscreen = MinHeight;
        _maxHeightBeforeFullscreen = MaxHeight;
        _smartSizingBeforeFullscreen = _settings.Current.Session.SmartSizing;

        _isFullscreen = true;

        _suppressStateChange = true;
        try
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;

            SetCurrentValue(TopmostProperty, IsActive && RdpHost.LoginComplete);
        }
        finally
        {
            _suppressStateChange = false;
        }

        // 全屏必须是一整块不透明黑。FluentWindow 默认挂着会在全屏露馅的东西：
        // ① DWM 圆角（WindowCornerPreference=Round）→ 四个角是圆的；
        // ② 背景材质会让窗口背景变透明 → 边缘 1px 能看到背后的窗口；
        // ③ 窗口背景在浅色主题下是白的 → 缩放取整留 1px 缝时会露白边。
        // 三者都压掉，退出时再逐项还原。
        WindowCornerPreference = WindowCornerPreference.DoNotRound;
        WindowBackdropType = WindowBackdropType.None;
        Background = Brushes.Black;
        if (PresentationSource.FromVisual(this) is HwndSource { CompositionTarget: HwndTarget target })
        {
            target.BackgroundColor = Colors.Black;
        }

        // 标题栏让位给画面。
        WindowTitleBar.Visibility = Visibility.Collapsed;
        TitleRow.Height = new GridLength(0);

        // 全屏不需要窗口边缘的 3px 拖拽命中区，画面布局仍由 DesktopViewport 负责。
        //
        // 那 3px 是给窗口边缘拖拽留的命中区（样式里只在 Maximized 时才归零），
        // 而全屏时窗口状态是 Normal，样式给的仍是 3,0,3,3——
        // 于是画面比屏幕窄 6px、矮 3px。此时就算分辨率完全一致，
        // 自适应缩放也会做一次非整数重采样（例如 2560 → 2554），画面必然发虚。
        // 全屏下没有边框可拖，这个边距只会帮倒忙。
        RdpViewport.ClearValue(FrameworkElement.MarginProperty);
        RdpViewport.Margin = new Thickness(0);

        // 通知条贴在画面顶端（正常模式下在标题栏下方）。
        NotificationPopup.VerticalOffset = FullscreenNotificationOffset;

        ApplyFullscreenBounds();

        UpdatePinButtons();
        ShowFullscreenBar();
        StartCursorWatch();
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
        StopCursorWatch();
        HideFullscreenBar();

        NotificationPopup.VerticalOffset = NormalNotificationOffset;

        _suppressStateChange = true;
        try
        {
            WindowStyle = _styleBeforeFullscreen;
            ResizeMode = _resizeBeforeFullscreen;

            // 还原 DWM 圆角与背景材质，并恢复窗口自己的背景。
            WindowCornerPreference = _cornerPreferenceBeforeFullscreen;
            WindowBackdropType = _backdropTypeBeforeFullscreen;
            Background = _backgroundBeforeFullscreen;

            WindowTitleBar.Visibility = Visibility.Visible;
            TitleRow.Height = GridLength.Auto;

            // 还原样式里给 RDP 宿主留的 3px 命中区（全屏时被清成 0 了）。
            RdpViewport.ClearValue(FrameworkElement.MarginProperty);

            SetCurrentValue(TopmostProperty, _settings.Current.Session.Topmost);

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
        UpdateFullscreenScaling(monitorWidth, monitorHeight);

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
    }

    /// <summary>
    /// 全屏时决定缩放模式与黑边，三条规则按顺序判定：
    ///
    /// 1. 屏幕正好等于分身分辨率 → 1:1 铺满；
    /// 2. 屏幕长宽都 ≥ 分身分辨率，且用户关掉了「自适应缩放」→ 1:1 居中，四周黑边；
    /// 3. 其余（屏幕比分身小，或用户开着自适应）→ 等比自适应缩放。
    ///
    /// 都只改运行时行为，不写设置，退出全屏时还原用户原本的选择。
    /// 这里用传进来的显示器尺寸算，不读窗口的 Width/Height——调用方是先定缩放再改窗口尺寸的。
    /// </summary>
    private void UpdateFullscreenScaling(int monitorWidth, int monitorHeight)
    {
        if (monitorWidth <= 0 || monitorHeight <= 0)
        {
            return;
        }

        var session = _settings.Current.Session;
        if (session.AutomaticDesktopSize)
        {
            RdpHost.SetSmartSizing(true);
            RdpViewport.Margin = new Thickness(0);
            QueueDisplayResize();
            return;
        }
        var desktopWidth = session.DesktopWidth;
        var desktopHeight = session.DesktopHeight;

        // 规则 1：分辨率一致，1:1 铺满。
        if (desktopWidth == monitorWidth && desktopHeight == monitorHeight)
        {
            _childSessionService.SetSmartSizing(false, persist: false);
            RdpViewport.Margin = new Thickness(0);
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var areaWidth = monitorWidth / dpi.DpiScaleX;
        var areaHeight = monitorHeight / dpi.DpiScaleY;

        // 规则 2：屏幕足够大且用户选了 1:1，按原始像素居中、四周留黑边。
        var displayCoversDesktop = monitorWidth >= desktopWidth && monitorHeight >= desktopHeight;
        if (displayCoversDesktop && !session.SmartSizing)
        {
            _childSessionService.SetSmartSizing(false, persist: false);

            var contentWidth = desktopWidth / dpi.DpiScaleX;
            var contentHeight = desktopHeight / dpi.DpiScaleY;
            var insetX = Math.Max(0d, (areaWidth - contentWidth) / 2);
            var insetY = Math.Max(0d, (areaHeight - contentHeight) / 2);
            RdpViewport.Margin = new Thickness(insetX, insetY, insetX, insetY);
            return;
        }

        // 规则 3：DesktopViewport 与窗口模式共用等比布局。
        _childSessionService.SetSmartSizing(true, persist: false);
        RdpViewport.Margin = new Thickness(0);

        // 只有真的退到自适应缩放时才提示模糊——这是唯一会让人察觉画面变差的场景。
        // 提示走 Popup（独立窗口），所以画在外层桌面、浮在分身画面之上，不会被 RDP 画面盖住。
        NotifyResolutionMismatch();
    }

    private IntPtr OnWindowMessage(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        const int WmDisplayChange = 0x007E;

        if (message == WmDisplayChange && _isFullscreen)
        {
            // 等系统把新的显示信息落定再重新贴合：在消息处理里立刻读
            // monitor rect，拿到的可能还是旧的尺寸。
            _ = Dispatcher.BeginInvoke(
                new Action(OnDisplaySettingsChanged),
                DispatcherPriority.Background);
        }

        return IntPtr.Zero;
    }

    private void OnDisplaySettingsChanged()
    {
        if (!_isFullscreen || !IsLoaded)
        {
            return;
        }

        // 重新贴合新尺寸；缩放模式与模糊提示都在 UpdateFullscreenScaling 里一并处理。
        ApplyFullscreenBounds();
    }

    /// <summary>
    /// 分身分辨率被修改（菜单里的「桌面分辨率」）。
    /// 全屏下要立刻重新判断该用 1:1 还是自适应，否则画面会停在旧的缩放方式上。
    /// </summary>
    private void OnDesktopSizeChanged(object? sender, EventArgs e)
    {
        QueueDisplayResize();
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
        _settings.Update(s => s with { Window = s.Window with { FullscreenBarPinned = _barPinned } });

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

        // Popup 是独立窗口，位置要自己算：水平居中，距顶部 10。
        // 首次打开时 ActualWidth 可能还是 0，退回 DesiredSize；
        // 两个都拿不到就按固定宽度估——以前这里一旦取不到宽度就完全不定位，
        // 结果工具栏停在最小化时的陈旧坐标上，看着像「没显示」。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (FullscreenBarPopup.Child is FrameworkElement bar)
            {
                var barWidth = bar.ActualWidth > 0 ? bar.ActualWidth : bar.DesiredSize.Width;
                if (barWidth <= 0)
                {
                    barWidth = 300;
                }

                FullscreenBarPopup.HorizontalOffset = Math.Max(0, (ActualWidth - barWidth) / 2);
                FullscreenBarPopup.VerticalOffset = FullscreenBarTopOffset;
            }
        }), DispatcherPriority.Loaded);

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
        if (!IsVisible || !IsActive || WindowState == WindowState.Minimized) return;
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

    private void OnRdpConnectionStateChanged(object? sender, EventArgs e)
    {
        if (_isFullscreen && !RdpHost.LoginComplete) SetCurrentValue(TopmostProperty, false);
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

    private async Task ConfirmAndLogoffAsync()
    {
        _closeRequestInProgress = true;
        try
        {
            if (!_childSessionService.HasActiveChildSession())
            {
                await ExitApplicationAsync();
                return;
            }

            var confirmed = await Dialogs.ConfirmAsync(
                Locale.Get("Main.ConfirmClose.Message"),
                Locale.Get("Main.ConfirmClose.Title"));
            if (!confirmed)
            {
                return;
            }

            await ExitImmediatelyAsync();
        }
        catch (Exception error)
        {
            AppLog.Error("退出未完成，临时任务清理必须先完成。", error);
            await Dialogs.ErrorAsync(error.Message, Locale.Get("Main.Title"));
        }
        finally
        {
            _closeRequestInProgress = false;
        }
    }

    private bool _exitRequestInProgress;

    /// <summary>
    /// 立即退出，不弹确认框。供托盘「退出」使用。
    ///
    /// 仍然会注销分身会话——不注销的话会话会残留在系统里，
    /// 下次启动还得先处理它。只是省掉了那一问。
    /// </summary>
    internal async Task ExitImmediatelyAsync()
    {
        if (_exitRequestInProgress) return;
        _exitRequestInProgress = true;
        using var timing = new PerformanceTrace("退出（注销请求与启动任务清理至应用关闭）");
        try
        {
            if (DataContext is MainWindowViewModel viewModel)
                viewModel.IsSessionClosing = true;
            try { await _childSessionService.RequestLogoffForExitAsync(); }
            catch (Exception exception) when (exception is InvalidOperationException
                or System.ComponentModel.Win32Exception or ObjectDisposedException)
            {
                AppLog.Warn("退出时注销分身会话失败，仍尝试清理临时启动任务。", exception);
            }
            await ExitApplicationAsync();
        }
        catch (Exception error)
        {
            AppLog.Error("退出未完成，临时任务清理必须先完成。", error);
            await Dialogs.ErrorAsync(error.Message, Locale.Get("Main.Title"));
        }
        finally { _exitRequestInProgress = false; }
    }

    /// <summary>
    /// 结束进程。
    ///
    /// 这里必须是「退出」而不是「隐藏」：单实例互斥体还握在手上，
    /// 只隐藏窗口的话用户再次双击只会看到「已经在运行了」，
    /// 而任务栏里又没有这个窗口——只能靠托盘图标或再启动一次唤回。
    /// 点 X 的语义就是退出，不该把进程留在后台。
    /// </summary>
    private async Task ExitApplicationAsync()
    {
        await ChildSessionProcessLauncher.StopAsync();
        // 放行 OnClosing 里的拦截，否则 Shutdown 关闭窗口时又会被当成用户点 X，再次弹确认框。
        AllowClose = true;

        if (Application.Current is { } application)
        {
            application.Shutdown();
            return;
        }

        Close();
    }
}

using System;
using System.ComponentModel;
using System.Threading;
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

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "WPF owns the window lifetime; OnClosed disposes the timer, view model and RDP host.")]
public partial class MainWindow : FluentWindow
{
    private const double FullscreenBarAutoHideSeconds = 6;

    private const double FullscreenBarTopOffset = 10;

    private const double FullscreenBarHeight = 44;

    private const double FullscreenBarHotZone = 6;

    private const double NormalNotificationOffset = 32;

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

    private const int CredentialDialogPollMilliseconds = 400;

    private readonly object _credentialDialogWatchGate = new();
    private System.Threading.Timer? _credentialDialogWatchTimer;
    private IntPtr _windowHandle;
    private IntPtr _revealedCredentialDialog;
    private bool _topmostSuppressedForCredential;
    private bool _credentialDialogWatchEnabled;

    private bool _windowIsActive;

    private bool _notificationReopenPending;
    private HwndSource? _windowSource;

    internal RdpActiveXHost RdpHost { get; } = new();
    internal RelativeInputController RelativeInput { get; }

    internal bool AllowClose { get; set; }

    public MainWindow(ChildSessionService childSessionService, SettingsService settings)
        : this(childSessionService, settings, new MainWindowViewModel(childSessionService, settings))
    {
    }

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

        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));

        Loaded += OnWindowLoaded;

        StateChanged += OnWindowStateChanged;

        Deactivated += OnWindowDeactivated;

        Activated += OnWindowActivated;

        IsVisibleChanged += OnWindowVisibilityChanged;

        _childSessionService.DesktopSizeChanged += OnDesktopSizeChanged;

        NotificationPopup.Opened += OnNotificationPopupOpened;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (AllowClose || Dispatcher.HasShutdownStarted)
        {
            HideFullscreenBar();
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        base.OnClosing(e);

        if (_closeRequestInProgress)
        {
            return;
        }

        _ = ConfirmAndLogoffAsync();
    }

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

        StopCredentialDialogWatch();
        _credentialDialogWatchTimer?.Dispose();
        _credentialDialogWatchTimer = null;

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
        if (_windowSource is null)
        {
            _windowHandle = new WindowInteropHelper(this).Handle;
            _windowSource = HwndSource.FromHwnd(_windowHandle);
            _windowSource?.AddHook(OnWindowMessage);
        }
        QueueDisplayResize();
    }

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
        UpdateCredentialDialogWatch();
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

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateCredentialDialogWatch();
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
        lock (_credentialDialogWatchGate)
        {
            _windowIsActive = false;
        }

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
        lock (_credentialDialogWatchGate)
        {
            _windowIsActive = true;
        }

        if (!_isFullscreen)
        {
            return;
        }

        SetCurrentValue(TopmostProperty, true);
        StartCursorWatch();

        RestoreTopmostAfterCredentialDialog();
    }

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
        UpdateCredentialDialogWatch();
        if (IsVisible)
        {
            if (_isFullscreen)
            {
                StartCursorWatch();
            }

            ReopenPopupsAfterRestore();
            return;
        }

        FullscreenBarPopup.IsOpen = false;
        StopCursorWatch();

        if (NotificationPopup.IsOpen)
        {
            _notificationReopenPending = true;
        }

        NotificationPopup.IsOpen = false;
    }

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

            SetCurrentValue(TopmostProperty, true);
        }
        finally
        {
            _suppressStateChange = false;
        }

        WindowCornerPreference = WindowCornerPreference.DoNotRound;
        WindowBackdropType = WindowBackdropType.None;
        Background = Brushes.Black;
        if (PresentationSource.FromVisual(this) is HwndSource { CompositionTarget: HwndTarget target })
        {
            target.BackgroundColor = Colors.Black;
        }

        WindowTitleBar.Visibility = Visibility.Collapsed;
        TitleRow.Height = new GridLength(0);

        RdpViewport.ClearValue(FrameworkElement.MarginProperty);
        RdpViewport.Margin = new Thickness(0);

        NotificationPopup.VerticalOffset = FullscreenNotificationOffset;

        ApplyFullscreenBounds();

        UpdatePinButtons();
        ShowFullscreenBar();
        StartCursorWatch();
        UpdateCredentialDialogWatch();
    }

    internal void ExitFullscreen()
    {
        if (!_isFullscreen)
        {
            return;
        }

        _isFullscreen = false;
        StopCursorWatch();
        StopCredentialDialogWatch();
        HideFullscreenBar();

        NotificationPopup.VerticalOffset = NormalNotificationOffset;

        _suppressStateChange = true;
        try
        {
            WindowStyle = _styleBeforeFullscreen;
            ResizeMode = _resizeBeforeFullscreen;

            WindowCornerPreference = _cornerPreferenceBeforeFullscreen;
            WindowBackdropType = _backdropTypeBeforeFullscreen;
            Background = _backgroundBeforeFullscreen;

            WindowTitleBar.Visibility = Visibility.Visible;
            TitleRow.Height = GridLength.Auto;

            RdpViewport.ClearValue(FrameworkElement.MarginProperty);

            SetCurrentValue(TopmostProperty, _settings.Current.Session.Topmost);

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

    private void ApplyFullscreenBounds()
    {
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

        UpdateFullscreenScaling(monitorWidth, monitorHeight);

        Left = monitor.Left / dpi.DpiScaleX;
        Top = monitor.Top / dpi.DpiScaleY;

        MinWidth = _minWidthBeforeFullscreen;
        MaxWidth = _maxWidthBeforeFullscreen;
        MinHeight = _minHeightBeforeFullscreen;
        MaxHeight = _maxHeightBeforeFullscreen;

        Width = monitorWidth / dpi.DpiScaleX;
        Height = monitorHeight / dpi.DpiScaleY;

        MinWidth = MaxWidth = Width;
        MinHeight = MaxHeight = Height;
    }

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

        if (desktopWidth == monitorWidth && desktopHeight == monitorHeight)
        {
            _childSessionService.SetSmartSizing(false, persist: false);
            RdpViewport.Margin = new Thickness(0);
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var areaWidth = monitorWidth / dpi.DpiScaleX;
        var areaHeight = monitorHeight / dpi.DpiScaleY;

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

        _childSessionService.SetSmartSizing(true, persist: false);
        RdpViewport.Margin = new Thickness(0);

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

        ApplyFullscreenBounds();
    }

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
        HideFullscreenBar();
        WindowState = WindowState.Minimized;
    }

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
            ShowFullscreenBar();
        }
    }

    private void UpdatePinButtons()
    {
        FullscreenPinOnButton.Visibility = _barPinned ? Visibility.Collapsed : Visibility.Visible;
        FullscreenPinOffButton.Visibility = _barPinned ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool IsNotificationStillActive()
    {
        return DataContext is MainWindowViewModel viewModel && viewModel.IsNotificationActive;
    }

    private void ReopenPopupsAfterRestore()
    {
        if (!NotificationPopup.IsOpen && !FullscreenBarPopup.IsOpen && !_isFullscreen
            && !_notificationReopenPending)
        {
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
                if (!IsVisible)
                {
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

    private void ShowFullscreenBar(bool keepOpen = false)
    {
        if (!_isFullscreen)
        {
            return;
        }

        if (!FullscreenBarPopup.IsOpen)
        {
            AppLog.Info($"全屏工具栏显示（固定={_barPinned}，来源：{(keepOpen ? "手动" : "自动/热区")}）。");
        }

        FullscreenBarPopup.IsOpen = true;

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

    private void OnRdpConnectionStateChanged(object? sender, EventArgs e) => UpdateCredentialDialogWatch();

    private void UpdateCredentialDialogWatch()
    {
        if (_isFullscreen && IsVisible && WindowState != WindowState.Minimized
            && !RdpHost.LoginComplete && RdpHost.ConnectedState == 2)
            StartCredentialDialogWatch();
        else StopCredentialDialogWatch();
    }

    internal bool CredentialDialogWatchEnabled
    {
        get { lock (_credentialDialogWatchGate) return _credentialDialogWatchEnabled; }
    }

    private void StartCredentialDialogWatch()
    {
        _windowHandle = new WindowInteropHelper(this).Handle;

        lock (_credentialDialogWatchGate)
        {
            if (_credentialDialogWatchEnabled) return;
            _revealedCredentialDialog = IntPtr.Zero;
            _topmostSuppressedForCredential = false;
            _credentialDialogWatchEnabled = true;
            _windowIsActive = IsActive;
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

    private void StopCredentialDialogWatch()
    {
        _credentialDialogWatchTimer?.Change(Timeout.Infinite, Timeout.Infinite);

        lock (_credentialDialogWatchGate)
        {
            _credentialDialogWatchEnabled = false;
        }

        RestoreTopmostAfterCredentialDialog();
    }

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

            var dialog = AutoLoginService.FindCredentialDialog();
            if (dialog != IntPtr.Zero)
            {
                lock (_credentialDialogWatchGate)
                {
                    if (!_credentialDialogWatchEnabled || dialog == _revealedCredentialDialog)
                    {
                        return;
                    }

                    _revealedCredentialDialog = dialog;
                }

                RevealCredentialDialog(handle, dialog);
                return;
            }

            bool marshalRestore;
            lock (_credentialDialogWatchGate)
            {
                marshalRestore = _topmostSuppressedForCredential
                                 && _credentialDialogWatchEnabled
                                 && _windowIsActive;
                _revealedCredentialDialog = IntPtr.Zero;
            }

            if (marshalRestore)
            {
                _ = Dispatcher.BeginInvoke(new Action(RestoreTopmostAfterCredentialDialog));
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("全屏凭据框轮询失败，跳过本轮。", exception);
        }
    }

    private void RevealCredentialDialog(IntPtr handle, IntPtr dialog)
    {
        lock (_credentialDialogWatchGate)
        {
            if (!_credentialDialogWatchEnabled)
            {
                _revealedCredentialDialog = IntPtr.Zero;
                return;
            }

            _topmostSuppressedForCredential = true;
        }

        if (!WindowNativeMethods.SetWindowTopmost(handle, false))
        {
            lock (_credentialDialogWatchGate)
            {
                _topmostSuppressedForCredential = false;
                _revealedCredentialDialog = IntPtr.Zero;
            }

            return;
        }

        _ = WindowNativeMethods.ShowWindow(dialog, WindowNativeMethods.SwRestore);
        _ = WindowNativeMethods.BringWindowToTop(dialog);
        _ = WindowNativeMethods.SetForegroundWindow(dialog);

        AppLog.Info($"全屏：检测到凭据框（句柄 0x{dialog.ToInt64():X}），已放下置顶并把它拉到前台。");
    }

    private void RestoreTopmostAfterCredentialDialog()
    {
        bool shouldRestore;
        IntPtr handle;
        lock (_credentialDialogWatchGate)
        {
            shouldRestore = _topmostSuppressedForCredential
                            && (_windowIsActive || !_isFullscreen);
            if (shouldRestore)
            {
                _topmostSuppressedForCredential = false;
                _revealedCredentialDialog = IntPtr.Zero;
            }

            handle = _windowHandle;
        }

        if (shouldRestore && handle != IntPtr.Zero)
        {
            WindowNativeMethods.SetWindowTopmost(handle, true);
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
            ShowFullscreenBar();
        }
    }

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

    private async Task ExitApplicationAsync()
    {
        await ChildSessionProcessLauncher.StopAsync();
        AllowClose = true;

        if (Application.Current is { } application)
        {
            application.Shutdown();
            return;
        }

        Close();
    }
}

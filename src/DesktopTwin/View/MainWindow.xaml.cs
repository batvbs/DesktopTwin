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
using DesktopTwin.View.Behaviors;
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

    private const double FullscreenBarHotZone = 18;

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
    private System.Drawing.Rectangle _boundsBeforeFullscreen;
    private bool _fullscreenBoundsPending;
    private WindowStyle _styleBeforeFullscreen = WindowStyle.SingleBorderWindow;
    private ResizeMode _resizeBeforeFullscreen = ResizeMode.CanResize;
    private WindowCornerPreference _cornerPreferenceBeforeFullscreen;
    private WindowBackdropType _backdropTypeBeforeFullscreen;
    private Brush _backgroundBeforeFullscreen = Brushes.Black;
    private double _minWidthBeforeFullscreen;
    private double _maxWidthBeforeFullscreen;
    private double _minHeightBeforeFullscreen;
    private double _maxHeightBeforeFullscreen;
    private DispatcherTimer? _barAutoHideTimer;
    private DispatcherTimer? _cursorWatchTimer;
    private DispatcherTimer? _displayResizeTimer;
    private bool _displayResizeFailureNotified;
    private DispatcherTimer? _displayConfirmationTimer;
    private System.Drawing.Size? _pendingDisplaySize;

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
        RelativeInput = new RelativeInputController(this, settings, childSessionService);

        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));

        Loaded += OnWindowLoaded;

        StateChanged += OnWindowStateChanged;

        Deactivated += OnWindowDeactivated;

        Activated += OnWindowActivated;

        IsVisibleChanged += OnWindowVisibilityChanged;
        LocationChanged += OnWindowLocationChanged;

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

        _childSessionService.DesktopSizeChanged -= OnDesktopSizeChanged;
        StopCursorWatch();
        HideFullscreenBar();
        if (_cursorWatchTimer is not null) _cursorWatchTimer.Tick -= OnCursorWatchTick;
        if (_barAutoHideTimer is not null) _barAutoHideTimer.Tick -= OnBarAutoHideTick;
        _displayResizeTimer?.Stop();
        _displayConfirmationTimer?.Stop();
        DesktopArea.SizeChanged -= OnDesktopAreaSizeChanged;
        RdpHost.LoginCompleted -= OnDisplayLoginCompleted;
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
            var handle = new WindowInteropHelper(this).Handle;
            _windowSource = HwndSource.FromHwnd(handle);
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
        if (WindowState == WindowState.Minimized)
        {
            _wasMinimized = true;
            StopCursorWatch();
            HideFullscreenBar();
            return;
        }
        if (_wasMinimized)
        {
            _wasMinimized = false;
            ReopenPopupsAfterRestore();
        }

        if (_isFullscreen)
        {
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
                return;
            }
            ApplyFullscreenBounds();
            ShowFullscreenBar();
            StartCursorWatch();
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
        if (!_isFullscreen)
        {
            return;
        }

        StopCursorWatch();
        HideFullscreenBar();
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (!_isFullscreen)
        {
            return;
        }

        ApplyFullscreenBounds();
        ShowFullscreenBar();
        StartCursorWatch();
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
        if (IsVisible)
        {
            if (_isFullscreen)
            {
                ApplyFullscreenBounds();
                StartCursorWatch();
            }

            ReopenPopupsAfterRestore();
            return;
        }

        HideFullscreenBar();
        StopCursorWatch();

        if (NotificationPopup.IsOpen)
        {
            _notificationReopenPending = true;
        }

        NotificationPopup.IsOpen = false;
    }

    internal void EnterFullscreen()
    {
        if (_isFullscreen || !IsVisible || WindowState == WindowState.Minimized)
        {
            return;
        }

        if (!WindowNativeMethods.TryGetWindowRect(new WindowInteropHelper(this).Handle, out var bounds)) return;
        _boundsBeforeFullscreen = System.Drawing.Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        _styleBeforeFullscreen = WindowStyle;
        _resizeBeforeFullscreen = ResizeMode;
        _cornerPreferenceBeforeFullscreen = WindowCornerPreference;
        _backdropTypeBeforeFullscreen = WindowBackdropType;
        _backgroundBeforeFullscreen = Background;
        _minWidthBeforeFullscreen = MinWidth;
        _maxWidthBeforeFullscreen = MaxWidth;
        _minHeightBeforeFullscreen = MinHeight;
        _maxHeightBeforeFullscreen = MaxHeight;

        _isFullscreen = true;

        _suppressStateChange = true;
        try
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;
            MinWidth = MinHeight = 0;
            MaxWidth = MaxHeight = double.PositiveInfinity;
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

        RdpViewport.Margin = new Thickness(0);

        NotificationPopup.VerticalOffset = FullscreenNotificationOffset;

        ApplyFullscreenBounds();

        UpdatePinButtons();
        ShowFullscreenBar();
        StartCursorWatch();
    }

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

            WindowCornerPreference = _cornerPreferenceBeforeFullscreen;
            WindowBackdropType = _backdropTypeBeforeFullscreen;
            Background = _backgroundBeforeFullscreen;

            WindowTitleBar.Visibility = Visibility.Visible;
            TitleRow.Height = GridLength.Auto;

            RdpViewport.ClearValue(FrameworkElement.MarginProperty);

            MinWidth = _minWidthBeforeFullscreen;
            MaxWidth = _maxWidthBeforeFullscreen;
            MinHeight = _minHeightBeforeFullscreen;
            MaxHeight = _maxHeightBeforeFullscreen;

            WindowState = WindowState.Normal;
            var bounds = WindowPlacement.ConstrainToScreens(_boundsBeforeFullscreen, true);
            WindowNativeMethods.SetWindowBounds(new WindowInteropHelper(this).Handle,
                bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        }
        finally
        {
            _suppressStateChange = false;
        }
    }

    private void ApplyFullscreenBounds()
    {
        if (!_isFullscreen || !IsVisible || WindowState == WindowState.Minimized)
        {
            return;
        }

        if (!WindowNativeMethods.TryGetMonitorRect(new WindowInteropHelper(this).Handle, out var monitor))
        {
            return;
        }

        if (WindowNativeMethods.TryGetWindowRect(new WindowInteropHelper(this).Handle, out var current)
            && current.Equals(monitor)) return;
        WindowNativeMethods.SetWindowBounds(new WindowInteropHelper(this).Handle,
            monitor.Left, monitor.Top, monitor.Right - monitor.Left, monitor.Bottom - monitor.Top);
        QueueFullscreenBarPlacement();
    }

    private IntPtr OnWindowMessage(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message is 0x007E or 0x02E0) QueueFullscreenBounds();

        return IntPtr.Zero;
    }

    private void OnWindowLocationChanged(object? sender, EventArgs e) => QueueFullscreenBounds();

    private void QueueFullscreenBounds()
    {
        if (!_isFullscreen || _fullscreenBoundsPending) return;
        _fullscreenBoundsPending = true;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            _fullscreenBoundsPending = false;
            ApplyFullscreenBounds();
        }), DispatcherPriority.Loaded);
    }

    private void OnDesktopSizeChanged(object? sender, EventArgs e)
    {
        QueueDisplayResize();
    }

    private void OnFullscreenMinimizeClicked(object sender, RoutedEventArgs e)
    {
        HideFullscreenBar();
        WindowState = WindowState.Minimized;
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
            StopCursorWatch();
        }
        else
        {
            StartCursorWatch();
        }
        ShowFullscreenBar();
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

    private void ShowFullscreenBar()
    {
        if (!_isFullscreen || !IsVisible || !IsActive || WindowState == WindowState.Minimized)
        {
            return;
        }

        if (!FullscreenBarPopup.IsOpen)
        {
            FullscreenBarPopup.IsOpen = true;
            QueueFullscreenBarPlacement();
        }

        if (_barAutoHideTimer is null)
        {
            _barAutoHideTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(FullscreenBarAutoHideSeconds)
            };
            _barAutoHideTimer.Tick += OnBarAutoHideTick;
        }
        _barAutoHideTimer.Stop();

        if (_barPinned || FullscreenBarPopup.Child?.IsMouseOver == true)
        {
            return;
        }

        _barAutoHideTimer.Start();
    }

    private void QueueFullscreenBarPlacement()
    {
        if (!FullscreenBarPopup.IsOpen) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (FullscreenBarPopup.IsOpen && FullscreenBarPopup.Child is FrameworkElement bar)
            {
                bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                FullscreenBarPopup.HorizontalOffset = Math.Max(0, (ActualWidth - bar.DesiredSize.Width) / 2);
                FullscreenBarPopup.VerticalOffset = FullscreenBarTopOffset;
            }
        }), DispatcherPriority.Loaded);
    }

    private void OnFullscreenBarMouseEnter(object sender, MouseEventArgs e) => _barAutoHideTimer?.Stop();

    private void OnFullscreenBarMouseLeave(object sender, MouseEventArgs e) => ShowFullscreenBar();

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
        FullscreenBarPopup.IsOpen = false;
    }

    private void StartCursorWatch()
    {
        if (!_isFullscreen || _barPinned || !IsVisible || !IsActive || WindowState == WindowState.Minimized) return;
        if (_cursorWatchTimer is null)
        {
            _cursorWatchTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            _cursorWatchTimer.Tick += OnCursorWatchTick;
        }
        _cursorWatchTimer.Start();
    }

    private void StopCursorWatch()
    {
        _cursorWatchTimer?.Stop();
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

        var insideHorizontally = x >= rect.Left && x < rect.Right;
        var nearTop = y >= rect.Top && y < rect.Top + FullscreenBarHotZone * VisualTreeHelper.GetDpi(this).DpiScaleY;

        if (!insideHorizontally || !nearTop)
        {
            return;
        }

        ShowFullscreenBar();
    }

    private async Task ConfirmAndLogoffAsync()
    {
        _closeRequestInProgress = true;
        try
        {
            var session = _childSessionService.CaptureSession();
            if (session.SessionId is not null)
            {
                var confirmed = await Dialogs.ConfirmAsync(
                    Locale.Get("Main.ConfirmClose.Message"),
                    Locale.Get("Main.ConfirmClose.Title"));
                if (!confirmed) return;
            }

            await ExitImmediatelyAsync(session);
        }
        catch (Exception error)
        {
            AppLog.Error("退出未完成。", error);
            await Dialogs.ErrorAsync(error.Message, Locale.Get("Main.Title"));
        }
        finally
        {
            _closeRequestInProgress = false;
        }
    }

    private bool _exitRequestInProgress;

    internal async Task ExitImmediatelyAsync(ChildSessionService.SessionSnapshot? session = null)
    {
        if (_exitRequestInProgress) return;
        _exitRequestInProgress = true;
        using var timing = new PerformanceTrace("退出（注销请求与启动任务清理至应用关闭）");
        try
        {
            var viewModel = DataContext as MainWindowViewModel;
            if (viewModel is not null) viewModel.IsSessionClosing = true;
            session ??= _childSessionService.CaptureSession();
            if (!await SaveSettingsBeforeExitAsync())
            {
                if (viewModel is not null) viewModel.IsSessionClosing = false;
                return;
            }
            await _childSessionService.RequestLogoffForExitAsync(session);
            await ExitApplicationAsync();
        }
        catch (Exception error)
        {
            if (DataContext is MainWindowViewModel viewModel) viewModel.IsSessionClosing = false;
            AppLog.Error("退出未完成。", error);
            await Dialogs.ErrorAsync(error.Message, Locale.Get("Main.Title"));
        }
        finally { _exitRequestInProgress = false; }
    }

    private async Task<bool> SaveSettingsBeforeExitAsync()
    {
        try
        {
            if (await _settings.FlushPendingAsync(TimeSpan.FromSeconds(10))) return true;
            await Dialogs.ErrorAsync(Locale.Get("Notify.SettingsExitTimeout"), Locale.Get("Notify.SettingsSaveFailed.Title"));
            return false;
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            return await Dialogs.ConfirmAsync(
                Locale.Format("Notify.SettingsExitWithoutSave.Message", error.GetBaseException().Message),
                Locale.Get("Notify.SettingsSaveFailed.Title"),
                Locale.Get("Notify.SettingsExitWithoutSave.Continue"), Locale.Get("Common.Cancel"));
        }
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

using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopTwin.Interop;
using DesktopTwin.ViewModel;

namespace DesktopTwin.View;

/// <summary>
/// 观看模式的鼠标反馈：远端画面上的禁止光标，以及点击后短暂的「观看模式」提示。
///
/// 不能直接依赖 WPF/WinForms 的鼠标事件：远端画面是 WindowsFormsHost 里的独立
/// HWND，观看模式还会把 RDP 的 Input Capture Window 禁用，点击会被系统转交给
/// 父窗口。这里用轻量轮询判断指针是否落在 RDP 子窗口上，不装全局鼠标钩子，也不
/// 去子类化 ActiveX 内部窗口。
/// </summary>
public partial class MainWindow
{
    private const int WatchModeFeedbackIntervalMs = 30;
    private static readonly TimeSpan WatchModeHintDuration = TimeSpan.FromSeconds(3);

    private DispatcherTimer? _watchModeFeedbackTimer;
    private DispatcherTimer? _watchModeHintTimer;
    private bool _watchModePrimaryButtonDown;
    private IntPtr _watchModeHintWindow;

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    /// <summary>
    /// 在窗口构造函数里调用一次：建立计时器并把提示 Popup 接到鼠标穿透样式。
    /// </summary>
    private void InitializeWatchModeFeedback()
    {
        _watchModeFeedbackTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(WatchModeFeedbackIntervalMs)
        };
        _watchModeFeedbackTimer.Tick += OnWatchModeFeedbackTick;

        _watchModeHintTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = WatchModeHintDuration
        };
        _watchModeHintTimer.Tick += OnWatchModeHintTick;

        WatchModeHintPopup.Opened += OnWatchModeHintOpened;
        Closed += OnWatchModeFeedbackClosed;

        // 提示是按 RootGrid 的坐标定位的，窗口移动/缩放后旧位置就失效了。
        LocationChanged += OnWatchModeWindowMoved;
        SizeChanged += OnWatchModeWindowSizeChanged;

        UpdateWatchModeFeedback();
    }

    /// <summary>
    /// 根据当前观看模式和窗口状态启动/停止反馈轮询。
    /// </summary>
    internal void UpdateWatchModeFeedback()
    {
        var enabled = ViewModel?.IsWatchModeEnabled == true;
        ApplyWatchModeCursor(enabled);

        // 窗口在后台且不置顶时不用轮询：指针不可能落在被盖住的远端画面上。
        // 全屏单独保留，因为它失焦时会临时放下置顶；窗口模式不是 topmost 时
        // 只要还是前台仍要继续。
        var backgroundVisible = IsActive || Topmost || _windowTopmost || _isFullscreen;

        if (!enabled || !IsVisible || WindowState == WindowState.Minimized || !backgroundVisible)
        {
            _watchModeFeedbackTimer?.Stop();
            _watchModePrimaryButtonDown = false;
            HideWatchModeHint();
            if (!enabled)
            {
                WindowNativeMethods.SetArrowCursor();
            }

            return;
        }

        if (_watchModeFeedbackTimer is { IsEnabled: false })
        {
            // 避免把切换模式前已经按住的那一下误判成新点击。
            _watchModePrimaryButtonDown = WindowNativeMethods.IsPrimaryMouseButtonDown();
            _watchModeFeedbackTimer.Start();
        }
    }

    /// <summary>
    /// RDP 控件重建后重新套用当前光标状态。
    /// </summary>
    internal void ApplyWatchModeCursor() =>
        ApplyWatchModeCursor(ViewModel?.IsWatchModeEnabled == true);

    private void ApplyWatchModeCursor(bool enabled)
    {
        // AxHost 的光标只作用于远端画面，不会影响标题栏和工具栏。
        RdpHost.Cursor = enabled
            ? System.Windows.Forms.Cursors.No
            : System.Windows.Forms.Cursors.Default;
    }

    private void OnWatchModeFeedbackTick(object? sender, EventArgs e)
    {
        if (ViewModel?.IsWatchModeEnabled != true
            || !IsVisible
            || WindowState == WindowState.Minimized
            || !RdpHost.IsHandleCreated
            || !WindowNativeMethods.TryGetCursorPosition(out var x, out var y))
        {
            return;
        }

        var window = WindowNativeMethods.WindowFromPoint(x, y);
        var overRemote = window != IntPtr.Zero
                         && (window == _watchModeHintWindow
                             || WindowNativeMethods.IsWindowOrChild(RdpHost.Handle, window));

        if (!overRemote)
        {
            _watchModePrimaryButtonDown = WindowNativeMethods.IsPrimaryMouseButtonDown();
            return;
        }

        // RDP 控件仍可能在光标更新时改回自己的形状；轮询期间持续压回禁止样式。
        WindowNativeMethods.SetNoCursor();

        var primaryDown = WindowNativeMethods.IsPrimaryMouseButtonDown();
        if (primaryDown && !_watchModePrimaryButtonDown && IsActive)
        {
            ShowWatchModeHint(x, y);
        }

        _watchModePrimaryButtonDown = primaryDown;
    }

    private void ShowWatchModeHint(int screenX, int screenY)
    {
        if (ViewModel?.IsWatchModeEnabled != true
            || RootGrid.ActualWidth <= 0
            || RootGrid.ActualHeight <= 0)
        {
            return;
        }

        WatchModeHintContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var hintSize = WatchModeHintContent.DesiredSize;
        if (hintSize.Width <= 0 || hintSize.Height <= 0)
        {
            hintSize = new Size(96, 34);
        }

        // 用轮询到的物理屏幕坐标换算，避免 WPF 在原生子窗口上收不到鼠标消息时
        // Mouse.GetPosition 返回上一次的旧位置。
        var point = RootGrid.PointFromScreen(new Point(screenX, screenY));
        var x = point.X + 12;
        var y = point.Y + 16;
        var maxX = Math.Max(8, RootGrid.ActualWidth - hintSize.Width - 8);
        var maxY = Math.Max(8, RootGrid.ActualHeight - hintSize.Height - 8);

        if (x > maxX)
        {
            x = point.X - hintSize.Width - 12;
        }

        if (y > maxY)
        {
            y = point.Y - hintSize.Height - 12;
        }

        WatchModeHintPopup.HorizontalOffset = Math.Max(8, Math.Min(x, maxX));
        WatchModeHintPopup.VerticalOffset = Math.Max(8, Math.Min(y, maxY));
        WatchModeHintPopup.IsOpen = true;

        _watchModeHintTimer?.Stop();
        _watchModeHintTimer?.Start();
    }

    private void HideWatchModeHint()
    {
        _watchModeHintTimer?.Stop();
        if (WatchModeHintPopup.IsOpen)
        {
            WatchModeHintPopup.IsOpen = false;
        }
    }

    private void OnWatchModeHintTick(object? sender, EventArgs e) => HideWatchModeHint();

    private void OnWatchModeHintOpened(object? sender, EventArgs e)
    {
        if (WatchModeHintPopup.Child is Visual child
            && PresentationSource.FromVisual(child) is HwndSource source)
        {
            _watchModeHintWindow = source.Handle;
            // 提示只是视觉反馈；鼠标穿透，避免挡住下面的工具栏或远端画面。
            WindowNativeMethods.SetWindowClickThrough(source.Handle);
        }
    }

    private void OnWatchModeWindowMoved(object? sender, EventArgs e) => HideWatchModeHint();

    private void OnWatchModeWindowSizeChanged(object sender, SizeChangedEventArgs e) =>
        HideWatchModeHint();

    private void OnWatchModeFeedbackClosed(object? sender, EventArgs e)
    {
        _watchModeFeedbackTimer?.Stop();
        _watchModeHintTimer?.Stop();
        WatchModeHintPopup.Opened -= OnWatchModeHintOpened;
        LocationChanged -= OnWatchModeWindowMoved;
        SizeChanged -= OnWatchModeWindowSizeChanged;
        HideWatchModeHint();
    }
}

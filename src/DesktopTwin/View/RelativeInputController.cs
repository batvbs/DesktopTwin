using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using DesktopTwin.Input;
using DesktopTwin.Interop;
using DesktopTwin.Services;
using DesktopTwin.ViewModel;

namespace DesktopTwin.View;

internal sealed class RelativeInputController : IDisposable
{
    private readonly MainWindow _window;
    private readonly SettingsService _settings;
    private readonly ChildSessionService _service;
    private readonly RelativeMouseCapture _capture;
    private readonly DispatcherTimer _poll;
    private readonly RelativeInputActivity _activity;
    private RelativeInputSession? _session;
    private CancellationTokenSource? _starting;
    private uint? _sessionId;
    private RdpActiveXHost _host;
    private readonly CaptureReleaseGesture _gesture = new();
    private bool _failed;
    private bool _disposed;
    private bool _foregroundActive;
    private bool _viewportEngaged;
    private DispatcherOperation? _pendingViewportLock;
    private long _foregroundExchangeWatermark;
    private bool _requiresFreshStatus;
    internal bool Captured => _capture.Active;
    internal bool Ready => _session?.Ready == true;
    internal RelativeInputStatus? Status => _session?.Status;
    internal string? Failure { get; private set; }

    internal RelativeInputController(MainWindow window, SettingsService settings, ChildSessionService service)
    {
        _window = window;
        _settings = settings;
        _service = service;
        _capture = new RelativeMouseCapture(
            Send,
            ObserveGesture,
            () => _session?.ReleaseForegroundLease());
        _activity = new RelativeInputActivity(allowed => _session?.SetForegroundLease(allowed),
            () => _session?.RequestStatus(), TimeProvider.System);
        _poll = new DispatcherTimer(DispatcherPriority.Input) { Interval = RelativeInputActivity.DiscoveryInterval };
        _poll.Tick += Poll;
        _host = window.RdpHost;
        _host.LoginCompleted += OnLogin;
        service.StateChanged += OnActivityChanged;
        window.Activated += OnActivityChanged;
        window.Deactivated += OnActivityChanged;
        window.StateChanged += OnActivityChanged;
        window.LocationChanged += OnActivityChanged;
        window.SizeChanged += OnActivityChanged;
        window.IsVisibleChanged += OnVisibility;
    }
    /// <summary>
    /// RDP 控件被重建后，把登录订阅从旧实例迁到新实例。
    /// 新实例登录时仍会清掉失败状态并重新拉起接收端。
    /// </summary>
    internal void RebindRdpHost(RdpActiveXHost previous)
    {
        previous.LoginCompleted -= OnLogin;
        _host = _window.RdpHost;
        _host.LoginCompleted += OnLogin;
    }

    /// <summary>
    /// 替换 RDP 控件前先撤销相对输入，避免旧会话继续接收捕获到的鼠标。
    /// </summary>
    internal void StopForHostRebind() => StopSession();

    private void OnLogin(object? sender, EventArgs e) { _failed = false; Failure = null; StopSession(); Synchronize(); }
    private void OnActivityChanged(object? sender, EventArgs e) => Synchronize();
    private void OnVisibility(object sender, DependencyPropertyChangedEventArgs e) => Synchronize();
    private bool Send(InputPacket packet) => _session?.TrySend(packet) == true;

    private void ObserveGesture(int message, int key, bool alt)
    {
        _gesture.ObserveMessage(message, key, alt);
        var pressingAlt = (message is 0x100 or 0x104) && (key is 0x12 or 0xA4 or 0xA5);
        if (_gesture.Released || alt || pressingAlt)
        {
            DisengageViewport();
            ReleasePointer();
            return;
        }

        if (!CaptureReleaseGesture.IsCaptureClick(message) || !ViewportLockAvailable()
            || _viewportEngaged || _pendingViewportLock is not null)
            return;

        // 等 RDP 处理原生按下消息后再锁住光标，保留控件自己的点击和拖拽捕获。
        _pendingViewportLock = _window.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(EngageViewport));
    }

    private void EngageViewport()
    {
        _pendingViewportLock = null;
        if (_disposed || !ViewportLockAvailable() || _gesture.Released || RawMouseNative.GetAsyncKeyState(0x12) < 0
            || !IsForeground() || !ChildSessionNativeMethods.IsRdpInputWindowFocused(_host.Handle)
            || !TryGetViewportBounds(out var bounds) || !CursorInput.TryCursor(out var point)
            || !Contains(bounds, point))
            return;

        _viewportEngaged = Captured || _capture.TryConstrainViewport(bounds);
        if (_viewportEngaged)
            _poll.Interval = RelativeInputActivity.CaptureInterval;
    }

    private void DisengageViewport()
    {
        _pendingViewportLock?.Abort();
        _pendingViewportLock = null;
        _viewportEngaged = false;
    }

    private void Poll(object? sender, EventArgs e) => Synchronize();
    private void Synchronize()
    {
        if (_disposed) return;
        try { Update(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or System.IO.IOException)
        { Fail(error); }
    }
    internal static bool ShouldRun(
        bool enabled,
        bool watchMode,
        bool loginComplete,
        bool connected) =>
        enabled && !watchMode && loginComplete && connected;

    private bool IsForeground()
    {
        var handle = new WindowInteropHelper(_window).Handle;
        return handle != 0 && _window.IsVisible && _window.WindowState != WindowState.Minimized
            && ChildSessionNativeMethods.GetForegroundWindow() == handle;
    }

    private bool ViewportLockAvailable() => ShouldRun(
        _settings.Current.Session.ConfinePointerToViewport, _settings.Current.Session.WatchMode,
        _service.IsLoginComplete, _service.ConnectedState == 1);

    private void Update()
    {
        var settings = _settings.Current.Session;
        var relativeEnabled = ShouldRun(
            settings.RelativeMouseMode, settings.WatchMode, _service.IsLoginComplete, _service.ConnectedState == 1);
        var viewportEnabled = ViewportLockAvailable();
        if (!settings.RelativeMouseMode || settings.WatchMode)
        {
            _failed = false;
            Failure = null;
        }

        if ((!relativeEnabled && !viewportEnabled) || _service.ChildSessionId is not { } id)
        {
            StopSession();
            return;
        }

        if (_sessionId != id && (_session is not null || _starting is not null))
            StopSession();
        if (!relativeEnabled && (_session is not null || _starting is not null))
            StopRelativeSession();
        if (relativeEnabled && _session is null && _starting is null && !_failed)
            _ = StartSessionAsync(id);

        if (_session?.Failure is { } failure)
            Fail(new InvalidOperationException(failure));

        if (!IsForeground())
        {
            _foregroundActive = false;
            _poll.Stop();
            _activity.Update(false, false, false);
            Release();
            return;
        }

        if (_session is { Ready: true } session && !_foregroundActive)
        {
            _foregroundActive = true;
            _foregroundExchangeWatermark = session.ExchangeSequence;
            _requiresFreshStatus = true;
        }

        var inputAvailable = UpdateCapture(viewportEnabled);
        _activity.Update(_session?.Ready == true, Captured, false, inputAvailable);
        var interval = _activity.PollInterval ?? RelativeInputActivity.DiscoveryInterval;
        if (_viewportEngaged && viewportEnabled && interval > RelativeInputActivity.CaptureInterval)
            interval = RelativeInputActivity.CaptureInterval;
        if (_poll.Interval != interval) _poll.Interval = interval;
        _poll.Start();
    }

    private bool UpdateCapture(bool viewportEnabled)
    {
        var inputWindow = ChildSessionNativeMethods.GetRdpInputWindow(_host.Handle);
        if (inputWindow == 0 || !TryGetViewportBounds(out var bounds))
        {
            Release();
            _capture.Detach();
            return false;
        }

        var relativeReady = _session?.Ready == true;
        if (_capture.Observe(inputWindow, _host.Handle))
            DisengageViewport();

        var alt = RawMouseNative.GetAsyncKeyState(0x12) < 0;
        _gesture.ObserveModifiers(alt, RawMouseNative.GetAsyncKeyState(0x11) < 0);
        if (alt || _gesture.Released || !ChildSessionNativeMethods.IsRdpInputWindowFocused(_host.Handle))
        {
            DisengageViewport();
            ReleasePointer();
            return true;
        }

        if (relativeReady && _requiresFreshStatus)
        {
            if (Status is { } fresh && fresh.Exchange > _foregroundExchangeWatermark)
                _requiresFreshStatus = false;
            else
                _session?.RequestStatus();
        }

        var relativeCapture = relativeReady && !_requiresFreshStatus && Status?.CursorVisible == false
            && Contains(bounds, CursorInput.Cursor())
            && (Captured || (!_capture.HasLegacyButtons && !AnyMouseButtonDown()));
        if (relativeCapture)
        {
            _viewportEngaged = viewportEnabled;
            _capture.Start(inputWindow, bounds);
            _capture.ConstrainCenter(bounds);
        }
        else if (viewportEnabled && _viewportEngaged)
        {
            if (Captured) ReleasePointer();
            _viewportEngaged = _capture.TryConstrainViewport(bounds);
        }
        else
        {
            ReleasePointer();
        }

        return !relativeReady || !_requiresFreshStatus;
    }

    private bool TryGetViewportBounds(out WindowNativeMethods.NativeRect bounds)
    {
        bounds = default;
        if (!_host.IsHandleCreated
            || !ChildSessionNativeMethods.TryGetClientRect(_host.Handle, out var width, out var height)
            || !ChildSessionNativeMethods.TryGetClientOrigin(_host.Handle, out var left, out var top))
            return false;

        bounds = new WindowNativeMethods.NativeRect { Left = left, Top = top, Right = left + width, Bottom = top + height };
        return true;
    }

    private static bool Contains(WindowNativeMethods.NativeRect bounds, (int X, int Y) point) =>
        point.X >= bounds.Left && point.X < bounds.Right && point.Y >= bounds.Top && point.Y < bounds.Bottom;

    private async Task StartSessionAsync(uint id)
    {
        using var start = new CancellationTokenSource();
        _starting = start;
        _sessionId = id;
        RelativeInputSession? session = null;
        try
        {
            session = await RelativeInputSession.ConnectAsync(id, start.Token);
            start.Token.ThrowIfCancellationRequested();
            _session = session;
            _sessionId = id;
            Failure = null;
            ObserveCompletion(session);
            if (!start.IsCancellationRequested
                && ReferenceEquals(_session, session)
                && session.Ready
                && ShouldRun(
                    _settings.Current.Session.RelativeMouseMode,
                    _settings.Current.Session.WatchMode,
                    _service.IsLoginComplete,
                    _service.ConnectedState == 1)
                && _window.DataContext is MainWindowViewModel vm)
            {
                vm.NotifyRelativeInputReady();
            }
        }
        catch (OperationCanceledException) when (start.IsCancellationRequested) { }
        catch (Exception error) when (error is System.IO.IOException or Win32Exception or InvalidOperationException
            or OperationCanceledException or UnauthorizedAccessException or COMException
            or SessionLaunchReceiptMismatchException)
        {
            // ConnectAsync 内部已重试过一次；这里再失败就是终态，必须通知用户，
            // 否则 finally 会继续同步并反复重启接收端。
            if (!start.IsCancellationRequested) Fail(error);
        }
        finally
        {
            if (session is not null && (start.IsCancellationRequested || !session.Ready)) session.Dispose();
            if (ReferenceEquals(_starting, start)) { _starting = null; Synchronize(); }
        }
    }
    /// <summary>
    /// 监听接收端循环结束。轮询可能刚好在失败前后停止，这里保证终止仍会
    /// 被处理：失败进入提示，正常结束则丢弃旧会话并重新按状态同步。
    /// </summary>
    private void ObserveCompletion(RelativeInputSession session)
    {
        _ = session.Completion.ContinueWith(
            _ => _window.Dispatcher.BeginInvoke(new Action<RelativeInputSession>(OnSessionCompleted), session),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void OnSessionCompleted(RelativeInputSession session)
    {
        if (_disposed || !ReferenceEquals(_session, session)) return;
        if (session.Failure is { } failure)
        {
            Fail(new InvalidOperationException(failure));
            return;
        }

        StopRelativeSession();
        Synchronize();
    }

    private void Fail(Exception error)
    {
        Failure = error.GetBaseException().Message;
        _failed = true;
        StopRelativeSession();
        AppLog.Warn("会话内游戏鼠标不可用。", error);
        if (ShouldRun(
                _settings.Current.Session.RelativeMouseMode,
                _settings.Current.Session.WatchMode,
                _service.IsLoginComplete,
                _service.ConnectedState == 1)
            && _window.DataContext is MainWindowViewModel vm)
        {
            vm.NotifyRelativeInputFailure(Failure);
        }
    }
    private static bool AnyMouseButtonDown() =>
        RawMouseNative.GetAsyncKeyState(0x01) < 0
        || RawMouseNative.GetAsyncKeyState(0x02) < 0
        || RawMouseNative.GetAsyncKeyState(0x04) < 0
        || RawMouseNative.GetAsyncKeyState(0x05) < 0
        || RawMouseNative.GetAsyncKeyState(0x06) < 0;

    private void ReleasePointer()
    {
        if (Captured) _session?.ReleaseForegroundLease();
        _capture.Stop();
    }
    private void Release()
    {
        DisengageViewport();
        ReleasePointer();
        _capture.ClearLegacyButtons();
        _gesture.ClearModifiers();
    }
    private void StopSession()
    {
        _poll.Stop();
        Release();
        _capture.Detach();
        StopRelativeSession();
    }

    private void StopRelativeSession()
    {
        if (Captured) ReleasePointer();
        _activity.Update(false, false, false);
        _starting?.Cancel();
        _session?.Dispose();
        _session = null;
        _sessionId = null;
        // 新会话的序号从 1 重新开始，不能沿用旧会话的水位或前台状态。
        _foregroundActive = false;
        _foregroundExchangeWatermark = 0;
        _requiresFreshStatus = false;
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _poll.Stop();
        _poll.Tick -= Poll;
        _host.LoginCompleted -= OnLogin;
        _service.StateChanged -= OnActivityChanged;
        _window.Activated -= OnActivityChanged;
        _window.Deactivated -= OnActivityChanged;
        _window.StateChanged -= OnActivityChanged;
        _window.LocationChanged -= OnActivityChanged;
        _window.SizeChanged -= OnActivityChanged;
        _window.IsVisibleChanged -= OnVisibility;
        StopSession();
        _capture.Dispose();
    }
}

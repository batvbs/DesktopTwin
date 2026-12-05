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
            () => Send(new InputPacket(InputOperation.ReleasePointer)));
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
        _gesture.ObserveMessage(message, key, alt || Status?.CursorVisible == true);
        if (_gesture.Released) ReleasePointer();
    }

    private void Poll(object? sender, EventArgs e) => Synchronize();
    private void Synchronize()
    {
        if (_disposed) return;
        try { Update(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or System.IO.IOException)
        { Fail(error); }
    }
    private void Update()
    {
        var enabled = _settings.Current.Session.RelativeMouseMode;
        if (!enabled) { _failed = false; Failure = null; StopSession(); return; }
        var id = _service.ChildSessionId;
        if (_service.ConnectedState != 1 || id is null)
        { StopSession(); return; }
        if (_sessionId != id && (_session is not null || _starting is not null)) StopSession();
        var session = _session;
        if (session is null)
        {
            _poll.Stop();
            if (_starting is null && !_failed) _ = StartSessionAsync(id.Value);
            return;
        }
        if (session.Failure is { } failure) { Fail(new InvalidOperationException(failure)); return; }
        var handle = new WindowInteropHelper(_window).Handle;
        var foreground = _window.IsVisible && _window.WindowState != WindowState.Minimized
            && ChildSessionNativeMethods.GetForegroundWindow() == handle && !_settings.Current.Session.WatchMode;
        if (!foreground || !session.Ready)
        {
            _poll.Stop();
            Release();
            _activity.Update(false, false, false);
            return;
        }
        var inputAvailable = UpdateCapture();
        // 键盘仍由 RDP 原生输入转发；这里只根据鼠标捕获状态决定是否授权相对输入。
        _activity.Update(true, Captured, false, inputAvailable);
        if (_activity.PollInterval is { } interval && _poll.Interval != interval) _poll.Interval = interval;
        _poll.Start();
    }
    private bool UpdateCapture()
    {
        var alt = RawMouseNative.GetAsyncKeyState(0x12) < 0;
        _gesture.ObserveModifiers(alt, RawMouseNative.GetAsyncKeyState(0x11) < 0);
        if (alt && Captured)
        {
            // Alt 会临时把鼠标交还给原生 RDP。必须立即结束相对捕获，
            // 否则原生收到按下、过滤器收到抬起，消息会不配对。
            ReleasePointer();
            return false;
        }

        var inputWindow = ChildSessionNativeMethods.GetRdpInputWindow(_window.RdpHost.Handle);
        if (inputWindow == 0) { Release(); return false; }
        _capture.Observe(inputWindow, _window.RdpHost.Handle);
        WindowNativeMethods.TryGetWindowRect(_window.RdpHost.Handle, out var bounds);
        var point = CursorInput.Cursor();
        var inside = point.X >= bounds.Left && point.X < bounds.Right && point.Y >= bounds.Top && point.Y < bounds.Bottom;
        var capture = !alt && !_gesture.Released && Status?.CursorVisible == false && inside
            && (Captured || (!_capture.HasLegacyButtons && !AnyMouseButtonDown()))
            && ChildSessionNativeMethods.IsRdpInputWindowFocused(_window.RdpHost.Handle);
        if (!capture) { ReleasePointer(); return true; }
        _capture.Start(inputWindow, bounds);
        _capture.Constrain(bounds);
        return true;
    }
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
            if (!start.IsCancellationRequested && _window.DataContext is MainWindowViewModel vm)
                vm.NotifyRelativeInputReady();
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

        StopSession();
        Synchronize();
    }

    private void Fail(Exception error)
    {
        Failure = error.GetBaseException().Message;
        _failed = true;
        StopSession();
        AppLog.Warn("会话内游戏鼠标不可用。", error);
        if (_window.DataContext is MainWindowViewModel vm) vm.NotifyRelativeInputFailure(Failure);
    }
    private static bool AnyMouseButtonDown() =>
        RawMouseNative.GetAsyncKeyState(0x01) < 0
        || RawMouseNative.GetAsyncKeyState(0x02) < 0
        || RawMouseNative.GetAsyncKeyState(0x04) < 0
        || RawMouseNative.GetAsyncKeyState(0x05) < 0
        || RawMouseNative.GetAsyncKeyState(0x06) < 0;

    private void ReleasePointer()
    {
        if (Captured) Send(new InputPacket(InputOperation.ReleasePointer));
        _capture.Stop();
    }
    private void Release()
    {
        ReleasePointer();
        _capture.ClearLegacyButtons();
        _gesture.ClearModifiers();
    }
    private void StopSession()
    {
        _poll.Stop();
        Release();
        _activity.Update(false, false, false);
        _capture.Detach();
        _starting?.Cancel();
        _session?.Dispose();
        _session = null;
        _sessionId = null;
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
        _window.IsVisibleChanged -= OnVisibility;
        StopSession();
        _capture.Dispose();
    }
}

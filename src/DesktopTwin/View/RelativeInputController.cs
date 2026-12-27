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
    private readonly GameMouseCaptureState _gameMouseState = new();
    private bool _failed;
    private bool _limitedFallbackNotified;
    private bool _disposed;
    private bool _foregroundActive;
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
        // 显式释放的清除只跟随真实 Alt 状态；远端光标是否可见由捕获分支单独判断，
        // 否则远端光标可见时客户区点击无法结束 Ctrl+Alt 的显式释放。
        _gesture.ObserveMessage(message, key, alt);
        var pressingAlt = (message is 0x100 or 0x104) && (key is 0x12 or 0xA4 or 0xA5);
        var releasingAlt = (message is 0x101 or 0x105) && (key is 0x12 or 0xA4 or 0xA5);
        if (pressingAlt)
        {
            BeginAltPause();
        }
        else if (releasingAlt)
        {
            EndAltPause();
        }

        if (!alt
            && !_gameMouseState.AltHeld
            && CaptureReleaseGesture.IsCaptureClick(message)
            && ShouldRun(
                _settings.Current.Session.RelativeMouseMode,
                _settings.Current.Session.WatchMode,
                _service.IsLoginComplete,
                _service.ConnectedState == 1))
        {
            // 消息过滤器已确认点击发生在 RDP 控件或其子窗口上；
            // 标题栏/窗口外的点击不会进入这里。
            _gameMouseState.Engage();
        }

        if (_gesture.Released && Captured && !alt && !pressingAlt && !releasingAlt) ReleasePointer();
    }

    private void BeginAltPause()
    {
        if (_gameMouseState.AltHeld) return;
        _gameMouseState.BeginAlt();
        // 只在 Alt 按下这一转换点释放一次；按住期间不重复调用，也不做其他处理。
        ReleasePointer();
    }

    private void EndAltPause()
    {
        if (!_gameMouseState.AltHeld) return;
        if (_gesture.Released)
        {
            // Ctrl+Alt 是显式释放：不要按普通 Alt 的临时暂停规则恢复限制。
            _gameMouseState.Reset();
            ReleasePointer();
            return;
        }

        // Alt 按住期间不做位置计算；只在松开时判断一次是否仍有资格恢复。
        _gameMouseState.EndAlt(CanResumeAfterAlt());
        if (!_gameMouseState.Engaged) ReleasePointer();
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

    private void Update()
    {
        var enabled = _settings.Current.Session.RelativeMouseMode;
        var watchMode = _settings.Current.Session.WatchMode;
        if (!ShouldRun(enabled, watchMode, _service.IsLoginComplete, _service.ConnectedState == 1))
        {
            _gameMouseState.Reset();
            // 观看模式/关闭游戏鼠标时彻底停止通道；登录未完成时先不启动，
            // 避免接收端尚未就绪就失败并弹出无意义通知。
            if (!enabled || watchMode)
            {
                _failed = false;
                _limitedFallbackNotified = false;
                Failure = null;
            }

            StopSession();
            return;
        }

        var id = _service.ChildSessionId;
        if (id is null)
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
        var foreground = IsForeground();
        if (!foreground || !session.Ready)
        {
            _gameMouseState.Reset();
            _foregroundActive = false;
            _poll.Stop();
            // 先撤销租约，再释放指针：ReleaseForegroundLease 需要短暂
            // 放行一个释放包，不能被紧接着的 authorize(false) 清掉。
            _activity.Update(false, false, false);
            Release();
            return;
        }

        if (!_foregroundActive)
        {
            // 重新回到前台后，后台期间缓存的光标/菜单状态可能已经过期。
            // 记录交换水位：只有回到前台之后才发起的交换，其回复才可信，
            // 请求前已在途的旧回复即使稍后到达也不能采用。
            _foregroundActive = true;
            _foregroundExchangeWatermark = session.ExchangeSequence;
            _requiresFreshStatus = true;
        }

        var inputAvailable = UpdateCapture();
        // 键盘仍由 RDP 原生输入转发；这里只根据鼠标捕获状态决定是否授权相对输入。
        _activity.Update(session.Ready, Captured, false, inputAvailable);
        if (_activity.PollInterval is { } interval && _poll.Interval != interval) _poll.Interval = interval;
        _poll.Start();
    }
    private bool UpdateCapture()
    {
        var alt = RawMouseNative.GetAsyncKeyState(0x12) < 0;
        _gesture.ObserveModifiers(alt, RawMouseNative.GetAsyncKeyState(0x11) < 0);
        if (alt)
        {
            // Alt 按住期间只暂停捕获，不计算 bounds / 光标位置。
            BeginAltPause();
            return false;
        }
        if (_gameMouseState.AltHeld)
        {
            // Alt 松开时只判断一次光标是否仍在本客户区内。
            EndAltPause();
            if (!_gameMouseState.Engaged)
            {
                return true;
            }
        }

        if (_gesture.Released)
        {
            // Ctrl+Alt 显式释放后保持光标自由，直到下一次客户区点击重新进入限制。
            if (_gameMouseState.Engaged || _gameMouseState.AltHeld)
            {
                _gameMouseState.Reset();
                ReleasePointer();
            }

            // 显式释放状态可能跨 StopSession/重连/关闭再开启游戏鼠标保留；
            // 提前返回前必须重新挂上点击观察器，否则下一次客户区点击无法清除 Released。
            var releasedInputWindow = ChildSessionNativeMethods.GetRdpInputWindow(_host.Handle);
            if (releasedInputWindow == 0 || !TryGetViewportBounds(out _))
            {
                Release();
                _capture.Detach();
                return false;
            }

            _capture.Observe(releasedInputWindow, _host.Handle);
            return true;
        }

        if (_requiresFreshStatus)
        {
            if (Status is not { } fresh || fresh.Exchange <= _foregroundExchangeWatermark)
            {
                // 此时 inputAvailable=false 会让 RelativeInputActivity 跳过状态请求，
                // 必须在这里主动要一份新状态，否则前台恢复后会一直等不到。
                _session?.RequestStatus();
                return false;
            }

            _requiresFreshStatus = false;
        }

        var inputWindow = ChildSessionNativeMethods.GetRdpInputWindow(_host.Handle);
        if (inputWindow == 0 || !TryGetViewportBounds(out var bounds))
        {
            Release();
            _capture.Detach();
            return false;
        }
        _capture.Observe(inputWindow, _host.Handle);

        if (!_gameMouseState.Engaged)
        {
            // 还没在客户区内点过鼠标：只保持消息过滤器，不裁剪、不捕获。
            ReleasePointer();
            return true;
        }

        if (!ChildSessionNativeMethods.HasRdpClientFocus(_host.Handle))
        {
            // 焦点离开 RDP 控件后不能再把光标困在客户区内；重新点击客户区才进入限制。
            _gameMouseState.Reset();
            ReleasePointer();
            return true;
        }

        if (!CursorInput.TryCursor(out var point))
        {
            ReleasePointer();
            return true;
        }

        var capture = !_gesture.Released && Status?.CursorVisible == false
            && (Captured || (Contains(bounds, point)
                && (_capture.HasLegacyButtons || !AnyMouseButtonDown())));
        if (!capture)
        {
            ReleasePointer();
            _capture.TryConstrainViewport(bounds);
            return true;
        }
        _capture.Start(inputWindow, bounds);
        _capture.Constrain(bounds);
        return true;
    }

    private bool TryGetViewportBounds(out WindowNativeMethods.NativeRect bounds)
    {
        bounds = default;
        if (!_host.IsHandleCreated
            || !ChildSessionNativeMethods.TryGetClientRect(_host.Handle, out var width, out var height)
            || !ChildSessionNativeMethods.TryGetClientOrigin(_host.Handle, out var left, out var top))
        {
            return false;
        }

        bounds = new WindowNativeMethods.NativeRect
        {
            Left = left,
            Top = top,
            Right = left + width,
            Bottom = top + height
        };
        return true;
    }

    private static bool Contains(WindowNativeMethods.NativeRect bounds, (int X, int Y) point) =>
        point.X >= bounds.Left && point.X < bounds.Right
        && point.Y >= bounds.Top && point.Y < bounds.Bottom;

    /// <summary>
    /// Alt 松开时是否仍有资格回到“已限制”状态。
    /// 必须同时满足：桌面分身仍在前台、模式仍有效、光标在 RDP 客户区内，
    /// 且光标下面确实是 RDP 控件（防止被别的窗口/置顶浮层覆盖）。
    /// </summary>
    private bool CanResumeAfterAlt()
    {
        if (!IsForeground()
            || !ShouldRun(
                _settings.Current.Session.RelativeMouseMode,
                _settings.Current.Session.WatchMode,
                _service.IsLoginComplete,
                _service.ConnectedState == 1))
        {
            return false;
        }

        if (!TryGetViewportBounds(out var bounds) || !CursorInput.TryCursor(out var point))
        {
            return false;
        }

        if (!Contains(bounds, point))
        {
            return false;
        }

        // 即使桌面分身自己置顶，它自己的全屏工具栏 Popup、本地浮层等仍可能盖在
        // RDP 控件上；必须确认光标下面确实是 RDP 控件，不能只看窗口是否置顶。
        var under = CursorInput.WindowAt(point.X, point.Y);
        return under != IntPtr.Zero
            && (under == _host.Handle || RawMouseNative.IsChild(_host.Handle, under));
    }

    private bool IsForeground()
    {
        var handle = new WindowInteropHelper(_window).Handle;
        return handle != IntPtr.Zero
            && _window.IsVisible
            && _window.WindowState != WindowState.Minimized
            && ChildSessionNativeMethods.GetForegroundWindow() == handle;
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
                if (session.LimitedFallbackReason is { } limitedReason)
                {
                    if (!_limitedFallbackNotified)
                    {
                        _limitedFallbackNotified = true;
                        vm.NotifyRelativeInputLimited(limitedReason);
                    }
                }
                else
                {
                    _limitedFallbackNotified = false;
                    vm.NotifyRelativeInputReady();
                }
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

        StopSession();
        Synchronize();
    }

    private void Fail(Exception error)
    {
        // 双重启动失败的消息已合并管理员与普通权限两边原因，
        // 不能再退回到只保留最后一次失败的 GetBaseException().Message。
        Failure = error is InputReceiverLaunchFallbackException
            ? error.Message
            : error.GetBaseException().Message;
        _failed = true;
        StopSession();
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
        _gameMouseState.Reset();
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

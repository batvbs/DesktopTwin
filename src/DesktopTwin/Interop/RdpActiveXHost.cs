using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DesktopTwin.Models;
using DesktopTwin.Services;
using DrawingSize = System.Drawing.Size;
using DesktopTwin.Localization;

namespace DesktopTwin.Interop;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2201", Justification = "COM adapters surface HRESULT failures as COMException for optional capability probes.")]
internal sealed class RdpActiveXHost : AxHost
{
    private const string RdpClientClsid = "A0C63C30-F08D-4AB4-907C-34905D770C7D";
    private const short VariantFalse = 0;
    private const short VariantTrue = -1;
    private const int RedirectAudioToClient = 0;
    private const int DisableRemoteAudio = 2;

    private static readonly RemoteKey LeftWindowsKey = new(0x5B, IsExtended: true);
    private static readonly RemoteKey DKey = new(0x20, IsExtended: false);
    private static readonly RemoteKey TabKey = new(0x0F, IsExtended: false);
    private ConnectionPointCookie? _eventCookie;
    private RdpEventSink? _eventSink;
    private bool _connectionAttemptInProgress;
    private bool _connectionFailureReported;
    private ChildSessionConnectionFailedEventArgs? _lastConnectionDiagnostic;
    private bool _disconnectRequested;
    private bool _sendSystemShortcutsToRemote = true;
    private bool _audioMuted;
    internal bool AbsoluteMouseModeResetAccepted { get; private set; }
    internal bool LoginComplete => _displayReady;

    private bool _smartSizingEnabled = true;
    private bool _displayReady;
    private readonly RdpDisplayRequestController _displayRequests;
    internal DrawingSize? ReportedDesktopSize { get; private set; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal uint DesktopScaleFactor { get; set; } = 100;
    internal event EventHandler? DesktopSizeChanged;
    private readonly RdpSmartSizingController _smartSizing;
    private bool _inputBlocked;
    private Func<(string UserName, string Domain, string Password)?>? _credentialProvider;

    internal event EventHandler<ChildSessionConnectionFailedEventArgs>? ConnectionFailed;

    internal event EventHandler? LoginCompleted;
    internal event EventHandler? ConnectionStateChanged;

    internal ChildSessionConnectionFailedEventArgs? LastConnectionDiagnostic =>
        _lastConnectionDiagnostic;

    internal RdpActiveXHost()
        : base(RdpClientClsid)
    {
        _smartSizing = new RdpSmartSizingController(
            ApplySmartSizing,
            callback => BeginInvoke(callback),
            RefreshSmartSizing);
        _displayRequests = new RdpDisplayRequestController(ApplyDesktopDisplay, TimeProvider.System);
        Dock = DockStyle.Fill;
    }

    internal int ConnectedState
    {
        get
        {
            if (!IsHandleCreated)
            {
                return 0;
            }

            return Convert.ToInt32(
                GetComProperty(GetRequiredOcx(), "Connected"),
                CultureInfo.InvariantCulture);
        }
    }

    internal void SetCredentialProvider(
        Func<(string UserName, string Domain, string Password)?>? provider)
    {
        _credentialProvider = provider;
    }

    internal void ConnectToChildSession(DrawingSize desktopSize)
    {
        if (ConnectedState != 0)
        {
            return;
        }

        ChildSessionNativeMethods.ClearRdpInputWindowCache(Handle);
        var client = GetRequiredOcx();
        _displayReady = false;
        _displayRequests.Reset();
        ReportedDesktopSize = null;
        var width = Math.Clamp(desktopSize.Width, 200, 8192);
        var height = Math.Clamp(desktopSize.Height, 200, 8192);

        SetComProperty(client, "Server", "127.0.0.1");
        SetComProperty(client, "DesktopWidth", width);
        SetComProperty(client, "DesktopHeight", height);
        SetComProperty(client, "ColorDepth", 32);
        SetComProperty(client, "ConnectingText", Locale.Get("Rdp.ConnectingText"));
        SetComProperty(client, "DisconnectedText", Locale.Get("Rdp.DisconnectedText"));

        var securedSettings = GetComProperty(client, "SecuredSettings2")
            ?? throw new COMException(Locale.Get("Rdp.Error.SecuredSettings"));
        RunComStep(Locale.Get("Rdp.Step.ShortcutTarget"), () =>
        {
            var hookMode = _sendSystemShortcutsToRemote ? 1 : 0;
            SetComProperty(securedSettings, "KeyboardHookMode", hookMode);

            try
            {
                var actual = GetComProperty(securedSettings, "KeyboardHookMode");
                AppLog.Info($"KeyboardHookMode 已写入 {hookMode}，读回 {actual ?? "(空)"}。");
            }
            catch (Exception exception) when (exception is COMException
                                                  or MissingMemberException
                                                  or InvalidCastException)
            {
                AppLog.Warn("KeyboardHookMode 读回失败，无法确认是否生效。", exception);
            }
        });
        RunComStep(Locale.Get("Rdp.Step.AudioRedirection"), () =>
            SetComProperty(
                securedSettings,
                "AudioRedirectionMode",
                _audioMuted ? DisableRemoteAudio : RedirectAudioToClient));

        var advancedSettings = GetComProperty(client, "AdvancedSettings7")
            ?? throw new COMException(Locale.Get("Rdp.Error.AdvancedSettings"));
        ApplyReconnectPolicy(advancedSettings);
        ApplyAbsoluteMouseMode(client, advancedSettings);
        RunComStep(Locale.Get("Rdp.Step.Port"), () =>
            SetComProperty(
                advancedSettings,
                "RDPPort",
                ChildSessionNativeMethods.GetConfiguredRdpPort()));
        RunComStep(Locale.Get("Rdp.Step.CredSsp"), () =>
            SetComProperty(advancedSettings, "EnableCredSspSupport", true));
        RunComStep(Locale.Get("Rdp.Step.RemoteWindowsKey"), () =>
            SetComProperty(advancedSettings, "EnableWindowsKey", 1));
        _smartSizing.Reset();
        _smartSizing.Apply(_smartSizingEnabled);

        object connectToChildSession = true;
        RunComStep(Locale.Get("Rdp.Step.ChildSession"), () =>
        {
            var extendedSettings = (IMsRdpExtendedSettings)client;
            TrySetExtendedProperty(extendedSettings, "EnableZoom", true);
            TrySetExtendedProperty(extendedSettings, nameof(DesktopScaleFactor), DesktopScaleFactor);
            TrySetExtendedProperty(extendedSettings, "DeviceScaleFactor", (uint)100);
            var accepted = RdpLocalGraphicsOptions.Apply((name, enabled) =>
            {
                object value = enabled;
                extendedSettings.set_Property(name, ref value);
            });
            AppLog.Info($"本机画面加速：共享帧缓冲属性接受={accepted.FrameBuffer}，"
                + $"硬件解码属性接受={accepted.HardwareDecoding}。属性接受不代表运行时已经启用。");
            extendedSettings.set_Property("ConnectToChildSession", ref connectToChildSession);
        });

        ApplyCredentials(client);

        _disconnectRequested = false;
        _connectionAttemptInProgress = true;
        _connectionFailureReported = false;
        _lastConnectionDiagnostic = null;
        try
        {
            RunComStep(Locale.Get("Rdp.Step.Connect"), () => InvokeComMethod(client, "Connect"));
        }
        catch
        {
            _connectionAttemptInProgress = false;
            throw;
        }
    }

    internal void SendShowDesktopShortcut()
    {
        KeyStroke[] strokes =
        [
            new KeyStroke(LeftWindowsKey, IsKeyUp: false),
            new KeyStroke(DKey, IsKeyUp: false),
            new KeyStroke(DKey, IsKeyUp: true),
            new KeyStroke(LeftWindowsKey, IsKeyUp: true)
        ];

        SendShortcut(strokes, "Win+D");
    }

    internal void SendTaskViewShortcut()
    {
        KeyStroke[] strokes =
        [
            new KeyStroke(LeftWindowsKey, IsKeyUp: false),
            new KeyStroke(TabKey, IsKeyUp: false),
            new KeyStroke(TabKey, IsKeyUp: true),
            new KeyStroke(LeftWindowsKey, IsKeyUp: true)
        ];

        SendShortcut(strokes, "Win+Tab");
    }

    internal void SetSmartSizing(bool enabled)
    {
        _smartSizingEnabled = enabled;
        if (!IsHandleCreated)
        {
            return;
        }

        if (!_smartSizing.Apply(enabled))
        {
            return;
        }

        if (ConnectedState != 1 || !IsHandleCreated)
        {
            return;
        }

        _smartSizing.ScheduleRefresh();
    }

    private void ApplySmartSizing(bool enabled)
    {
        var advancedSettings = GetAdvancedSettings();
        RunComStep(Locale.Get("Rdp.Step.DisplayScale"), () =>
            SetComProperty(advancedSettings, "SmartSizing", enabled));
    }

    private object GetAdvancedSettings() => GetComProperty(GetRequiredOcx(), "AdvancedSettings7")
        ?? throw new COMException(Locale.Get("Rdp.Error.AdvancedSettings"));

    internal bool UpdateDesktopDisplay(RdpDisplaySettings settings)
    {
        if (!_displayReady || ConnectedState != 1) return true;
        try
        {
            if (_displayRequests.Request(settings, ReportedDesktopSize))
                AppLog.Info($"已请求窗口桌面尺寸 {settings.DesktopSize.Width}×{settings.DesktopSize.Height}，"
                    + $"DPI={settings.ScaleFactor}%；实际尺寸等待 RDP 回调确认。");
            return true;
        }
        catch (Exception error) when (error is COMException or MissingMemberException
            || error is TargetInvocationException { InnerException: COMException })
        {
            AppLog.Warn("RDP 未接受窗口分辨率更新，保留当前桌面与等比显示，不自动重连。", error);
            return false;
        }
    }

    private void ApplyDesktopDisplay(RdpDisplaySettings settings) =>
        InvokeComMethod(GetRequiredOcx(), "UpdateSessionDisplaySettings",
            (uint)settings.DesktopSize.Width, (uint)settings.DesktopSize.Height,
            settings.PhysicalWidth, settings.PhysicalHeight, (uint)0, settings.ScaleFactor, (uint)100);

    private void RefreshSmartSizing()
    {
        if (IsDisposed || Disposing || !IsHandleCreated || ConnectedState != 1
            || Width <= 1 || Height <= 1)
        {
            return;
        }

        var size = Size;
        Size = new DrawingSize(size.Width - 1, size.Height);
        Size = size;
    }

    internal void SetSendSystemShortcutsToRemote(bool enabled)
    {
        _sendSystemShortcutsToRemote = enabled;
    }

    internal void SetAudioMuted(bool muted)
    {
        _audioMuted = muted;
    }

    private static void ApplyReconnectPolicy(object advancedSettings) =>
        SetComProperty(advancedSettings, "EnableAutoReconnect", false);

    private void ApplyAbsoluteMouseMode(object client, object advancedSettings)
    {
        var extendedSettings = (IMsRdpExtendedSettings)client;
        AbsoluteMouseModeResetAccepted = RdpAbsoluteMouseOptions.Reset(
            enabled =>
            {
                object value = enabled;
                extendedSettings.set_Property("AllowRelativeMouseMode", ref value);
            },
            enabled => SetComProperty(advancedSettings, "RelativeMouseMode", enabled));
        AppLog.Info($"原生 RDP 保持绝对模式，复位属性接受={AbsoluteMouseModeResetAccepted}。");
    }

    internal void SetInputBlocked(bool blocked)
    {
        _inputBlocked = blocked;
        if (!IsHandleCreated)
        {
            AppLog.Info($"SetInputBlocked: blocked={blocked}，控件句柄未创建，仅记录期望状态。");
            return;
        }

        ChildSessionNativeMethods.SetRdpInputWindowEnabled(Handle, !blocked);

        if (!blocked && ConnectedState == 1)
        {
            var focused = ChildSessionNativeMethods.TryFocusRdpInputWindow(Handle);
            AppLog.Info(
                $"SetInputBlocked: blocked={blocked}，解除后焦点归还输入窗口 {(focused ? "成功" : "失败")}，"
                + $"前台窗口 0x{ChildSessionNativeMethods.GetForegroundWindow():X}。");
        }
        else
        {
            AppLog.Info($"SetInputBlocked: blocked={blocked}，控件句柄 0x{Handle:X}。");
        }
    }

    internal void DisconnectSession() => _ = DisconnectCore();

    private bool DisconnectCore()
    {
        if (IsHandleCreated)
        {
            ChildSessionNativeMethods.ClearRdpInputWindowCache(Handle);
        }

        if (ConnectedState == 0)
        {
            return false;
        }

        _disconnectRequested = true;
        try
        {
            InvokeComMethod(GetRequiredOcx(), "Disconnect");
            return true;
        }
        catch
        {
            _disconnectRequested = false;
            throw;
        }
    }

    internal bool IsInputWindowFocused()
    {
        return ConnectedState == 1
               && ChildSessionNativeMethods.IsRdpInputWindowFocused(Handle);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _smartSizing.Reset();
        if (IsHandleCreated)
        {
            ChildSessionNativeMethods.ClearRdpInputWindowCache(Handle);
        }

        base.OnHandleDestroyed(e);
    }

    protected override void CreateSink()
    {
        base.CreateSink();

        _eventSink = new RdpEventSink(this);
        var ocx = GetOcx()
                  ?? throw new InvalidOperationException(
                      Locale.Get("Rdp.Error.SinkNotReady"));
        _eventCookie = new ConnectionPointCookie(
            ocx,
            _eventSink,
            typeof(IMsTscAxEvents));
    }

    protected override void DetachSink()
    {
        try
        {
            _eventCookie?.Disconnect();
            _eventCookie = null;
            _eventSink = null;
        }
        finally
        {
            base.DetachSink();
        }
    }

    private void SendShortcut(KeyStroke[] strokes, string displayName)
    {
        if (ConnectedState != 1)
        {
            throw new InvalidOperationException(
                Locale.Format("Rdp.Error.CannotSend", displayName));
        }

        if (_inputBlocked)
        {
            ChildSessionNativeMethods.SetRdpInputWindowEnabled(Handle, true);
        }

        try
        {
            if (!ChildSessionNativeMethods.TryFocusRdpInputWindow(Handle))
            {
                throw new InvalidOperationException(Locale.Get("Rdp.Error.CannotFocus"));
            }

            RunComStep($"向 Child Session 发送 {displayName}", () => SendKeyStrokes(strokes));
        }
        finally
        {
            if (_inputBlocked)
            {
                ChildSessionNativeMethods.SetRdpInputWindowEnabled(Handle, false);
            }
        }
    }

    private void SendKeyStrokes(KeyStroke[] strokes)
    {
        var keyUpStates = new short[strokes.Length];
        var keyData = new int[strokes.Length];

        for (var index = 0; index < strokes.Length; index++)
        {
            var stroke = strokes[index];
            keyUpStates[index] = stroke.IsKeyUp ? VariantTrue : VariantFalse;
            keyData[index] = CreateRdpScanCode(stroke.Key);
        }

        var nonScriptableClient = (IMsRdpClientNonScriptable)GetRequiredOcx();
        nonScriptableClient.SendKeys(
            strokes.Length,
            ref keyUpStates[0],
            ref keyData[0]);
    }

    private static int CreateRdpScanCode(RemoteKey key)
    {
        const int extendedScanCodeFlag = 0x0100;
        return key.ScanCode | (key.IsExtended ? extendedScanCodeFlag : 0);
    }

    private void OnLoginComplete()
    {
        _displayReady = true;
        _displayRequests.Reset();
        try
        {
            var client = GetRequiredOcx();
            var width = Convert.ToInt32(GetComProperty(client, "DesktopWidth"), CultureInfo.InvariantCulture);
            var height = Convert.ToInt32(GetComProperty(client, "DesktopHeight"), CultureInfo.InvariantCulture);
            if (width > 0 && height > 0)
            {
                ReportedDesktopSize = new DrawingSize(width, height);
                DesktopSizeChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception error) when (error is COMException
            || error is TargetInvocationException { InnerException: COMException })
        {
            AppLog.Warn("登录后读取远端桌面尺寸失败，等待尺寸回调。", error);
        }
        _connectionAttemptInProgress = false;
        _connectionFailureReported = false;
        _lastConnectionDiagnostic = null;
        LoginCompleted?.Invoke(this, EventArgs.Empty);
        _smartSizing.ScheduleRefresh();
    }

    private void OnDisconnected(int disconnectReason)
    {
        _displayReady = false;
        var failedWhileConnecting = _connectionAttemptInProgress;
        _connectionAttemptInProgress = false;

        if (_disconnectRequested)
        {
            _disconnectRequested = false;
            return;
        }

        var extendedDisconnectReason = TryGetExtendedDisconnectReason();
        if (_connectionFailureReported
            || (!failedWhileConnecting
                && IsNormalDisconnect(disconnectReason, extendedDisconnectReason)))
        {
            return;
        }

        var errorDescription = TryGetErrorDescription(
            disconnectReason,
            extendedDisconnectReason);
        var failureTitle = failedWhileConnecting
            ? "RDP 连接失败"
            : "RDP 连接意外断开";
        var message = string.IsNullOrWhiteSpace(errorDescription)
            ? $"{failureTitle}。\n\n断开原因：{FormatErrorCode(disconnectReason)}\n扩展原因：{FormatErrorCode(extendedDisconnectReason)}"
            : $"{failureTitle}：{errorDescription}\n\n断开原因：{FormatErrorCode(disconnectReason)}\n扩展原因：{FormatErrorCode(extendedDisconnectReason)}";

        ReportConnectionFailure(
            message,
            disconnectReason,
            extendedDisconnectReason);
    }

    private void OnFatalError(int errorCode)
    {
        _connectionAttemptInProgress = false;
        if (_disconnectRequested)
        {
            return;
        }

        ReportConnectionFailure(
            $"RDP 客户端发生致命错误：{GetFatalErrorDescription(errorCode)}\n\n错误代码：{FormatErrorCode(errorCode)}",
            errorCode);
    }

    private void OnLogonError(int errorCode)
    {
        if (_disconnectRequested)
        {
            return;
        }

        var message =
            $"RDP 登录阶段：{GetLogonErrorDescription(errorCode)}\n\n错误代码：{FormatErrorCode(errorCode)}";
        if (IsNonTerminalLogonEvent(errorCode))
        {
            _lastConnectionDiagnostic =
                new ChildSessionConnectionFailedEventArgs(message, errorCode);
            return;
        }

        _connectionAttemptInProgress = false;
        ReportConnectionFailure(
            message.Replace("RDP 登录阶段：", "RDP 登录失败：", StringComparison.Ordinal),
            errorCode);
    }

    private int TryGetExtendedDisconnectReason()
    {
        try
        {
            return Convert.ToInt32(
                GetComProperty(GetRequiredOcx(), "ExtendedDisconnectReason"),
                CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is COMException
                                              or TargetInvocationException
                                              or InvalidOperationException)
        {
            return 0;
        }
    }

    private string? TryGetErrorDescription(
        int disconnectReason,
        int extendedDisconnectReason)
    {
        try
        {
            return Convert.ToString(
                InvokeComMethod(
                    GetRequiredOcx(),
                    "GetErrorDescription",
                    disconnectReason,
                    extendedDisconnectReason),
                CultureInfo.CurrentCulture);
        }
        catch (Exception exception) when (exception is COMException
                                              or TargetInvocationException
                                              or InvalidOperationException)
        {
            return null;
        }
    }

    private void ReportConnectionFailure(
        string message,
        int errorCode,
        int? extendedErrorCode = null)
    {
        if (_connectionFailureReported)
        {
            return;
        }

        _connectionFailureReported = true;
        ConnectionFailed?.Invoke(
            this,
            new ChildSessionConnectionFailedEventArgs(
                message,
                errorCode,
                extendedErrorCode));
    }

    private static bool IsNormalDisconnect(
        int disconnectReason,
        int extendedDisconnectReason)
    {
        return disconnectReason is 1 or 2 or 3
               && extendedDisconnectReason is 0 or 1 or 2;
    }

    private static string FormatErrorCode(int errorCode)
    {
        return $"{errorCode} (0x{unchecked((uint)errorCode):X8})";
    }

    private static string GetFatalErrorDescription(int errorCode)
    {
        return errorCode switch
        {
            0 => "发生未知错误。",
            1 => "发生内部错误（1）。",
            2 => "内存不足。",
            3 => "无法创建 RDP 窗口。",
            4 => "发生内部错误（2）。",
            5 => "RDP 客户端进入了无效状态。",
            6 => "发生内部错误（4）。",
            7 => "建立客户端连接时发生不可恢复的错误。",
            100 => "Windows 套接字初始化失败。",
            _ => "发生未识别的致命错误。"
        };
    }

    private static string GetLogonErrorDescription(int errorCode)
    {
        return errorCode switch
        {
            -7 => "Winlogon 正在显示“拒绝断开现有会话”对话框。",
            -6 => "Winlogon 正在显示“无权限”对话框。",
            -5 => "Winlogon 正在显示会话争用选项。",
            -4 => "Winlogon 正在显示重新连接选项。",
            -3 => "Winlogon 已静默终止登录。",
            -1 => "访问被拒绝。",
            0 => "登录凭据无效。",
            1 => "密码已过期，必须先修改密码。",
            2 => "登录或登录后的处理发生错误。",
            3 => "RDP 客户端正在显示登录警告。",
            unchecked((int)0xC000006D) => "用户名或身份验证信息无效。",
            unchecked((int)0xC000006E) => "身份验证受到用户账户限制。",
            unchecked((int)0xC0000224) => "密码已过期，必须先修改密码。",
            _ => "登录阶段发生未识别的错误或事件。"
        };
    }

    private static bool IsNonTerminalLogonEvent(int errorCode)
    {
        return errorCode is -5 or -4 or -2 or 3;
    }

    private object GetRequiredOcx()
    {
        if (!IsHandleCreated)
        {
            _ = Handle;
        }

        return GetOcx()
               ?? throw new InvalidOperationException(
                   "RDP ActiveX 控件尚未完成初始化，无法访问 COM 实例。");
    }

    private static object? GetComProperty(object target, string propertyName)
    {
        return target.GetType().InvokeMember(
            propertyName,
            BindingFlags.GetProperty,
            binder: null,
            target,
            args: null,
            CultureInfo.InvariantCulture);
    }

    private static void SetComProperty(object target, string propertyName, object value)
    {
        target.GetType().InvokeMember(
            propertyName,
            BindingFlags.SetProperty,
            binder: null,
            target,
            [value],
            CultureInfo.InvariantCulture);
    }

    private static void TrySetExtendedProperty(
        IMsRdpExtendedSettings extendedSettings,
        string propertyName,
        object value)
    {
        try
        {
            extendedSettings.set_Property(propertyName, ref value);
        }
        catch (COMException)
        {
        }
    }

    private void ApplyCredentials(object client)
    {
        var credential = _credentialProvider?.Invoke();
        if (credential is not { } value || string.IsNullOrWhiteSpace(value.UserName))
        {
            AppLog.Info("自动登录：本次连接没有可用凭据，将走交互式输入。");
            return;
        }

        AppLog.Info(
            $"自动登录：已提供凭据（用户 {value.UserName}，"
            + $"域 {(string.IsNullOrEmpty(value.Domain) ? "空" : value.Domain)}，"
            + $"密码长度 {value.Password?.Length ?? 0}）。");

        try
        {
            SetComProperty(client, "UserName", value.UserName);
        }
        catch (Exception exception) when (IsCredentialStepException(exception))
        {
            AppLog.Warn("设置 RDP 登录用户名失败，将退回手动输入。", exception);
        }

        if (!string.IsNullOrWhiteSpace(value.Domain))
        {
            try
            {
                SetComProperty(client, "Domain", value.Domain);
            }
            catch (Exception exception) when (IsCredentialStepException(exception))
            {
                AppLog.Warn("设置 RDP 登录域失败，将退回手动输入。", exception);
            }
        }

        if (string.IsNullOrEmpty(value.Password))
        {
            return;
        }

        try
        {
            ((IMsRdpClientNonScriptable)client).put_ClearTextPassword(value.Password);
        }
        catch (Exception exception) when (IsCredentialStepException(exception))
        {
            AppLog.Warn("设置 RDP 登录密码失败，将退回手动输入。", exception);
        }
    }

    private static bool IsCredentialStepException(Exception exception) =>
        exception.GetBaseException() is COMException
            or InvalidCastException
            or TargetInvocationException
            or MissingMemberException
            or InvalidOperationException;

    private static object? InvokeComMethod(object target, string methodName, params object[]? args)
    {
        return target.GetType().InvokeMember(
            methodName,
            BindingFlags.InvokeMethod,
            binder: null,
            target,
            args,
            CultureInfo.InvariantCulture);
    }

    private static void RunComStep(string stepName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            var actualException = exception.GetBaseException();
            if (actualException is COMException comException)
            {
                throw new COMException(
                    Locale.Format("Rdp.Step.Failed", stepName, comException.Message),
                    comException.ErrorCode);
            }

            throw;
        }
    }

    [ComImport]
    [Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    [TypeLibType(TypeLibTypeFlags.FDispatchable)]
    private interface IMsTscAxEvents
    {
        [DispId(1)]
        void OnConnecting();

        [DispId(2)]
        void OnConnected();

        [DispId(3)]
        void OnLoginComplete();

        [DispId(4)]
        void OnDisconnected([In] int disconnectReason);

        [DispId(5)]
        void OnEnterFullScreenMode();

        [DispId(6)]
        void OnLeaveFullScreenMode();

        [DispId(7)]
        void OnChannelReceivedData(
            [In, MarshalAs(UnmanagedType.BStr)] string channelName,
            [In, MarshalAs(UnmanagedType.BStr)] string data);

        [DispId(8)]
        void OnRequestGoFullScreen();

        [DispId(9)]
        void OnRequestLeaveFullScreen();

        [DispId(10)]
        void OnFatalError([In] int errorCode);

        [DispId(11)]
        void OnWarning([In] int warningCode);

        [DispId(12)]
        void OnRemoteDesktopSizeChange([In] int width, [In] int height);

        [DispId(13)]
        void OnIdleTimeoutNotification();

        [DispId(14)]
        void OnRequestContainerMinimize();

        [DispId(15)]
        void OnConfirmClose([Out] out bool allowClose);

        [DispId(16)]
        void OnReceivedTSPublicKey(
            [In, MarshalAs(UnmanagedType.BStr)] string publicKey,
            [Out] out bool continueLogon);

        [DispId(17)]
        void OnAutoReconnecting(
            [In] int disconnectReason,
            [In] int attemptCount,
            [Out] out AutoReconnectContinueState continueStatus);

        [DispId(18)]
        void OnAuthenticationWarningDisplayed();

        [DispId(19)]
        void OnAuthenticationWarningDismissed();

        [DispId(20)]
        void OnRemoteProgramResult(
            [In, MarshalAs(UnmanagedType.BStr)] string remoteProgram,
            [In] RemoteProgramResult error,
            [In] bool isExecutable);

        [DispId(21)]
        void OnRemoteProgramDisplayed(
            [In] bool displayed,
            [In] uint displayInformation);

        [DispId(29)]
        void OnRemoteWindowDisplayed(
            [In] bool displayed,
            [In] ref RemotableHandle windowHandle,
            [In] RemoteWindowDisplayedAttribute windowAttribute);

        [DispId(22)]
        void OnLogonError([In] int errorCode);

        [DispId(23)]
        void OnFocusReleased([In] int direction);

        [DispId(24)]
        void OnUserNameAcquired(
            [In, MarshalAs(UnmanagedType.BStr)] string userName);

        [DispId(26)]
        void OnMouseInputModeChanged([In, MarshalAs(UnmanagedType.VariantBool)] bool isRelativeMouseMode);

        [DispId(28)]
        void OnServiceMessageReceived(
            [In, MarshalAs(UnmanagedType.BStr)] string serviceMessage);

        [DispId(30)]
        void OnConnectionBarPullDown();

        [DispId(32)]
        void OnNetworkStatusChanged(
            [In] uint qualityLevel,
            [In] int bandwidth,
            [In] int roundTripTime);

        [DispId(35)]
        void OnDevicesButtonPressed();

        [DispId(33)]
        void OnAutoReconnected();

        [DispId(34)]
        void OnAutoReconnecting2(
            [In] int disconnectReason,
            [In] bool networkAvailable,
            [In] int attemptCount,
            [In] int maxAttemptCount);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RdpEventSink(RdpActiveXHost owner) : IMsTscAxEvents
    {
        public void OnConnecting()
        {
            owner.ConnectionStateChanged?.Invoke(owner, EventArgs.Empty);
        }

        public void OnConnected()
        {
            owner.ConnectionStateChanged?.Invoke(owner, EventArgs.Empty);
        }

        public void OnLoginComplete()
        {
            owner.OnLoginComplete();
        }

        public void OnDisconnected(int disconnectReason)
        {
            try { owner.OnDisconnected(disconnectReason); }
            finally { owner.ConnectionStateChanged?.Invoke(owner, EventArgs.Empty); }
        }

        public void OnEnterFullScreenMode()
        {
        }

        public void OnLeaveFullScreenMode()
        {
        }

        public void OnChannelReceivedData(string channelName, string data)
        {
        }

        public void OnRequestGoFullScreen()
        {
        }

        public void OnRequestLeaveFullScreen()
        {
        }

        public void OnFatalError(int errorCode)
        {
            owner.OnFatalError(errorCode);
        }

        public void OnWarning(int warningCode)
        {
        }

        public void OnRemoteDesktopSizeChange(int width, int height)
        {
            if (width <= 0 || height <= 0) return;
            var size = new DrawingSize(width, height);
            if (owner.ReportedDesktopSize == size) return;
            owner.ReportedDesktopSize = size;
            AppLog.Info($"RDP 确认桌面尺寸 {width}×{height}。");
            owner.DesktopSizeChanged?.Invoke(owner, EventArgs.Empty);
            if (owner._displayReady) owner._smartSizing.ScheduleRefresh();
        }

        public void OnIdleTimeoutNotification()
        {
        }

        public void OnRequestContainerMinimize()
        {
        }

        public void OnConfirmClose(out bool allowClose)
        {
            allowClose = true;
        }

        public void OnReceivedTSPublicKey(
            string publicKey,
            out bool continueLogon)
        {
            continueLogon = true;
        }

        public void OnAutoReconnecting(
            int disconnectReason,
            int attemptCount,
            out AutoReconnectContinueState continueStatus)
        {
            continueStatus = AutoReconnectContinueState.Stop;
        }

        public void OnAuthenticationWarningDisplayed()
        {
        }

        public void OnAuthenticationWarningDismissed()
        {
        }

        public void OnRemoteProgramResult(
            string remoteProgram,
            RemoteProgramResult error,
            bool isExecutable)
        {
        }

        public void OnRemoteProgramDisplayed(
            bool displayed,
            uint displayInformation)
        {
        }

        public void OnRemoteWindowDisplayed(
            bool displayed,
            ref RemotableHandle windowHandle,
            RemoteWindowDisplayedAttribute windowAttribute)
        {
        }

        public void OnLogonError(int errorCode)
        {
            owner.OnLogonError(errorCode);
        }

        public void OnFocusReleased(int direction)
        {
        }

        public void OnUserNameAcquired(string userName)
        {
        }

        public void OnMouseInputModeChanged(bool isRelativeMouseMode)
        {
            AppLog.Info($"RDP 鼠标输入模式回调：相对模式={isRelativeMouseMode}。");
        }

        public void OnServiceMessageReceived(string serviceMessage)
        {
        }

        public void OnConnectionBarPullDown()
        {
        }

        public void OnNetworkStatusChanged(
            uint qualityLevel,
            int bandwidth,
            int roundTripTime)
        {
        }

        public void OnDevicesButtonPressed()
        {
        }

        public void OnAutoReconnected()
        {
            owner.OnLoginComplete();
        }

        public void OnAutoReconnecting2(
            int disconnectReason,
            bool networkAvailable,
            int attemptCount,
            int maxAttemptCount)
        {
        }
    }

    private enum AutoReconnectContinueState
    {
        Automatic,
        Stop,
        Manual
    }

    private enum RemoteProgramResult
    {
        Ok,
        Locked,
        ProtocolError,
        NotInWhitelist,
        NetworkPathDenied,
        FileNotFound,
        Failure,
        HookNotLoaded
    }

    private enum RemoteWindowDisplayedAttribute
    {
        None,
        WindowDisplayed,
        ShellIconDisplayed
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RemotableHandle
    {
        internal int Context;
        internal RemotableHandleUnion Value;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RemotableHandleUnion
    {
        [FieldOffset(0)]
        internal int InProcessHandle;

        [FieldOffset(0)]
        internal int RemoteHandle;
    }

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        void set_Property(
            [In, MarshalAs(UnmanagedType.BStr)] string propertyName,
            [In, MarshalAs(UnmanagedType.Struct)] ref object value);

        [return: MarshalAs(UnmanagedType.Struct)]
        object get_Property([In, MarshalAs(UnmanagedType.BStr)] string propertyName);
    }

    [ComImport]
    [Guid("2F079C4C-87B2-4AFD-97AB-20CDB43038AE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpClientNonScriptable
    {
        void put_ClearTextPassword([In, MarshalAs(UnmanagedType.BStr)] string value);

        void put_PortablePassword([In, MarshalAs(UnmanagedType.BStr)] string value);

        [return: MarshalAs(UnmanagedType.BStr)]
        string get_PortablePassword();

        void put_PortableSalt([In, MarshalAs(UnmanagedType.BStr)] string value);

        [return: MarshalAs(UnmanagedType.BStr)]
        string get_PortableSalt();

        void put_BinaryPassword([In, MarshalAs(UnmanagedType.BStr)] string value);

        [return: MarshalAs(UnmanagedType.BStr)]
        string get_BinaryPassword();

        void put_BinarySalt([In, MarshalAs(UnmanagedType.BStr)] string value);

        [return: MarshalAs(UnmanagedType.BStr)]
        string get_BinarySalt();

        void ResetPassword();

        void NotifyRedirectDeviceChange(nuint wParam, nint lParam);

        void SendKeys(
            int numKeys,
            [In] ref short keyUpStates,
            [In] ref int keyData);
    }

    private readonly record struct RemoteKey(int ScanCode, bool IsExtended);

    private readonly record struct KeyStroke(RemoteKey Key, bool IsKeyUp);
}

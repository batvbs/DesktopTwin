using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using DesktopTwin.Models;
using DesktopTwin.Services;
using DrawingSize = System.Drawing.Size;
using DesktopTwin.Localization;

namespace DesktopTwin.Interop;

/// <summary>
/// 观看模式只需要对现有 RDP 连接施加输入阻断，不暴露建连、登录或重连能力。
/// 生产实现是 <see cref="RdpActiveXHost"/>；测试可替换这个最窄接口。
/// </summary>
internal interface IRdpInputWindowController
{
    int ConnectedState { get; }

    RdpInputWindowApplyResult SetInputBlocked(bool blocked);
}

internal sealed class RdpActiveXHost : AxHost, IRdpInputWindowController
{
    // Windows 上可用的非脚本化 RDP ActiveX 控件：优先 version 11，Server 2016 回退 version 10。
    internal const string RdpClientClsidVersion11 = "A0C63C30-F08D-4AB4-907C-34905D770C7D";
    internal const string RdpClientClsidVersion10 = "8B918B82-7985-4C24-89DF-C33AD2BBFBCD";
    private static readonly string[] RdpClientClsidCandidates =
        [RdpClientClsidVersion11, RdpClientClsidVersion10];
    private static readonly object RdpClientClsidLock = new();
    private static string? _resolvedRdpClientClsid;
    // SendKeys 的 pbArrayKeyUp 是 2 字节 VARIANT_BOOL 数组。
    private const short VariantFalse = 0;
    private const short VariantTrue = -1;

    private const int RedirectAudioToClient = 0;
    private const int DisableRemoteAudio = 2;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);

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

    /// <summary>
    /// 是否要求把 RDP 剪贴板重定向隔离在子会话内。只有启用 MCP 时才需要；
    /// 由服务在挂载控件时注入读取器，连接时再取值，默认保留 RDP 原有行为。
    /// </summary>
    private Func<bool>? _clipboardIsolationProvider;

    /// <summary>
    /// 待重连的代际号。取消（DisconnectSession / ResetDisconnectState）时自增，
    /// 让已经排上、还在等「会话释放」的那次重连作废——否则它醒来后照样去连，
    /// 把刚刚发起的断开又接回来。
    /// </summary>
    private int _reconnectGeneration;
    private DrawingSize? _pendingReconnectDesktopSize;
    private bool _pendingReconnectRequiresSettings;
    private bool _pendingReconnectExactSize;
    private bool _reconnectAfterLoginScheduled;

    /// <summary>
    /// 登录完成时是否仍需要执行延迟重连（尺寸不同或设置变更）。
    /// 尺寸已匹配且没有设置变更时，待办只需消费，不应阻止设置完成上报。
    /// </summary>
    internal bool NeedsDeferredReconnect =>
        _pendingReconnectDesktopSize is { } pending
        && (_pendingReconnectRequiresSettings
            || _desktopSizeFromPropertyReadback
            || ReportedDesktopSize is not { } reported
            || PendingSizeDiffers(pending, reported));

    private bool PendingSizeDiffers(DrawingSize pending, DrawingSize reported) =>
        _pendingReconnectExactSize
            ? pending.Width != reported.Width || pending.Height != reported.Height
            : Math.Abs(pending.Width - reported.Width) > 2
              || Math.Abs(pending.Height - reported.Height) > 2;
    private bool _smartSizingEnabled = true;

    /// <summary>
    /// 当前是否使用固定分辨率。固定模式下远端桌面尺寸就是用户设置的物理像素，
    /// 连接时必须按 100% 缩放提交，不能再让本机 DPI 改写桌面尺寸。
    /// </summary>
    private bool _fixedResolution;
    private readonly RdpSmartSizingController _smartSizing;
    private bool _displayReady;
    private int _initialDesktopWidth;
    private int _initialDesktopHeight;
    private bool _localGraphicsEnabled;
    private readonly RdpDisplayRequestController _displayRequests;
    internal DrawingSize? ReportedDesktopSize { get; private set; }

    /// <summary>
    /// 每次 RDP 回报的桌面尺寸发生变化时递增。调用方在发出尺寸请求前
    /// 记下版本，只有看到更新的版本才能确认“请求之后产生”的报告。
    /// </summary>
    internal long DesktopSizeReportVersion { get; private set; }

    /// <summary>
    /// 当前 ReportedDesktopSize 是否来自实时回调，而不是连接初始属性读回。
    /// </summary>
    internal bool ReportedDesktopSizeIsLive =>
        _liveDesktopSizeReported && !_desktopSizeFromPropertyReadback;

    private bool UpdateReportedDesktopSize(DrawingSize? size)
    {
        if (ReportedDesktopSize == size)
        {
            return false;
        }

        ReportedDesktopSize = size;
        DesktopSizeReportVersion++;
        return true;
    }

    /// <summary>
    /// 记录一次实时尺寸回调。即使尺寸与缓存相同，也要推进报告版本：
    /// 这是一份“请求之后产生”的新证据，等待确认的逻辑不能把它当旧报告。
    /// 返回尺寸是否发生变化（只有变化时才需要通知订阅者）。
    /// </summary>
    internal bool NoteLiveDesktopSizeReport(DrawingSize size)
    {
        _liveDesktopSizeReported = true;
        _desktopSizeFromPropertyReadback = false;
        if (ReportedDesktopSize == size)
        {
            DesktopSizeReportVersion++;
            return false;
        }

        ReportedDesktopSize = size;
        DesktopSizeReportVersion++;
        return true;
    }

    private bool _liveDesktopSizeReported;
    private bool _desktopSizeFromPropertyReadback;
    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal uint DesktopScaleFactor { get; set; } = 100;
    internal bool LoginComplete => _displayReady;
    internal event EventHandler? DesktopSizeChanged;
    private bool _inputBlocked;
    private bool _shellGateSelectionConfigured;
    private bool _useAlternateShell;
    private string? _shellGateProgramPath;
    private string? _shellGateWorkingDirectory;
    private Func<(string UserName, string Domain, string Password)?>? _credentialProvider;

    internal event EventHandler<ChildSessionConnectionFailedEventArgs>? ConnectionFailed;

    internal event EventHandler? LoginCompleted;

    /// <summary>
    /// 尺寸-only 的延迟重连发现目标已匹配、无需真正断开时触发，
    /// 让服务层消费对应的待应用分辨率设置。
    /// </summary>
    internal event EventHandler? PendingResolutionSatisfied;

    internal ChildSessionConnectionFailedEventArgs? LastConnectionDiagnostic =>
        _lastConnectionDiagnostic;

    internal RdpActiveXHost()
        : base(ResolveRdpClientClsid())
    {
        _smartSizing = new RdpSmartSizingController(
            ApplySmartSizing,
            callback => BeginInvoke(callback),
            RefreshSmartSizing);
        _displayRequests = new RdpDisplayRequestController(ApplyDesktopDisplay, TimeProvider.System);
        Dock = DockStyle.Fill;
        BackColor = System.Drawing.Color.Black;
    }

    private static string ResolveRdpClientClsid()
    {
        if (_resolvedRdpClientClsid is { } cached)
        {
            return cached;
        }

        lock (RdpClientClsidLock)
        {
            if (_resolvedRdpClientClsid is { } resolvedByOtherThread)
            {
                return resolvedByOtherThread;
            }

            var resolved = ResolveRdpClientClsid(
                RdpClientClsidCandidates,
                ProbeRdpClientClsid,
                message => AppLog.Warn(message));
            _resolvedRdpClientClsid = resolved;
            return resolved;
        }
    }

    /// <summary>
    /// 依次探测候选 CLSID，返回实际可实例化的控件 CLSID。
    /// 不能只查注册表：Server 2016 上可能注册了 version 11 但 ClassFactory 不可用。
    /// </summary>
    internal static string ResolveRdpClientClsid(
        IReadOnlyList<string> candidates,
        Func<string, Exception?> probe,
        Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(warn);

        var failures = new List<string>();
        foreach (var candidate in candidates)
        {
            var failure = probe(candidate);
            if (failure is null)
            {
                if (failures.Count > 0)
                {
                    warn("RDP ActiveX 主候选不可用，已回退到 " + candidate
                         + "：" + string.Join("；", failures));
                }

                return candidate;
            }

            failures.Add($"{candidate}（{DescribeClsidFailure(failure)}）");
        }

        var detail = failures.Count == 0 ? "候选列表为空" : string.Join("；", failures);
        var message = "找不到可用的 RDP ActiveX 控件：" + detail;
        warn(message);
        throw new InvalidOperationException(message);
    }

    private static Exception? ProbeRdpClientClsid(string clsid)
    {
        object? instance = null;
        try
        {
            if (!Guid.TryParse(clsid, out var guid))
            {
                return new FormatException("CLSID 格式无效");
            }

            var type = Type.GetTypeFromCLSID(guid, throwOnError: false);
            if (type is null)
            {
                return new TypeLoadException("系统未注册该 CLSID");
            }

            instance = Activator.CreateInstance(type);
            return instance is null
                ? new InvalidOperationException("COM 类工厂返回了 null")
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return exception;
        }
        finally
        {
            if (instance is not null && Marshal.IsComObject(instance))
            {
                try
                {
                    Marshal.FinalReleaseComObject(instance);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    AppLog.Warn($"释放 RDP ActiveX 探测实例失败（{clsid}）。", exception);
                }
            }
        }
    }

    private static string DescribeClsidFailure(Exception exception)
    {
        var root = exception.GetBaseException();
        return $"{root.GetType().Name} 0x{root.HResult:X8}：{root.Message}";
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // AxHost 默认背景是系统灰色；未覆盖满时会在黑底窗口里露出灰条。
        BackColor = System.Drawing.Color.Black;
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

    /// <summary>
    /// 当前这条 RDP 连接建立时是否关闭了音频重定向（静音启动/静音重连）。
    /// 关闭时服务器不会发送音频，恢复声音只能重新连接；开启时可用 WASAPI
    /// 在本机音频会话上静音/恢复，无需重连。
    /// 两份读回不一致或无法判断时为 null，调用方必须走可验证的重连路径，
    /// 不能把“未知”当成已静音。
    /// 每次 ConnectToChildSession 都会按本次实际写入/读回的模式重新设置。
    /// </summary>
    internal bool? AudioRedirectionDisabledForCurrentConnection { get; private set; }

    /// <summary>
    /// 设置自动登录凭据的来源。每次发起连接时都会调用一次，取不到就退回交互式输入。
    ///
    /// 用回调而不是缓存值：设置类重连（改分辨率、切音频）也会走连接流程，
    /// 回调能保证这些路径同样拿得到最新凭据。
    /// </summary>
    internal void SetCredentialProvider(
        Func<(string UserName, string Domain, string Password)?>? provider)
    {
        _credentialProvider = provider;
    }

    /// <summary>
    /// 设置剪贴板隔离的取值来源。MCP 启用且勾选“关闭剪贴板同步”时需要把
    /// RDP 剪贴板重定向隔离在子会话内；否则保持 RDP 默认行为，避免用户莫名失去剪贴板同步。
    /// </summary>
    internal void SetClipboardIsolationProvider(Func<bool>? provider)
    {
        _clipboardIsolationProvider = provider;
    }

    /// <summary>
    /// 当前这次连接是否实际应用了剪贴板隔离。MCP 在已连接状态下启用时要检查它。
    /// </summary>
    internal bool ClipboardIsolationApplied { get; private set; }

    /// <summary>
    /// 指定替代资源管理器的隐藏外壳门卫。该入口仅保留给旧日志兼容与隔离测试；
    /// 正常可见桌面路径必须调用 <see cref="ClearShellGate"/>，不得安装或启用门卫。
    /// 路径必须已经由 <see cref="SessionAgentService.TryEnsureShellGateInstalled"/>
    /// 释放并验证。这里再次校验固定文件名、同目录关系、普通文件和绝对路径，
    /// 避免任意程序被误写进 RDP 的 StartProgram。
    /// </summary>
    internal void SetShellGate(string programPath, string workingDirectory)    {
        if (!Path.IsPathFullyQualified(programPath)
            || !Path.IsPathFullyQualified(workingDirectory))
        {
            throw new ArgumentException("外壳门卫路径必须是绝对路径。");
        }

        var normalizedProgram = Path.GetFullPath(programPath);
        var normalizedDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(workingDirectory));
        if (!string.Equals(
                Path.GetFileName(normalizedProgram),
                SessionAgentService.ShellGateFileName,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("外壳门卫文件名不符合固定安装约定。");
        }

        var actualDirectory = Path.GetDirectoryName(normalizedProgram);
        if (string.IsNullOrWhiteSpace(actualDirectory)
            || !string.Equals(
                Path.TrimEndingDirectorySeparator(actualDirectory),
                normalizedDirectory,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("外壳门卫必须位于指定的工作目录中。");
        }

        if (!File.Exists(normalizedProgram))
        {
            throw new FileNotFoundException("外壳门卫文件不存在。", normalizedProgram);
        }

        var attributes = File.GetAttributes(normalizedProgram);
        if ((attributes & FileAttributes.ReparsePoint) != 0
            || (attributes & FileAttributes.Directory) != 0)
        {
            throw new IOException("外壳门卫必须是普通文件，不能是目录或重解析点。");
        }

        _shellGateSelectionConfigured = true;
        _useAlternateShell = true;
        _shellGateProgramPath = normalizedProgram;
        _shellGateWorkingDirectory = normalizedDirectory;
    }

    /// <summary>
    /// 正常可见桌面路径显式恢复标准 Explorer。每次连接都必须清空
    /// StartProgram/WorkDir 并读回确认，不能只依赖控件上次会话的残留值；
    /// 旧替代 Shell 模式仅保留给兼容测试和旧日志恢复。
    /// </summary>
    internal void ClearShellGate()
    {
        _shellGateSelectionConfigured = true;
        _useAlternateShell = false;
        _shellGateProgramPath = null;
        _shellGateWorkingDirectory = null;
    }

    /// <summary>
    /// 本次连接实际选择的外壳模式。登录后续验证必须读这里，不能重新读取
    /// 可随时被用户改动的设置，否则连接使用 Explorer 时可能跳过门卫检查，
    /// 或连接使用门卫时误按 Explorer 模式收尾。
    /// </summary>
    internal void ConnectToChildSession(DrawingSize desktopSize)
    {
        if (ConnectedState != 0)
        {
            return;
        }

        // 直接启动会替代所有正在等待“会话释放”的旧重连任务；
        // 推进代次后，旧任务恢复时不能再清掉新连接排队的设置。
        _reconnectGeneration++;
        _pendingReconnectDesktopSize = null;
        _pendingReconnectRequiresSettings = false;
        _pendingReconnectExactSize = false;
        _reconnectAfterLoginScheduled = false;

        // 新一次连接尝试开始：先清掉上一次的失败标记和诊断，否则本次在
        // 配置/末次预检阶段失败时会被当成重复报告直接丢弃。
        _connectionFailureReported = false;
        _lastConnectionDiagnostic = null;
        _disconnectRequested = false;
        _displayReady = false;
        UpdateReportedDesktopSize(null);
        _liveDesktopSizeReported = false;
        _desktopSizeFromPropertyReadback = false;
        _displayRequests.Reset();
        AudioRedirectionDisabledForCurrentConnection = _audioMuted;

        ChildSessionNativeMethods.ClearRdpInputWindowCache(Handle);
        var client = GetRequiredOcx();
        var width = Math.Clamp(desktopSize.Width, 200, 8192);
        var height = Math.Clamp(desktopSize.Height, 200, 8192);
        _initialDesktopWidth = width;
        _initialDesktopHeight = height;

        // 显式使用回环 IP 而不是 "localhost"：目标地址不参与任何名称解析，
        // 避免 hosts 文件或 DNS 配置把连接引到别处。
        SetComProperty(client, "Server", "127.0.0.1");
        SetComProperty(client, "DesktopWidth", width);
        SetComProperty(client, "DesktopHeight", height);
        SetComProperty(client, "ColorDepth", 32);
        RunNonCriticalSetting(
            "连接中提示文字",
            () => SetComProperty(client, "ConnectingText", Locale.Get("Rdp.ConnectingText")));
        RunNonCriticalSetting(
            "断开提示文字",
            () => SetComProperty(client, "DisconnectedText", Locale.Get("Rdp.DisconnectedText")));

        var securedSettings = GetComProperty(client, "SecuredSettings2")
            ?? throw new COMException(Locale.Get("Rdp.Error.SecuredSettings"));

        // 整个连接只认调用开始时的模式。后面的 COM 调用可能处理消息并发生重入，
        // 若逐步读取字段，连接参数、读回校验和 Connect 前的预检可能属于两种模式。
        // 外壳与隔离配置都是尽力而为：缺失或不一致时记录日志并按默认 Explorer 继续连接。
        var useAlternateShell = _shellGateSelectionConfigured && _useAlternateShell;
        if (!_shellGateSelectionConfigured)
        {
            AppLog.Warn("尚未选择分身外壳模式，按默认 Explorer 继续连接。");
        }

        var clipboardIsolationRequired = _clipboardIsolationProvider?.Invoke() == true;
        ClipboardIsolationApplied = false;
        var shellGateProgram = string.Empty;
        var shellGateDirectory = string.Empty;
        if (useAlternateShell)
        {
            var gateProgram = _shellGateProgramPath;
            var gateDirectory = _shellGateWorkingDirectory;
            if (!string.IsNullOrWhiteSpace(gateProgram)
                && !string.IsNullOrWhiteSpace(gateDirectory))
            {
                shellGateProgram = gateProgram;
                shellGateDirectory = gateDirectory;
            }
            else
            {
                AppLog.Warn("外壳门卫配置不完整，按默认 Explorer 继续连接。");
                useAlternateShell = false;
            }
        }
        // 观看模式必须把键盘钩子留在远程会话内。SendSystemShortcutsToRemote
        // 只影响控制模式；用户以前存下的 true 不能在观看/MCP 模式下恢复本机钩子。
        var hookMode = GetSafeKeyboardHookMode(
            _sendSystemShortcutsToRemote,
            _inputBlocked);
        try
        {
            RunComStep(Locale.Get("Rdp.Step.ShortcutTarget"), () =>
            {
                SetComProperty(securedSettings, "KeyboardHookMode", hookMode);

                // 这个属性既决定 RDP 是否安装本机键盘钩子，也决定组合键是否转发到
                // 远程会话。读不回来或值不一致时只记录日志，不阻止用户连接。
                var actual = GetComProperty(securedSettings, "KeyboardHookMode");
                if (!MatchesKeyboardHookMode(actual, hookMode))
                {
                    AppLog.Warn(
                        $"KeyboardHookMode 读回 {actual ?? "(空)"}，期望 {hookMode}；继续连接。");
                }
                else
                {
                    AppLog.Info($"KeyboardHookMode 已写入 {hookMode}，读回 {actual}。");
                }
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            AppLog.Warn("KeyboardHookMode 设置或读回失败，继续连接。", exception);
        }
        RunComStep(Locale.Get("Rdp.Step.AudioRedirection"), () =>
        {
            try
            {
                var expectedAudioMode = _audioMuted ? DisableRemoteAudio : RedirectAudioToClient;
                SetComProperty(securedSettings, "AudioRedirectionMode", expectedAudioMode);
                var securedActual = GetComProperty(securedSettings, "AudioRedirectionMode");

                // 不同版本的 ActiveX 可能只认 AdvancedSettings 上的一份副本；
                // 两份都写，并记录读回值，便于确认重连后音频模式是否真的生效。
                object? advancedActual = null;
                try
                {
                    var advancedSettings = GetComProperty(client, "AdvancedSettings6")
                        ?? GetComProperty(client, "AdvancedSettings5")
                        ?? GetComProperty(client, "AdvancedSettings");
                    if (advancedSettings is not null)
                    {
                        SetComProperty(advancedSettings, "AudioRedirectionMode", expectedAudioMode);
                        advancedActual = GetComProperty(advancedSettings, "AudioRedirectionMode");
                    }
                }
                catch (Exception error) when (error is COMException
                                                  or MissingMemberException
                                                  or TargetInvocationException
                                                  {
                                                      InnerException: COMException or MissingMemberException
                                                  }
                                                  or InvalidCastException)
                {
                    AppLog.Warn("写入 AdvancedSettings.AudioRedirectionMode 失败。", error);
                }

                AppLog.Info(
                    $"音频重定向模式：期望 {expectedAudioMode}，"
                    + $"SecuredSettings2 读回 {securedActual ?? "(空)"}，"
                    + $"AdvancedSettings 读回 {advancedActual ?? "(空)"}。");

                // 以读回值判断本次连接究竟有没有音频流。
                // 两份都可用但互相冲突时才是未知；只有一份可用时采用这一份，
                // 否则会把大量“只暴露一份属性”的系统误判为未知并每次重连。
                // 每次连接（包括重连）都会重新计算，避免沿用上一条连接的状态。
                var securedDisabled = TryReadAudioRedirectionDisabled(securedActual);
                var advancedDisabled = TryReadAudioRedirectionDisabled(advancedActual);
                var disabled = ResolveAudioRedirectionDisabled(
                    securedDisabled,
                    advancedDisabled);

                AudioRedirectionDisabledForCurrentConnection = disabled;
                AppLog.Info(
                    $"本次连接音频重定向：{disabled switch { true => "关闭（静音）", false => "开启", null => "未知（两份读回不一致）" }}。");
            }
            catch (Exception error) when (error is not OutOfMemoryException
                                              and not StackOverflowException)
            {
                AudioRedirectionDisabledForCurrentConnection = null;
                AppLog.Warn("音频重定向设置或读回失败，继续连接。", error);
            }
        });
        RunComStep(Locale.Get("Rdp.Step.ShellGate"), () =>
        {
            try
            {
                // 正常路径在连接前已清空 StartProgram/WorkDir，让标准 Explorer 成为
                // 可见桌面外壳。仅旧替代 Shell 兼容模式才写入隐藏门卫；该模式不启动
                // Explorer，因此会跳过 Run、RunOnce、Startup 文件夹及 shell 启动项。
                // 两种模式都尝试写入并读回记录；读回不一致只警告，不阻止连接。
                SetComProperty(securedSettings, "StartProgram", shellGateProgram);
                SetComProperty(securedSettings, "WorkDir", shellGateDirectory);
                var actualProgram = GetComProperty(securedSettings, "StartProgram");
                var actualDirectory = GetComProperty(securedSettings, "WorkDir");
                var pathsMatch = useAlternateShell
                    ? MatchesConfiguredPath(
                          actualProgram,
                          shellGateProgram,
                          isDirectory: false)
                      && MatchesConfiguredPath(
                          actualDirectory,
                          shellGateDirectory,
                          isDirectory: true)
                    : IsUnsetConfiguredPath(actualProgram)
                      && IsUnsetConfiguredPath(actualDirectory);
                if (!pathsMatch)
                {
                    AppLog.Warn(
                        $"外壳配置读回不一致：StartProgram={actualProgram ?? "(空)"}，"
                        + $"WorkDir={actualDirectory ?? "(空)"}；继续连接。");
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException
                                              and not StackOverflowException)
            {
                AppLog.Warn("外壳配置写入或读回失败，继续连接。", error);
            }
        });

        var advancedSettings = GetComProperty(client, "AdvancedSettings7")
            ?? throw new COMException(Locale.Get("Rdp.Error.AdvancedSettings"));
        RunComStep(Locale.Get("Rdp.Step.Port"), () =>
            SetComProperty(
                advancedSettings,
                "RDPPort",
                ChildSessionNativeMethods.GetConfiguredRdpPort()));
        RunComStep(Locale.Get("Rdp.Step.CredSsp"), () =>
            SetComProperty(advancedSettings, "EnableCredSspSupport", true));
        RunComStep(Locale.Get("Rdp.Step.ClipboardRedirect"), () =>
        {
            try
            {
                if (!clipboardIsolationRequired)
                {
                    // 不要求剪贴板隔离：恢复 RDP 默认的剪贴板重定向。同一控件可能在
                    // 之前隔离时被写成 false，不能让它一直保留。
                    SetComProperty(advancedSettings, "RedirectClipboard", true);
                    ClipboardIsolationApplied = false;
                    return;
                }

                // MCP 要求关闭剪贴板同步时尽力隔离：关闭重定向并尝试读回确认。
                // 读回失败只记录日志并继续连接，登录后还会尝试结束 rdpclip 兜底。
                SetComProperty(advancedSettings, "RedirectClipboard", false);
                var actual = GetComProperty(advancedSettings, "RedirectClipboard");
                if (IsConfirmedFalse(actual))
                {
                    ClipboardIsolationApplied = true;
                    return;
                }

                ClipboardIsolationApplied = false;
                AppLog.Warn(
                    $"RDP 剪贴板重定向读回 {actual ?? "(空)"}，"
                    + "未能确认剪贴板隔离，继续连接。");
            }
            catch (Exception error) when (error is not OutOfMemoryException
                                              and not StackOverflowException)
            {
                ClipboardIsolationApplied = false;
                AppLog.Warn("RDP 剪贴板重定向设置或读回失败，继续连接。", error);
            }
        });
        RunNonCriticalSetting(
            "远程 Windows 键",
            () => SetComProperty(advancedSettings, "EnableWindowsKey", 1));
        AbsoluteMouseModeResetAccepted = false;
        RunNonCriticalSetting(
            "相对鼠标模式复位",
            () => ApplyAbsoluteMouseMode(client, advancedSettings));
        // 每次连接重新确认设置，同时作废上一连接遗留的异步重排。
        _smartSizing.Reset();
        RunNonCriticalSetting(
            "RDP 自适应缩放",
            () => _smartSizing.Apply(_smartSizingEnabled));

        object connectToChildSession = true;
        RunComStep(Locale.Get("Rdp.Step.ChildSession"), () =>
        {
            var extendedSettings = (IMsRdpExtendedSettings)client;
            TrySetExtendedProperty(extendedSettings, "EnableZoom", true);
            TrySetExtendedProperty(extendedSettings, nameof(DesktopScaleFactor), _fixedResolution ? 100u : DesktopScaleFactor);
            TrySetExtendedProperty(extendedSettings, "DeviceScaleFactor", (uint)100);
            var accepted = RdpLocalGraphicsOptions.Apply((name, enabled) =>
            {
                object value = enabled;
                extendedSettings.set_Property(name, ref value);
            }, _localGraphicsEnabled);
            AppLog.Info(
                $"硬件加速：{(_localGraphicsEnabled ? "请求开启" : "显式关闭")}；"
                + $"共享帧缓冲属性接受={accepted.FrameBuffer}，"
                + $"硬件解码属性接受={accepted.HardwareDecoding}。"
                + "属性接受不代表运行时已经启用。");
            extendedSettings.set_Property("ConnectToChildSession", ref connectToChildSession);
        });

        // 写入后、原生 Connect 前再读回一次。隔离属于尽力而为：读回未确认时
        // 只记录日志并继续连接；登录后由 rdpclip 兜底。
        Action connect = () =>
        {
            var isolationPreflightConfirmed = RunIsolationPreflightBeforeConnect(
                hookMode,
                () => GetComProperty(securedSettings, "KeyboardHookMode"),
                clipboardIsolationRequired,
                () => GetComProperty(advancedSettings, "RedirectClipboard"),
                () =>
                {
                    // 上一次尝试的失败标记必须先清掉：ApplyCredentials 失败时会主动
                    // 报告连接失败，如果这里还留着上次的 true，报告会被当成重复丢弃，
                    // 既不会重建控件，也不会重试，只能干等到超时。
                    _connectionFailureReported = false;
                    _lastConnectionDiagnostic = null;
                    _disconnectRequested = false;

                    if (!ApplyCredentials(client))
                    {
                        _connectionAttemptInProgress = false;
                        return;
                    }

                    _connectionAttemptInProgress = true;
                    try
                    {
                        RunComStep(
                            Locale.Get("Rdp.Step.Connect"),
                            () => InvokeComMethod(client, "Connect"));
                    }
                    catch
                    {
                        _connectionAttemptInProgress = false;
                        throw;
                    }
                });

            // 连接前读回未确认时，登录后交给 rdpclip 兜底；这里只更新隔离标记，
            // 绝不因为隔离未确认而拒绝连接。
            if (clipboardIsolationRequired && !isolationPreflightConfirmed)
            {
                ClipboardIsolationApplied = false;
            }
        };
        if (useAlternateShell)
        {
            RunShellGatePreflightBeforeConnect(
                shellGateProgram,
                shellGateDirectory,
                () => GetComProperty(securedSettings, "StartProgram"),
                () => GetComProperty(securedSettings, "WorkDir"),
                connect);
        }
        else
        {
            RunExplorerShellPreflightBeforeConnect(
                () => GetComProperty(securedSettings, "StartProgram"),
                () => GetComProperty(securedSettings, "WorkDir"),
                connect);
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

    /// <summary>
    /// 当前连接已确认生效的自适应缩放状态；未确认或写入失败时为 null（未知）。
    /// 不能用期望值 <see cref="_smartSizingEnabled"/> 代替。
    /// </summary>
    internal bool? ConfirmedSmartSizing => _smartSizing.AppliedValue;

    /// <summary>连接时是否请求本机画面加速属性；切换需重连。</summary>
    internal void SetLocalGraphicsEnabled(bool enabled) => _localGraphicsEnabled = enabled;

    /// <summary>
    /// 切换显示模式。固定分辨率下连接和直接切换都按 100% 物理像素提交；
    /// 模式变化时作废上一轮显示请求，避免把旧模式的目标当成当前目标确认。
    /// </summary>
    internal void SetDisplayMode(bool fixedResolution, bool smartSizing)
    {
        if (_fixedResolution != fixedResolution)
        {
            _fixedResolution = fixedResolution;
            _displayRequests.Reset();
        }

        SetSmartSizing(smartSizing);
    }

    internal void SetSmartSizing(bool enabled)
    {
        if (!IsHandleCreated)
        {
            _smartSizingEnabled = enabled;
            return;
        }

        if (!_smartSizing.Apply(enabled))
        {
            _smartSizingEnabled = enabled;
            return;
        }

        // 只在确认写入成功后更新期望值；写入失败时保留旧值，避免与持久化设置分叉。
        _smartSizingEnabled = enabled;

        // 这个属性允许联机修改，但控件是在「尺寸变化」时按它重算缩放比例的：
        // 只改属性不会重绘，画面上看不出任何变化（全屏自适应/1:1 切换失灵的原因）。
        // 把尺寸推一像素再复位，逼它按新设置重新排版。
        if (ConnectedState != 1 || !IsHandleCreated)
        {
            return;
        }

        _smartSizing.ScheduleRefresh();
    }

    private void ApplySmartSizing(bool enabled)
    {
        var advancedSettings = GetComProperty(GetRequiredOcx(), "AdvancedSettings7")
            ?? throw new COMException(Locale.Get("Rdp.Error.AdvancedSettings"));
        RunComStep(Locale.Get("Rdp.Step.DisplayScale"), () =>
            SetComProperty(advancedSettings, "SmartSizing", enabled));
    }

    internal enum RdpDisplayUpdateResult
    {
        /// <summary>当前没有可用连接，请求没有发出。</summary>
        NotConnected,

        /// <summary>登录尚未完成，请求还不能提交；调用方应重新等待登录。</summary>
        NotReady,

        /// <summary>请求已受理但尚未确认，或相同请求已在确认窗口内提交。</summary>
        Queued,

        /// <summary>本次确实向控件提交了一个新请求。</summary>
        Sent
    }

    internal RdpDisplayUpdateResult RequestDesktopDisplay(
        RdpDisplaySettings settings,
        bool fixedResolution = false)
    {
        // 固定分辨率请求只能走固定模式：否则本机 DPI 会参与缩放，
        // 提交的尺寸和用户设置的物理像素不一致。
        if (fixedResolution != _fixedResolution)
        {
            return RdpDisplayUpdateResult.NotConnected;
        }

        try
        {
            // ConnectedState 是 COM 读取，也可能瞬时失败；放进 try 里，
            // 让单次显示路径异常由调用方按“可重试”处理。
            if (!_displayReady)
            {
                // 登录还没完成不代表失败，但调用方不能把当前缓存尺寸
                // 当成“请求已提交后的确认”；应重新等待登录再提交。
                return RdpDisplayUpdateResult.NotReady;
            }

            if (ConnectedState != 1)
            {
                return RdpDisplayUpdateResult.Queued;
            }

            if (_displayRequests.Request(settings, ReportedDesktopSize))
            {
                AppLog.Info($"已请求窗口桌面尺寸 {settings.DesktopSize.Width}×{settings.DesktopSize.Height}，"
                    + $"DPI={settings.ScaleFactor}%；实际尺寸等待 RDP 回调确认。");
                return RdpDisplayUpdateResult.Sent;
            }

            // 相同目标已在 2 秒确认窗口内提交过，等待现有请求即可。
            return RdpDisplayUpdateResult.Queued;
        }
        catch (Exception error) when (error is COMException or MissingMemberException
                                          or TargetInvocationException { InnerException: COMException })
        {
            AppLog.Warn("RDP 未接受窗口分辨率更新，保留当前桌面与等比显示，不自动重连。", error);
            return RdpDisplayUpdateResult.NotConnected;
        }
    }

    /// <summary>
    /// 读取远端桌面尺寸。优先返回最近一次 OnRemoteDesktopSizeChange 的值，
    /// 避免 DesktopWidth/DesktopHeight 的初始桌面尺寸覆盖实时 resize 结果。
    /// 只有还没有任何回调值时才退回读取控件属性。
    /// </summary>
    internal DrawingSize? ReadReportedDesktopSize()
    {
        if (ReportedDesktopSize is { } reported)
        {
            return reported;
        }

        try
        {
            if (!_displayReady || !IsHandleCreated || ConnectedState != 1)
            {
                return null;
            }

            var client = GetRequiredOcx();
            var width = Convert.ToInt32(
                GetComProperty(client, "DesktopWidth"),
                CultureInfo.InvariantCulture);
            var height = Convert.ToInt32(
                GetComProperty(client, "DesktopHeight"),
                CultureInfo.InvariantCulture);
            return width > 0 && height > 0
                ? new DrawingSize(width, height)
                : null;
        }
        catch (Exception error) when (error is COMException
                                          or TargetInvocationException { InnerException: COMException })
        {
            AppLog.Warn("读回远端桌面尺寸失败。", error);
            return null;
        }
    }

    /// <summary>
    /// 主动读回 RDP 控件的 DesktopWidth/DesktopHeight。
    /// 某些服务端接受 UpdateSessionDisplaySettings 后不会及时触发
    /// OnRemoteDesktopSizeChange，确认定时器需要主动刷新一次。
    /// </summary>
    internal void RefreshReportedDesktopSize()
    {
        DrawingSize size;
        try
        {
            if (!_displayReady || !IsHandleCreated || ConnectedState != 1)
            {
                return;
            }

            var client = GetRequiredOcx();
            var width = Convert.ToInt32(
                GetComProperty(client, "DesktopWidth"),
                CultureInfo.InvariantCulture);
            var height = Convert.ToInt32(
                GetComProperty(client, "DesktopHeight"),
                CultureInfo.InvariantCulture);
            if (width <= 0 || height <= 0)
            {
                return;
            }

            size = new DrawingSize(width, height);
        }
        catch (Exception error) when (error is COMException
                                          or TargetInvocationException { InnerException: COMException })
        {
            AppLog.Warn("读回远端桌面尺寸失败。", error);
            return;
        }

        // DesktopWidth/DesktopHeight 在部分控件版本上仍描述连接初始桌面。
        // 如果读回值就是初始值，不要用它覆盖 OnRemoteDesktopSizeChange
        // 已经给出的实时尺寸；属性确实变化时才作为补充确认。
        if (ReportedDesktopSize is not null
            && size.Width == _initialDesktopWidth
            && size.Height == _initialDesktopHeight)
        {
            return;
        }

        if (!UpdateReportedDesktopSize(size))
        {
            return;
        }

        // 这次值来自属性读回，不是实时回调；即使覆盖了旧的实时尺寸，
        // 也不能把来源标成实时，否则延迟重连会误判为已有实时证据。
        _desktopSizeFromPropertyReadback = true;
        AppLog.Info($"RDP 尺寸读回确认 {size.Width}×{size.Height}。");
        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);
        _smartSizing.ScheduleRefresh();
    }

    private void ApplyDesktopDisplay(RdpDisplaySettings settings) =>
        InvokeComMethod(
            GetRequiredOcx(),
            "UpdateSessionDisplaySettings",
            (uint)settings.DesktopSize.Width,
            (uint)settings.DesktopSize.Height,
            settings.PhysicalWidth,
            settings.PhysicalHeight,
            (uint)0,
            settings.ScaleFactor,
            (uint)100);

    private void RefreshSmartSizing()
    {
        // 全屏先定缩放、再改窗口尺寸，必须在回调里取最新大小；断开后不再重排。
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

    /// <summary>
    /// 计算本次连接必须写入的 RDP KeyboardHookMode。屏蔽本机输入期间
    /// 无条件选择 0；控制模式才允许根据系统组合键设置安装本机钩子。
    /// </summary>
    internal static int GetSafeKeyboardHookMode(
        bool sendSystemShortcutsToRemote,
        bool inputBlocked)
    {
        return inputBlocked || !sendSystemShortcutsToRemote ? 0 : 1;
    }

    /// <summary>
    /// 只接受确实读回且与期望一致的 KeyboardHookMode。COM 缺少该属性时
    /// 可能返回 null，不能把它静默转换为 0 后误判为已建立隔离。
    /// </summary>
    internal static bool MatchesKeyboardHookMode(object? actual, int expected)
    {
        if (actual is null)
        {
            return false;
        }

        return actual switch
        {
            sbyte value => value == expected,
            byte value => value == expected,
            short value => value == expected,
            ushort value => value == expected,
            int value => value == expected,
            uint value => value == expected,
            long value => value == expected,
            ulong value => value == (ulong)expected,
            _ => false
        };
    }

    /// <summary>
    /// 在调用 RDP 原生 Connect 前复核替代 shell 的程序与工作目录。
    /// 复核属于尽力而为：路径无效、读回不匹配或读取异常都只记录日志，仍继续连接。
    /// </summary>
    internal static void RunShellGatePreflightBeforeConnect(
        string expectedProgramPath,
        string expectedWorkingDirectory,
        Func<object?> readStartProgram,
        Func<object?> readWorkingDirectory,
        Action connect)
    {
        ArgumentNullException.ThrowIfNull(readStartProgram);
        ArgumentNullException.ThrowIfNull(readWorkingDirectory);
        ArgumentNullException.ThrowIfNull(connect);
        if (!TryNormalizeConfiguredPath(
                expectedProgramPath,
                isDirectory: false,
                out var expectedProgram)
            || !TryNormalizeConfiguredPath(
                expectedWorkingDirectory,
                isDirectory: true,
                out var expectedDirectory))
        {
            AppLog.Warn("外壳门卫的期望路径无效，继续连接。");
            connect();
            return;
        }

        try
        {
            var actualProgram = readStartProgram();
            if (!TryNormalizeConfiguredPath(
                    actualProgram as string,
                    isDirectory: false,
                    out var normalizedProgram)
                || !string.Equals(
                    normalizedProgram,
                    expectedProgram,
                    StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Warn(
                    $"连接前 StartProgram 读回 {actualProgram ?? "(空)"}，"
                    + $"期望 {expectedProgram}；继续连接。");
            }
            else
            {
                var actualDirectory = readWorkingDirectory();
                if (!TryNormalizeConfiguredPath(
                        actualDirectory as string,
                        isDirectory: true,
                        out var normalizedDirectory)
                    || !string.Equals(
                        normalizedDirectory,
                        expectedDirectory,
                        StringComparison.OrdinalIgnoreCase))
                {
                    AppLog.Warn(
                        $"连接前 WorkDir 读回 {actualDirectory ?? "(空)"}，"
                        + $"期望 {expectedDirectory}；继续连接。");
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            AppLog.Warn("外壳门卫连接前校验失败，继续连接。", exception);
        }

        connect();
    }

    /// <summary>
    /// 连接前尝试确认 StartProgram/WorkDir 确实为空；残留或读取失败只记录日志，仍继续连接。
    /// </summary>
    internal static void RunExplorerShellPreflightBeforeConnect(
        Func<object?> readStartProgram,
        Func<object?> readWorkingDirectory,
        Action connect)
    {
        ArgumentNullException.ThrowIfNull(readStartProgram);
        ArgumentNullException.ThrowIfNull(readWorkingDirectory);
        ArgumentNullException.ThrowIfNull(connect);
        try
        {
            var actualProgram = readStartProgram();
            if (!IsUnsetConfiguredPath(actualProgram))
            {
                AppLog.Warn(
                    $"连接前 StartProgram 读回 {actualProgram ?? "(空)"}，期望为空；继续连接。");
            }
            else
            {
                var actualDirectory = readWorkingDirectory();
                if (!IsUnsetConfiguredPath(actualDirectory))
                {
                    AppLog.Warn(
                        $"连接前 WorkDir 读回 {actualDirectory ?? "(空)"}，期望为空；继续连接。");
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            AppLog.Warn("资源管理器外壳连接前校验失败，继续连接。", exception);
        }

        connect();
    }

    internal static bool IsUnsetConfiguredPath(object? actual) =>
        actual is null || actual is string value && string.IsNullOrWhiteSpace(value);

    internal static bool MatchesConfiguredPath(
        object? actual,
        string expected,
        bool isDirectory) =>
        TryNormalizeConfiguredPath(actual as string, isDirectory, out var normalizedActual)
        && TryNormalizeConfiguredPath(expected, isDirectory, out var normalizedExpected)
        && string.Equals(
            normalizedActual,
            normalizedExpected,
            StringComparison.OrdinalIgnoreCase);

    private static bool TryNormalizeConfiguredPath(
        string? value,
        bool isDirectory,
        out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var candidate = value.Trim();
        if (candidate.Length >= 2 && candidate[0] == '"' && candidate[^1] == '"')
        {
            candidate = candidate[1..^1];
            if (candidate.Length == 0 || candidate.Contains('"'))
            {
                return false;
            }
        }
        else if (candidate.Contains('"'))
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(candidate))
            {
                return false;
            }

            normalized = Path.GetFullPath(candidate);
            if (isDirectory)
            {
                normalized = Path.TrimEndingDirectorySeparator(normalized);
            }

            return normalized.Length > 0;
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or NotSupportedException
                                              or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 在触发 RDP 原生 <c>Connect</c> 前重新读回隔离属性。隔离属于尽力而为：
    /// 键盘钩子或剪贴板重定向未确认时只记录日志并继续连接，不得拒绝连接。
    /// 返回剪贴板隔离是否已确认（未要求隔离时返回 true）。
    /// </summary>
    internal static bool RunIsolationPreflightBeforeConnect(
        int expectedKeyboardHookMode,
        Func<object?> readKeyboardHookMode,
        bool requireClipboardIsolation,
        Func<object?> readClipboardRedirect,
        Action connect)
    {
        ArgumentNullException.ThrowIfNull(readKeyboardHookMode);
        ArgumentNullException.ThrowIfNull(readClipboardRedirect);
        ArgumentNullException.ThrowIfNull(connect);

        try
        {
            var hookMode = readKeyboardHookMode();
            if (!MatchesKeyboardHookMode(hookMode, expectedKeyboardHookMode))
            {
                // 键盘钩子未确认不阻止连接。
                AppLog.Warn(
                    $"连接前 KeyboardHookMode 读回 {hookMode ?? "(空)"}，"
                    + $"期望 {expectedKeyboardHookMode}；继续连接。");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            AppLog.Warn("连接前 KeyboardHookMode 读回失败，继续连接。", exception);
        }

        var clipboardConfirmed = !requireClipboardIsolation;
        if (requireClipboardIsolation)
        {
            try
            {
                var clipboardRedirect = readClipboardRedirect();
                clipboardConfirmed = IsConfirmedFalse(clipboardRedirect);
                if (!clipboardConfirmed)
                {
                    AppLog.Warn(
                        $"连接前 RDP 剪贴板重定向读回 {clipboardRedirect ?? "(空)"}，"
                        + "未能确认剪贴板隔离，继续连接。");
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                                                  and not StackOverflowException)
            {
                clipboardConfirmed = false;
                AppLog.Warn("连接前剪贴板隔离读回失败，继续连接。", exception);
            }
        }

        connect();
        return clipboardConfirmed;
    }

    /// <summary>
    /// 只接受确实读回为 false 的布尔属性；属性缺失、类型异常或值为 true
    /// 都视为未确认（不阻止连接，但调用方不应标记隔离已生效）。
    /// </summary>
    internal static bool IsConfirmedFalse(object? actual)
    {
        if (actual is null)
        {
            return false;
        }

        return actual is bool value && !value;
    }

    /// <summary>
    /// 输入隔离应用失败时仍要尝试禁用 RDP 的原生 Input Capture Window。
    /// 无论失败发生在键盘钩子、控件句柄还是原生窗口回调上，都不能因此跳过
    /// 本机输入窗口阻断；合并结果始终是 <see cref="RdpInputWindowApplyResult.Failed"/>，
    /// 因为隔离前置条件已经失败，调用方不得据此继续连接。
    /// </summary>
    internal static RdpInputWindowApplyResult ContainKeyboardHookFailure(
        IntPtr hostWindow,
        Func<IntPtr, bool, RdpInputWindowApplyResult> applyInputWindowState)
    {
        ArgumentNullException.ThrowIfNull(applyInputWindowState);
        if (hostWindow == IntPtr.Zero)
        {
            return RdpInputWindowApplyResult.Failed;
        }

        try
        {
            var result = applyInputWindowState(hostWindow, false);
            AppLog.Warn(
                "输入隔离未能确认，已同步尝试禁用 Input Capture Window："
                + $"applyResult={result}，host=0x{hostWindow:X}。");
        }
        catch (Exception exception)
        {
            AppLog.Warn(
                "输入隔离未能确认，且禁用 Input Capture Window 失败。",
                exception);
        }

        return RdpInputWindowApplyResult.Failed;
    }

    internal void SetAudioMuted(bool muted)
    {
        _audioMuted = muted;
    }

    /// <summary>
    /// 合并两份 AudioRedirectionMode 读回。只有两份都可用且冲突时返回 null；
    /// 只有一份可用时采用这一份，两份都不可用也返回 null。
    /// </summary>
    internal static bool? ResolveAudioRedirectionDisabled(bool? secured, bool? advanced)
    {
        if (secured is not null && advanced is not null)
        {
            return secured == advanced ? secured : null;
        }

        return secured ?? advanced;
    }

    private static bool? TryReadAudioRedirectionDisabled(object? value)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        try
        {
            return Convert.ToInt32(value, CultureInfo.InvariantCulture) switch
            {
                RedirectAudioToClient => false,
                DisableRemoteAudio => true,
                _ => null
            };
        }
        catch (Exception error) when (error is FormatException
                                          or InvalidCastException
                                          or OverflowException)
        {
            return null;
        }
    }



    internal bool AbsoluteMouseModeResetAccepted { get; private set; }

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

    /// <summary>
    /// 立即把当前期望的 KeyboardHookMode 写入 RDP 控件并读回。
    /// 失败返回 false；调用方必须把它当成隔离未建立，而不是只记录设置值。
    /// 这里的读回只证明控件接受并缓存了配置值，不证明本机全局键盘钩子已经
    /// 实际安装或卸载；现场热切换仍需独立实测。
    /// </summary>
    private bool TryApplyKeyboardHookMode(bool inputBlocked)
    {
        try
        {
            if (!IsHandleCreated)
            {
                return true;
            }

            var hookMode = GetSafeKeyboardHookMode(_sendSystemShortcutsToRemote, inputBlocked);
            var client = GetRequiredOcx();
            var securedSettings = GetComProperty(client, "SecuredSettings2")
                                 ?? throw new COMException(
                                     Locale.Get("Rdp.Error.SecuredSettings"));
            SetComProperty(securedSettings, "KeyboardHookMode", hookMode);
            var actual = GetComProperty(securedSettings, "KeyboardHookMode");
            if (!MatchesKeyboardHookMode(actual, hookMode))
            {
                AppLog.Warn(
                    $"KeyboardHookMode 读回 {actual ?? "(空)"}，期望 {hookMode}，拒绝建立输入隔离。");
                return false;
            }

            AppLog.Info(
                $"KeyboardHookMode 配置已即时写入 {hookMode}，COM 读回 {actual}；"
                + "该读回不代表全局键盘钩子的现场状态。");
            return true;
        }
        catch (Exception exception)
        {
            // GetRequiredOcx 内部会读取 Handle，InvokeMember 也可能抛
            // TargetInvocationException 或其它未被具体 COM 异常类型覆盖的异常。
            // 这里一律按“未确认隔离”返回，让 SetInputBlocked 继续执行原生
            // Input Capture Window 禁用，绝不能把异常带到窗口状态处理之外。
            AppLog.Warn("KeyboardHookMode 即时应用失败，拒绝建立输入隔离。", exception);
            return false;
        }
    }

    /// <summary>
    /// 屏蔽或恢复本机进入桌面分身的鼠标键盘输入。期望状态会被记住，
    /// 每次连接登录后由 ChildSessionService 重新施加。
    ///
    /// 实际流程由 <see cref="ApplyInputBlocked"/> 完成；这里只绑定生产依赖，
    /// 并通过可注入 helper 保证测试覆盖真实的 SetInputBlocked 调用链。
    /// </summary>
    int IRdpInputWindowController.ConnectedState => ConnectedState;

    public RdpInputWindowApplyResult SetInputBlocked(bool blocked)
    {
        var result = ApplyInputBlocked(
            blocked,
            TryApplyKeyboardHookMode,
            () => IsHandleCreated,
            () => Handle,
            ChildSessionNativeMethods.SetRdpInputWindowEnabled,
            () => ConnectedState,
            ChildSessionNativeMethods.TryFocusRdpInputWindow,
            out var inputBlocked);
        _inputBlocked = inputBlocked;
        return result;
    }

    /// <summary>
    /// SetInputBlocked 的异常安全实现。任何依赖（键盘钩子、OCX/InvokeMember、
    /// Handle、原生窗口或焦点回调）抛异常时，都会维持最严格的屏蔽期望，尽力
    /// 禁用原生 Input Capture Window，并返回 <see cref="RdpInputWindowApplyResult.Failed"/>。
    /// </summary>
    internal static RdpInputWindowApplyResult ApplyInputBlocked(
        bool blocked,
        Func<bool, bool> tryApplyKeyboardHookMode,
        Func<bool> isHandleCreated,
        Func<IntPtr> getHostWindow,
        Func<IntPtr, bool, RdpInputWindowApplyResult> applyInputWindowState,
        Func<int> getConnectedState,
        Func<IntPtr, bool> tryFocusInputWindow,
        out bool inputBlocked)
    {
        ArgumentNullException.ThrowIfNull(tryApplyKeyboardHookMode);
        ArgumentNullException.ThrowIfNull(isHandleCreated);
        ArgumentNullException.ThrowIfNull(getHostWindow);
        ArgumentNullException.ThrowIfNull(applyInputWindowState);
        ArgumentNullException.ThrowIfNull(getConnectedState);
        ArgumentNullException.ThrowIfNull(tryFocusInputWindow);

        inputBlocked = true;
        try
        {
            if (!tryApplyKeyboardHookMode(blocked))
            {
                // 未确认键盘钩子范围时只能维持更严格的阻断状态。这里不能提前返回：
                // 键盘钩子失败并不代表原生 Input Capture Window 已经禁用，必须仍尝试
                // 关掉窗口层输入，否则观看/MCP 模式可能继续把本机键鼠送进子会话。
                TryDisableInputWindowBestEffort(
                    getHostWindow,
                    applyInputWindowState,
                    "KeyboardHookMode 未能确认隔离");

                // 解除屏蔽时钩子写入可能已部分生效才失败。无论读回失败发生在哪一步，
                // 都必须再次尝试把 KeyboardHookMode 压回 0，避免只剩原生窗口阻断
                // 而系统快捷键仍被送进子会话。
                if (!blocked)
                {
                    try
                    {
                        if (!tryApplyKeyboardHookMode(true))
                        {
                            AppLog.Warn("KeyboardHookMode 应用失败后，未能回滚为 0。");
                        }
                    }
                    catch (Exception rollbackException)
                    {
                        AppLog.Warn("KeyboardHookMode 应用失败后，回滚也失败。", rollbackException);
                    }
                }

                return RdpInputWindowApplyResult.Failed;
            }

            if (!isHandleCreated())
            {
                inputBlocked = blocked;
                AppLog.Info($"SetInputBlocked: blocked={blocked}，控件句柄未创建，仅记录期望状态。");
                return blocked
                    ? RdpInputWindowApplyResult.WindowMissing
                    : RdpInputWindowApplyResult.Applied;
            }

            var hostWindow = getHostWindow();
            var result = applyInputWindowState(hostWindow, !blocked);
            if (result == RdpInputWindowApplyResult.WindowMissing)
            {
                // 未登录或新连接尚未创建输入窗口时没有可接收本机输入的 RDP 子窗口。
                // 记录期望状态，登录完成后再强制施加并读回。
                inputBlocked = blocked;
                AppLog.Info(
                    $"SetInputBlocked: blocked={blocked}，Input Capture Window 尚未创建，"
                    + $"仅记录期望状态（控件句柄 0x{hostWindow:X}）。");
                return result;
            }

            if (result != RdpInputWindowApplyResult.Applied)
            {
                // 找到了窗口却无法读回目标状态时按最安全的解释处理：认为输入窗口仍被屏蔽。
                // 原生回调返回 Failed 时，目标状态可能已经部分生效；尤其解除屏蔽失败时，
                // 不能只回滚 KeyboardHookMode 就返回，必须先尽力再次禁用 Input Capture Window。
                inputBlocked = true;
                TryDisableInputWindowBestEffort(
                    getHostWindow,
                    applyInputWindowState,
                    $"SetInputBlocked 未能验证目标状态（result={result}）");

                // 若这次原本要解除屏蔽，刚才可能已把 KeyboardHookMode 写成 1；
                // 因此还要立即把钩子模式压回 0，不能留下一个失败的半解除状态。
                if (!blocked && !tryApplyKeyboardHookMode(true))
                {
                    AppLog.Warn("解除输入屏蔽失败后，KeyboardHookMode 也未能回滚为 0。");
                }

                AppLog.Warn(
                    $"SetInputBlocked 未能验证目标状态：blocked={blocked}，result={result}，"
                    + $"控件句柄 0x{hostWindow:X}。");
                return RdpInputWindowApplyResult.Failed;
            }

            inputBlocked = blocked;

            // 解除阻止后把焦点交还给输入窗口：被禁用期间 Windows 已把焦点移走，
            // 仅重新启用输入窗口不会让 RDP 自动恢复输入转发，必须让它重新持有焦点，
            // 否则表现为「按钮已切回控制模式，画面却始终像观看模式一样没反应」。
            if (!blocked && getConnectedState() == 1)
            {
                var focused = tryFocusInputWindow(hostWindow);
                if (!focused)
                {
                    // 解除屏蔽后必须把焦点交还 RDP 输入窗口，否则界面看似已回到
                    // 控制模式，实际键鼠仍不会进入子会话。不能把这种半成功报告为
                    // Applied；立即重新阻断原生窗口和键盘钩子，回到 fail-closed 终态。
                    inputBlocked = true;
                    TryDisableInputWindowBestEffort(
                        getHostWindow,
                        applyInputWindowState,
                        "解除输入屏蔽后焦点归还失败");
                    try
                    {
                        if (!tryApplyKeyboardHookMode(true))
                        {
                            AppLog.Warn("解除输入屏蔽后焦点归还失败，KeyboardHookMode 也未能回滚为 0。");
                        }
                    }
                    catch (Exception rollbackException)
                    {
                        AppLog.Warn("解除输入屏蔽后焦点归还失败，KeyboardHookMode 回滚失败。", rollbackException);
                    }

                    AppLog.Warn(
                        $"SetInputBlocked: blocked={blocked}，解除后焦点归还输入窗口失败，"
                        + $"已回退屏蔽；前台窗口 0x{ChildSessionNativeMethods.GetForegroundWindow():X}。");
                    return RdpInputWindowApplyResult.Failed;
                }

                AppLog.Info(
                    $"SetInputBlocked: blocked={blocked}，解除后焦点归还输入窗口成功，"
                    + $"前台窗口 0x{ChildSessionNativeMethods.GetForegroundWindow():X}。");
            }
            else
            {
                AppLog.Info($"SetInputBlocked: blocked={blocked}，控件句柄 0x{hostWindow:X}。");
            }

            return RdpInputWindowApplyResult.Applied;
        }
        catch (Exception exception)
        {
            // Handle、ConnectedState 与原生/焦点回调都可能在保护范围外抛错。
            // 任何一处异常都要先把内存状态压回屏蔽，再同时回滚键盘钩子并重试
            // 原生窗口禁用，最后向调用方报告失败，不能把异常或半解除状态泄漏出去。
            inputBlocked = true;
            AppLog.Warn("SetInputBlocked 在确认输入隔离时发生异常，按失败处理。", exception);

            // 若这次原本要解除屏蔽，KeyboardHookMode 可能已经写成 1，随后才在
            // 窗口句柄、原生回调或焦点归还处失败。只禁用 Input Capture Window
            // 仍不够，键盘钩子也必须压回 0，否则半解除状态仍可能把本机系统
            // 快捷键送进子会话。这里是最后的保护范围，回滚本身也绝不能抛出去。
            if (!blocked)
            {
                try
                {
                    if (!tryApplyKeyboardHookMode(true))
                    {
                        AppLog.Warn("SetInputBlocked 异常后，KeyboardHookMode 未能回滚为 0。");
                    }
                }
                catch (Exception rollbackException)
                {
                    AppLog.Warn("SetInputBlocked 异常后，KeyboardHookMode 回滚失败。", rollbackException);
                }
            }

            TryDisableInputWindowBestEffort(
                getHostWindow,
                applyInputWindowState,
                "SetInputBlocked 异常");
            return RdpInputWindowApplyResult.Failed;
        }
    }

    private static void TryDisableInputWindowBestEffort(
        Func<IntPtr> getHostWindow,
        Func<IntPtr, bool, RdpInputWindowApplyResult> applyInputWindowState,
        string failureContext)
    {
        try
        {
            // Handle 求值本身也可能抛错。失败路径上再读一次句柄，避免一次
            // 瞬时的句柄读取异常就直接跳过原生 Input Capture Window 禁用。
            IntPtr hostWindow;
            try
            {
                hostWindow = getHostWindow();
            }
            catch (Exception firstException)
            {
                try
                {
                    hostWindow = getHostWindow();
                }
                catch (Exception secondException)
                {
                    throw new AggregateException(
                        "读取 RDP 控件 Handle 连续失败。",
                        firstException,
                        secondException);
                }
            }

            if (hostWindow == IntPtr.Zero)
            {
                AppLog.Warn(
                    $"{failureContext}，控件句柄不可用，未能禁用 Input Capture Window。");
                return;
            }

            _ = ContainKeyboardHookFailure(hostWindow, applyInputWindowState);
        }
        catch (Exception exception)
        {
            AppLog.Warn(
                $"{failureContext}，读取控件句柄或禁用 Input Capture Window 失败。",
                exception);
        }
    }

    /// <summary>
    /// 登录完成后重新施加已记录的输入屏蔽状态，并返回是否已通过原生窗口读回验证。
    /// </summary>
    internal bool TryReapplyInputBlockState()
    {
        return SetInputBlocked(_inputBlocked) == RdpInputWindowApplyResult.Applied;
    }

    internal bool InputBlocked => _inputBlocked;

    /// <summary>
    /// 清掉「正在断开」的排队状态。
    ///
    /// <see cref="Disconnect"/> 会置 <c>_disconnectRequested</c>，要等 <c>OnDisconnected</c>
    /// 回调回来才复位。回调一旦丢失，就会永远卡在「正在断开」：
    /// <see cref="ReconnectToChildSession"/> 走的是「只排队、不重连」那条分支，
    /// 表现为切回分身时画面一直黑着，用户只能自己去点「启动并连接」。
    ///
    /// 调用方必须已经确认过会话状态，否则可能打断一次真正的断开。
    /// </summary>
    internal void ResetDisconnectState()
    {
        _reconnectGeneration++;
        _disconnectRequested = false;
        _pendingReconnectDesktopSize = null;
        _pendingReconnectRequiresSettings = false;
        _pendingReconnectExactSize = false;
        _reconnectAfterLoginScheduled = false;
    }

    /// <summary>
    /// 登录期间已经排队的重连在等待时，用户可能又通过直接切分辨率改了目标。
    /// 这里只更新待办尺寸，不改变“是否必须重连”的标记。
    /// </summary>
    internal void UpdatePendingReconnectDesktopSize(DrawingSize desktopSize, bool exactDesktopSize = false)
    {
        if (_pendingReconnectDesktopSize.HasValue)
        {
            _pendingReconnectDesktopSize = desktopSize;
            _pendingReconnectExactSize = exactDesktopSize;
        }
    }

    internal void ReconnectToChildSession(
        DrawingSize desktopSize,
        bool requireSettingsReconnect = false,
        bool exactDesktopSize = false)
    {
        // 连接还在建立时断开容易把刚登录的会话直接注销；先记下目标尺寸，
        // 登录完成并稳定一小段时间后再重连。
        if (_connectionAttemptInProgress)
        {
            _pendingReconnectDesktopSize = desktopSize;
            _pendingReconnectRequiresSettings |= requireSettingsReconnect;
            _pendingReconnectExactSize |= exactDesktopSize;
            return;
        }

        if (_disconnectRequested || _pendingReconnectDesktopSize.HasValue)
        {
            _pendingReconnectDesktopSize = desktopSize;
            _pendingReconnectRequiresSettings |= requireSettingsReconnect;
            _pendingReconnectExactSize |= exactDesktopSize;
            return;
        }

        if (ConnectedState == 0)
        {
            // 直接连也作废在途的那次「等会话释放」重连：它拿的是旧尺寸，
            // 等这边失败（控件回 0）时它会醒过来，用旧分辨率把新的一次顶掉。
            _reconnectGeneration++;
            ConnectToChildSession(desktopSize);
            return;
        }

        _pendingReconnectDesktopSize = desktopSize;
        _pendingReconnectRequiresSettings = requireSettingsReconnect;
        _pendingReconnectExactSize = exactDesktopSize;
        try
        {
            if (!DisconnectCore())
            {
                _pendingReconnectDesktopSize = null;
                _pendingReconnectRequiresSettings = false;
                _pendingReconnectExactSize = false;
                _reconnectAfterLoginScheduled = false;
                ConnectToChildSession(desktopSize);
            }
        }
        catch
        {
            _pendingReconnectDesktopSize = null;
            _pendingReconnectRequiresSettings = false;
            _pendingReconnectExactSize = false;
            _reconnectAfterLoginScheduled = false;
            throw;
        }
    }

    /// <summary>
    /// 作废尚未执行的重连。
    ///
    /// 切到主桌面时用：那次重连可能正停在「等会话释放」上，等完就会把分身连回来，
    /// 和「切到整台电脑」的目的正好相反。只是断开（Disconnect）不会动这个标记，
    /// 所以要显式取消。
    /// </summary>
    internal void CancelPendingReconnect()
    {
        _reconnectGeneration++;
        _pendingReconnectDesktopSize = null;
        _pendingReconnectRequiresSettings = false;
        _pendingReconnectExactSize = false;
        _reconnectAfterLoginScheduled = false;
    }

    internal void DisconnectSession()
    {
        _reconnectGeneration++;
        _pendingReconnectDesktopSize = null;
        _pendingReconnectRequiresSettings = false;
        _pendingReconnectExactSize = false;
        _reconnectAfterLoginScheduled = false;
        _ = DisconnectCore();
    }

    /// <summary>
    /// 主动断开 RDP 连接，但保留远端会话（桌面上的程序继续运行）。
    /// 走这条路径不会触发「连接意外断开」的失败提示。
    /// </summary>
    /// <returns>确实发起了断开返回 true。</returns>
    internal bool Disconnect() => DisconnectCore();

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

        // 观看模式下绝不为了组合键短暂打开 RDP 输入窗口。否则本机键鼠会在
        // 发送窗口内重新挂到远程会话，MCP 并发注入时尤其无法证明输入隔离。
        if (_inputBlocked)
        {
            throw new InvalidOperationException(
                Locale.Get("Rdp.Error.ShortcutBlockedByWatchMode"));
        }

        if (!ChildSessionNativeMethods.TryFocusRdpInputWindow(Handle))
        {
            throw new InvalidOperationException(Locale.Get("Rdp.Error.CannotFocus"));
        }

        RunComStep($"向 Child Session 发送 {displayName}", () => SendKeyStrokes(strokes));
    }

    private void SendKeyStrokes(KeyStroke[] strokes)
    {
        var keyUpStates = new short[strokes.Length];
        var keyData = new int[strokes.Length];

        for (var index = 0; index < strokes.Length; index++)
        {
            var stroke = strokes[index];
            keyUpStates[index] = stroke.IsKeyUp ? VariantTrue : VariantFalse;
            keyData[index] = CreateRdpScanCode(
                stroke.Key.ScanCode,
                stroke.Key.IsExtended);
        }

        SendScanCodeEvents(strokes.Length, keyUpStates, keyData);
    }

    private void SendScanCodeEvents(int count, short[] keyUpStates, int[] keyData)
    {
        // SendKeys 单次最多 20 个键，超过会返回 E_INVALIDARG。
        const int maxKeysPerCall = 20;
        var keyUpHandle = GCHandle.Alloc(keyUpStates, GCHandleType.Pinned);
        var keyDataHandle = GCHandle.Alloc(keyData, GCHandleType.Pinned);
        try
        {
            var nonScriptableClient = (IMsRdpClientNonScriptable)GetRequiredOcx();
            var keyUpBase = keyUpHandle.AddrOfPinnedObject();
            var keyDataBase = keyDataHandle.AddrOfPinnedObject();
            for (var offset = 0; offset < count; offset += maxKeysPerCall)
            {
                var size = Math.Min(maxKeysPerCall, count - offset);
                nonScriptableClient.SendKeys(
                    size,
                    IntPtr.Add(keyUpBase, offset * sizeof(short)),
                    IntPtr.Add(keyDataBase, offset * sizeof(int)));
            }
        }
        finally
        {
            keyUpHandle.Free();
            keyDataHandle.Free();
        }
    }

    internal static int CreateRdpScanCode(int scanCode, bool extended)
    {
        // RDP ActiveX 的 SendKeys 需要扫描码格式，扩展键标志在 0x0100；
        // 按键抬起/按下由 keyUpStates 单独表达，不能改写 keyData。
        // 改成 WM_KEYDOWN lParam 位布局（扫描码移到 16-23 位）后，Win+Tab 等
        // 系统快捷键在控制模式下会被远端忽略。
        const int extendedScanCodeFlag = 0x0100;
        return (scanCode & 0xFF) | (extended ? extendedScanCodeFlag : 0);
    }

    private void OnLoginComplete()
    {
        _displayReady = true;
        _displayRequests.Reset();
        var desktopSizeChanged = false;
        try
        {
            var client = GetRequiredOcx();
            var width = Convert.ToInt32(
                GetComProperty(client, "DesktopWidth"),
                CultureInfo.InvariantCulture);
            var height = Convert.ToInt32(
                GetComProperty(client, "DesktopHeight"),
                CultureInfo.InvariantCulture);
            if (width > 0 && height > 0 && !_liveDesktopSizeReported)
            {
                // DesktopWidth/DesktopHeight 是连接初始桌面尺寸；若本次连接
                // 已有 OnRemoteDesktopSizeChange 实时值，不能再用初始值覆盖。
                UpdateReportedDesktopSize(new DrawingSize(width, height));
                _desktopSizeFromPropertyReadback = true;
                desktopSizeChanged = true;
            }
        }
        catch (Exception error) when (error is COMException
                                          or TargetInvocationException { InnerException: COMException })
        {
            AppLog.Warn("登录后读取远端桌面尺寸失败，等待尺寸回调。", error);
        }

        // 订阅者异常不能跳过登录完成的收尾步骤，也不能被误当成尺寸读取失败。
        if (desktopSizeChanged)
        {
            try { DesktopSizeChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception error) { AppLog.Warn("通知远端桌面尺寸变化失败。", error); }
        }

        _connectionAttemptInProgress = false;
        _connectionFailureReported = false;
        _lastConnectionDiagnostic = null;
        LoginCompleted?.Invoke(this, EventArgs.Empty);
        _smartSizing.ScheduleRefresh();

        // 连接建立期间收到的重连请求：等登录稳定后再处理。
        // 设置类请求即使尺寸相同也必须重连；分辨率请求在尺寸已匹配时
        // 只需消费掉待办，避免后续 ReconnectToChildSession 一直提前返回。
        if (_pendingReconnectDesktopSize is { } deferred)
        {
            var requiresSettings = _pendingReconnectRequiresSettings;
            if (requiresSettings
                || _desktopSizeFromPropertyReadback
                || ReportedDesktopSize is not { } reported
                || PendingSizeDiffers(deferred, reported))
            {
                ScheduleReconnectAfterLogin();
            }
            else
            {
                _pendingReconnectDesktopSize = null;
                _pendingReconnectRequiresSettings = false;
                _pendingReconnectExactSize = false;
            }
        }
    }

    private void ScheduleReconnectAfterLogin()
    {
        if (_reconnectAfterLoginScheduled)
        {
            return;
        }

        _reconnectAfterLoginScheduled = true;
        var generation = _reconnectGeneration;
        _ = ReconnectAfterLoginAsync(generation);
    }

    private void ClearReconnectScheduledIfCurrent(int generation)
    {
        if (generation == _reconnectGeneration)
        {
            _reconnectAfterLoginScheduled = false;
        }
    }

    private async Task ReconnectAfterLoginAsync(int generation)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true); }
        catch (Exception)
        {
            ClearReconnectScheduledIfCurrent(generation);
            return;
        }

        if (generation != _reconnectGeneration
            || IsDisposed
            || Disposing
            || _connectionAttemptInProgress)
        {
            ClearReconnectScheduledIfCurrent(generation);
            return;
        }

        try
        {
            BeginInvoke(new Action(() =>
            {
                // 只有仍属于当前代次的任务才能清掉调度标记；被取消的旧
                // 任务不能把新登录排上的重连标记一起清掉。
                ClearReconnectScheduledIfCurrent(generation);
                if (generation != _reconnectGeneration || IsDisposed || Disposing)
                {
                    return;
                }

                // 等待期间可能又有直接尺寸更新/设置切换；使用最新待办目标。
                if (_pendingReconnectDesktopSize is not { } latest)
                {
                    return;
                }

                var requiresSettings = _pendingReconnectRequiresSettings;
                var exactSize = _pendingReconnectExactSize;
                _pendingReconnectDesktopSize = null;
                _pendingReconnectRequiresSettings = false;
                _pendingReconnectExactSize = false;
                var matches = ReportedDesktopSize is { } reported
                              && (exactSize
                                  ? latest.Width == reported.Width && latest.Height == reported.Height
                                  : Math.Abs(latest.Width - reported.Width) <= 2
                                    && Math.Abs(latest.Height - reported.Height) <= 2);
                // 初始 DesktopWidth/DesktopHeight 只是连接时的读回值，不能证明
                // 远端已按目标尺寸显示；延迟检查也必须有实时尺寸报告。
                if (!requiresSettings && matches && !_desktopSizeFromPropertyReadback)
                {
                    PendingResolutionSatisfied?.Invoke(this, EventArgs.Empty);
                    return;
                }

                try
                {
                    ReconnectToChildSession(latest, exactDesktopSize: exactSize);
                }
                catch (Exception exception) when (exception is COMException
                                                      or TargetInvocationException
                                                      or InvalidOperationException)
                {
                    var actualException = exception.GetBaseException();
                    var errorCode = actualException is COMException comException
                        ? comException.ErrorCode
                        : 0;
                    ReportConnectionFailure(
                        $"RDP 自动重新连接失败：{actualException.Message}",
                        errorCode);
                }
            }));
        }
        catch (InvalidOperationException)
        {
            _reconnectAfterLoginScheduled = false;
        }
    }

    private void OnDisconnected(int disconnectReason)
    {
        var failedWhileConnecting = _connectionAttemptInProgress;
        _connectionAttemptInProgress = false;
        _displayReady = false;
        _displayRequests.Reset();
        RdpWgcCapture.ResetAll();

        if (_disconnectRequested)
        {
            _disconnectRequested = false;
            if (_pendingReconnectDesktopSize.HasValue && !IsDisposed && !Disposing)
            {
                try
                {
                    BeginInvoke(new Action(ConnectPendingReconnect));
                }
                catch (InvalidOperationException)
                {
                    _pendingReconnectDesktopSize = null;
                }
            }
            return;
        }

        // 非主动断开（登录失败、异常掉线、用户注销）后，旧的重连待办已经失效。
        // 服务层的下一次重试会重新发起 ReconnectToChildSession；若不清空，
        // 这里会一直提前返回。
        _reconnectGeneration++;
        _pendingReconnectDesktopSize = null;
        _pendingReconnectRequiresSettings = false;
        _pendingReconnectExactSize = false;
        _reconnectAfterLoginScheduled = false;

        var extendedDisconnectReason = TryGetExtendedDisconnectReason();

        // 已建立连接后的断开要区分用户主动断开/注销和真正的异常断开。
        // 原因 1（本地主动）与 2（远端用户）保持静默，避免用户注销时弹诊断；
        // 网络中断、系统回收等仍交给上层诊断。
        if (!ShouldReportDisconnect(
                failedWhileConnecting,
                _connectionFailureReported,
                disconnectReason,
                extendedDisconnectReason))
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

        var isLogonFailure = ChildSessionLogonFailure.IsRejectedDisconnectCode(disconnectReason)
                              || ChildSessionLogonFailure.IsRejectedExtendedReason(
                                  extendedDisconnectReason);

        ReportConnectionFailure(
            message,
            disconnectReason,
            extendedDisconnectReason,
            isLogonFailure: isLogonFailure);
    }

    /// <summary>
    /// 是否把一次断开上报为失败。连接尝试期间的失败一律上报；已建立连接后
    /// 只有用户主动断开/注销（原因 1、2）保持静默，其余异常断开仍需诊断。
    /// </summary>
    internal static bool ShouldReportDisconnect(
        bool failedWhileConnecting,
        bool failureAlreadyReported,
        int disconnectReason,
        int extendedDisconnectReason)
    {
        if (failureAlreadyReported)
        {
            return false;
        }

        if (failedWhileConnecting)
        {
            return true;
        }

        // 原因 1/2 是本地/远端用户主动断开；主原因 3 + 扩展原因 2 是
        // 服务端发起的正常注销。它们都不应触发失败诊断或重连。
        if (disconnectReason is 1 or 2)
        {
            return false;
        }

        return !(disconnectReason == 3 && extendedDisconnectReason == 2);
    }

    private async void ConnectPendingReconnect()
    {
        var generation = _reconnectGeneration;

        await Task.Delay(ReconnectDelay);

        // 等待期间可能被取消（主动断开）或被新的一次重连取代：这时不能再连。
        if (generation != _reconnectGeneration || IsDisposed || Disposing)
        {
            return;
        }

        if (!_pendingReconnectDesktopSize.HasValue || IsDisposed || Disposing)
        {
            return;
        }

        // 控件回到「已断开」不代表上一轮连接在系统里已经收尾。这时立刻重连，
        // RDS 会用「访问被拒绝」把新连接顶回来——日志里每次改设置都这样，
        // 隔几秒再连就好。等会话真的不再是 Active 再连，和「切回分身」那条
        // 路径（先等会话离开 Active 再 StartAsync）保持一致。
        await WaitForChildSessionReleasedAsync(TimeSpan.FromSeconds(10));
        if (generation != _reconnectGeneration || IsDisposed || Disposing)
        {
            return;
        }

        // 等待期间可能又有新的尺寸/设置请求；使用最新待办目标。
        if (_pendingReconnectDesktopSize is not { } desktopSize)
        {
            return;
        }

        _pendingReconnectDesktopSize = null;
        _pendingReconnectRequiresSettings = false;
        _pendingReconnectExactSize = false;
        _reconnectAfterLoginScheduled = false;

        try
        {
            ConnectToChildSession(desktopSize);
        }
        catch (Exception exception) when (exception is COMException
                                              or TargetInvocationException
                                              or InvalidOperationException)
        {
            var actualException = exception.GetBaseException();
            var errorCode = actualException is COMException comException
                ? comException.ErrorCode
                : 0;
            ReportConnectionFailure(
                $"RDP 自动重新连接失败：{actualException.Message}",
                errorCode);
        }
    }

    /// <summary>
    /// 等分身会话离开 Active 状态。没有会话（已经注销）也算可以连了。
    /// </summary>
    private static async Task WaitForChildSessionReleasedAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            // 查询失败不能当成「会话已经释放」，否则会立刻重连，撞上服务端的「访问被拒绝」。
            if (ChildSessionNativeMethods.TryQueryChildSessionId(out var sessionId))
            {
                if (sessionId is null)
                {
                    return;
                }

                if (ChildSessionNativeMethods.TryQuerySessionActive(sessionId.Value, out var active)
                    && !active)
                {
                    return;
                }
            }

            await Task.Delay(200);
        }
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
        var isLogonFailure = ChildSessionLogonFailure.IsRejectedLogonCode(errorCode);
        var isInteractiveLogon = ChildSessionLogonFailure.IsInteractiveLogonCode(errorCode);

        if (IsNonTerminalLogonEvent(errorCode))
        {
            // 2 表示控件已经弹出登录界面在等用户输入。3/-4/-5 也可能随后出现，
            // 不能把「仍在等待输入」的状态清掉，否则连接超时会掐掉用户正在输的界面。
            // -2 是继续登录流程（界面通常已关闭），只有它能清掉该状态。
            var interactiveLogonStillPending = isInteractiveLogon
                || (errorCode != -2
                    && _lastConnectionDiagnostic?.IsInteractiveLogon == true);

            _lastConnectionDiagnostic = new ChildSessionConnectionFailedEventArgs(
                message,
                errorCode)
            {
                IsLogonFailure = isLogonFailure,
                IsInteractiveLogon = interactiveLogonStillPending
            };
            return;
        }

        _connectionAttemptInProgress = false;
        ReportConnectionFailure(
            message.Replace("RDP 登录阶段：", "RDP 登录失败：", StringComparison.Ordinal),
            errorCode,
            isLogonFailure: isLogonFailure,
            isInteractiveLogon: isInteractiveLogon);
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
        int? extendedErrorCode = null,
        bool isLogonFailure = false,
        bool recoverableByRecreatingHost = false,
        bool isInteractiveLogon = false)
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
                extendedErrorCode)
            {
                IsLogonFailure = isLogonFailure,
                RecoverableByRecreatingHost = recoverableByRecreatingHost,
                IsInteractiveLogon = isInteractiveLogon
            });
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
        // 这些代码表示登录仍在继续或 ActiveX 正在显示可交互选项，不应提前判定连接失败。
        // 2 = LOGON_FAILED_OTHER：控件弹出了交互式登录界面，连接是通的，等用户输入。
        return errorCode is -5 or -4 or -2 or 2 or 3;
    }

    private object GetRequiredOcx()
    {
        if (!IsHandleCreated)
        {
            // WindowsFormsHost 在未连接空白态会被折叠，普通 CreateControl() 会因不可见而跳过创建。
            // 读取 Handle 会忽略可见性并强制 AxHost 创建底层窗口及 ActiveX 实例。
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
            // 旧版 MsTscAx 可能不支持该扩展属性，继续使用原有显示行为。
        }
    }

    /// <summary>
    /// 把自动登录凭据交给 RDP 客户端。
    ///
    /// 每一步都单独兜住异常：凭据设不上只是退回「让用户自己输」，
    /// 不该因为一个可选属性不支持就让整次连接失败。
    /// </summary>
    /// <returns>始终允许继续连接。</returns>
    private bool ApplyCredentials(object client)
    {
        var credential = _credentialProvider?.Invoke();
        if (credential is not { } value || string.IsNullOrWhiteSpace(value.UserName))
        {
            // 这里以前是静默返回的：连不上时完全看不出是「没提供凭据」还是
            // 「提供了但认证失败」，两种情况的修法完全不同。
            AppLog.Info("自动登录：本次连接没有可用凭据，将走交互式输入。");

            // 控件会在多次连接间保留上一次的 ClearTextPassword；尽力清掉，
            // 清不掉只记录日志并继续，不因残留密码清除失败而拒绝连接。
            if (!TryClearStoredPassword(client))
            {
                AppLog.Warn(
                    "RDP 控件里残留的密码清除失败，继续连接；"
                    + "若仍被旧凭据登录，请手动注销或重启程序。");
            }

            return true;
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
            return true;
        }

        try
        {
            // 密码只经过 RDP 的凭据通道，不写入任何持久化存储。
            ((IMsRdpClientNonScriptable)client).put_ClearTextPassword(value.Password);
        }
        catch (Exception exception) when (IsCredentialStepException(exception))
        {
            AppLog.Warn("设置 RDP 登录密码失败，将退回手动输入。", exception);
        }

        return true;
    }

    private static bool TryClearStoredPassword(object client)
    {
        try
        {
            ((IMsRdpClientNonScriptable)client).ResetPassword();
            return true;
        }
        catch (Exception exception) when (IsCredentialStepException(exception))
        {
            AppLog.Warn("自动登录：清除 RDP 控件里残留的密码失败。", exception);
            return false;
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

    /// <summary>
    /// 非关键连接设置尽力而为：失败只记录告警并继续连接，不能阻止分身启动。
    /// </summary>
    internal static void RunNonCriticalSetting(string description, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            AppLog.Warn(
                $"非关键 RDP 设置“{description}”失败，继续连接："
                + exception.GetBaseException().Message,
                exception);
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
        void OnMouseInputModeChanged([In] bool isRelativeMouseMode);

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
        }

        public void OnConnected()
        {
        }

        public void OnLoginComplete()
        {
            owner.OnLoginComplete();
        }

        public void OnDisconnected(int disconnectReason)
        {
            owner.OnDisconnected(disconnectReason);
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
            var wasLive = owner.ReportedDesktopSizeIsLive;
            // 实时报告即使尺寸与缓存相同也要推进版本，避免等待方把
            // 这份新证据误判成请求前的旧报告。
            var changed = owner.NoteLiveDesktopSizeReport(size);
            if (!changed && wasLive) return;
            AppLog.Info($"RDP 确认桌面尺寸 {width}×{height}。");
            // 尺寸没变但来源从属性读回变为实时报告时，也要通知等待方
            // 清除“未确认”状态；布局刷新只在尺寸真的变化时需要。
            owner.DesktopSizeChanged?.Invoke(owner, EventArgs.Empty);
            if (changed && owner._displayReady) owner._smartSizing.ScheduleRefresh();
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
            continueStatus = AutoReconnectContinueState.Automatic;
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

        // VARIANT_BOOL*/LONG* 必须是真正的数组指针。用 ref short 时 COM
        // 封送只会复制一个元素，numKeys>1 就会读到栈上的垃圾并返回 E_FAIL。
        void SendKeys(
            int numKeys,
            IntPtr pbArrayKeyUp,
            IntPtr plKeyData);
    }

    private readonly record struct RemoteKey(int ScanCode, bool IsExtended);

    private readonly record struct KeyStroke(RemoteKey Key, bool IsKeyUp);
}

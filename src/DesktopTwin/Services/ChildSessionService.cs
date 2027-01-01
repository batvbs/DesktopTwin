using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopTwin.Interop;
using DesktopTwin.Models;
using DesktopTwin.View;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingSize = System.Drawing.Size;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

/// <summary>
/// SetWatchModeEnabled 面对的当前 RDP 连接。生产环境包装同一个
/// <see cref="MainWindow"/> 与 <see cref="RdpActiveXHost"/>；测试只替换这个视图，
/// 不伪造服务私有状态，也不启动 COM/WPF。
/// </summary>
internal interface IWatchModeRdpConnection
{
    bool IsConnected { get; }

    RdpInputWindowApplyResult SetInputBlocked(bool blocked);
}

/// <summary>
/// 桌面分身的编排层：负责会话生命周期、RDP 连接状态、失败重试与界面状态文本。
///
/// 分层说明：本类直接持有 <see cref="MainWindow"/> 的引用。这是一个单窗口应用，
/// 为「一个窗口 + 一个会话」的强绑定关系引入额外抽象只会增加阅读成本，
/// 因此这里选择务实做法：服务负责状态与流程，窗口只负责显示。
/// </summary>
public sealed class ChildSessionService : IDisposable
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 连接失败后等多久再试一次。
    ///
    /// 凭据被拒时 Windows 会直接把 RDP 断开，只有重新连接才会再次弹出凭据框，
    /// 所以「再给用户一次机会」在实现上就是「等几秒重连一次」。
    /// 4 秒给用户留出看清提示、重新输入的时间。
    /// </summary>
    private static readonly TimeSpan ConnectionRetryDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan HostRecreationDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 一次启动最多再重试几次。
    ///
    /// 只留 1 次：每次重试都会再试一次密码，失败一次就消耗一次账户的锁定配额
    /// （默认阈值 10 次）。两次足够覆盖手滑，再多就是在拿用户账户冒险。
    /// </summary>
    private const int ConnectionRetryCount = 1;

    /// <summary>
    /// 设置切换后的自动重连次数。
    ///
    /// 断开之后立刻重连，经常被 RDS 用「访问被拒绝」顶回来（日志里几乎每次都复现），
    /// 隔几秒再连就能成功。重试不够时，用户看到的是「第一次必定失败、手动再点一次才行」，
    /// 所以这里给足三次（2s / 4s / 8s）。
    /// </summary>
    private const int RdpSettingsReconnectRetryCount = 3;
    private const int ErrorTimeout = 1460;

    private readonly SettingsService _settings;
    private readonly AutoLoginService? _autoLogin;
    private readonly DispatcherTimer _statusTimer;
    private readonly SemaphoreSlim _launchSemaphore = new(1, 1);
    /// <summary>
    /// RDP 截图会临时改写窗口尺寸/可见性；Dispatcher 只保证线程亲和，
    /// 不保证跨 await 的独占，必须用独立闸门串行化。
    /// </summary>
    private readonly SemaphoreSlim _rdpScreenshotGate = new(1, 1);

    private readonly SessionOperations _operations = new();
    private readonly CancellationTokenSource _disposeCancellationTokenSource = new();

    /// <summary>
    /// 窗口是不是用户主动隐藏的。
    ///
    /// 视角切换里凡是要「确保窗口显示」的地方都要先看这个：用户点「隐藏」
    /// 就是不想看见它，切回分身时突然弹出来会打断他正在做的事。
    /// 反过来，切换过程中为了挂后台而最小化的窗口，不受这个标志约束。
    /// </summary>
    private bool _windowHiddenByUser;

    /// <summary>
    /// 创建服务时所在的 UI 线程调度器。
    ///
    /// 视角切换里多处 await 用了 ConfigureAwait(false)，等到需要操作 RDP 控件时
    /// 已经在线程池上了；WPF 对象只认创建它的线程，直接碰就是
    /// 「调用线程无法访问此对象，因为另一个线程拥有该对象」。
    /// 涉及 UI 的入口统一用它切回去。
    /// </summary>
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    private MainWindow? _desktopWindow;
    private bool _autoLaunchPending;
    private TaskCompletionSource<bool>? _connectionAttemptCompletionSource;
    private ChildSessionConnectionFailedEventArgs? _lastConnectionFailure;
    private int _initialConnectionRetriesRemaining;
    private bool _connectionRetryInProgress;

    /// <summary>本轮连接是否已经尝试重建过 RDP 控件；每次新连接重置。</summary>
    private bool _controlRecreatedForAttempt;

    /// <summary>连接尝试代次，防止旧重建任务覆盖新连接。</summary>
    private int _connectionAttemptGeneration;

    /// <summary>
    /// 当前这一次连接尝试的超时截止时刻（<see cref="Environment.TickCount64"/>）。
    /// 重试会重新计算，否则总超时会把刚开始的重试直接掐掉。
    /// </summary>
    private long _attemptDeadlineTick;

    /// <summary>
    /// 最近一次连接失败像是「凭据被拒」。成功登录或开始新一轮尝试时清掉。
    /// </summary>
    private bool _credentialFailureSuspected;
    private volatile bool _loginInProgress;
    private volatile bool _loginComplete;

    /// <summary>
    /// 本轮尝试是否不自动填凭据弹窗。
    ///
    /// 重试的唯一目的是让用户自己再输一次密码，自动填会把同一份密码再提交一遍——
    /// 错的还是错，只是又消耗一次失败登录。注意只关「填弹窗」这一路，
    /// 直接交给 RDP 的凭据（<see cref="ProvideAutoLoginCredential"/>）保持不动。
    /// </summary>
    private bool _suppressCredentialDialogFill;
    private RdpSettingChange _pendingRdpSettingChanges;

    /// <summary>
    /// 设置重连重试的代际号。切到主桌面时自增，让还在 <c>Task.Delay</c> 里等的
    /// 那次重试作废——否则它醒来后会把刚断开的分身又连回来。
    /// 只作废这一次重试，不清 <see cref="_pendingRdpSettingChanges"/>：
    /// 待应用的设置要留给下一次成功登录去收尾。
    /// </summary>
    private int _settingsReconnectGeneration;
    private int _intentionalDisconnectGeneration = -1;
    private int _sessionStartsSuspended;
    private int _rdpSettingsReconnectRetriesRemaining;
    private bool _rdpSettingsReconnectRetryInProgress;

    /// <summary>
    /// 当前这次启动来自静默/后台入口；连接失败事件不应自动弹诊断窗口。
    /// 只在一次连接尝试进行期间有效，成功后立即清除。
    /// </summary>
    private bool _suppressConnectionFailureDiagnostics;
    private DrawingSize? _resolutionConfirmationPendingFor;
    private DrawingSize? _inFlightFixedSizeTarget;
    private int _inFlightFixedSizeGeneration;
    private int _fixedDesktopSizeGeneration;
    private bool _watchModeVerified;
    private bool _taskViewerLock;
    private bool _statusTickInProgress;
    private bool _disposed;
    private bool _preserveSessionOnExit;
    private string? _lastOperationMessage;

    private readonly StartupSnoozeService _startupSnooze;
    private StartupGuardService? _startupGuard;

    /// <summary>本次连接是否已经把启动项关掉（置 true 后必须成对恢复）。</summary>
    private bool _startupIsolationActive;

    /// <summary>孤儿恢复是否已在后台执行，避免每个状态轮询都重复排队。</summary>
    private int _startupIsolationRestoreInProgress;

    /// <summary>串行化注销、释放和孤儿兜底三条恢复路径。</summary>
    private readonly object _startupIsolationRestoreGate = new();

    /// <summary>关停动作完成的时间点，用来给「会话还没建起来」留一段宽限。</summary>
    private long _startupIsolationArmedTick;

    /// <summary>孤儿恢复失败后的下一次重试时间，避免每 500ms 轮询都重复打系统接口。</summary>
    private long _startupIsolationRestoreNotBeforeTick;
    private System.Collections.Generic.IReadOnlyList<ChildSessionEnvironmentCheck.Issue> _environmentIssues = [];

    /// <summary>
    /// 启动代际。注销与释放会让它自增，正在跑的启动据此判断自己是否已经被取代。
    /// 预检被移到后台后，启动流程中间多了一个等待点，等待期间用户完全可能点了注销。
    /// </summary>
    private int _startGeneration;

    /// <summary>
    /// 同步状态刷新的版本号。后台轮询采到的快照只有在版本未变时才能发布，
    /// 避免旧的「有子会话」结果把同步刷新刚发布的「无会话」覆盖回去。
    /// </summary>
    private int _statusSnapshotVersion;

    /// <summary>
    /// 当前会话是否已经完成过一次成功登录。用于区分「连接尝试失败」和
    /// 「已连接会话的意外断开」——后者也必须进入诊断，不能因为完成源已清空被丢弃。
    /// </summary>
    private int _sessionEstablished;

    /// <summary>
    /// 界面需要刷新的状态发生变化。
    /// </summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// RDP 连接失败或被意外断开。
    /// </summary>
    public event EventHandler<ChildSessionConnectionFailedEventArgs>? ConnectionFailed;

    /// <summary>
    /// 隔离未完成时的告警通知；仅告知，不停止会话，也不阻止连接/MCP。
    /// </summary>
    public event EventHandler<ChildSessionConnectionFailedEventArgs>? IsolationFailed;

    /// <summary>
    /// 「系统组合键发送位置」切换后的自动重连已完成。
    /// </summary>
    public event EventHandler? SystemShortcutsReconnectCompleted;

    /// <summary>
    /// 音频静音切换后的自动重连已完成。
    /// </summary>
    public event EventHandler<bool>? AudioReconnectCompleted;

    /// <summary>
    /// 因为目标程序要求管理员权限，自动启动被跳过，需要用户手动确认。
    /// </summary>
    public event EventHandler<string>? AutoLaunchSkipped;

    /// <summary>
    /// 分身分辨率被修改。全屏模式据此重新判断该用 1:1 还是自适应缩放。
    /// </summary>
    public event EventHandler? DesktopSizeChanged;

    /// <summary>
    /// 分身窗口实例。窗口在首次显示或首次连接时创建，未创建时为 null。
    /// </summary>
    public MainWindow? Window => _desktopWindow;

    /// <summary>
    /// 自动登录服务。未注入时为 null。
    ///
    /// 界面要读写「已保存的密码」，而凭据的实际使用发生在本服务内部，
    /// 与其让两处各持一个实例，不如由本服务持有、界面借用。
    /// </summary>
    internal AutoLoginService? AutoLogin => _autoLogin;

    /// <summary>
    /// 状态栏文本。
    /// </summary>
    public string StatusText { get; private set; } = Locale.Get("Main.Status.NotStarted");

    /// <summary>
    /// 分身窗口当前是否可见。
    /// </summary>
    public bool IsDesktopVisible => _desktopWindow?.IsVisible == true;

    /// <summary>
    /// RDP ActiveX 的连接状态：0 未连接、1 已连接、2 正在连接。
    /// </summary>
    public int ConnectedState { get; private set; }

    /// <summary>
    /// 当前分身会话号，未创建时为 null。
    /// </summary>
    public uint? ChildSessionId { get; private set; }

    /// <summary>
    /// 分身端 HKCU Run 值此刻是否必须保持原样。启动项关停日志存在、
    /// 子会话仍在运行或 WTS 查询失败时都不能改写该值：前两者会破坏隔离，
    /// 最后一种无法证明改写安全，必须失败关闭。
    /// </summary>
    internal bool ShouldDeferSessionAgentStartupMutation()
    {
        bool journalExists;
        try
        {
            journalExists = _startupSnooze.HasPendingJournal;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            AppLog.Warn("无法确认启动项关停日志状态，暂不修改分身端自启项。", exception);
            return true;
        }

        var querySucceeded = ChildSessionNativeMethods.TryQueryChildSessionId(out var sessionId);
        return ShouldDeferSessionAgentStartupMutation(journalExists, querySucceeded, sessionId);
    }

    internal static bool ShouldDeferSessionAgentStartupMutation(
        bool journalExists,
        bool querySucceeded,
        uint? sessionId) => journalExists || !querySucceeded || sessionId.HasValue;

    /// <summary>
    /// 登录完成后可能已等待数秒的隔离检查只能作用于捕获时的启动代际；
    /// 后续启动已推进代际时，旧事件的失败与成功续体都必须作废。
    /// </summary>
    internal static bool IsCurrentLoginGeneration(
        int capturedGeneration,
        int currentGeneration) => capturedGeneration == currentGeneration;

    /// <summary>
    /// 登录完成时先消费明确的否定结果（无子会话），再读取宿主连接状态；
    /// 后续 COM 读取即使异常，也不能把已知无子会话改判成成功。
    /// </summary>
    internal static bool HasConfirmedLoginSession(
        uint? confirmedSessionId,
        Func<int> connectedStateProvider,
        Func<uint, bool> isSessionActive)
    {
        ArgumentNullException.ThrowIfNull(connectedStateProvider);
        ArgumentNullException.ThrowIfNull(isSessionActive);

        if (confirmedSessionId is null)
        {
            return false;
        }

        return connectedStateProvider() == 1
               && isSessionActive(confirmedSessionId.Value);
    }

    /// <summary>
    /// 启动失败后是否需要立即恢复启动项隔离。
    ///
    /// 只有「本次确实隔离成功、日志仍在、当前没有已连接会话（含 RDP 控件侧）」时才恢复；
    /// 被注销/释放取消的启动交给注销或 Dispose 恢复，不能把仍在使用的会话的启动项提前打开。
    /// </summary>
    internal static bool ShouldRestoreStartupIsolationAfterFailedStart(
        bool cancelled,
        bool isolated,
        bool snoozed,
        bool sessionConnected,
        bool hostConnected)
    {
        return !cancelled && isolated && snoozed && !sessionConnected && !hostConnected;
    }

    /// <summary>
    /// 系统组合键是否发送到分身。
    /// </summary>
    public bool SendSystemShortcutsToRemote { get; private set; }

    /// <summary>
    /// 窗口是否置顶。
    /// </summary>
    public bool TopmostEnabled => _settings.Current.Session.Topmost;

    /// <summary>
    /// 画面是否自适应窗口。
    /// </summary>
    public bool SmartSizingEnabled => _settings.Current.Session.SmartSizing;

    /// <summary>
    /// 分身声音是否关闭。
    /// </summary>
    public bool AudioMuted => _settings.Current.Session.AudioMuted;

    /// <summary>
    /// 是否处于观看模式；MCP 任务期间的内存态锁定也算观看模式，但不写入设置。
    /// </summary>
    public bool WatchModeEnabled => _settings.Current.Session.WatchMode || _taskViewerLock;

    /// <summary>当前是否有 MCP 任务临时锁定仅查看模式。</summary>
    public bool TaskViewerLocked => _taskViewerLock;

    /// <summary>游戏鼠标/相对输入是否启用。</summary>
    public bool RelativeMouseModeEnabled => _settings.Current.Session.RelativeMouseMode;

    /// <summary>本机画面加速是否启用；切换需重连 RDP。</summary>
    public bool LocalGraphicsAccelerationEnabled => _settings.Current.Session.LocalGraphicsAcceleration;

    /// <summary>切换本机画面加速。返回是否已发起重连。</summary>
    public bool SetLocalGraphicsAcceleration(bool enabled)
    {
        ThrowIfDisposed();
        if (LocalGraphicsAccelerationEnabled == enabled)
        {
            return false;
        }

        _settings.Current.Session.LocalGraphicsAcceleration = enabled;
        _settings.SaveSoon();
        var window = EnsureDesktopWindow();
        window.RdpHost.SetLocalGraphicsEnabled(enabled);
        if (window.RdpHost.ConnectedState == 0 && ChildSessionId is null)
        {
            RefreshState(Locale.Get(enabled
                ? "Svc.Status.LocalGraphicsNextConnect"
                : "Svc.Status.LocalGraphicsOffNextConnect"));
            return false;
        }

        return ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.LocalGraphics,
            Locale.Get(enabled
                ? "Svc.Status.LocalGraphicsOn"
                : "Svc.Status.LocalGraphicsOff"));
    }

    /// <summary>切换游戏鼠标；控制器会立即响应，不需要重连。</summary>
    public void SetRelativeMouseMode(bool enabled)
    {
        ThrowIfDisposed();
        if (RelativeMouseModeEnabled == enabled)
        {
            return;
        }

        _settings.Current.Session.RelativeMouseMode = enabled;
        _settings.SaveSoon();
        RefreshState(enabled
            ? Locale.Get("Svc.Status.RelativeMouseOn")
            : Locale.Get("Svc.Status.RelativeMouseOff"));
    }

    /// <summary>
    /// 观看模式是否已经对当前连接实际生效。设置里的布尔值不等于已验证的
    /// 输入阻断状态，状态查询应使用这个值。
    /// </summary>
    public bool WatchModeVerified =>
        WatchModeEnabled
        && _watchModeVerified
        && _desktopWindow?.RdpHost.ConnectedState == 1;

    /// <summary>
    /// 当前已连接的会话是否按 MCP 要求关闭了 RDP 剪贴板重定向。
    ///
    /// MCP 在已连接状态下启用时必须检查：连接时未隔离剪贴板的话，
    /// 子会话的剪贴板会桥接主桌面，违背「只操作分身」的承诺。
    /// </summary>
    internal bool IsClipboardIsolationActive =>
        ConnectedState == 1 && _desktopWindow?.RdpHost.ClipboardIsolationApplied == true;

    /// <summary>
    /// MCP 在已连接会话上启用时，结束子会话内的 rdpclip 来实现剪贴板隔离。
    ///
    /// rdpclip 是 RDP 剪贴板同步的会话端执行者；结束它后主/子剪贴板立即断开，
    /// 不需要重连。只处理与当前子会话号、系统目录路径都匹配的进程。
    /// </summary>
    internal bool TryStopRdpClipForClipboardIsolation(out string error)
    {
        error = string.Empty;
        try
        {
            return TryStopRdpClipForClipboardIsolationCore(out error);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            error = "清理分身会话内的 rdpclip 失败：" + exception.GetBaseException().Message;
            AppLog.Warn(error, exception);
            return false;
        }
    }

    private bool TryStopRdpClipForClipboardIsolationCore(out string error)
    {
        error = string.Empty;
        uint? sessionId;
        try
        {
            sessionId = ChildSessionNativeMethods.GetChildSessionIdStrict();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                              or InvalidOperationException)
        {
            // 这是登录回调里的尽力隔离步骤，WTS 查询失败不能逸出 async void。
            error = "无法确认当前子会话：" + exception.Message;
            AppLog.Warn(error, exception);
            return false;
        }

        if (sessionId is null)
        {
            error = "尚未连接分身。";
            return false;
        }

        var expectedPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "rdpclip.exe");
        var remaining = 0;
        foreach (var process in Process.GetProcessesByName("rdpclip"))
        {
            try
            {
                if (process.SessionId != sessionId.Value)
                {
                    continue;
                }

                var imagePath = process.MainModule?.FileName;
                if (!string.Equals(imagePath, expectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                process.Kill();
                if (!process.WaitForExit(3000) || !process.HasExited)
                {
                    remaining++;
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException
                                                  or SystemException
                                                  or Win32Exception)
            {
                AppLog.Warn("结束分身剪贴板进程失败。", exception);
                remaining++;
            }
            finally
            {
                process.Dispose();
            }
        }

        if (remaining > 0)
        {
            error = "无法结束分身内的 rdpclip，剪贴板隔离未完成。";
            return false;
        }

        AppLog.Info("已结束分身内 rdpclip，剪贴板隔离生效（无需重连）。");
        return true;
    }

    /// <summary>
    /// 剪贴板隔离属于尽力而为：任何非致命异常都只返回 false，不能阻止 MCP 或登录完成。
    /// </summary>
    internal static bool TryRunClipboardIsolationBestEffort(Action action, out Exception? failure)
    {
        failure = null;
        try
        {
            action();
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            failure = exception;
            return false;
        }
    }

    private static void TryRunLoginCompletionStep(string description, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            AppLog.Warn($"登录完成后的非关键步骤“{description}”失败，继续确认连接：", exception);
        }
    }

    /// <summary>
    /// 分身桌面的逻辑分辨率。
    /// </summary>
    public DrawingSize DesktopSize => _settings.Current.Session.AutomaticDesktopSize
        ? GetAutomaticDesktopSize()
        : new DrawingSize(
            _settings.Current.Session.DesktopWidth,
            _settings.Current.Session.DesktopHeight);

    private DrawingSize GetAutomaticDesktopSize()
    {
        var session = _settings.Current.Session;
        if (!session.UsesMainDesktopAutomaticSize)
        {
            return _desktopWindow?.AvailableDesktopSize
                ?? new DrawingSize(session.DesktopWidth, session.DesktopHeight);
        }

        if (_desktopWindow?.MainDesktopSize is { Width: > 0, Height: > 0 } main
            && SessionSettings.IsValidDesktopSize(main.Width, main.Height))
        {
            return main;
        }

        // 取不到当前显示器分辨率时退回上次的分辨率；仍然无效就用默认值。
        if (SessionSettings.IsValidDesktopSize(session.DesktopWidth, session.DesktopHeight))
        {
            return new DrawingSize(session.DesktopWidth, session.DesktopHeight);
        }

        return new DrawingSize(1920, 1080);
    }

    /// <summary>RDP 实际确认的远端桌面尺寸；自动分辨率下作为截图/坐标换算的依据。</summary>
    public DrawingSize RenderedDesktopSize =>
        _desktopWindow?.RdpHost.ReportedDesktopSize ?? DesktopSize;

    /// <summary>是否启用自动分辨率。</summary>
    public bool AutomaticDesktopSizeEnabled => _settings.Current.Session.AutomaticDesktopSize;

    /// <summary>切换到自动分辨率：远端桌面跟随窗口视口，不再使用固定分辨率。</summary>
    public void UseAutomaticDesktopSize()
    {
        ThrowIfDisposed();
        var wasAutomatic = AutomaticDesktopSizeEnabled;
        _fixedDesktopSizeGeneration++;
        _resolutionConfirmationPendingFor = null;
        _settings.Current.Session.AutomaticDesktopSize = true;
        _settings.Current.Session.AutomaticDesktopTarget = AutomaticDesktopSizeTarget.Window;
        if (!wasAutomatic)
        {
            // 固定请求留下的尺寸报告不能确认切换前的自动请求。
            _desktopWindow?.ResetDisplayConfirmation();
        }
        _desktopWindow?.RdpHost.SetDisplayMode(false, SmartSizingEnabled);
        _settings.SaveSoon();
        _desktopWindow?.RdpHost.UpdatePendingReconnectDesktopSize(DesktopSize);
        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);
        _desktopWindow?.RequestAutomaticDesktopSize();
        RefreshState(Locale.Get("Svc.Status.AutomaticResolution"));
    }

    /// <summary>
    /// 切换到自动（全屏）：远端桌面跟随当前主桌面/显示器分辨率。
    /// 取不到显示器分辨率时使用上次分辨率，仍无效则 1920×1080。
    /// </summary>
    public void UseAutomaticFullscreenDesktopSize()
    {
        ThrowIfDisposed();
        var wasAutomatic = AutomaticDesktopSizeEnabled;
        _fixedDesktopSizeGeneration++;
        _resolutionConfirmationPendingFor = null;
        _settings.Current.Session.AutomaticDesktopSize = true;
        _settings.Current.Session.AutomaticDesktopTarget = AutomaticDesktopSizeTarget.MainDesktop;
        if (!wasAutomatic)
        {
            // 固定请求留下的尺寸报告不能确认切换前的自动请求。
            _desktopWindow?.ResetDisplayConfirmation();
        }
        _desktopWindow?.RdpHost.SetDisplayMode(false, SmartSizingEnabled);
        _settings.SaveSoon();
        _desktopWindow?.RdpHost.UpdatePendingReconnectDesktopSize(DesktopSize);
        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);
        _desktopWindow?.RequestAutomaticDesktopSize();
        RefreshState(Locale.Get("Svc.Status.AutomaticFullscreenResolution"));
    }

    /// <summary>
    /// 自动分辨率兜底：按当前窗口视口/显示器分辨率重连 RDP，
    /// 强制远端接受新的桌面尺寸。
    /// </summary>
    public bool ReconnectForAutomaticResolution()
    {
        ThrowIfDisposed();
        if (!_settings.Current.Session.AutomaticDesktopSize)
        {
            return false;
        }

        var window = EnsureDesktopWindow();
        if (window.RdpHost.ConnectedState == 0 && ChildSessionId is null)
        {
            return false;
        }

        return ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.Resolution,
            Locale.Get("Svc.Status.AutomaticResolutionReconnecting"));
    }

    /// <summary>
    /// 普通窗口模式的记忆位置。
    /// </summary>
    public WindowPosition? NormalWindowPosition
    {
        get => _settings.Current.Window.NormalPosition;
        set
        {
            _settings.Current.Window.NormalPosition = value;
            _settings.SaveSoon();
        }
    }

    /// <summary>
    /// 小窗模式的记忆位置。
    /// </summary>
    public WindowPosition? SmallWindowPosition
    {
        get => _settings.Current.Window.SmallPosition;
        set
        {
            _settings.Current.Window.SmallPosition = value;
            _settings.SaveSoon();
        }
    }

    /// <summary>
    /// 系统是否已安装并启用 RDP Wrapper。它与桌面分身功能不兼容，界面会在启动前据此提示用户。
    /// </summary>
    public static bool IsRdpWrapperEnabled()
    {
        return ChildSessionNativeMethods.IsRdpWrapperEnabled();
    }

    /// <summary>
    /// 最近一次启动前环境预检是否发现了可能影响桌面分身的环境设置。
    /// </summary>
    public bool HasEnvironmentIssue => _environmentIssues.Count > 0;

    /// <summary>
    /// 最近一次失败是否像是「凭据被拒」。
    ///
    /// 诊断面板据此补一条「密码可能不正确」的结论；成功登录或开始新一轮尝试后自动作废。
    /// </summary>
    public bool CredentialFailureSuspected => _credentialFailureSuspected;

    /// <summary>
    /// 作废「凭据被拒」的推断。用户重设密码后调用，避免面板上那条提示赖着不走。
    /// </summary>
    public void ClearCredentialFailureSuspected() => _credentialFailureSuspected = false;

    /// <summary>
    /// 当前是否还没完成登录（初次连接、重连、登录界面等待都算）。
    /// 由 UI 线程的状态刷新维护，凭据框前台轮询只读这个快照，避免在
    /// 线程池里访问 RDP ActiveX 的 COM 状态。
    /// </summary>
    internal bool IsLoginInProgress => _loginInProgress;

    /// <summary>当前连接是否已经完成登录；用于标题栏在启动/隐藏之间切换。</summary>
    internal bool IsLoginComplete => _loginComplete;

    private bool ComputeLoginInProgress(int connectedState, bool loginComplete) =>
        connectedState == 2
        || (connectedState == 1 && !loginComplete)
        || _connectionRetryInProgress
        || _connectionAttemptCompletionSource is { Task.IsCompleted: false }
        // 未应用完的设置可能只是保留着等下次连接，并不代表现在正在登录。
        || _rdpSettingsReconnectRetryInProgress;

    /// <summary>
    /// 创建服务。构造时立即刷新一次状态，界面随后可以安全读取。
    /// </summary>
    public ChildSessionService(SettingsService settings)
        : this(settings, autoLogin: null)
    {
    }

    /// <summary>
    /// 创建服务并注入自动登录。
    /// </summary>
    /// <param name="settings">设置来源。</param>
    /// <param name="autoLogin">自动登录服务；为空表示不启用自动登录。</param>
    internal ChildSessionService(
        SettingsService settings,
        AutoLoginService? autoLogin,
        StartupSnoozeService? startupSnooze = null)
    {
        _settings = settings;
        _autoLogin = autoLogin;
        _startupSnooze = startupSnooze ?? new StartupSnoozeService();
        SendSystemShortcutsToRemote = settings.Current.Session.SendSystemShortcutsToRemote;
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _statusTimer.Tick += OnStatusTimerTick;
        _statusTimer.Start();
        RefreshState();
    }

    /// <summary>
    /// 当前是否存在分身会话。
    /// </summary>
    public bool HasActiveChildSession()
    {
        RefreshState();
        return ChildSessionId is not null;
    }

    /// <summary>
    /// 连接前再次核对并恢复上次遗留的启动项。启动时恢复失败后，用户点击
    /// 「启动并连接」就是明确的重试动作；恢复不成功时绝不允许继续建会话。
    /// </summary>
    internal StartupSnoozeResult? RecoverStartupIsolationBeforeConnect()
    {
        if (ConnectedState != 0 || _disposeCancellationTokenSource.IsCancellationRequested)
        {
            return null;
        }

        return _startupSnooze.RecoverOnStartup();
    }

    /// <summary>
    /// 只读枚举「阻止在分身内启动」会禁用的启动项，供启动管理界面预览。
    /// </summary>
    internal Task<StartupIsolationPreview> PreviewStartupIsolationAsync(
        CancellationToken cancellationToken = default) =>
        _startupSnooze.PreviewIsolationAsync(cancellationToken);

    /// <summary>
    /// 启动桌面分身：环境预检只用于诊断展示，不参与启动决策；随后确保 Child Sessions
    /// 已启用并建立 RDP 连接。已经处于已连接状态时直接返回。
    /// </summary>
    public Task<bool> StartAsync(CancellationToken cancellationToken) =>
        StartAsync(cancellationToken, background: true);

    /// <summary>
    /// 暂停所有新建/恢复会话的入口。清空数据确认后调用，直到流程失败/取消
    /// 或进程退出；避免 MCP、UU 热键或自动重连把刚注销的分身又连回来。
    /// </summary>
    internal void SuspendSessionStarts()
    {
        Interlocked.Exchange(ref _sessionStartsSuspended, 1);

        // 只拦新入口不够：已经排队的设置重试、控件延迟重连和分辨率确认
        // 仍可能在注销等待期间被唤醒并恢复会话。这里立即作废这些在途任务。
        _settingsReconnectGeneration++;
        _intentionalDisconnectGeneration = _settingsReconnectGeneration;
        _pendingRdpSettingChanges = RdpSettingChange.None;
        _rdpSettingsReconnectRetriesRemaining = 0;
        _rdpSettingsReconnectRetryInProgress = false;
        _fixedDesktopSizeGeneration++;
        _resolutionConfirmationPendingFor = null;
        _desktopWindow?.RdpHost.CancelPendingReconnect();
        _autoLogin?.StopWatching();

        AppLog.Info("已暂停会话启动与自动恢复，并作废排队中的重连。");
    }

    /// <summary>恢复新建/恢复会话的入口（清空数据流程被取消或失败时）。</summary>
    internal void ResumeSessionStarts()
    {
        Interlocked.Exchange(ref _sessionStartsSuspended, 0);
        AppLog.Info("已恢复会话启动与自动恢复。");
    }

    internal bool SessionStartsSuspended =>
        Volatile.Read(ref _sessionStartsSuspended) != 0;

    internal CancellationTokenSource BeginSessionOperation(CancellationToken cancellationToken = default) =>
        _operations.Begin(cancellationToken);

    internal Task WaitForSessionEndAsync(CancellationToken cancellationToken) =>
        _operations.WaitForSessionEndAsync(cancellationToken);

    internal async Task<bool> StartAsync(
        CancellationToken cancellationToken,
        bool background,
        bool suppressFailureDiagnostics = false)
    {
        ThrowIfDisposed();
        if (SessionStartsSuspended)
        {
            AppLog.Info("会话启动已暂停，忽略本次启动请求。");
            return false;
        }

        using var operation = BeginSessionOperation(cancellationToken);
        var token = operation.Token;
        if (_dispatcher.CheckAccess())
        {
            return await _operations.StartAsync(
                ct => StartCoreAsync(ct, background, suppressFailureDiagnostics),
                token);
        }

        return await _dispatcher.InvokeAsync(
                () => _operations.StartAsync(
                    ct => StartCoreAsync(ct, background, suppressFailureDiagnostics),
                    token),
                DispatcherPriority.Normal, token)
            .Task.Unwrap().ConfigureAwait(false);
    }

    /// <summary>
    /// 已连接控制但本轮登录完成事件可能仍在处理时，等待会话建立结果，
    /// 不能把 ConnectedState==1 直接当成启动成功。
    /// </summary>
    private async Task<bool> WaitForEstablishedSessionAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _sessionEstablished) == 1)
        {
            return true;
        }

        var deadline = DateTime.UtcNow + ConnectionTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ConnectedState != 1)
            {
                return false;
            }

            if (Volatile.Read(ref _sessionEstablished) == 1)
            {
                return true;
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(true);
        }

        return ConnectedState == 1
               && Volatile.Read(ref _sessionEstablished) == 1;
    }

    private async Task<bool> StartCoreAsync(
        CancellationToken cancellationToken,
        bool background,
        bool suppressFailureDiagnostics)
    {
        ThrowIfDisposed();
        if (SessionStartsSuspended)
        {
            // 入口检查可能发生在暂停之前（例如排队到 UI 线程的 MCP 请求），
            // 真正开始连接前必须再确认一次。
            AppLog.Info("会话启动已暂停，取消排队中的启动操作。");
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _connectionAttemptGeneration++;
        _controlRecreatedForAttempt = false;
        RdpWgcCapture.ResetAll();
        RefreshState();
        if (ConnectedState == 1)
        {
            return await WaitForEstablishedSessionAsync(cancellationToken).ConfigureAwait(true);
        }

        // 新一次连接开始：旧会话的「已建立」标记失效，避免这轮失败被误当成
        // 已连接会话的断开而跳过诊断。
        Volatile.Write(ref _sessionEstablished, 0);

        // 环境预检只负责给诊断面板提供结论，绝不参与「能不能启动」的决策。
        // 任何检查失败都只记日志，继续往下走；真正的失败由 RDP 连接结果决定。
        try
        {
            await RefreshEnvironmentCheckAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("环境预检失败，继续启动。", exception);
        }

        // 远程桌面服务没起来时尽力拉起；起不来也继续尝试连接，失败后由诊断面板解释。
        var termServiceStarted = false;
        try
        {
            termServiceStarted = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return TryStartTermServiceIfStopped(out _);
            }, cancellationToken).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("尝试启动远程桌面服务失败，继续启动。", exception);
        }

        // 刚拉起服务后重新采集诊断快照，避免连接失败时仍引用「服务未运行」的旧结论。
        // 刷新同样是尽力而为：失败只记日志，不影响本次启动。
        if (termServiceStarted)
        {
            try
            {
                await RefreshEnvironmentCheckAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                AppLog.Warn("启动远程桌面服务后刷新环境预检失败，继续启动。", exception);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Child Sessions 开关同样是尽力而为：API 失败不拦启动，让后续连接给出真实结果。
        try
        {
            EnsureChildSessionsEnabled();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("启用 Child Session 失败，继续尝试连接。", exception);
        }

        RefreshState();
        if (ConnectedState == 1)
        {
            return await WaitForEstablishedSessionAsync(cancellationToken).ConfigureAwait(true);
        }

        // 取消可能发生在 RefreshState/环境检查之间：此时不能再进入隔离准备，
        // 更不能在跳过隔离后继续调用原生 Connect。
        cancellationToken.ThrowIfCancellationRequested();

        // 启动项隔离默认关闭：只有用户关掉「在分身里运行」时才会真正关停启动入口。
        // 快照只读一次，避免连接过程中设置被切换造成半隔离。
        var startupAppsEnabled = _settings.Current.Session.StartupAppsEnabled;
        StartupSnoozeResult? startupIsolation = null;
        if (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                startupIsolation = await PrepareStartupIsolationAsync(startupAppsEnabled)
                    .ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 启动项隔离是尽力而为：准备过程本身失败也不能拦住连接。
                AppLog.Warn("准备启动项隔离失败，继续连接。", exception);
            }

            if (cancellationToken.IsCancellationRequested || _disposed)
            {
                // EnsureSnoozed 可能刚好在 Dispose 的恢复之后才落盘。这里必须
                // 再按日志恢复一次，否则应用退出后会留下「开机启动被关掉」的状态。
                if (_startupSnooze.IsSnoozed)
                {
                    try
                    {
                        // 注销可能仍在等待子会话退出。只有连续确认会话缺席才允许恢复；
                        // 会话仍存在时保留日志，由注销流程在终止完成后恢复。
                        var cleanup = await Task.Run(RestoreStartupIsolationCore).ConfigureAwait(true);
                        if (!cleanup.Success)
                        {
                            AppLog.Warn("被取消的启动流程暂未恢复启动项：" + cleanup.Message);
                        }
                    }
                    catch (Exception exception) when (IsStartupSnoozeException(exception))
                    {
                        AppLog.Warn("被取消的启动流程恢复启动项时出错。", exception);
                    }
                }

                AppLog.Info("关停启动项期间启动已被注销或释放取代，放弃后续步骤。");
                throw new OperationCanceledException(cancellationToken);
            }

            // 启动项隔离失败不再阻止连接。若已经写入一半，尽量按日志恢复；
            // 恢复失败也继续连接，并把残留日志留给孤儿恢复。
            if (startupIsolation is { Success: false } failedIsolation)
            {
                AppLog.Warn("启动项隔离未完成，按尽力而为继续连接：" + failedIsolation.Message);
                try
                {
                    await RestoreStartupIsolationAfterGuardFailureAsync().ConfigureAwait(true);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException
                                                      and not StackOverflowException)
                {
                    AppLog.Warn("启动项隔离失败后恢复原值失败，保留日志继续连接。", exception);
                }
            }

            if (startupIsolation is { Success: true })
            {
                try
                {
                    StartStartupGuard(
                        startupIsolation.StartupExecutables,
                        startupIsolation.ManagedStartupExecutables);
                }
                catch (Exception exception)
                {
                    // 守卫只是兜底层；构造失败记录后继续，不能因此阻止连接。
                    AppLog.Warn("启动项守卫启动失败，继续连接。", exception);
                }
            }
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectionAttemptCompletionSource = completion;
        _lastConnectionFailure = null;
        _credentialFailureSuspected = false;
        _suppressConnectionFailureDiagnostics = suppressFailureDiagnostics;
        MarkAttemptStarted();
        try
        {
            // 准备阶段结束前可能已被注销；此时绝不能已经发出原生 Connect。
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCore(Locale.Get("Svc.Status.Starting"), background: background);
            return await WaitForConnectionAttemptAsync(completion, cancellationToken);
        }
        catch
        {
            // 取消或启动异常只收掉自己的连接，旧操作不能清掉注销后新启动的连接。
            if (ReferenceEquals(_connectionAttemptCompletionSource, completion))
            {
                var superseded = cancellationToken.IsCancellationRequested;
                if (superseded)
                {
                    AppLog.Info("启动已被注销或释放取代，失败收尾不再修改共享状态或恢复启动项。");
                }
                else
                {
                    _autoLaunchPending = false;
                    _initialConnectionRetriesRemaining = 0;
                    _autoLogin?.StopWatching();
                    TryDisconnectRdpHost();

                    // ConnectCore 同步失败时连接流程不会再进入会话生命周期；
                    // 这里立即恢复启动项，不能等 20 秒孤儿兜底，更不能让用户
                    // 以为失败后系统仍处于「隔离中」。
                    if (ShouldRestoreStartupIsolationAfterFailedStart(
                            cancelled: superseded,
                            isolated: startupIsolation is { Success: true },
                            snoozed: _startupSnooze.IsSnoozed,
                            sessionConnected: ConnectedState != 0,
                            hostConnected: (_desktopWindow?.RdpHost.ConnectedState ?? 0) != 0))
                    {
                        try
                        {
                            var restore = await Task.Run(RestoreStartupIsolationCore).ConfigureAwait(true);
                            if (restore.Success)
                            {
                                // 只有启动项确实写回且当前没有已连接的分身时才撤掉守卫。
                                // 恢复失败时会话可能仍在运行，守卫必须继续兜底启动程序。
                                StopStartupGuard();
                            }
                            else
                            {
                                AppLog.Warn("连接启动失败后暂未恢复启动项，将等待会话退出后重试：" + restore.Message);
                            }
                        }
                        catch (Exception exception) when (IsStartupSnoozeException(exception))
                        {
                            AppLog.Warn("连接启动失败后恢复启动项时出错。", exception);
                        }
                    }
                }

                throw;
            }
            throw;
        }
        finally
        {
            _suppressConnectionFailureDiagnostics = false;
            completion.TrySetResult(false);
            if (ReferenceEquals(_connectionAttemptCompletionSource, completion))
            {
                _connectionAttemptCompletionSource = null;
            }
        }
    }

    /// <summary>
    /// 等本次启动出结果。
    ///
    /// 超时按**单次尝试**计算：重试会把截止时刻推后，否则用户在第一轮慢慢输入密码，
    /// 重试刚开始就被总超时掐掉，日志还会误报成「连接超时」。
    /// 超时属于外部原因（会话没响应），不再重试——直接按失败处理。
    /// </summary>
    private async Task<bool> WaitForConnectionAttemptAsync(
        TaskCompletionSource<bool> completionSource, CancellationToken cancellationToken)
    {
        while (!completionSource.Task.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingMilliseconds = _attemptDeadlineTick - Environment.TickCount64;
            if (remainingMilliseconds <= 0)
            {
                // ActiveX 已经弹出交互式登录界面，说明连接是通的，只是在等用户输入。
                // 这时按超时失败会把用户正在输入的界面直接掐掉。
                if (_desktopWindow?.RdpHost.LastConnectionDiagnostic?.IsInteractiveLogon == true)
                {
                    _attemptDeadlineTick = Environment.TickCount64
                                           + (long)ConnectionTimeout.TotalMilliseconds;
                    remainingMilliseconds = _attemptDeadlineTick - Environment.TickCount64;
                }
                else
                {
                    _autoLaunchPending = false;
                    _initialConnectionRetriesRemaining = 0;
                    CompleteConnectionFailure(CreateConnectionTimeoutFailure());
                    TryDisconnectRdpHost();
                    return false;
                }
            }

            try
            {
                await completionSource.Task.WaitAsync(
                    TimeSpan.FromMilliseconds(remainingMilliseconds),
                    cancellationToken);
            }
            catch (TimeoutException)
            {
                // 回到循环顶部重新读截止时刻：可能刚被重试推后了。
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await completionSource.Task;
    }

    /// <summary>
    /// 标记一次新的连接尝试开始，重置单次尝试的超时截止时刻。
    /// </summary>
    private void MarkAttemptStarted() =>
        _attemptDeadlineTick = Environment.TickCount64 + (long)ConnectionTimeout.TotalMilliseconds;

    /// <summary>
    /// 显示分身窗口。窗口不存在时创建。
    /// </summary>
    public void ShowWindow()
    {
        ThrowIfDisposed();
        _windowHiddenByUser = false;
        ShowDesktopWindow(EnsureDesktopWindow());
        RefreshState();
    }

    /// <summary>
    /// 隐藏分身窗口，RDP 连接保持不变。
    /// </summary>
    public void HideWindow()
    {
        ThrowIfDisposed();
        _windowHiddenByUser = true;
        _desktopWindow?.Hide();
        RefreshState(Locale.Get("Svc.Status.Hidden"));
    }

    /// <summary>
    /// 在隐藏状态初始化主窗口及其服务（托盘常驻/静默启动用）。
    ///
    /// 主窗口需要完成一次 Loaded，MCP 监听、全局热键和消息钩子才会挂上；
    /// 这里让窗口以不可见、不激活、不占任务栏的方式完成加载，然后立即隐藏。
    /// 之后由用户从托盘或再次启动唤回，或在隐藏状态下后台连接分身。
    /// </summary>
    public Task InitializeHiddenWindowAsync()
    {
        ThrowIfDisposed();
        if (!_dispatcher.CheckAccess())
        {
            return _dispatcher.InvokeAsync(InitializeHiddenWindowAsync).Task.Unwrap();
        }

        _windowHiddenByUser = true;
        var window = EnsureDesktopWindow();
        return InitializeHiddenWindowCoreAsync(window);
    }

    private async Task InitializeHiddenWindowCoreAsync(MainWindow window)
    {
        if (!window.IsLoaded)
        {
            await window.PrepareHiddenAsync().ConfigureAwait(true);
        }
        else if (window.IsVisible)
        {
            window.Hide();
        }

        _windowHiddenByUser = true;
        RefreshState(Locale.Get("Svc.Status.Hidden"));
    }

    /// <summary>
    /// 断开分身桌面，但保留会话（桌面里的程序继续运行）。
    ///
    /// 供 UU 视角切换使用：UU 的被控端只会挑会话号最大的已登录桌面，
    /// 把分身断开它就只能落到 Console。
    /// </summary>
    /// <returns>确实发起了断开返回 true。</returns>
    public bool DisconnectDesktopForSwitch(CancellationToken cancellationToken)
    {
        // 与 StartAsync 同理：切换流程在线程池上跑，这里要碰 RDP 控件。
        if (!_dispatcher.CheckAccess())
        {
            return _dispatcher.Invoke(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return DisconnectDesktopForSwitchCore();
            }, DispatcherPriority.Send, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return DisconnectDesktopForSwitchCore();
    }

    private bool DisconnectDesktopForSwitchCore()
    {
        ThrowIfDisposed();
        var window = _desktopWindow;

        // 先作废还在等的自动重连：它只认代际号，普通断开不会让它停下，
        // 等「会话释放」结束后会把分身又连回来——和切到主桌面的目的相反。
        // 放在状态判断之前：控件已经是 0 时也要取消。
        // 两处都要：控件侧排队的重连，以及服务侧还在 Delay 里的那次重试。
        _settingsReconnectGeneration++;
        _intentionalDisconnectGeneration = _settingsReconnectGeneration;
        _rdpSettingsReconnectRetryInProgress = false;
        RdpWgcCapture.ResetAll();
        window?.RdpHost.CancelPendingReconnect();

        // 在途的自动重连已经作废，这次连接不会再继续：凭据框监听也一并停掉，
        // 否则它会一直盯到 60 秒上限，期间本机任何一个凭据框都可能被误填。
        _autoLogin?.StopWatching();

        if (window is null || window.RdpHost.ConnectedState == 0)
        {
            return false;
        }

        // 走 RDP 客户端的正常断开：这是「有意的断开」，
        // 不会触发「RDP 连接意外断开」的失败提示与重试。
        var disconnected = window.RdpHost.Disconnect();
        RefreshState(disconnected
            ? Locale.Get("Svc.Status.Disconnected")
            : Locale.Get("Svc.Status.DisconnectFailed"));
        return disconnected;
    }

    /// <summary>
    /// 手动断开当前 RDP 连接，并停止所有排队中/在途的自动重连与重试。
    /// 只断开桌面连接，保留分身会话和其中运行的程序。
    /// </summary>
    public bool DisconnectAndStopReconnects(CancellationToken cancellationToken = default)
    {
        if (!_dispatcher.CheckAccess())
        {
            return _dispatcher.Invoke(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return DisconnectAndStopReconnectsCore();
                },
                DispatcherPriority.Send,
                cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return DisconnectAndStopReconnectsCore();
    }

    private bool DisconnectAndStopReconnectsCore()
    {
        ThrowIfDisposed();
        var window = _desktopWindow;
        var connectedState = window?.RdpHost.ConnectedState ?? 0;

        // 先作废所有可能再次拉起连接的状态：初始连接重试、设置重连重试、
        // 控件延迟重连、后台重建控件以及自动分辨率的恢复重连。
        _autoLaunchPending = false;
        _initialConnectionRetriesRemaining = 0;
        _connectionRetryInProgress = false;
        _pendingRdpSettingChanges = RdpSettingChange.None;
        _rdpSettingsReconnectRetriesRemaining = 0;
        _rdpSettingsReconnectRetryInProgress = false;
        _settingsReconnectGeneration++;
        _intentionalDisconnectGeneration = _settingsReconnectGeneration;
        _connectionAttemptGeneration++;
        _fixedDesktopSizeGeneration++;
        _resolutionConfirmationPendingFor = null;
        _inFlightFixedSizeTarget = null;
        _suppressCredentialDialogFill = false;
        _autoLogin?.StopWatching();
        RdpWgcCapture.ResetAll();

        var attemptCompletion = _connectionAttemptCompletionSource;
        _connectionAttemptCompletionSource = null;
        attemptCompletion?.TrySetResult(false);
        _operations.CancelPending();

        if (window is not null)
        {
            window.ResetDisplayConfirmation();
            window.RdpHost.CancelPendingReconnect();
        }

        if (connectedState == 0)
        {
            RefreshState(Locale.Get("Svc.Status.Disconnected"));
            AppLog.Info("已停止在途的自动重连（当前没有 RDP 连接）。");
            return true;
        }

        try
        {
            var disconnected = window!.RdpHost.Disconnect();
            RefreshState(disconnected
                ? Locale.Get("Svc.Status.Disconnected")
                : Locale.Get("Svc.Status.DisconnectFailed"));
            AppLog.Info(disconnected
                ? "已手动断开 RDP 连接并停止在途重连。"
                : "手动断开 RDP 连接时控件返回未断开。");
            return disconnected;
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            AppLog.Warn("手动断开 RDP 连接失败。", exception);
            RefreshState(Locale.Get("Svc.Status.DisconnectFailed"));
            throw;
        }
    }

    /// <summary>
    /// 确保分身桌面处于已连接状态。会话不存在时走完整启动流程。
    /// </summary>
    /// <param name="cancellationToken">取消标记。</param>
    /// <param name="existingSessionOnly">自动纠正只重连已有会话，不创建新会话。</param>
    /// <returns>连接成功返回 true。</returns>
    public async Task<bool> EnsureDesktopConnectedAsync(
        CancellationToken cancellationToken,
        bool showWindow = true,
        bool existingSessionOnly = false)
    {
        ThrowIfDisposed();
        if (SessionStartsSuspended)
        {
            AppLog.Info("会话启动已暂停，忽略本次自动连接请求。");
            return false;
        }

        using var operation = BeginSessionOperation(cancellationToken);
        cancellationToken = operation.Token;
        await WaitForSessionEndAsync(cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();

        // 同上：这里的每一步都是窗口/RDP 控件操作。
        if (_dispatcher.CheckAccess())
        {
            return await EnsureDesktopConnectedCoreAsync(cancellationToken, showWindow, existingSessionOnly);
        }

        return await _dispatcher
            .InvokeAsync(() => EnsureDesktopConnectedCoreAsync(cancellationToken, showWindow, existingSessionOnly), DispatcherPriority.Normal, cancellationToken)
            .Task
            .Unwrap().ConfigureAwait(false);
    }

    private async Task<bool> EnsureDesktopConnectedCoreAsync(
        CancellationToken cancellationToken,
        bool showWindow,
        bool existingSessionOnly)
    {
        ThrowIfDisposed();
        if (SessionStartsSuspended)
        {
            return false;
        }

        // 排队等 UI 线程期间可能已经被取消（切换超时、用户又按了一次热键）。
        // 这里必须先看：再往下就会显示窗口、改连接状态，然后才在别处发现「已取消」，
        // 于是一次已取消的切换照样改掉了桌面连接。
        cancellationToken.ThrowIfCancellationRequested();

        if (existingSessionOnly && ChildSessionNativeMethods.TryGetChildSessionId() is null) return false;
        _desktopWindow?.RdpHost.ResetDisconnectState();
        var window = EnsureDesktopWindow();
        // 分辨率/静音/UU 切换等重连不改变窗口状态：已显示的不 Activate（不抢焦点）、
        // 最小化的不还原、隐藏的保持隐藏。只有从未显示过的窗口（程序刚开、句柄
        // 还没建）才 Show——RDP 连接只依赖句柄，不需要窗口可见。
        if (showWindow && !_windowHiddenByUser && !window.IsVisible && !window.IsLoaded)
        {
            ShowDesktopWindow(window);
        }

        // ActiveX 的 Connected 可能滞后于 WTS：会话层面已经断开时，
        // 不能把「看起来连着」当成真的——强制走重连。
        var childSessionNow = ChildSessionNativeMethods.TryGetChildSessionId();
        var sessionUsable = true;
        if (childSessionNow is { } currentSessionId
            && ChildSessionNativeMethods.TryQuerySessionActive(currentSessionId, out var active))
        {
            // 复用这次查到的 active：再查一次若失败，会把本来活动的桌面误判成不可用。
            // 用户名查询失败按「未知」处理，只有明确为空（例如停在改密界面）才判未登录。
            sessionUsable = active
                            && ChildSessionNativeMethods.IsSessionLoggedOn(currentSessionId);
        }

        if (window.RdpHost.ConnectedState != 1 || !sessionUsable)
        {
            // 排队到 UI 线程期间可能刚好进入清空数据流程。
            if (SessionStartsSuspended)
            {
                return false;
            }

            // 这次要重新建立连接：旧会话的「登录验证完成」标记失效，
            // 必须等本轮登录完成事件处理完才能返回成功。
            Volatile.Write(ref _sessionEstablished, 0);
            if (!ChildSessionNativeMethods.TryQueryChildSessionId(out var sessionId))
            {
                // 查询失败时既不能新建会话，也不能假定旧会话还能重连。
                AppLog.Warn("无法确认分身会话是否仍存在，已取消本次自动连接。");
                return false;
            }

            if (sessionId is null)
            {
                if (existingSessionOnly) return false;
                // 手动操作可以启动；自动纠正只操作既有会话。
                if (!await StartAsync(cancellationToken).ConfigureAwait(true)) return false;
            }
            else
            {
                // 会话还在（只是断开）：重新连回去，桌面上的程序都还在。
                window.RdpHost.ReconnectToChildSession(DesktopSize);
                RefreshState(Locale.Get("Svc.Status.Reconnecting"));
            }
        }

        var deadline = DateTime.UtcNow + ConnectionTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (window.RdpHost.ConnectedState == 1
                && Volatile.Read(ref _sessionEstablished) == 1)
            {
                return true;
            }

            await Task.Delay(400, cancellationToken).ConfigureAwait(true);
        }

        return window.RdpHost.ConnectedState == 1
               && Volatile.Read(ref _sessionEstablished) == 1;
    }

    /// <summary>
    /// 把分身重新连上但不显示窗口，并最小化到任务栏。
    ///
    /// 用途是「切到整台电脑」之后的收尾：UU 的串流端已经落到主桌面了，
    /// 这时把分身挂回后台不会影响它的选择，而下次切回分身就能秒切——
    /// 不用重新走一遍连接握手。原版社区脚本把这个行为叫 keep_child_connected。
    /// </summary>
    /// <param name="minimizeWindow">
    /// 连上之后要不要把分身窗口最小化。切换成功时为 true（分身退到后台）；
    /// 切换失败、只是把连接恢复回来时为 false——那时用户正看着这个窗口，
    /// 缩下去等于让他自己去任务栏里找回来。
    /// </param>
    public async Task<bool> ConnectDesktopInBackgroundAsync(
        CancellationToken cancellationToken,
        bool existingSessionOnly = false)
    {
        ThrowIfDisposed();
        using var operation = BeginSessionOperation(cancellationToken);
        cancellationToken = operation.Token;
        await WaitForSessionEndAsync(cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();

        // 调用方多半在线程池上（切换流程里到处是 ConfigureAwait(false)），
        // 而下面要碰 RDP 控件和窗口——WPF 对象只认创建它的线程，
        // 必须先切回 UI 线程，否则直接抛 InvalidOperationException。
        if (_dispatcher.CheckAccess())
        {
            return await ConnectDesktopInBackgroundCoreAsync(cancellationToken, existingSessionOnly);
        }

        return await _dispatcher
            .InvokeAsync(
                () => ConnectDesktopInBackgroundCoreAsync(cancellationToken, existingSessionOnly),
                DispatcherPriority.Normal, cancellationToken)
            .Task
            .Unwrap().ConfigureAwait(false);
    }

    private async Task<bool> ConnectDesktopInBackgroundCoreAsync(
        CancellationToken cancellationToken,
        bool existingSessionOnly)
    {
        try
        {
            // 沿用入口捕获的操作令牌，排队与重试都不能跨过注销边界。
            cancellationToken.ThrowIfCancellationRequested();

            var host = EnsureDesktopWindow().RdpHost;

            // 等 RDP 控件真正回到「已断开」。
            //
            // ConnectToChildSession 开头有 `if (ConnectedState != 0) return;`：
            // 刚断开时控件还停在连接/断开中的状态，这次重连会被静默跳过。
            for (var attempt = 0; attempt < 25 && host.ConnectedState != 0; attempt++)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(true);
            }

            // 断开是「有意」的，靠 OnDisconnected 回调复位标志；回调丢了就会一直卡在
            // 「正在断开」，后续连接只排队不执行。
            cancellationToken.ThrowIfCancellationRequested();
            host.ResetDisconnectState();

            // 直接走完整启动流程，而不是 ReconnectToChildSession。
            //
            // 后者在控件刚断开时会抛 InvalidCastException：
            //   Unable to cast COM object to interface type 'IMsRdpExtendedSettings'
            //   不支持此接口 (0x80004002 E_NOINTERFACE)
            // 异常发生在 ConnectToChildSession 的「设置 ConnectToChildSession」那一步，
            // 一个连接都发不起来。而 StartAsync 这条路（用户再按一次热键走的正是它）
            // 实测是能连上的，所以后台重连直接复用它。
            // 最多试两次。第一次失败最常见的原因是控件状态还没稳定，
            // 隔 3 秒重来一次基本都能成——比让用户自己再按一次热键强。
            var connected = false;

            for (var attempt = 1; attempt <= 2; attempt++)
            {
                // 后续启动继承同一个取消边界。
                cancellationToken.ThrowIfCancellationRequested();

                host.ResetDisconnectState();

                // 自动恢复只操作既有会话：排队期间会话以任何方式结束（不只注销），
                // 都不能让完整启动流程把它重建出来——那是程序在替用户决定重新开分身。
                if (existingSessionOnly && ChildSessionNativeMethods.TryGetChildSessionId() is null)
                {
                    AppLog.Info("后台重连分身：会话已结束，按既有会话限制放弃（不重建）。");
                    return false;
                }

                if (SessionStartsSuspended)
                {
                    // 延时期间可能已经进入清空数据流程。
                    AppLog.Info("会话启动已暂停，放弃后台重连。");
                    return false;
                }

                var started = await StartAsync(cancellationToken).ConfigureAwait(true);

                // StartAsync 可能已经重建并释放了旧控件；之后只使用当前控件。
                host = EnsureDesktopWindow().RdpHost;

                // 凭据被拒时重试没有意义，后台恢复也不该绕开这条策略。
                if (!started && _lastConnectionFailure?.IsLogonFailure == true)
                {
                    AppLog.Warn("后台重连分身：凭据被拒，停止自动重试。");
                    break;
                }

                // Connected 属性和会话状态会脱节：断开后属性可能还是 1，
                // 于是看起来「已连上」，而实际会话停在 Disconnected。两个都要查。
                connected = host.ConnectedState == 1
                    && ChildSessionNativeMethods.TryGetChildSessionId() is { } sessionId
                    && ChildSessionNativeMethods.IsSessionActive(sessionId);

                if (connected)
                {
                    break;
                }

                if (attempt < 2)
                {
                    // 控件可能停在「属性说已连接、会话其实是断的」这种假象上，
                    // 不先断掉，下一次 StartAsync 会被开头的 ConnectedState 判断直接跳过。
                    if (host.ConnectedState == 1)
                    {
                        try
                        {
                            _ = host.Disconnect();
                        }
                        catch (Exception exception) when (IsExpectedChildSessionException(exception))
                        {
                            AppLog.Warn("后台重连：重试前断开失败，忽略。", exception);
                        }

                        await Task.Delay(600, cancellationToken).ConfigureAwait(true);
                    }

                    AppLog.Warn($"后台重连分身：第 {attempt} 次未成功，3 秒后重试。");
                    await Task.Delay(3000, cancellationToken).ConfigureAwait(true);
                }
            }

            AppLog.Info(connected
                ? Locale.Get("Svc.Background.Reconnected")
                : Locale.Get("Svc.Background.ReconnectFailed"));


            return connected;
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            // 之前这里不捕获：异常沿着 fire-and-forget 的 Task 传上去被吞掉，
            // 日志里只留下一条「KeyboardHookMode」就断了。
            AppLog.Warn("后台重连分身时出错。", exception);
            return false;
        }
    }

    /// <summary>
    /// 向分身发送 Win+D 显示桌面。
    /// </summary>
    public void ShowChildSessionDesktop()
    {
        ThrowIfDisposed();
        // 用户主动点了这个菜单，等于要把窗口叫回来。
        _windowHiddenByUser = false;
        var window = EnsureDesktopWindow();
        ShowDesktopWindow(window);
        window.RdpHost.SendShowDesktopShortcut();
        RefreshState(Locale.Get("Svc.Status.SentWinD"));
    }

    /// <summary>
    /// 向分身发送 Win+Tab 打开任务视图。
    /// </summary>
    public void ShowChildSessionTaskView()
    {
        ThrowIfDisposed();
        // 同上：主动点了菜单，等于要把窗口叫回来。
        _windowHiddenByUser = false;
        var window = EnsureDesktopWindow();
        ShowDesktopWindow(window);
        window.RdpHost.SendTaskViewShortcut();
        RefreshState(Locale.Get("Svc.Status.SentWinTab"));
    }

    /// <summary>
    /// 切换画面「自适应缩放 / 1:1」。
    /// </summary>
    public void SetSmartSizing(bool enabled, bool persist = true)
    {
        ThrowIfDisposed();
        EnsureDesktopWindow().RdpHost.SetSmartSizing(enabled);

        // 全屏模式会临时强制自适应，退出时要还原用户原本的选择，
        // 因此这条路径不能写设置，否则用户的选择会被悄悄改掉。
        if (persist)
        {
            _settings.Current.Session.SmartSizing = enabled;
            _settings.SaveSoon();
        }

        RefreshState(enabled ? Locale.Get("Svc.Status.Adaptive") : Locale.Get("Svc.Status.OneToOne"));
    }

    /// <summary>
    /// 切换窗口置顶。
    /// </summary>
    public void SetTopmost(bool enabled)
    {
        ThrowIfDisposed();
        _settings.Current.Session.Topmost = enabled;
        _settings.SaveSoon();
        RefreshState(enabled ? Locale.Get("Svc.Status.Topmost") : Locale.Get("Svc.Status.NotTopmost"));
    }

    /// <summary>
    /// 切换 MCP「关闭剪贴板同步」。仅影响 MCP 启用时的剪贴板隔离：
    /// 勾选时关闭 RDP 剪贴板重定向（仅留在分身内），取消勾选时恢复 RDP
    /// 默认剪贴板同步。已连接时分发一次 RDP 重连立即应用。
    /// </summary>
    /// <returns>是否触发了自动重连。</returns>
    public bool SetMcpDisableClipboardSync(bool disabled)
    {
        ThrowIfDisposed();
        var settings = _settings.Current.Mcp;
        if (settings.DisableClipboardSync == disabled)
        {
            return false;
        }

        settings.DisableClipboardSync = disabled;
        _settings.SaveSoon();
        if (!settings.Enabled)
        {
            return false;
        }

        var window = EnsureDesktopWindow();
        return ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.Clipboard,
            Locale.Get(disabled
                ? "Svc.Status.McpClipboardIsolationOn"
                : "Svc.Status.McpClipboardIsolationOff"));
    }

    /// <summary>
    /// 切换系统组合键的发送位置。需要重连 RDP 才生效。
    /// </summary>
    /// <returns>是否触发了自动重连。</returns>
    public bool SetSendSystemShortcutsToRemote(bool enabled)
    {
        ThrowIfDisposed();
        if (SendSystemShortcutsToRemote == enabled)
        {
            return false;
        }

        SendSystemShortcutsToRemote = enabled;
        _settings.Current.Session.SendSystemShortcutsToRemote = enabled;
        _settings.SaveSoon();
        var window = EnsureDesktopWindow();
        window.RdpHost.SetSendSystemShortcutsToRemote(enabled);
        var target = enabled ? Locale.Get("Svc.Target.Child") : Locale.Get("Svc.Target.Local");
        return ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.SystemShortcuts,
            Locale.Format("Svc.Status.SystemShortcuts", target));
    }

    /// <summary>
    /// 切换分身声音。已连接时优先用 WASAPI 立即静音/恢复，失败才重连。
    /// </summary>
    public readonly record struct AudioMuteChangeResult(
        bool ReconnectStarted,
        bool AppliedImmediately);

    private readonly SemaphoreSlim _audioMuteGate = new(1, 1);

    public async Task<AudioMuteChangeResult> SetAudioMutedAsync(
        bool muted,
        CancellationToken cancellationToken = default)
    {
        await _audioMuteGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        var previousMuted = AudioMuted;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await SetAudioMutedCoreAsync(muted, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 取消发生在设置已保存、但静音尚未应用完的等待期时，
            // 把保存值恢复成调用前的状态，避免“设置说静音、实际仍有声”。
            if (AudioMuted != previousMuted)
            {
                _settings.Current.Session.AudioMuted = previousMuted;
                _settings.SaveSoon();
                // 同步恢复 RDP 控件的下次连接参数，避免保存值已回滚、
                // 控件仍保留本次请求的静音模式。
                _desktopWindow?.RdpHost.SetAudioMuted(previousMuted);
            }

            throw;
        }
        finally
        {
            _audioMuteGate.Release();
        }
    }

    private async Task<AudioMuteChangeResult> SetAudioMutedCoreAsync(
        bool muted,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (AudioMuted == muted)
        {
            return new AudioMuteChangeResult(false, false);
        }

        _settings.Current.Session.AudioMuted = muted;
        _settings.SaveSoon();

        // 未连接或已断联时只更新下次连接使用的 RDP 设置：
        // 不创建窗口、不扫描 WASAPI、不重连、不启动会话。
        var existingWindow = _desktopWindow;
        var connectedState = existingWindow?.RdpHost.ConnectedState ?? 0;
        existingWindow?.RdpHost.SetAudioMuted(muted);
        if (connectedState == 0)
        {
            RefreshState(Locale.Format(
                "Svc.Status.SettingAppliedNextConnect",
                muted ? Locale.Get("Svc.Status.AudioOff") : Locale.Get("Svc.Status.AudioOn")));
            return new AudioMuteChangeResult(false, false);
        }

        var window = EnsureDesktopWindow();
        window.RdpHost.SetAudioMuted(muted);

        // AudioRedirectionMode 只能在连接前设置。已连接时先判断本次连接
        // 建立时是否真的有音频流：
        // - 连接时已静音（服务器根本不发音频）→ 恢复只能重连；
        // - 连接时音频开启 → 用 WASAPI 静音/恢复本机会话，避免重连；
        // - 找不到本进程音频会话 → 尝试无声播放刷新会话，再回退重连。
        var audioDisabledForCurrentConnection =
            window.RdpHost.AudioRedirectionDisabledForCurrentConnection;
        var settingsGenerationBeforeWait = _settingsReconnectGeneration;
        var sessionIdBeforeWait = ChildSessionId;
        AppLog.Info(
            $"静音切换：muted={muted}，RDP 连接状态={connectedState}，"
            + $"本次连接音频重定向={audioDisabledForCurrentConnection switch
            {
                true => "关闭",
                false => "开启",
                null => "未知（读回不一致）"
            }}。");

        var action = AudioMutePolicy.Decide(
            connectedState == 1,
            audioDisabledForCurrentConnection,
            muted);

        if (action == AudioMuteAction.AlreadySilent)
        {
            // 服务器本来就没发声音，不需要再动本机音频会话。
            RefreshState(Locale.Get("Svc.Status.AudioOff"));
            return new AudioMuteChangeResult(false, true);
        }

        if (action == AudioMuteAction.ApplyThroughSession)
        {
            var outcome = AudioSessionMute.TrySetMuteForCurrentProcess(muted);
            if (outcome == AudioSessionMuteOutcome.NoOwnedSessions && muted)
            {
                // 本进程开机后还没发过声音时 WASAPI 里没有会话。播放一段
                // 全零 WAV 让会话出现，再重试一次静音；仍然无效才重连。
                AppLog.Info("WASAPI 没有本进程音频会话，尝试无声播放刷新会话。");
                using var silent = SilentAudioPlayback.Start();
                if (silent is not null)
                {
                    await Task.Delay(
                            TimeSpan.FromMilliseconds(500),
                            cancellationToken)
                        .ConfigureAwait(true);
                    if (_disposed
                        || SessionStartsSuspended
                        || settingsGenerationBeforeWait != _settingsReconnectGeneration
                        || (sessionIdBeforeWait is not null
                            && sessionIdBeforeWait != ChildSessionId)
                        || ConnectedState != 1)
                    {
                        AppLog.Info("静音操作等待期间连接已变化，放弃本次重试。");
                        return new AudioMuteChangeResult(false, false);
                    }

                    outcome = AudioSessionMute.TrySetMuteForCurrentProcess(muted);
                }
            }

            if (outcome == AudioSessionMuteOutcome.Applied)
            {
                RefreshState(muted
                    ? Locale.Get("Svc.Status.AudioOff")
                    : Locale.Get("Svc.Status.AudioOn"));
                return new AudioMuteChangeResult(false, true);
            }

            if (outcome == AudioSessionMuteOutcome.NoOwnedSessions
                && !muted
                && audioDisabledForCurrentConnection == false)
            {
                // 音频重定向已确认开启且没有会话可恢复：只保存设置，不重连。
                // 读回未知时不能这样返回，否则可能留下一个仍然静音的连接。
                AppLog.Info("WASAPI 没有本进程音频会话，恢复设置保存到下次连接。");
                RefreshState(Locale.Format(
                    "Svc.Status.SettingAppliedNextConnect",
                    Locale.Get("Svc.Status.AudioOn")));
                return new AudioMuteChangeResult(false, false);
            }

            AppLog.Info(outcome == AudioSessionMuteOutcome.NoOwnedSessions
                ? "无声刷新后仍没有本进程音频会话，回退到重连。"
                : "WASAPI 应用静音失败，回退到重连。");
        }
        else if (connectedState == 1)
        {
            AppLog.Info("当前连接以静音模式建立，服务器没有音频流，恢复声音必须重连。");
        }

        if (!muted)
        {
            // 之前的 WASAPI 静音可能还挂在进程会话上；即使接下来要重连
            // 恢复音频重定向，也先把本地会话解静音，避免重连后仍然无声。
            _ = AudioSessionMute.TrySetMuteForCurrentProcess(false);
        }

        var reconnectStarted = ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.Audio,
            muted ? Locale.Get("Svc.Status.AudioOff") : Locale.Get("Svc.Status.AudioOn"));
        return new AudioMuteChangeResult(reconnectStarted, false);
    }

    /// <summary>
    /// 切换观看模式：开启后本机键鼠不会进入分身。
    ///
    /// 观看/控制模式只作用于当前 RDP 连接，绝不通过重连来切换。KeyboardHookMode
    /// 在连接期间能否真正热切换仍取决于 RDP 客户端实现，不能把 COM 属性读回当成
    /// 全局键盘钩子已安装/卸载的现场证据。
    /// </summary>
    public void SetWatchModeEnabled(bool enabled)
    {
        ThrowIfDisposed();
        if (_taskViewerLock && !enabled)
        {
            // MCP 任务期间的仅查看锁定优先于界面切换；不修改持久设置。
            RefreshState(Locale.Get("Svc.Status.WatchModeOn"));
            return;
        }

        var window = _desktopWindow;
        var connection = window is null
            ? null
            : new RdpHostWatchModeConnection(window.RdpHost);
        _watchModeVerified = ApplyWatchModeTransition(
            enabled,
            connection,
            _settings.Current.Session,
            _settings.SaveSoon,
            RefreshState);
    }

    /// <summary>
    /// MCP 任务开始时在内存中强制观看模式。返回当前连接是否确认已阻断输入；
    /// 不修改 setting 中的 WatchMode，任务结束由 EndTaskViewerLock 恢复原状态。
    /// </summary>
    public bool BeginTaskViewerLock()
    {
        ThrowIfDisposed();
        _taskViewerLock = true;
        var window = _desktopWindow;
        var connection = window is null
            ? null
            : new RdpHostWatchModeConnection(window.RdpHost);
        var connected = connection?.IsConnected == true;
        var result = connection is null
            ? RdpInputWindowApplyResult.WindowMissing
            : connection.SetInputBlocked(true);
        _watchModeVerified = connected && result == RdpInputWindowApplyResult.Applied;
        if (result == RdpInputWindowApplyResult.Failed
            || (connected && result != RdpInputWindowApplyResult.Applied))
        {
            AppLog.Warn(
                $"MCP 任务观看模式锁定未能确认（result={result}），仅保留内存锁定并继续。");
        }

        RefreshState(Locale.Get("Svc.Status.WatchModeOn"));
        return _watchModeVerified;
    }

    /// <summary>
    /// 结束 MCP 任务的观看模式锁定，恢复任务开始前的模式；若持久设置本来就是观看模式，
    /// 保持观看模式而不是切回控制模式。
    /// </summary>
    public void EndTaskViewerLock()
    {
        ThrowIfDisposed();
        if (!_taskViewerLock)
        {
            return;
        }

        _taskViewerLock = false;
        if (!_settings.Current.Session.WatchMode)
        {
            var window = _desktopWindow;
            if (window is not null && window.RdpHost.ConnectedState == 1)
            {
                var result = new RdpHostWatchModeConnection(window.RdpHost).SetInputBlocked(false);
                if (result == RdpInputWindowApplyResult.Failed)
                {
                    AppLog.Warn("MCP 任务结束恢复控制模式失败，交由下次切换或重连重试。");
                }
            }

            _watchModeVerified = false;
        }

        RefreshState(Locale.Get(
            WatchModeEnabled
                ? "Svc.Status.WatchModeOn"
                : "Svc.Status.WatchModeOff"));
    }

    /// <summary>
    /// 观看模式切换的纯编排核心。它只对现有连接调用 SetInputBlocked；接口不暴露
    /// 建连、登录或重连能力，因此回归测试不会靠一个从未被生产代码调用的重连桩
    /// 来证明「没有重连」。隔离属于尽力而为：输入阻断未能确认时只记录日志，
    /// 仍然保存设置并继续，不抛错也不回退。返回当前连接是否已确认进入观看模式。
    /// </summary>
    internal static bool ApplyWatchModeTransition(
        bool enabled,
        IWatchModeRdpConnection? connection,
        SessionSettings sessionSettings,
        Action saveSettings,
        Action<string> refreshState)
    {
        ArgumentNullException.ThrowIfNull(sessionSettings);
        ArgumentNullException.ThrowIfNull(saveSettings);
        ArgumentNullException.ThrowIfNull(refreshState);

        var result = RdpInputWindowApplyResult.Applied;
        var connected = connection?.IsConnected == true;
        if (connection is not null)
        {
            result = connection.SetInputBlocked(enabled);
        }
        else if (enabled)
        {
            // 尚未创建 RDP 控件时只记录期望状态；真正登录后 OnRdpLoginCompleted
            // 会重新施加并记录验证结果。
            result = RdpInputWindowApplyResult.WindowMissing;
        }

        if (result == RdpInputWindowApplyResult.Failed
            || (connected && result != RdpInputWindowApplyResult.Applied))
        {
            AppLog.Warn(
                $"观看模式输入隔离未能确认（result={result}，enabled={enabled}），"
                + "仅保存设置并继续运行。");
        }

        sessionSettings.WatchMode = enabled;
        saveSettings();

        // 切回控制模式时 SetInputBlocked 会把焦点还给输入窗口：观看模式期间
        // 被系统移走的焦点不会自动回来，画面看着像还在观看模式。
        refreshState(Locale.Get(enabled
            ? "Svc.Status.WatchModeOn"
            : "Svc.Status.WatchModeOff"));
        return enabled && connected && result == RdpInputWindowApplyResult.Applied;
    }

    internal sealed class RdpHostWatchModeConnection : IWatchModeRdpConnection
    {
        private readonly IRdpInputWindowController _host;

        internal RdpHostWatchModeConnection(IRdpInputWindowController host)
        {
            _host = host;
        }

        public bool IsConnected => _host.ConnectedState == 1;

        public RdpInputWindowApplyResult SetInputBlocked(bool blocked) =>
            _host.SetInputBlocked(blocked);
    }

    /// <summary>
    /// 在已连接的会话上重新读回 RDP 输入窗口状态。MCP 启动前必须调用，
    /// 不能只检查设置里的 WatchMode 布尔值。
    /// </summary>
    public void VerifyWatchModeIsolation()
    {
        ThrowIfDisposed();
        if (!WatchModeEnabled)
        {
            throw new InvalidOperationException(Locale.Get("Mcp.WatchMode.Failed"));
        }

        var host = _desktopWindow?.RdpHost;
        if (host?.ConnectedState != 1)
        {
            // 未连接时不存在可接收本机输入的 RDP 输入窗口；登录完成回调会再次
            // 施加并验证，失败时直接断开，因此这里不能把“尚未连接”当成失败。
            _watchModeVerified = false;
            return;
        }

        if (host.SetInputBlocked(true) != RdpInputWindowApplyResult.Applied)
        {
            _watchModeVerified = false;
            throw new InvalidOperationException(Locale.Get("Mcp.WatchMode.Failed"));
        }

        _watchModeVerified = true;
    }

    /// <summary>
    /// 切换分身桌面分辨率。优先直接切换；失败重试一次，仍失败才重连 RDP。
    /// </summary>
    public readonly record struct DesktopSizeChangeResult(
        bool ReconnectStarted,
        bool Applying);

    public DesktopSizeChangeResult SetDesktopSize(int width, int height)
    {
        ThrowIfDisposed();
        var wasAutomatic = AutomaticDesktopSizeEnabled;
        if (!SessionSettings.IsValidDesktopSize(width, height))
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                Locale.Format(
                    "Svc.Error.ResolutionRange",
                    SessionSettings.MinDesktopWidth,
                    SessionSettings.MinDesktopHeight,
                    SessionSettings.MaxDesktopWidth,
                    SessionSettings.MaxDesktopHeight));
        }

        // MS-RDPEDISP 要求显示器宽度为偶数；直接切换和保存使用同一值。
        if ((width & 1) != 0)
        {
            width--;
        }

        _settings.Current.Session.AutomaticDesktopSize = false;
        _settings.Current.Session.AutomaticDesktopTarget = AutomaticDesktopSizeTarget.Window;
        _settings.Current.Session.DesktopWidth = width;
        _settings.Current.Session.DesktopHeight = height;
        _settings.SaveSoon();

        // 新的固定分辨率请求作废上一轮还在等待确认的请求。
        _resolutionConfirmationPendingFor = null;
        var generation = ++_fixedDesktopSizeGeneration;
        var settingsGeneration = _settingsReconnectGeneration;

        // 分辨率变了，全屏下「1:1 还是自适应」的判定前提也变了，通知界面重新算。
        var window = EnsureDesktopWindow();
        if (wasAutomatic)
        {
            // 自动请求的待确认状态不能跨模式保留；固定请求产生的尺寸报告
            // 也不能用来确认它。
            window.ResetDisplayConfirmation();
        }
        // 固定模式必须在下一次连接/切换前告诉控件：远端尺寸按物理像素提交，
        // 连接时也按 100% 缩放，避免本机 DPI 把固定分辨率放大。
        window.RdpHost.SetDisplayMode(true, SmartSizingEnabled);
        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);

        window.RdpHost.UpdatePendingReconnectDesktopSize(DesktopSize, exactDesktopSize: true);
        if (window.RdpHost.ConnectedState == 0 && ChildSessionId is null)
        {
            RefreshState(Locale.Format("Svc.Status.ResolutionSetNext", width, height));
            return new DesktopSizeChangeResult(false, false);
        }

        if (window.RdpHost.ConnectedState != 1)
        {
            // 已经断开但会话还在：直接切不了，只能重连。
            var reconnect = ReconnectForRdpSettingChange(
                window,
                RdpSettingChange.Resolution,
                Locale.Format("Svc.Status.ResolutionApplied", width, height));
            return new DesktopSizeChangeResult(reconnect, true);
        }

        RefreshState(Locale.Format("Svc.Status.ResolutionApplying", width, height));
        _ = ApplyFixedDesktopSizeAsync(window, width, height, generation, settingsGeneration);
        return new DesktopSizeChangeResult(false, true);
    }

    /// <summary>
    /// 优先用 UpdateSessionDisplaySettings 直接切固定分辨率：
    /// 等待确认，失败重试一次，连续两次失败才重连。
    /// </summary>
    private async Task ApplyFixedDesktopSizeAsync(
        MainWindow window,
        int width,
        int height,
        int generation,
        int settingsGeneration)
    {
        bool StillOwned() =>
            generation == _fixedDesktopSizeGeneration
            && settingsGeneration == _settingsReconnectGeneration
            && !_disposed;

        try
        {
            var requested = RdpDisplaySettings.FromFixedSize(width, height);
            var targetSize = requested.DesktopSize;
            // 让无关的设置重连在接管时能把仍未确认的固定目标一起带走。
            _inFlightFixedSizeTarget = targetSize;
            _inFlightFixedSizeGeneration = generation;

            // Windows 登录界面可能锁定分辨率。登录完成前不提交任何
            // UpdateSessionDisplaySettings，等真正进入桌面后再按最新目标发一次。
            if (!await WaitForLoginCompleteAsync(window, generation, settingsGeneration)
                    .ConfigureAwait(true))
            {
                if (!StillOwned())
                {
                    RecordUnconfirmedFixedSizeIfSuperseded(
                        window.RdpHost,
                        targetSize,
                        generation,
                        settingsGeneration);
                    return;
                }

                window.Dispatcher.Invoke(() =>
                    ReconnectForRdpSettingChange(
                        window,
                        RdpSettingChange.Resolution,
                        Locale.Format("Svc.Status.ResolutionApplied", width, height)));
                return;
            }

            var loginRetries = 0;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (!StillOwned())
                {
                    RecordUnconfirmedFixedSizeIfSuperseded(
                        window.RdpHost,
                        targetSize,
                        generation,
                        settingsGeneration);
                    return;
                }

                var reportVersionBeforeRequest = 0L;
                var update = await window.Dispatcher.InvokeAsync(() =>
                {
                    if (!StillOwned())
                    {
                        return RdpActiveXHost.RdpDisplayUpdateResult.NotConnected;
                    }

                    reportVersionBeforeRequest = window.RdpHost.DesktopSizeReportVersion;
                    return window.RdpHost.RequestDesktopDisplay(requested, fixedResolution: true);
                });
                if (update == RdpActiveXHost.RdpDisplayUpdateResult.NotConnected)
                {
                    await Task.Delay(200).ConfigureAwait(true);
                    continue;
                }

                if (update == RdpActiveXHost.RdpDisplayUpdateResult.NotReady)
                {
                    // 登录状态在等待期间丢失：重新等登录，再提交一次，
                    // 不能用属性读回的缓存尺寸直接确认。
                    var recovered = loginRetries < 2
                        && await WaitForLoginCompleteAsync(
                                window,
                                generation,
                                settingsGeneration)
                            .ConfigureAwait(true)
                        && StillOwned();
                    await Task.Delay(200).ConfigureAwait(true);
                    if (recovered)
                    {
                        // 登录恢复后重新提交，不消耗真正提交请求的次数。
                        loginRetries++;
                        attempt--;
                    }

                    continue;
                }

                // 只有本次真的提交了新请求，才要求一个“请求之后”的新报告。
                // 相同请求在确认窗口内被合并时，当前报告仍可作为结果。
                var minimumReportVersion =
                    update == RdpActiveXHost.RdpDisplayUpdateResult.Sent
                        ? reportVersionBeforeRequest
                        : (long?)null;
                if (await WaitForDesktopSizeAsync(
                            window,
                            requested.DesktopSize,
                            generation,
                            settingsGeneration,
                            minimumReportVersion)
                        .ConfigureAwait(true))
                {
                    if (!StillOwned())
                    {
                        RecordUnconfirmedFixedSizeIfSuperseded(
                            window.RdpHost,
                            targetSize,
                            generation,
                            settingsGeneration);
                        return;
                    }

                    // 后续一次精确确认成功，也消费掉之前遗留的“未确认”提示。
                    _resolutionConfirmationPendingFor = null;
                    RefreshState(Locale.Format(
                        "Svc.Status.ResolutionApplied", width, height));
                    return;
                }

                await Task.Delay(200).ConfigureAwait(true);
            }

            if (!StillOwned())
            {
                RecordUnconfirmedFixedSizeIfSuperseded(
                    window.RdpHost,
                    targetSize,
                    generation,
                    settingsGeneration);
                return;
            }

            window.Dispatcher.Invoke(() =>
            {
                if (!StillOwned())
                {
                    RecordUnconfirmedFixedSizeIfSuperseded(
                        window.RdpHost,
                        targetSize,
                        generation,
                        settingsGeneration);
                    return;
                }

                RefreshState(Locale.Format(
                    "Svc.Status.ResolutionReconnecting", width, height));
                ReconnectForRdpSettingChange(
                    window,
                    RdpSettingChange.Resolution,
                    Locale.Format("Svc.Status.ResolutionApplied", width, height));
            });
        }
        catch (Exception exception)
        {
            AppLog.Warn("直接切换分辨率失败，保留当前桌面。", exception);
            if (StillOwned())
            {
                try
                {
                    window.Dispatcher.Invoke(() =>
                        ReconnectForRdpSettingChange(
                            window,
                            RdpSettingChange.Resolution,
                            Locale.Format("Svc.Status.ResolutionApplied", width, height)));
                }
                catch (Exception reconnectError)
                {
                    AppLog.Warn("直接切换失败后的重连也失败。", reconnectError);
                }
            }
        }
        finally
        {
            // 本次在途请求结束（成功、失败或被接管）后清掉共享标记；
            // 若已被新一代固定请求替换则不要动它的标记。
            if (_inFlightFixedSizeGeneration == generation)
            {
                _inFlightFixedSizeTarget = null;
            }
        }
    }

    /// <summary>
    /// 固定分辨率请求被无关的设置重连取代时，把仍未确认的目标保留下来，
    /// 避免重连后的登录流程只看到设置变更而漏掉分辨率。
    /// </summary>
    private void RecordUnconfirmedFixedSizeIfSuperseded(
        RdpActiveXHost host,
        DrawingSize target,
        int generation,
        int settingsGeneration)
    {
        // 被新的固定分辨率请求取代时，由新请求自己维护待确认状态；
        // 用户主动切回主桌面导致的断开也不能再写“未确认”状态。
        // 若替代重连已经接管并清空了在途目标，旧等待者不要再覆盖。
        if (generation != _fixedDesktopSizeGeneration
            || settingsGeneration == _settingsReconnectGeneration
            || _settingsReconnectGeneration == _intentionalDisconnectGeneration
            || AutomaticDesktopSizeEnabled
            || (_inFlightFixedSizeGeneration == generation
                && _inFlightFixedSizeTarget is null))
        {
            return;
        }

        if (host.ReportedDesktopSizeIsLive
            && host.ReportedDesktopSize is { } reported
            && reported.Width == target.Width
            && reported.Height == target.Height)
        {
            _resolutionConfirmationPendingFor = null;
            return;
        }

        _resolutionConfirmationPendingFor = target;
        RefreshState(Locale.Format(
            "Svc.Status.ResolutionUnconfirmed",
            target.Width,
            target.Height));
    }

    /// <summary>
    /// 等待 RDP 登录完成。登录界面期间不提交分辨率请求；连接明确断开时
    /// 返回 false，让调用方走重连流程。
    /// </summary>
    private async Task<bool> WaitForLoginCompleteAsync(
        MainWindow window,
        int generation,
        int settingsGeneration)
    {
        long? statusReadFailedSince = null;
        var loginDeadline = Environment.TickCount64 + 60_000;
        while (true)
        {
            if (Environment.TickCount64 >= loginDeadline)
            {
                AppLog.Warn("等待登录完成超时，停止等待。");
                return false;
            }

            if (generation != _fixedDesktopSizeGeneration
                || settingsGeneration != _settingsReconnectGeneration
                || _disposed)
            {
                return false;
            }

            var state = await window.Dispatcher.InvokeAsync(() =>
            {
                if (generation != _fixedDesktopSizeGeneration
                    || settingsGeneration != _settingsReconnectGeneration
                    || _disposed)
                {
                    return -2;
                }

                try
                {
                    var connected = window.RdpHost.ConnectedState;
                    if (connected == 1 && window.RdpHost.LoginComplete)
                    {
                        return 1;
                    }

                    // 已连上但登录还没完成：不能报告成功，否则调用方会把
                    // 分辨率请求当成已提交；继续等待登录完成。
                    return connected == 1 ? 2 : connected;
                }
                catch (Exception error) when (error is not OutOfMemoryException
                                                  and not StackOverflowException)
                {
                    AppLog.Warn("等待登录完成时读取连接状态失败，稍后重试。", error);
                    return -1;
                }
            });

            if (state == 1)
            {
                return true;
            }

            if (state == 0)
            {
                return false;
            }

            if (state == -1)
            {
                statusReadFailedSince ??= Environment.TickCount64;
                if (Environment.TickCount64 - statusReadFailedSince.Value >= 10_000)
                {
                    AppLog.Warn("等待登录完成时连续读取连接状态失败，已停止等待。");
                    return false;
                }
            }
            else
            {
                statusReadFailedSince = null;
            }

            await Task.Delay(100).ConfigureAwait(true);
        }
    }

    private async Task<bool> WaitForDesktopSizeAsync(
        MainWindow window,
        DrawingSize expected,
        int generation,
        int settingsGeneration,
        long? minimumReportVersion = null)
    {
        // 登录没完成时请求还没有真正提交，不能把这几秒算进 3 秒确认窗口。
        // 先等登录（受连接超时约束），登录后再从“实际可确认”的时刻开始计时。
        var loginDeadline = Environment.TickCount64 + (long)ConnectionTimeout.TotalMilliseconds;
        var sizeDeadline = long.MaxValue;
        while (true)
        {
            if (generation != _fixedDesktopSizeGeneration
                || settingsGeneration != _settingsReconnectGeneration
                || _disposed)
            {
                return false;
            }

            var snapshot = await window.Dispatcher.InvokeAsync(() =>
            {
                if (generation != _fixedDesktopSizeGeneration
                    || settingsGeneration != _settingsReconnectGeneration
                    || _disposed)
                {
                    return (Owned: false, State: 0, Ready: false, Matches: false);
                }

                int connectedState;
                try
                {
                    connectedState = window.RdpHost.ConnectedState;
                }
                catch (Exception error) when (error is not OutOfMemoryException
                                                  and not StackOverflowException)
                {
                    AppLog.Warn("等待分辨率确认时读取连接状态失败，稍后重试。", error);
                    return (Owned: true, State: -1, Ready: false, Matches: false);
                }

                if (connectedState != 1 || !window.RdpHost.LoginComplete)
                {
                    return (Owned: true, State: connectedState, Ready: false, Matches: false);
                }

                window.RdpHost.RefreshReportedDesktopSize();
                // 固定分辨率必须精确匹配；2px 容差会把 1280×720 当成
                // 1282×720 已生效，从而提前结束重试。
                // 固定分辨率必须有实时回调佐证；属性读回可能只是我们把
                // 目标值写进控件后的初始尺寸。
                var matches = window.RdpHost.ReportedDesktopSizeIsLive
                              && window.RdpHost.ReportedDesktopSize is { } reported
                              && reported.Width == expected.Width
                              && reported.Height == expected.Height;
                if (matches && minimumReportVersion is { } minimum)
                {
                    matches = window.RdpHost.DesktopSizeReportVersion > minimum;
                }

                return (Owned: true, State: connectedState, Ready: true, Matches: matches);
            });

            if (!snapshot.Owned || snapshot.State == 0)
            {
                // 明确断开时无需再等登录；交给上层重连。
                return false;
            }

            var now = Environment.TickCount64;
            // 尺寸窗口一旦开始计时，即使中间状态读取失败也要持续生效，
            // 迟到的匹配报告不能绕过已经过期的确认窗口。
            if (sizeDeadline != long.MaxValue && now >= sizeDeadline)
            {
                return false;
            }

            if (snapshot.Ready)
            {
                if (snapshot.Matches)
                {
                    return true;
                }

                if (sizeDeadline == long.MaxValue)
                {
                    sizeDeadline = now + 3000;
                }
            }
            else if (now >= loginDeadline)
            {
                return false;
            }

            await Task.Delay(100).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// 通过 Windows.Graphics.Capture 捕获 RDP 控件画面。
    ///
    /// WGC 只能捕获顶层窗口，因此这里捕获主窗口并裁剪 RDP 控件区域。
    /// <paramref name="native"/> 为 true 时会临时把窗口调整到分身分辨率，
    /// 让控件以 1:1 渲染；窗口大于屏幕时 WGC 仍能拿到完整表面。
    /// </summary>
    internal async Task<RdpScreenshotOutcome> CaptureRdpScreenshotAsync(
        int? left,
        int? top,
        int? width,
        int? height,
        bool native,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _rdpScreenshotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 请求可能在等待截图闸门时，用户关闭了 RDP 截图或切换到纯文本模式。
            // 获准入口时仍需在临界区内复查，避免旧请求继续创建 WGC 捕获。
            if (!_settings.Current.Mcp.ShouldWarmUpRdpCapture)
            {
                RdpWgcCapture.ResetAll();
                return ScreenshotFailure("RDP 截图已禁用，或当前为纯文本模式。");
            }

            if (!_dispatcher.CheckAccess())
            {
                return await _dispatcher
                    .InvokeAsync(
                        () => CaptureRdpScreenshotCoreAsync(
                            left,
                            top,
                            width,
                            height,
                            native,
                            cancellationToken),
                        DispatcherPriority.Normal,
                        cancellationToken)
                    .Task
                    .Unwrap()
                    .ConfigureAwait(false);
            }

            return await CaptureRdpScreenshotCoreAsync(
                left,
                top,
                width,
                height,
                native,
                cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            // 截图执行期间设置也可能被撤销；结束时再清理一次，确保不会留下
            // 在临界区内新登记的常驻 WGC 会话。
            if (!_settings.Current.Mcp.ShouldWarmUpRdpCapture)
            {
                RdpWgcCapture.ResetAll();
            }

            _rdpScreenshotGate.Release();
        }
    }

    /// <summary>
    /// 释放 WGC 常驻捕获会话。MCP 关闭时调用；下次启用后首次截图会按需重建。
    /// </summary>
    internal void ResetWgcCapture() => RdpWgcCapture.ResetAll();

    /// <summary>
    /// 根据当前 MCP 设置同步 WGC 常驻捕获会话：
    /// 需要 RDP 截图时预热，不需要时立即释放，避免残留捕获黄框。
    /// </summary>
    internal void RefreshMcpCaptureWarmup()
    {
        if (_disposed)
        {
            return;
        }

        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(RefreshMcpCaptureWarmup));
            return;
        }

        if (!_settings.Current.Mcp.ShouldWarmUpRdpCapture)
        {
            RdpWgcCapture.ResetAll();
            return;
        }

        if (_desktopWindow is not { } captureWindow
            || captureWindow.RdpHost.ConnectedState != 1
            || !captureWindow.RdpHost.LoginComplete)
        {
            return;
        }

        var captureHandle = new WindowInteropHelper(captureWindow).Handle;
        if (captureHandle == IntPtr.Zero)
        {
            return;
        }

        RdpWgcCapture.WarmUp(captureHandle);
        if (TryGetRdpControlCrop(captureWindow.RdpHost, captureHandle, out var crop))
        {
            RdpWgcCapture.SetControlCrop(captureHandle, crop);
        }
    }

    private async Task<RdpScreenshotOutcome> CaptureRdpScreenshotCoreAsync(
        int? left,
        int? top,
        int? width,
        int? height,
        bool native,
        CancellationToken cancellationToken)
    {
        var window = _desktopWindow;
        if (window is null || window.RdpHost.ConnectedState != 1)
        {
            return ScreenshotFailure("分身桌面尚未连接。");
        }

        var host = window.RdpHost;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return ScreenshotFailure("主窗口句柄不可用。");
        }

        var regionLeft = left ?? 0;
        var regionTop = top ?? 0;
        // 明显的非法区域在改窗口几何之前就拒绝；动态桌面尺寸相关的
        // 越界检查仍放在等待之后，用最终快照再做一次。
        if (regionLeft < 0
            || regionTop < 0
            || (width is <= 0)
            || (height is <= 0))
        {
            return ScreenshotFailure("截图区域必须完全位于分身桌面内。");
        }

        // 截图的区域校验必须使用等待后的最终快照；这里不能先用
        // 还未生效的 DesktopSize 提前拒绝，否则固定分辨率切换确认期间
        // 仍属于旧桌面的合法区域会被误判。

        var savedState = window.WindowState;
        var savedLeft = window.Left;
        var savedTop = window.Top;
        var savedWidth = window.Width;
        var savedHeight = window.Height;
        var savedMaxWidth = window.MaxWidth;
        var savedMaxHeight = window.MaxHeight;
        ChildSessionNativeMethods.TryGetWindowRect(
            hwnd,
            out var savedWindowLeft,
            out var savedWindowTop,
            out var savedWindowWidth,
            out var savedWindowHeight);

        var wasMinimized = savedState == WindowState.Minimized
                           || ChildSessionNativeMethods.IsMinimized(hwnd);
        // 以 Win32 可见性为准：WPF 的 IsVisible 在外部 ShowWindow 后
        // 可能仍为 false，但 HWND 已经可见且可以被 WGC 捕获。
        var wasHidden = !ChildSessionNativeMethods.IsVisibleWindow(hwnd);
        var hasCaptureSession = RdpWgcCapture.HasSession(hwnd);
        var cachedControlCrop = RdpWgcCapture.GetControlCrop(hwnd);
        // 已建立的 WGC 会话在窗口最小化/隐藏后仍能继续取帧，viewport
        // 捕获无需把窗口拉到前台；native 需要改尺寸，仍要临时显示。
        var canCaptureWhileHidden = (wasMinimized || wasHidden)
                                    && hasCaptureSession
                                    && cachedControlCrop is not null
                                    && !native;
        var temporarilyShown = (wasMinimized || wasHidden) && !canCaptureWhileHidden;
        var nativeApplied = false;
        string? warning = null;

        try
        {
            if (!canCaptureWhileHidden)
            {
                if (wasMinimized)
                {
                    window.WindowState = WindowState.Normal;
                }

                if (wasHidden)
                {
                    // 窗口可能被 Win32 ShowWindow(SW_HIDE) 隐藏，而 WPF 仍认为
                    // IsVisible=true。先 Hide 再 Show，强制 WPF 重新显示。
                    window.Hide();
                    window.Show();
                    window.WindowState = WindowState.Normal;
                }

                if (temporarilyShown || wasMinimized)
                {
                    _ = ChildSessionNativeMethods.ForceShowWindowForCapture(hwnd);
                    await Task.Delay(500, cancellationToken).ConfigureAwait(true);
                    if (!ChildSessionNativeMethods.IsVisibleWindow(hwnd)
                        || ChildSessionNativeMethods.IsMinimized(hwnd))
                    {
                        return ScreenshotFailure("窗口处于隐藏或最小化状态，且无法临时恢复。");
                    }
                }
            }

            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Render);

            if (native)
            {
                window.MaxWidth = double.PositiveInfinity;
                window.MaxHeight = double.PositiveInfinity;
                nativeApplied = await TryResizeForNativeCaptureAsync(
                    window,
                    host,
                    hwnd,
                    RenderedDesktopSize,
                    cancellationToken).ConfigureAwait(true);
                if (!nativeApplied)
                {
                    warning = "无法把窗口调整到分身分辨率，已返回当前视口画面。";
                }
            }

            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Render);

            // 前面的等待里自动分辨率可能又改了远端桌面。区域校验、坐标映射
            // 和缓存键必须共用这个最终快照，否则会按旧尺寸裁剪新桌面。
            var desktopSize = RenderedDesktopSize;
            var regionWidth = width ?? desktopSize.Width;
            var regionHeight = height ?? desktopSize.Height;
            if (regionLeft < 0
                || regionTop < 0
                || regionWidth <= 0
                || regionHeight <= 0
                || (long)regionLeft + regionWidth > desktopSize.Width
                || (long)regionTop + regionHeight > desktopSize.Height)
            {
                // 需要先让 finally 恢复为 native 截图临时改掉的窗口几何。
                nativeApplied = false;
                return ScreenshotFailure("截图区域必须完全位于分身桌面内。");
            }

            if (nativeApplied && !IsHostReadyForNativeCapture(host, desktopSize))
            {
                // 等待期间自动分辨率又变了，或控件客户区仍小于桌面（会出现
                // 原生滚动条/缺边），当前画面不能再当作 1:1 原生截图。
                // 回退到视口画面，并让 finally 恢复临时调整过的窗口几何。
                nativeApplied = false;
                warning = string.IsNullOrWhiteSpace(warning)
                    ? "截图期间桌面尺寸或 RDP 控件尺寸发生变化，已返回当前视口画面。"
                    : warning + " 截图期间桌面尺寸或 RDP 控件尺寸发生变化，已返回当前视口画面。";
            }

            DrawingRectangle controlCrop;
            if (canCaptureWhileHidden)
            {
                if (cachedControlCrop is not { } hiddenCrop)
                {
                    return ScreenshotFailure("窗口最小化/隐藏，且没有缓存的 RDP 控件区域。");
                }

                controlCrop = hiddenCrop;
            }
            else
            {
                if (!TryGetRdpControlCrop(host, hwnd, out controlCrop))
                {
                    return ScreenshotFailure("无法读取窗口或 RDP 控件的位置。");
                }

                RdpWgcCapture.SetControlCrop(hwnd, controlCrop);
            }

            var hostWidth = controlCrop.Width;
            var hostHeight = controlCrop.Height;
            if (hostWidth <= 0 || hostHeight <= 0)
            {
                return ScreenshotFailure("RDP 控件没有可捕获的尺寸。");
            }

            var cropX = controlCrop.X;
            var cropY = controlCrop.Y;

            // 缩放写入失败后控件实际模式未知，不能拿期望值换算截图坐标。
            if (host.ConfirmedSmartSizing is not { } smartSizingActive)
            {
                return ScreenshotFailure("无法确认当前 RDP 自适应缩放状态，请重新连接后再试区域截图。");
            }

            if (!TryMapScreenshotRegion(
                    smartSizingActive,
                    desktopSize.Width,
                    desktopSize.Height,
                    hostWidth,
                    hostHeight,
                    regionLeft,
                    regionTop,
                    regionWidth,
                    regionHeight,
                    out var mappedRegion,
                    out var viewportOnly,
                    out var mapError))
            {
                return ScreenshotFailure(mapError!);
            }

            if (viewportOnly)
            {
                warning = "当前为 1:1 显示，仅返回可见视口画面。";
            }

            var crop = new DrawingRectangle(
                cropX + mappedRegion.X,
                cropY + mappedRegion.Y,
                mappedRegion.Width,
                mappedRegion.Height);
            if (native && nativeApplied)
            {
                // 窗口尺寸已变化，旧 frame pool 的尺寸不再匹配。
                RdpWgcCapture.Reset(hwnd);
            }

            var scaleKey = (smartSizingActive ? "smart" : "one")
                           + ":" + desktopSize.Width + "x" + desktopSize.Height
                           + ":" + hostWidth + "x" + hostHeight;
            var capture = await RdpWgcCapture
                .CaptureAsync(hwnd, crop, scaleKey, cancellationToken)
                .ConfigureAwait(true);
            if (!capture.Success)
            {
                return ScreenshotFailure(capture.Error ?? "Windows.Graphics.Capture 没有返回画面。");
            }

            // 等待/捕获期间自动分辨率可能再次改变远端桌面；此时缓存帧和
            // 坐标映射都属于旧尺寸，丢弃并要求调用方重试。
            host.RefreshReportedDesktopSize();
            if (RenderedDesktopSize != desktopSize)
            {
                nativeApplied = false;
                RdpWgcCapture.Reset(hwnd);
                return ScreenshotFailure("截图期间桌面尺寸发生变化，请重试截图。");
            }

            if (capture.UsedCachedFrame)
            {
                warning = string.IsNullOrWhiteSpace(warning)
                    ? "窗口当前没有新帧，返回最后一帧画面。"
                    : warning + " 窗口当前没有新帧，返回最后一帧画面。";
            }

            return new RdpScreenshotOutcome(
                true,
                capture.PngBytes,
                capture.Width,
                capture.Height,
                temporarilyShown,
                nativeApplied,
                capture.UsedCachedFrame,
                warning,
                null);
        }
        finally
        {
            // native 成功调整到 1:1 后保留新窗口尺寸，不回滚，避免用户看到
            // 一次“放大再缩回”的闪烁。只有调整失败时才恢复原尺寸/位置。
            if ((!native || !nativeApplied)
                && savedWindowWidth > 0
                && savedWindowHeight > 0)
            {
                _ = ChildSessionNativeMethods.TrySetWindowRect(
                    hwnd,
                    savedWindowLeft,
                    savedWindowTop,
                    savedWindowWidth,
                    savedWindowHeight);
                if (!wasHidden)
                {
                    window.Left = savedLeft;
                    window.Top = savedTop;
                    window.Width = savedWidth;
                    window.Height = savedHeight;
                }
            }

            window.MaxWidth = savedMaxWidth;
            window.MaxHeight = savedMaxHeight;

            // 只恢复“可见性”，不恢复尺寸/位置；隐藏和最小化是用户预期状态。
            // 如果等待期间用户主动 ShowWindow，必须保持用户要求的可见状态。
            if (wasHidden && _windowHiddenByUser)
            {
                window.Hide();
            }
            else if (wasMinimized)
            {
                window.WindowState = WindowState.Minimized;
            }
            else if (!nativeApplied && savedState != WindowState.Normal)
            {
                window.WindowState = savedState;
            }
        }
    }

    /// <summary>
    /// 把分身桌面坐标映射到 RDP 控件的像素坐标。
    ///
    /// 自适应缩放时按比例映射；1:1 显示时桌面像素与控件像素一一对应，
    /// 按比例会把区域映射错位。1:1 且窗口小于桌面时，全桌面请求退化为
    /// 可见视口；其他超出视口的区域直接拒绝，避免返回错误位置。
    /// </summary>
    internal static bool TryMapScreenshotRegion(
        bool smartSizing,
        int desktopWidth,
        int desktopHeight,
        int hostWidth,
        int hostHeight,
        int left,
        int top,
        int width,
        int height,
        out DrawingRectangle region,
        out bool viewportOnly,
        out string? error)
    {
        region = default;
        viewportOnly = false;
        error = null;

        if (desktopWidth <= 0
            || desktopHeight <= 0
            || hostWidth <= 0
            || hostHeight <= 0
            || width <= 0
            || height <= 0)
        {
            error = "截图区域或控件尺寸无效。";
            return false;
        }

        int mappedLeft;
        int mappedTop;
        int mappedWidth;
        int mappedHeight;
        if (smartSizing)
        {
            mappedLeft = (int)((long)left * hostWidth / desktopWidth);
            mappedTop = (int)((long)top * hostHeight / desktopHeight);
            mappedWidth = Math.Max(
                1,
                (int)((long)width * hostWidth / desktopWidth));
            mappedHeight = Math.Max(
                1,
                (int)((long)height * hostHeight / desktopHeight));
        }
        else
        {
            mappedLeft = left;
            mappedTop = top;
            mappedWidth = width;
            mappedHeight = height;

            var fullDesktop = left == 0
                              && top == 0
                              && width == desktopWidth
                              && height == desktopHeight;
            if (fullDesktop
                && (width > hostWidth || height > hostHeight))
            {
                mappedLeft = 0;
                mappedTop = 0;
                mappedWidth = hostWidth;
                mappedHeight = hostHeight;
                viewportOnly = true;
            }
            else if ((long)mappedLeft + mappedWidth > hostWidth
                     || (long)mappedTop + mappedHeight > hostHeight)
            {
                error = "当前为 1:1 显示，截图区域超出可见视口；"
                        + "请缩小区域，或切换到自适应缩放后再截取。";
                return false;
            }
        }

        mappedLeft = Math.Max(0, mappedLeft);
        mappedTop = Math.Max(0, mappedTop);
        mappedWidth = Math.Min(mappedWidth, hostWidth - mappedLeft);
        mappedHeight = Math.Min(mappedHeight, hostHeight - mappedTop);
        if (mappedWidth <= 0 || mappedHeight <= 0)
        {
            error = "截图区域映射后没有可见像素。";
            return false;
        }

        region = new DrawingRectangle(mappedLeft, mappedTop, mappedWidth, mappedHeight);
        return true;
    }

    private static bool IsHostReadyForNativeCapture(RdpActiveXHost host, DrawingSize desktopSize) =>
        IsHostReadyForNativeCapture(
            host.Width,
            host.Height,
            host.ClientSize.Width,
            host.ClientSize.Height,
            desktopSize);

    internal static bool IsHostReadyForNativeCapture(
        int hostWidth,
        int hostHeight,
        int clientWidth,
        int clientHeight,
        DrawingSize desktopSize) =>
        clientWidth >= desktopSize.Width
        && clientHeight >= desktopSize.Height
        && hostWidth <= desktopSize.Width + 2
        && hostHeight <= desktopSize.Height + 2;

    /// <summary>
    /// 计算把 RDP 控件调整到桌面尺寸所需的窗口客户区大小。
    /// 自适应模式下视口会按桌面比例等比缩放内容，且 WindowsFormsHost 的
    /// DIP→像素截断可能让控件比桌面少 1px；仅扩大窗口宽度无法让等比内容变大，
    /// 因此额外留 1px 取整余量。
    /// </summary>
    internal static DrawingSize CalculateNativeCaptureClientSize(
        DrawingSize desktopSize,
        int hostLeft,
        int hostTop,
        int hostRight,
        int hostBottom,
        bool smartSizing)
    {
        var roundingMargin = smartSizing ? 1 : 0;
        return new DrawingSize(
            desktopSize.Width + roundingMargin + Math.Max(0, hostLeft) + Math.Max(0, hostRight),
            desktopSize.Height + roundingMargin + Math.Max(0, hostTop) + Math.Max(0, hostBottom));
    }

    private async Task<bool> TryResizeForNativeCaptureAsync(
        MainWindow window,
        RdpActiveXHost host,
        IntPtr hwnd,
        DrawingSize desktopSize,
        CancellationToken cancellationToken)
    {
        window.SetNativeCaptureOversizeAllowed(true);
        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                window.UpdateLayout();
                if (IsHostReadyForNativeCapture(host, desktopSize))
                {
                    return true;
                }

                var physicalWidth = host.Width;
                var physicalHeight = host.Height;
                if (!ChildSessionNativeMethods.TryGetWindowRect(
                        hwnd,
                        out var windowLeft,
                        out var windowTop,
                        out var windowWidth,
                        out var windowHeight)
                    || !ChildSessionNativeMethods.TryGetClientRect(hwnd, out var clientWidth, out var clientHeight)
                    || !ChildSessionNativeMethods.TryGetClientOrigin(hwnd, out var clientLeft, out var clientTop))
                {
                    return false;
                }

                var hostScreen = host.PointToScreen(System.Drawing.Point.Empty);
                var hostLeft = hostScreen.X - clientLeft;
                var hostTop = hostScreen.Y - clientTop;
                var hostRight = clientWidth - hostLeft - physicalWidth;
                var hostBottom = clientHeight - hostTop - physicalHeight;
                var targetClient = CalculateNativeCaptureClientSize(
                    desktopSize,
                    hostLeft,
                    hostTop,
                    hostRight,
                    hostBottom,
                    host.ConfirmedSmartSizing == true);
                var desiredWindowWidth = targetClient.Width + (windowWidth - clientWidth);
                var desiredWindowHeight = targetClient.Height + (windowHeight - clientHeight);
                if (desiredWindowWidth <= 0
                    || desiredWindowHeight <= 0
                    || desiredWindowWidth > 16384
                    || desiredWindowHeight > 16384)
                {
                    return false;
                }

                if (!ChildSessionNativeMethods.TrySetWindowRect(
                        hwnd,
                        windowLeft,
                        windowTop,
                        desiredWindowWidth,
                        desiredWindowHeight))
                {
                    return false;
                }

                await Task.Delay(200, cancellationToken).ConfigureAwait(true);
            }

            window.UpdateLayout();
            return IsHostReadyForNativeCapture(host, desktopSize);
        }
        finally
        {
            window.SetNativeCaptureOversizeAllowed(false);
        }
    }

    private static bool TryGetRdpControlCrop(
        RdpActiveXHost host,
        IntPtr hwnd,
        out DrawingRectangle crop)
    {
        crop = default;
        if (!ChildSessionNativeMethods.TryGetWindowVisibleRect(
                hwnd,
                out var windowLeft,
                out var windowTop,
                out _,
                out _)
            || host.Width <= 0
            || host.Height <= 0)
        {
            return false;
        }

        var hostOrigin = host.PointToScreen(System.Drawing.Point.Empty);
        crop = new DrawingRectangle(
            hostOrigin.X - windowLeft,
            hostOrigin.Y - windowTop,
            host.Width,
            host.Height);
        return true;
    }

    private static RdpScreenshotOutcome ScreenshotFailure(string error) =>
        new(false, null, 0, 0, false, false, false, null, error);

    /// <summary>
    /// 在分身中启动一条已配置的目标程序。
    /// </summary>
    public Task LaunchTargetAsync(LaunchTarget target)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(target.Path))
        {
            throw new InvalidOperationException(Locale.Get("Svc.Error.NoTargetProgram"));
        }

        return LaunchProgramCoreAsync(
            target.Path,
            target.Arguments,
            target.RunAsAdministrator,
            isAutomatic: false,
            workingDirectory: target.WorkingDirectory);
    }

    /// <summary>
    /// 在分身中启动指定程序。
    /// </summary>
    public Task LaunchProgramAsync(string executablePath, bool runAsAdministrator)
    {
        ThrowIfDisposed();
        return LaunchProgramCoreAsync(executablePath, string.Empty, runAsAdministrator, isAutomatic: false);
    }

    /// <summary>
    /// 断开 RDP、注销分身会话并隐藏窗口。
    /// </summary>
    /// <param name="expectedSessionId">需要注销的预期会话标识；为空时注销当前分身会话。</param>
    public async Task LogoffAndHideAsync(uint? expectedSessionId = null)
    {
        _ = await LogoffAndHideCoreAsync(expectedSessionId, expectedGeneration: null);
    }

    private async Task<bool> LogoffAndHideCoreAsync(
        uint? expectedSessionId,
        int? expectedGeneration)
    {
        ThrowIfDisposed();

        await _launchSemaphore.WaitAsync();
        try
        {
            if (expectedGeneration is { } generation && generation != _startGeneration)
            {
                // 失败关闭可能在 UI 调度队列里等待；期间用户已经发起了新一轮连接。
                // 迟到的旧故障不能注销新会话。
                AppLog.Warn("已忽略上一代子会话的迟到隔离故障。");
                return false;
            }

            // WTS 查询失败不等于会话已经消失。注销前必须确认当前会话身份；
            // 查询故障时保持启动项守卫继续运行，绝不能带着不确定目标去注销。
            var activeSessionId = ChildSessionNativeMethods.GetChildSessionIdStrict();
            if (expectedSessionId is { } expected
                && activeSessionId is { } active
                && active != expected)
            {
                throw new InvalidOperationException(
                    Locale.Format("Svc.Status.SessionChanged", expected, active));
            }

            // 完成目标会话校验后再取消连接和重试状态，避免旧菜单项影响刚创建的新会话。
            await _operations.EndSessionAsync(async () =>
            {
                // 代际在这里推进：注销会让在途的登录/隔离检查失效，迟到的旧故障不能
                // 再去注销重新建起来的会话。校验没过时不会走到这里。
                _startGeneration++;
                Volatile.Write(ref _sessionEstablished, 0);
                _autoLaunchPending = false;
                _initialConnectionRetriesRemaining = 0;
                _pendingRdpSettingChanges = RdpSettingChange.None;
                _rdpSettingsReconnectRetriesRemaining = 0;

                // 注销也是主动断开：作废还在延时里的控件重建，别让它把刚注销的会话又连回来。
                _settingsReconnectGeneration++;
                _intentionalDisconnectGeneration = _settingsReconnectGeneration;
                _resolutionConfirmationPendingFor = null;
                _connectionAttemptCompletionSource?.TrySetResult(false);

                TryDisconnectRdpHost();
                RefreshState(Locale.Get("Svc.Status.LoggingOff"));

                // 使用已校验的会话号；若注销期间会话被替换，原生层会再次比对并拒绝。
                // 守卫保持到注销返回之后，避免注销失败时留下「启动项已关、守卫已停」的窗口。
                var terminatedSessionId = await Task.Run(() =>
                    activeSessionId is { } targetSessionId
                        ? ChildSessionNativeMethods.TerminateChildSession(targetSessionId)
                        : (uint?)null);
                _desktopWindow?.Hide();

                // 会话已经不在了，启动项必须立刻恢复：否则用户关掉桌面分身之后，
                // 本机的开机自启动一直是关的，他下次开机才会发现少了一堆程序。
                // 恢复可能部分成功或因 WTS/权限失败；守卫必须保留到整份日志写回成功，
                // 否则下一次连接尝试前可能出现重复启动程序。
                var restore = await Task.Run(RestoreStartupIsolationCore);
                if (restore.Success)
                {
                    StopStartupGuard();
                }
                else
                {
                    AppLog.Warn("注销后恢复启动项失败，稍后继续重试：" + restore.Message);
                }

                RefreshState(terminatedSessionId is null
                    ? Locale.Get("Svc.Status.NoSessionHidden")
                    : Locale.Format("Svc.Status.SessionLoggedOff", terminatedSessionId.Value));
            });

            return true;
        }
        finally
        {
            _launchSemaphore.Release();
        }
    }

    /// <summary>
    /// 连接前准备启动项隔离。
    ///
    /// 启动项隔离默认关闭：只有用户关掉「允许开机自启动项在分身里运行」时才真正关停；
    /// 否则把可能残留的关停日志恢复掉，让启动项照常运行。
    /// </summary>
    private async Task<StartupSnoozeResult> PrepareStartupIsolationAsync(
        bool startupAppsEnabled)
    {
        var suppress = !startupAppsEnabled;
        var service = _startupSnooze;

        StartupSnoozeResult result;
        try
        {
            // 计划任务 COM 查询、注册表写入和杀软放行等待都不能占着 UI 线程。
            // 新连接和崩溃后接管旧会话必须走不同路径：只有拿到严格 WTS 结果后，
            // 才允许复用旧日志，不能把查询失败当成“没有会话”。
            result = await Task.Run(() =>
                {
                    if (!suppress)
                    {
                        if (!service.IsSnoozed)
                        {
                            return StartupSnoozeResult.Ok("未发现需要恢复的启动项关停日志。");
                        }

                        // 用户显式启用启动项时也不能绕过会话边界：如果旧日志仍在，
                        // 必须确认没有活动分身，避免恢复后由连接/登录触发器再次拉起程序。
                        return service.RestoreIfChildAbsent();
                    }

                    var existingSessionId = ChildSessionNativeMethods.GetChildSessionIdStrict();
                    // 保留默认可见 Explorer，只用四个精确的 Explorer Run/RunOnce
                    // 策略跳过注册表与启动文件夹；计划任务和 UWP 仍逐项隔离。
                    // 这样既不会再出现隐藏门卫造成的黑屏，也不会直接改写
                    // 火绒等受保护启动项的原始值。
                    return existingSessionId.HasValue
                        ? service.EnsureSnoozedForExistingChildSession(
                            StartupIsolationMode.ExplorerRunPolicies)
                        : service.EnsureSnoozed(
                            StartupIsolationMode.ExplorerRunPolicies);
                })
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (IsStartupSnoozeException(exception))
        {
            AppLog.Warn("准备启动项隔离时出错。", exception);
            result = StartupSnoozeResult.Fail(
                "准备启动项隔离时出错，继续连接：" + exception.Message);
        }

        if (!result.Success && suppress && service.IsSnoozed)
        {
            // EnsureSnoozed 通常已经自行回滚；这里再补一次，覆盖回滚本身失败、
            // 或异常发生在落盘与回滚之间的极端情况。日志仍读不出来时保持原日志，
            // 下次启动会继续尝试恢复，不能为了「看起来干净」把证据删掉。
            StartupSnoozeResult recovery;
            try
            {
                recovery = await Task.Run(RestoreStartupIsolationCore).ConfigureAwait(true);
            }
            catch (Exception exception) when (IsStartupSnoozeException(exception))
            {
                AppLog.Warn("补做启动项恢复时出错。", exception);
                recovery = StartupSnoozeResult.Fail(exception.Message);
            }

            result = recovery.Success
                ? StartupSnoozeResult.Fail(
                    result.Message + "；已按日志恢复原启动项。",
                    result.Warnings)
                : StartupSnoozeResult.Fail(
                    result.Message + "；再次恢复原启动项失败：" + recovery.Message,
                    result.Warnings);
        }

        // 只要日志还在，就仍有需要恢复的系统状态；即使本次连接失败或恢复失败，
        // 也必须让注销/释放路径继续重试，不能把日志留在磁盘上却认为隔离未生效。
        // 恢复模式（用户显式启用）成功时日志应已删除，因此不会在断线时再改回去。
        _startupIsolationActive = suppress && service.IsSnoozed;
        _startupIsolationArmedTick = Environment.TickCount64;
        Interlocked.Exchange(ref _startupIsolationRestoreNotBeforeTick, 0);
        ReportStartupSnoozeResult(result);
        return result;
    }

    /// <summary>
    /// 在连接前启动子会话启动项守卫。守卫只按日志里记录的精确程序路径匹配，
    /// 且必须在子会话里；主桌面进程永远不在扫描范围内。
    /// <paramref name="startupExecutables"/> 是登录阶段无条件兜底的未确认项；
    /// <paramref name="managedStartupExecutables"/> 还包含已确认关闭的项，
    /// 常驻阶段只拦截由会话 0 服务重新拉起的副本。
    /// </summary>
    private void StartStartupGuard(
        System.Collections.Generic.IReadOnlyList<string>? startupExecutables,
        System.Collections.Generic.IReadOnlyList<string>? managedStartupExecutables)
    {
        if ((startupExecutables is null || startupExecutables.Count == 0)
            && (managedStartupExecutables is null || managedStartupExecutables.Count == 0))
        {
            StopStartupGuard();
            return;
        }

        try
        {
            var guard = new StartupGuardService(
                startupExecutables ?? Array.Empty<string>(),
                managedStartupExecutables ?? startupExecutables ?? Array.Empty<string>(),
                ChildSessionNativeMethods.GetChildSessionIdStrict,
                ChildSessionNativeMethods.TryGetSessionLogonTime,
                // 生命周期由 StopStartupGuard 显式管理。Dispose 会先取消连接等待，
                // 但注销子会话和恢复启动项尚未完成，守卫不能跟着提前退出。
                CancellationToken.None);
            guard.IsolationFailed += OnStartupGuardIsolationFailure;

            // 新守卫构建成功后再原子替换旧守卫。构建失败时旧守卫继续工作，
            // 不能先停旧守卫再失败，留下启动程序可以漏进子会话的窗口。
            var previous = Interlocked.Exchange(ref _startupGuard, guard);
            if (previous is not null)
            {
                previous.IsolationFailed -= OnStartupGuardIsolationFailure;
                previous.Dispose();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            // 守卫只是兜底手段，构造失败不应阻止用户启动分身；继续连接，
            // 启动项隔离仍按本次已写入的日志在断开/退出时恢复。
            AppLog.Warn(
                "启动子会话启动项守卫失败，继续连接：" + exception.Message,
                exception);
        }
    }

    private void StopStartupGuard(StartupGuardService? expected = null)
    {
        while (true)
        {
            var current = Volatile.Read(ref _startupGuard);
            if (current is null
                || (expected is not null && !ReferenceEquals(current, expected)))
            {
                // 新一次启动已经装入新守卫：旧恢复只负责自己那一份。
                return;
            }

            if (!ReferenceEquals(
                    Interlocked.CompareExchange(ref _startupGuard, null, current),
                    current))
            {
                continue;
            }

            current.IsolationFailed -= OnStartupGuardIsolationFailure;
            current.Dispose();
            return;
        }
    }

    /// <summary>
    /// 守卫构造失败后按日志恢复启动项。隔离已经写入日志，不能让启动项一直关着。
    /// </summary>
    private async Task RestoreStartupIsolationAfterGuardFailureAsync()
    {
        try
        {
            if (!_startupSnooze.IsSnoozed)
            {
                return;
            }

            var restore = await Task.Run(RestoreStartupIsolationCore).ConfigureAwait(true);
            if (restore.Success)
            {
                StopStartupGuard();
            }
            else
            {
                AppLog.Warn("启动守卫失败后暂未恢复启动项：" + restore.Message);
            }
        }
        catch (Exception exception) when (IsStartupSnoozeException(exception))
        {
            AppLog.Warn("启动守卫失败后恢复启动项时出错。", exception);
        }
    }

    /// <summary>
    /// 把启动项按日志写回原样。同步版本，调用方负责扔到后台线程。
    /// </summary>
    private StartupSnoozeResult RestoreStartupIsolationCore()
    {
        // 注销和孤儿兜底可能同时发现会话消失；两次 Restore 并发会争抢同一份
        // 日志并把已经恢复的启动项再按旧值写一遍，必须串行执行。
        lock (_startupIsolationRestoreGate)
        {
            if (!_startupSnooze.IsSnoozed)
            {
                _startupIsolationActive = false;
                Interlocked.Exchange(ref _startupIsolationRestoreNotBeforeTick, 0);
                return StartupSnoozeResult.Ok("没有需要恢复的启动项。");
            }

            StartupSnoozeResult result;
            try
            {
                result = _startupSnooze.RestoreIfChildAbsent();
            }
            catch (Exception exception) when (IsStartupSnoozeException(exception))
            {
                AppLog.Warn("恢复启动项失败。", exception);
                return StartupSnoozeResult.Fail("恢复启动项失败：" + exception.Message);
            }

            if (result.Success)
            {
                _startupIsolationActive = false;
                Interlocked.Exchange(ref _startupIsolationRestoreNotBeforeTick, 0);
            }

            return result;
        }
    }

    /// <summary>
    /// 保留分身退出时立即恢复启动项。与正常注销不同，这里允许子会话仍存在；
    /// 调用方必须在确认框里明确提示启动项可能进入仍在运行的分身。
    /// </summary>
    internal async Task<StartupSnoozeResult> RestoreStartupIsolationForPreservedExitAsync()
    {
        var result = await Task.Run(RestoreStartupIsolationKeepingSessionCore).ConfigureAwait(true);
        if (result.Success)
        {
            StopStartupGuard();
        }

        return result;
    }

    private StartupSnoozeResult RestoreStartupIsolationKeepingSessionCore()
    {
        lock (_startupIsolationRestoreGate)
        {
            if (!_startupSnooze.IsSnoozed)
            {
                _startupIsolationActive = false;
                Interlocked.Exchange(ref _startupIsolationRestoreNotBeforeTick, 0);
                return StartupSnoozeResult.Ok("没有需要恢复的启动项。");
            }

            var result = _startupSnooze.RestoreKeepingChildSession();
            if (result.Success)
            {
                _startupIsolationActive = false;
                Interlocked.Exchange(ref _startupIsolationRestoreNotBeforeTick, 0);
            }

            return result;
        }
    }

    /// <summary>
    /// 清空数据前强制确认启动项已恢复；失败时必须中止清理，不能先删日志。
    /// </summary>
    internal async Task<StartupSnoozeResult> RestoreStartupIsolationForResetAsync()
    {
        var result = await Task.Run(RestoreStartupIsolationCore).ConfigureAwait(true);
        if (result.Success)
        {
            StopStartupGuard();
        }

        return result;
    }

    /// <summary>
    /// 标记下一次 Dispose 不注销子会话，只断开 RDP 并退出。
    /// </summary>
    internal void PreserveSessionOnExit() => _preserveSessionOnExit = true;

    /// <summary>
    /// 兜底：会话自己消失了（用户从子桌面注销、会话被系统回收）时把启动项恢复回去。
    ///
    /// 刚关完启动项、会话还没建起来的这段窗口期里 ChildSessionId 也是空的，
    /// 所以要求「关停后至少 20 秒」才允许走这条路，避免刚关完就立刻恢复。
    /// </summary>
    private void RestoreStartupIsolationIfOrphaned()
    {
        if (!_startupIsolationActive || _disposed)
        {
            return;
        }

        if (ChildSessionId is not null || ConnectedState != 0)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _startupIsolationArmedTick < 20_000
            || now < Interlocked.Read(ref _startupIsolationRestoreNotBeforeTick))
        {
            return;
        }

        // 恢复可能要几秒，用独立标记避免每 500ms 重复排队；不能提前把
        // _startupIsolationActive 置 false，否则恢复失败后本轮再也不会重试。
        if (Interlocked.CompareExchange(ref _startupIsolationRestoreInProgress, 1, 0) != 0)
        {
            return;
        }

        AppLog.Info("尝试确认分身会话已经结束并恢复开机启动项。");
        // 捕获当前守卫：恢复期间新启动可能装入新守卫，旧恢复不能把它停掉。
        var expectedGuard = Volatile.Read(ref _startupGuard);
        _ = Task.Run(() =>
        {
            try
            {
                var result = RestoreStartupIsolationCore();
                if (result.Success)
                {
                    // 只有在 WTS 明确确认没有子会话并完成恢复后才停守卫。
                    // 查询失败时继续拦截，不能留下“日志还在、守卫却已停”的窗口。
                    StopStartupGuard(expectedGuard);
                }
                else
                {
                    // 恢复失败通常意味着会话仍在、WTS 查询失败或杀软/权限暂时未放行；
                    // 给系统接口留出冷却时间，避免状态轮询每 500ms 都触发一轮计划任务查询与恢复尝试。
                    Interlocked.Exchange(
                        ref _startupIsolationRestoreNotBeforeTick,
                        Environment.TickCount64 + 30_000);
                    AppLog.Warn("恢复启动项失败，保留日志稍后重试：" + result.Message);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _startupIsolationRestoreInProgress, 0);
            }
        });
    }

    private static void ReportStartupSnoozeResult(StartupSnoozeResult result)
    {
        if (!result.Success)
        {
            AppLog.Warn("启动项隔离未完成，按尽力而为继续：" + result.Message);
            return;
        }

        if (result.Warnings.Count > 0)
        {
            AppLog.Warn("部分启动项未能关停：" + string.Join("；", result.Warnings));
        }
    }

    private static bool IsStartupSnoozeException(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException
            or System.Text.Json.JsonException
            or InvalidOperationException
            or ArgumentException
            or NotSupportedException
            or Win32Exception;

    /// <summary>
    /// 关闭 Windows 的 Child Sessions 功能。属于高级操作，界面会二次确认。
    /// </summary>
    public void DisableChildSessionsFeature()
    {
        ThrowIfDisposed();
        ChildSessionNativeMethods.DisableChildSessions();
        RefreshState(Locale.Get("Svc.Status.ChildSessionsDisabled"));
    }

    /// <summary>
    /// 刷新状态文本与连接状态。
    /// </summary>
    /// <param name="operationMessage">覆盖显示的最近操作说明。</param>
    public void RefreshState(string? operationMessage = null)
    {
        if (_disposed)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(operationMessage))
        {
            _lastOperationMessage = operationMessage;
        }

        try
        {
            // 同步刷新代表最新事实：先推进版本，让在途的后台快照作废。
            Interlocked.Increment(ref _statusSnapshotVersion);
            var host = _desktopWindow?.RdpHost;
            var connectedState = host?.ConnectedState ?? 0;
            _loginInProgress = ComputeLoginInProgress(connectedState, host?.LoginComplete == true);
            _loginComplete = connectedState == 1 && host?.LoginComplete == true;
            ApplyStatusSnapshot(QueryStatusSnapshot(), connectedState);
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            StatusText = exception.GetBaseException().Message;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 状态轮询的 WTS、注册表和服务查询都在线程池执行；RDP ActiveX 的
    /// ConnectedState 仍由 UI 线程读取。这样 500ms 轮询不会把数毫秒到上百毫秒的
    /// 系统调用压到输入线程上，也不降低轮询频率或跳过状态检查。
    /// </summary>
    private async Task RefreshStateFromTimerAsync()
    {
        if (_disposed)
        {
            return;
        }

        StatusSnapshot snapshot;
        var connectedState = 0;
        var snapshotVersion = Volatile.Read(ref _statusSnapshotVersion);
        try
        {
            var host = _desktopWindow?.RdpHost;
            connectedState = host?.ConnectedState ?? 0;
            _loginInProgress = ComputeLoginInProgress(connectedState, host?.LoginComplete == true);
            _loginComplete = connectedState == 1 && host?.LoginComplete == true;
            snapshot = await Task.Run(QueryStatusSnapshot);
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            if (!_disposed)
            {
                StatusText = exception.GetBaseException().Message;
            }

            return;
        }

        if (_disposed)
        {
            return;
        }

        // 等待后台查询期间登录可能已经完成，同步刷新先发布了 1；这里再读一次，
        // 不能用旧快照把状态盖回 2，也不能据此重新开启凭据弹窗监听。
        var currentState = _desktopWindow?.RdpHost.ConnectedState ?? 0;
        if (currentState != connectedState
            || snapshotVersion != Volatile.Read(ref _statusSnapshotVersion))
        {
            return;
        }

        ApplyStatusSnapshot(snapshot, currentState);
    }

    private void RaiseStateChangedSafely()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            // 状态订正已经完成；一个订阅者失败不能阻断自动登录监听或下一轮轮询。
            AppLog.Error("状态变更订阅者抛出异常。", exception);
        }
    }

    private static StatusSnapshot QueryStatusSnapshot()
    {
        return new StatusSnapshot(
            ChildSessionNativeMethods.IsChildSessionsEnabled(),
            ChildSessionNativeMethods.TryGetChildSessionId(),
            DescribeTermServiceForStatus());
    }

    private void ApplyStatusSnapshot(StatusSnapshot snapshot, int connectedState)
    {
        ChildSessionId = snapshot.ChildSessionId;
        ConnectedState = connectedState;

        var connectionText = connectedState switch
        {
            0 => Locale.Get("Svc.Conn.None"),
            1 => Locale.Get("Svc.Conn.Connected"),
            2 => Locale.Get("Svc.Conn.Connecting"),
            _ => Locale.Format("Svc.Conn.Unknown", connectedState)
        };
        var sessionText = ChildSessionId?.ToString() ?? Locale.Get("Check.None");
        var mainText = _lastOperationMessage ?? connectionText;
        var enabledText = snapshot.ChildSessionsEnabled
            ? Locale.Get("Svc.Status.On")
            : Locale.Get("Svc.Status.Off");

        // 服务正常时不占用状态栏；只有「没启动」或「被禁用」才追加一段，
        // 让用户在点启动之前就能看出是环境问题、而不是连接问题。
        StatusText = Locale.Format("Svc.Status.Bar", mainText, connectionText, sessionText, enabledText)
                     + snapshot.TermServiceText;
    }

    private readonly record struct StatusSnapshot(
        bool ChildSessionsEnabled,
        uint? ChildSessionId,
        string TermServiceText);

    /// <summary>
    /// 状态栏里描述远程桌面服务的那一段：正常返回空串，异常时返回「 | TermService：未启动/已禁用」。
    /// </summary>
    private static string DescribeTermServiceForStatus()
    {
        var (state, startType) = ChildSessionEnvironmentCheck.QueryTermService();

        if (startType == "Disabled")
        {
            return Locale.Get("Svc.Status.TermDisabled");
        }

        return state is "Stopped" or "StopPending" ? Locale.Get("Svc.Status.TermStopped") : string.Empty;
    }

    /// <summary>
    /// 用户点「启动」时，把「已停止」的远程桌面服务拉起来。
    ///
    /// 只处理「启动类型正常、但服务没在运行」这一种情况：被禁用的服务不在这里动，
    /// 那需要改启动类型，属于用户的显式选择，交给诊断面板处理。
    /// 服务本来就在运行（或已禁用）时返回 false，调用方据此决定要不要重新预检。
    /// </summary>
    /// <param name="error">启动失败的原因；没做事或成功时为空。</param>
    /// <returns>本次是否真的把服务启动起来了。</returns>
    public bool TryStartTermServiceIfStopped(out string error)
    {
        error = string.Empty;

        var (state, startType) = ChildSessionEnvironmentCheck.QueryTermService();
        if (startType == "Disabled" || state is not ("Stopped" or "StopPending"))
        {
            return false;
        }

        if (!ServiceNativeMethods.TryStart("TermService", out var startError))
        {
            error = startError;
            AppLog.Warn($"启动远程桌面服务失败：{startError}");
            return false;
        }

        // 服务启动是异步的：等它真的进入 Running，调用方才能据此重新预检。
        const int timeoutSeconds = 5;
        for (var elapsed = 0; elapsed < timeoutSeconds * 5; elapsed++)
        {
            if (ServiceNativeMethods.TryQueryState("TermService", out var current) && current == 4)
            {
                AppLog.Info("远程桌面服务已自动启动。");
                return true;
            }

            Thread.Sleep(200);
        }

        error = Locale.Format("Svc.Error.TermServiceStartTimeout", timeoutSeconds);
        AppLog.Warn(error);
        return false;
    }

    /// <summary>在后台采集并返回本次快照；启动决策不读取共享的界面状态。</summary>
    private async Task<IReadOnlyList<ChildSessionEnvironmentCheck.Issue>> RefreshEnvironmentCheckAsync(
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var issues = await Task.Run(() => ChildSessionEnvironmentCheck.Collect(), cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await _dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            PublishEnvironmentIssues(issues);
        }, DispatcherPriority.Normal, cancellationToken).Task.ConfigureAwait(false);
        return issues;
    }

    /// <summary>
    /// 发布一次预检结果（字段 + 日志）。调用方必须已经在 UI 线程上。
    /// </summary>
    private void PublishEnvironmentIssues(
        System.Collections.Generic.IReadOnlyList<ChildSessionEnvironmentCheck.Issue> issues)
    {
        _environmentIssues = issues;

        foreach (var issue in issues)
        {
            AppLog.Warn($"环境预检：{issue.Title}。{issue.Summary}");
        }
    }

    /// <summary>
    /// 释放资源并注销分身会话。应用退出时调用。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _startGeneration++;
        Volatile.Write(ref _sessionEstablished, 0);
        RdpWgcCapture.ResetAll();
        _operations.Dispose();
        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTimerTick;
        _disposeCancellationTokenSource.Cancel();
        _autoLaunchPending = false;
        _connectionAttemptCompletionSource?.TrySetCanceled();
        _connectionAttemptCompletionSource = null;
        _initialConnectionRetriesRemaining = 0;
        _pendingRdpSettingChanges = RdpSettingChange.None;
        _rdpSettingsReconnectRetriesRemaining = 0;

        if (_desktopWindow is not null)
        {
            _desktopWindow.IsVisibleChanged -= OnDesktopWindowVisibilityChanged;
            _desktopWindow.RdpHost.ConnectionFailed -= OnRdpConnectionFailed;
            _desktopWindow.RdpHost.LoginCompleted -= OnRdpLoginCompleted;
            _desktopWindow.RdpHost.PendingResolutionSatisfied -= OnPendingResolutionSatisfied;
            _desktopWindow.RdpHost.DesktopSizeChanged -= OnRdpDesktopSizeChanged;
            TryDisconnectRdpHost();
        }

        // 带上当前会话号：若期间会话已被重建，宁可残留也不要误注销别人的会话。
        // WTS 查询失败时不能伪造一个「没有会话」的结论，否则既不会注销，
        // 也不会启动恢复助手，启动项日志会一直悬着。
        var sessionQuerySucceeded = ChildSessionNativeMethods.TryQueryChildSessionId(out var sessionId);
        if (!_preserveSessionOnExit
            && sessionQuerySucceeded
            && sessionId is { } knownSessionId)
        {
            try
            {
                // 应用正在退出，注销失败不应阻止主程序关闭；但会话残留会占着第二个桌面，必须尝试。
                _ = ChildSessionNativeMethods.TerminateChildSession(knownSessionId, wait: false);
            }
            catch (Exception exception) when (IsExpectedChildSessionException(exception))
            {
                AppLog.Warn("退出时注销分身会话失败。", exception);
            }
        }
        else if (!sessionQuerySucceeded)
        {
            AppLog.Warn("退出时无法确认分身会话是否仍存在，将保留启动项日志并交由独立助手恢复。");
        }

        // 注销是异步排队的。会话断开/注销触发的计划任务可能在启动项恢复后启动，
        // 因此必须先确认会话真正消失，不能在 WTSLogoffSession 返回后立刻写回。
        // 没有任何隔离日志时无需等待，避免默认配置退出多等最多 10 秒。
        var needsStartupRestore = _startupSnooze.IsSnoozed;
        // 用户选择保留分身时不要等会话退出：这个会话本就会继续运行，
        // 立即恢复启动项即可，最多等 10 秒只会拖慢退出。
        var sessionExited = _preserveSessionOnExit
                            || !needsStartupRestore
                            || (sessionQuerySucceeded
                                && (sessionId is null
                                    || ChildSessionNativeMethods.WaitForSessionExit(
                                        sessionId.Value,
                                        TimeSpan.FromSeconds(10))));
        var needsDetachedRecovery = !sessionExited;
        if (!sessionExited)
        {
            AppLog.Warn("退出时分身会话状态未知或未在限时内结束，启动项恢复将交由独立助手等待会话结束后继续。");
        }
        else
        {
            try
            {
                // 退出前必须把启动项写回原样。进程内等待有上限，超时或失败时再启动
                // 独立助手：它等主进程彻底退出后接管互斥体继续恢复，避免应用退出把
                // 正在执行的任务直接截断。日志始终保留，下次启动仍可兜底。
                // 保留分身时子会话仍在运行，必须走允许会话存在的恢复路径；
                // 正常退出的路径才要求子会话已经消失。
                Func<StartupSnoozeResult> restoreAction = _preserveSessionOnExit
                    ? RestoreStartupIsolationKeepingSessionCore
                    : RestoreStartupIsolationCore;
                var restore = Task.Run(restoreAction);
                if (!restore.Wait(TimeSpan.FromSeconds(10)))
                {
                    needsDetachedRecovery = true;
                    AppLog.Warn("退出时恢复启动项超时，将交由独立恢复助手继续。");
                }
                else if (restore.Result is { Success: false } failure)
                {
                    needsDetachedRecovery = true;
                    AppLog.Warn("退出时恢复启动项失败，将重试：" + failure.Message);
                }
            }
            catch (AggregateException exception)
            {
                needsDetachedRecovery = true;
                AppLog.Warn("退出时恢复启动项失败。", exception);
            }
        }

        if (needsDetachedRecovery)
        {
            StartupRecoveryCommand.TryLaunch(Environment.ProcessId);
        }

        // 守卫最后再停：注销失败或会话仍在退出时，它可以继续拦住由服务
        // 重新拉起的启动程序，直到这个进程真正结束。
        StopStartupGuard();

        if (_desktopWindow is not null)
        {
            _desktopWindow.AllowClose = true;
            _desktopWindow.Close();
            _desktopWindow = null;
        }

        _launchSemaphore.Dispose();
        _disposeCancellationTokenSource.Dispose();
    }

    /// <summary>
    /// 无论用户是否允许启动项，都不再使用 RDP 的 StartProgram/WorkDir。
    /// <c>ConnectToChildSession</c> 会忽略这两个设置；登录外壳始终是系统默认的
    /// %WINDIR%\explorer.exe。启动项隔离改由 Explorer Run/RunOnce 策略完成，
    /// 连接后再按子会话号、创建时间与最终镜像路径确认 Explorer 确实在运行。
    /// </summary>
    private static void ConfigureRdpShell(MainWindow window)
    {
        window.RdpHost.ClearShellGate();
    }

    private void ConnectCore(string operationMessage, bool background = false)
    {
        // WTS 查询失败时绝不能当作「没有已有会话」继续新建，否则会重复登录、
        // 重复拉起程序，并破坏启动项隔离的会话边界。
        var existingSessionId = ChildSessionNativeMethods.GetChildSessionIdStrict();
        var window = EnsureDesktopWindow();

        // 显式启动（用户点了启动）照常显示；后台重连（切换流程的恢复路径）不动
        // 窗口：已显示的不抢焦点、最小化的不还原、隐藏的保持隐藏——RDP 连接只
        // 依赖句柄，不需要窗口可见。
        var showAllowed = background
            ? !window.IsVisible && !window.IsLoaded
            : !_windowHiddenByUser;
        if (showAllowed)
        {
            ShowDesktopWindow(window);
        }

        if (window.RdpHost.ConnectedState == 0)
        {
            // 用户主动「启动并连接」时总是按当前列表自动启动；只有后台重连
            // （UU 切回等）在接管已有会话时才跳过，避免替用户重复开程序。
            _autoLaunchPending = (!background || existingSessionId is null)
                                 && _settings.Current.Launch.Targets.Any(target =>
                                     target.LaunchOnConnect
                                     && !string.IsNullOrWhiteSpace(target.Path));
            // 重试与「连接后自动启动目标程序」无关：输错密码的用户往往根本没开那个开关，
            // 而重连一次正是唯一能让他再输一次密码的途径。
            _initialConnectionRetriesRemaining = ConnectionRetryCount;
            _suppressCredentialDialogFill = false;
            MarkAttemptStarted();
            window.RdpHost.ConnectToChildSession(DesktopSize);
        }

        RefreshState(operationMessage);
    }

    private MainWindow EnsureDesktopWindow()
    {
        if (_desktopWindow is not null)
        {
            return _desktopWindow;
        }

        _desktopWindow = new MainWindow(this, _settings);
        _desktopWindow.IsVisibleChanged += OnDesktopWindowVisibilityChanged;
        AttachRdpHost(_desktopWindow);

        // 控件刚创建时还没有 Input Capture Window，但必须先写入观看模式的期望状态。
        // 隔离失败只记录日志，不阻止用户启动分身；后续登录完成时还会再次尝试。
        if (WatchModeEnabled)
        {
            try
            {
                if (_desktopWindow.RdpHost.SetInputBlocked(true)
                    == RdpInputWindowApplyResult.Failed)
                {
                    _watchModeVerified = false;
                    AppLog.Warn("观看模式输入隔离未能确认，继续启动分身。");
                }
                else
                {
                    _watchModeVerified = true;
                }
            }
            catch (Exception exception)
            {
                _watchModeVerified = false;
                AppLog.Warn("观看模式输入隔离出错，继续启动分身。", exception);
            }
        }
        return _desktopWindow;
    }

    private void AttachRdpHost(MainWindow window)
    {
        window.RdpHost.SetCredentialProvider(ProvideAutoLoginCredential);
        window.RdpHost.SetDisplayMode(!AutomaticDesktopSizeEnabled, SmartSizingEnabled);
        window.RdpHost.SetLocalGraphicsEnabled(_settings.Current.Session.LocalGraphicsAcceleration);
        window.RdpHost.SetSendSystemShortcutsToRemote(SendSystemShortcutsToRemote);
        window.RdpHost.SetAudioMuted(AudioMuted);
        window.RdpHost.SetInputBlocked(WatchModeEnabled);
        // 新建和重建控件都要重新选默认 Explorer 外壳：控件实例换了之后
        // ConnectToChildSession 会拒绝未配置外壳的连接。
        ConfigureRdpShell(window);
        // 剪贴板隔离跟随 MCP 开关与「关闭剪贴板同步」选项；未隔离时保持 RDP 默认剪贴板重定向。
        window.RdpHost.SetClipboardIsolationProvider(
            () => _settings.Current.Mcp.ShouldIsolateClipboard);

        // 配置完再订阅：配置中途抛异常时，重建流程才能安全地把订阅补回去。
        SubscribeRdpHostEvents(window);
    }

    private void SubscribeRdpHostEvents(MainWindow window)
    {
        window.RdpHost.ConnectionFailed += OnRdpConnectionFailed;
        window.RdpHost.LoginCompleted += OnRdpLoginCompleted;
        window.RdpHost.PendingResolutionSatisfied += OnPendingResolutionSatisfied;
        window.RdpHost.DesktopSizeChanged += OnRdpDesktopSizeChanged;
    }

    private void OnRdpDesktopSizeChanged(object? sender, EventArgs e)
    {
        // 待确认项必须绑定到当初失败的那个目标；用户改选其他分辨率后，
        // 新目标的尺寸回调不能消费旧目标的待确认标记。
        if (_resolutionConfirmationPendingFor is { } pendingTarget
            && !AutomaticDesktopSizeEnabled
            && sender is RdpActiveXHost host
            && host.ReportedDesktopSizeIsLive
            && host.ReportedDesktopSize is { } reported
            && pendingTarget.Width == DesktopSize.Width
            && pendingTarget.Height == DesktopSize.Height
            && reported.Width == pendingTarget.Width
            && reported.Height == pendingTarget.Height)
        {
            _resolutionConfirmationPendingFor = null;
            RefreshState(Locale.Format(
                "Svc.Status.ResolutionApplied",
                DesktopSize.Width,
                DesktopSize.Height));
        }

        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 给 RDP 客户端提供自动登录凭据。关闭开关或没存密码时返回 null，退回交互式输入。
    /// </summary>
    private (string UserName, string Domain, string Password)? ProvideAutoLoginCredential()
    {
        if (_autoLogin is null)
        {
            return null;
        }

        return _autoLogin.TryGetCredential(out var credential)
            ? (credential.UserName, credential.Domain, credential.Password)
            : null;
    }

    private static void ShowDesktopWindow(Window window)
    {
        if (!window.IsVisible)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

    /// <summary>
    /// 是否正处在连接流程里（RDP 正在连接，或有一次连接尝试在途）。
    ///
    /// 不能只看 <see cref="ConnectedState"/>：Connect 是异步发起的，刚调用完的那一小段
    /// 时间里状态还没变成 2，只看它会误判成「不在连接中」而把刚启动的凭据框监听停掉。
    /// 设置变更后的自动重连也要算进来——那段时间状态同样是 0，但它确实还会再连一次。
    /// </summary>
    internal bool IsConnectionAttemptInProgress()
    {
        return (_desktopWindow?.RdpHost.ConnectedState ?? 0) == 2
               || _connectionAttemptCompletionSource is { Task.IsCompleted: false }
               || _pendingRdpSettingChanges != RdpSettingChange.None;
    }

    private async void OnStatusTimerTick(object? sender, EventArgs e)
    {
        if (_statusTickInProgress || _disposed)
        {
            return;
        }

        _statusTickInProgress = true;
        try
        {
            RestoreStartupIsolationIfOrphaned();
            await RefreshStateFromTimerAsync();

            if (_disposed)
            {
                return;
            }

            RaiseStateChangedSafely();

            // 连接中且开了自动登录：开始盯着可能出现的凭据弹窗。
            // 放在状态轮询里而不是每个连接入口各写一遍，重连、重试、设置变更全覆盖。
            // 重试这一轮例外：它的意义就是让用户重新输一次，自动填会把同一份（很可能
            // 已经失效的）密码再提交一遍，白白多一次失败登录。
            // 必须读控件的实时状态：上面丢弃过期快照后，缓存字段可能还停在 2。
            if (!SessionStartsSuspended
                && (_desktopWindow?.RdpHost.ConnectedState ?? 0) == 2
                && _autoLogin is
                {
                    IsEnabled: true,
                    IsAutoFillCredentialDialogEnabled: true
                }
                && !_suppressCredentialDialogFill)
            {
                _autoLogin.StartWatching();
            }
            else if (!IsConnectionAttemptInProgress())
            {
                // 连接已经不在进行中（既没在连、也没有在途的连接尝试）就别再盯着凭据框：
                // 监听会自己跑到 60 秒上限，这段时间里本机任何一个凭据框都有可能被误填。
                _autoLogin?.StopWatching();
            }
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            if (!_disposed)
            {
                StatusText = exception.GetBaseException().Message;
                RaiseStateChangedSafely();
            }
        }
        catch (Exception exception)
        {
            // async void 没有外层 Dispatcher 异常边界；状态订阅者或 COM 意外失败
            // 不能把整个进程带走。轮询下一轮仍会照常重试。
            AppLog.Error("状态轮询发生未预期异常。", exception);
        }
        finally
        {
            _statusTickInProgress = false;
        }
    }

    private Task LaunchProgramCoreAsync(
        string executablePath,
        string arguments,
        bool runAsAdministrator,
        bool isAutomatic,
        string? workingDirectory = null) =>
        LaunchProgramCoreAsync(
            executablePath,
            arguments,
            runAsAdministrator,
            isAutomatic,
            expectedLoginGeneration: null,
            workingDirectory: workingDirectory);

    private async Task<bool> LaunchProgramCoreAsync(
        string executablePath,
        string arguments,
        bool runAsAdministrator,
        bool isAutomatic,
        int? expectedLoginGeneration,
        string? workingDirectory = null)
    {
        await _launchSemaphore.WaitAsync();
        try
        {
            // 排队期间用户可能已经注销并开始新一轮登录；取得启动锁后、
            // 解析目标会话前复核代际，旧批次不能把程序启动进新会话。
            if (expectedLoginGeneration is { } expected
                && !IsCurrentLoginGeneration(expected, Volatile.Read(ref _startGeneration)))
            {
                AppLog.Info("登录代际已变化，丢弃过期的自动启动目标：" + executablePath);
                return false;
            }

            var childSessionId = GetRequiredChildSessionId();

            // 目标程序可能读取同一个程序目录下的配置，启动前先把设置刷到磁盘。
            if (!_settings.Flush())
            {
                AppLog.Warn("设置暂未保存到磁盘，已取消本次程序启动。");
                return false;
            }

            var fileName = Path.GetFileName(executablePath);
            RefreshState(isAutomatic
                ? Locale.Format("Svc.Status.ReadyAutoLaunching", fileName)
                : Locale.Format("Svc.Status.Launching", fileName));
            await ChildSessionProcessLauncher.LaunchAsync(
                childSessionId,
                executablePath,
                arguments,
                runAsAdministrator,
                workingDirectory);
            RefreshState(
                Locale.Format("Svc.Status.Launched", childSessionId, fileName)
                + (runAsAdministrator ? Locale.Get("Svc.Status.LaunchedElevated") : string.Empty));
            return true;
        }
        finally
        {
            _launchSemaphore.Release();
        }
    }

    /// <summary>
    /// 取当前分身会话 ID；没有可用会话时抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    private uint GetRequiredChildSessionId()
    {
        var childSessionId = ChildSessionNativeMethods.TryGetChildSessionId();
        if (childSessionId is null)
        {
            throw new InvalidOperationException(Locale.Get("Svc.Error.NoSession"));
        }

        return childSessionId.Value;
    }

    private void EnsureChildSessionsEnabled()
    {
        if (!ChildSessionNativeMethods.IsChildSessionsEnabled())
        {
            ChildSessionNativeMethods.EnableChildSessions();
        }
    }

    private void OnDesktopWindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        RefreshState();
    }

    /// <summary>
    /// 启动项守卫报告隔离未完成：只记录日志并通知上层，不强制断开或注销会话，
    /// 当前分身继续运行（隔离属于尽力而为）。
    /// </summary>
    private void OnStartupGuardIsolationFailure(uint sessionId, string message)
    {
        if (_disposed)
        {
            return;
        }

        AppLog.Warn($"启动项隔离未完成（会话 {sessionId}），当前分身继续运行：{message}");
        try
        {
            IsolationFailed?.Invoke(
                this,
                new ChildSessionConnectionFailedEventArgs(message, 0));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            AppLog.Warn("通知启动项隔离未完成状态失败。", exception);
        }
    }

    private void OnRdpConnectionFailed(
        object? sender,
        ChildSessionConnectionFailedEventArgs e)
    {
        // 旧控件或上一轮连接迟到的失败事件不能覆盖新一轮尝试的状态。
        // 重试方法会以本服务作为 sender 合成失败事件，因此这里同时承认 self。
        var senderIsForeign = sender is not null
                              && !ReferenceEquals(sender, this)
                              && !ReferenceEquals(sender, _desktopWindow?.RdpHost);

        // 初始化/重试期间由连接完成源接收；分辨率等设置触发的重连则由待处理
        // 设置标记接收。两者都不存在时，这轮尝试已经结束，迟到事件只能忽略。
        var completionSource = _connectionAttemptCompletionSource;
        var connectionAttemptPending = completionSource is { Task.IsCompleted: false };
        var settingsReconnectPending = _pendingRdpSettingChanges != RdpSettingChange.None;
        if (!ShouldAcceptRdpConnectionFailure(
                _disposed,
                isolationFailureInProgress: false,
                senderIsForeign,
                connectionAttemptPending,
                settingsReconnectPending,
                sessionEstablished: Volatile.Read(ref _sessionEstablished) != 0))
        {
            AppLog.Warn("已忽略上一代、外来或已结束连接的迟到 RDP 失败事件。");
            return;
        }

        _lastConnectionFailure = e;

        // 这一轮连接结束了，停止盯凭据弹窗；下一次连接会重新开始计数。
        _autoLogin?.StopWatching();

        // 凭据错误重试没有意义，还会把账户往锁定策略上推。
        // 这个判断必须在设置重连之前：否则改音频/分辨率触发的重连会先走设置重试，
        // 用同一个错误密码再撞三次。
        if (e.IsLogonFailure)
        {
            _initialConnectionRetriesRemaining = 0;

            // 作废排队中的设置重连，以及它还在等待/延时里的那次尝试。
            _settingsReconnectGeneration++;
            _pendingRdpSettingChanges = RdpSettingChange.None;
            _rdpSettingsReconnectRetriesRemaining = 0;
            _rdpSettingsReconnectRetryInProgress = false;
        }
        else
        {
            if (_pendingRdpSettingChanges != RdpSettingChange.None)
            {
                if (_rdpSettingsReconnectRetryInProgress)
                {
                    return;
                }

                if (_rdpSettingsReconnectRetriesRemaining > 0)
                {
                    RetryRdpSettingsReconnectAsync(e);
                    return;
                }

                _pendingRdpSettingChanges = RdpSettingChange.None;
            }

            // 明确要靠换控件才能恢复的失败，在旧控件上重试没有意义，直接进重建。
            if (!e.RecoverableByRecreatingHost
                && _initialConnectionRetriesRemaining > 0
                && !_connectionRetryInProgress)
            {
                RetryInitialConnectionAsync(e);
                return;
            }
        }

        // 重试都失败后，试着换一个全新的 ActiveX 控件。控件内部状态卡死时，
        // 原控件重试多少次都一样；每次连接只重建一次。
        if (!e.IsLogonFailure && !_controlRecreatedForAttempt && !_disposed)
        {
            _controlRecreatedForAttempt = true;
            RecreateRdpHostAndRetryAsync(e);
            return;
        }

        CompleteConnectionFailure(e);
    }

    /// <summary>
    /// 重建 RDP ActiveX 控件并重连一次。用于控件内部状态卡死、普通重试无效的情况。
    /// </summary>
    private async void RecreateRdpHostAndRetryAsync(ChildSessionConnectionFailedEventArgs failure)
    {
        var generation = _connectionAttemptGeneration;
        var settingsGeneration = _settingsReconnectGeneration;
        var attemptCompletion = _connectionAttemptCompletionSource;
        var window = _desktopWindow;
        if (window is null)
        {
            CompleteConnectionFailure(failure);
            return;
        }

        var eventsDetached = false;

        try
        {
            // 重建要等两秒，别让原来的连接超时先把这次尝试判死。
            _attemptDeadlineTick = Math.Max(
                _attemptDeadlineTick,
                Environment.TickCount64 + (long)HostRecreationDelay.TotalMilliseconds + 20_000);

            RefreshState(Locale.Get("Svc.Status.Reconnecting"));

            await Task.Delay(HostRecreationDelay, _disposeCancellationTokenSource.Token);
            if (_disposed
                || generation != _connectionAttemptGeneration
                || settingsGeneration != _settingsReconnectGeneration
                || !IsOwningStartStillActive(attemptCompletion)
                || !ReferenceEquals(_desktopWindow, window))
            {
                return;
            }

            // 延迟期间不要解绑：用户可能取消这次启动后马上重新开始，
            // 新启动会复用尚未替换的控件，提前解绑会让它收不到登录/失败通知。
            // 等确认所有权后，再紧挨着替换控件解绑。
            window.RdpHost.ConnectionFailed -= OnRdpConnectionFailed;
            window.RdpHost.LoginCompleted -= OnRdpLoginCompleted;
            window.RdpHost.PendingResolutionSatisfied -= OnPendingResolutionSatisfied;
            window.RdpHost.DesktopSizeChanged -= OnRdpDesktopSizeChanged;
            eventsDetached = true;

            await window.Dispatcher.InvokeAsync(window.RecreateRdpHost);
            AttachRdpHost(window);
            eventsDetached = false;

            // 全屏时 AttachRdpHost 会按持久设置恢复 SmartSizing，
            // 覆盖掉全屏临时启用的自适应缩放；这里按当前显示器重新算一次。
            window.ReapplyFullscreenScaling();

            await Task.Delay(500, _disposeCancellationTokenSource.Token);
            if (_disposed
                || generation != _connectionAttemptGeneration
                || settingsGeneration != _settingsReconnectGeneration
                || !IsOwningStartStillActive(attemptCompletion))
            {
                return;
            }

            // 重建和等待已经消耗掉一部分预算；新连接应重新拿完整的单次尝试时间。
            MarkAttemptStarted();
            window.RdpHost.ReconnectToChildSession(DesktopSize);
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            var actual = exception.GetBaseException();
            var errorCode = actual is COMException comException ? comException.ErrorCode : 0;
            AppLog.Warn("重建 RDP 控件后重连失败。", exception);
            CompleteConnectionFailure(new ChildSessionConnectionFailedEventArgs(
                $"重建 RDP 连接控件后仍然失败：{actual.Message}",
                errorCode));
        }
        finally
        {
            // 取消发生在重新挂载之前时，旧控件还活着，要把事件补回去，
            // 否则下一次登录/失败通知就丢了。
            if (eventsDetached && !_disposed && ReferenceEquals(_desktopWindow, window))
            {
                SubscribeRdpHostEvents(window);
            }
        }
    }

    /// <summary>
    /// 重建任务所属的连接尝试是否仍有效。
    ///
    /// 没有关联启动任务（设置重连、后台恢复等）时返回 true，保留原有恢复路径；
    /// 有关联启动任务时，一旦该启动被取消或已经结束，就不允许重建流程再发起连接。
    /// </summary>
    private bool IsOwningStartStillActive(TaskCompletionSource<bool>? attemptCompletion)
    {
        return attemptCompletion is null
               || (ReferenceEquals(_connectionAttemptCompletionSource, attemptCompletion)
                   && !attemptCompletion.Task.IsCompleted);
    }

    /// <summary>
    /// 严格判定“本次子会话中标准路径的 Explorer”。会话号必须完全一致，
    /// 路径必须已经归一化并等于预期全路径；任何缺失都返回 false。
    /// </summary>
    internal static bool IsExactExplorerCandidate(
        uint processSessionId,
        string processImagePath,
        uint expectedSessionId,
        string expectedExplorerPath)
    {
        if (processSessionId == 0
            || expectedSessionId == 0
            || processSessionId != expectedSessionId
            || string.IsNullOrWhiteSpace(processImagePath)
            || string.IsNullOrWhiteSpace(expectedExplorerPath))
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(processImagePath)
                || !Path.IsPathFullyQualified(expectedExplorerPath))
            {
                return false;
            }

            return string.Equals(
                Path.GetFullPath(processImagePath),
                Path.GetFullPath(expectedExplorerPath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or NotSupportedException
                                              or PathTooLongException)
        {
            return false;
        }
    }

    private void OnPendingResolutionSatisfied(object? sender, EventArgs e)
    {
        if ((_pendingRdpSettingChanges & RdpSettingChange.Resolution) == 0)
        {
            return;
        }

        _pendingRdpSettingChanges &= ~RdpSettingChange.Resolution;
        if (_pendingRdpSettingChanges == RdpSettingChange.None)
        {
            _rdpSettingsReconnectRetriesRemaining = 0;
            _rdpSettingsReconnectRetryInProgress = false;
        }

        RefreshState(Locale.Get("Svc.Status.RdpSettingsApplied"));
    }

    // RDP 报告连接成功后稍作等待，让新分身会话的桌面初始化完成。
    // 使用 OnLoginComplete 等待实际登录完成，避免依赖固定时长的延时。
    private async void OnRdpLoginCompleted(object? sender, EventArgs e)
    {
        // 会话登录事件属于事件到达时的这一代连接；这期间用户完全可能注销并
        // 重新启动，因此代际必须在这里冻结，不能在后续处理之后读取最新值。
        var loginGeneration = Volatile.Read(ref _startGeneration);

        // 迟到事件可能在暂停期间排进调度队列。这里必须先于任何共享字段写入
        // 判断代际，否则旧事件会清掉新一轮连接刚记录的失败、重试和凭据状态。
        if (!IsCurrentLoginGeneration(
                loginGeneration,
                Volatile.Read(ref _startGeneration)))
        {
            AppLog.Info("忽略上一代 RDP 连接的迟到登录完成事件。");
            return;
        }

        // 控件也必须仍是当前桌面窗口的控件，避免已销毁窗口的迟到事件操作新连接。
        var rdpHost = sender as RdpActiveXHost;
        if (rdpHost is null || !ReferenceEquals(rdpHost, _desktopWindow?.RdpHost))
        {
            AppLog.Warn("收到不属于当前桌面窗口的 RDP 登录完成事件，已忽略。");
            return;
        }

        var watchMode = WatchModeEnabled;
        // 只有发起这次登录的连接尝试才能提交成功；期间可能已经超时并开始了
        // 新一轮，不能把成功写到新一轮的完成源上。
        var attemptCompletion = _connectionAttemptCompletionSource;
        bool IsCurrentAttempt() =>
            ReferenceEquals(_connectionAttemptCompletionSource, attemptCompletion)
            && ReferenceEquals(rdpHost, _desktopWindow?.RdpHost);

        // 登录已经完成，再盯着凭据弹窗只会误填下一个（比如用户手动打开的安全对话框）。
        TryRunLoginCompletionStep("停止自动登录监听", () => _autoLogin?.StopWatching());

        // 上一次连接可能通过 WASAPI 静音了本进程会话，而用户在断联期间
        // 只改了设置没有机会恢复。新连接如果应播放声音，先把本地会话恢复。
        if (!AudioMuted)
        {
            TryRunLoginCompletionStep(
                "恢复本进程音频",
                () => _ = AudioSessionMute.TrySetMuteForCurrentProcess(false));
        }

        // 登录完成后启动项通常很快稳定；通知守卫再守固定时间即可，
        // 不能因为它启动得早而在真正的登录/延迟启动之前就过期。
        TryRunLoginCompletionStep(
            "通知启动项守卫登录完成",
            () => _startupGuard?.NotifyLoginCompleted());

        // 输入窗口每次连接都会新建，观看模式需要重新施加到新窗口上。
        // 读回失败只记录日志，不阻止用户继续使用分身。
        var inputResult = RdpInputWindowApplyResult.Failed;
        TryRunLoginCompletionStep(
            "重新施加观看模式输入隔离",
            () => inputResult = rdpHost.SetInputBlocked(watchMode));
        if (watchMode && inputResult != RdpInputWindowApplyResult.Applied)
        {
            // 输入隔离未能确认只记录日志，不再注销会话或阻止用户使用分身。
            _watchModeVerified = false;
            AppLog.Warn("登录完成后观看模式输入隔离未能确认，继续连接。");
        }
        else
        {
            _watchModeVerified = watchMode;
        }

        if (!IsCurrentLoginGeneration(
                loginGeneration,
                Volatile.Read(ref _startGeneration))
            || !IsCurrentAttempt())
        {
            // 旧连接不能继续消费新连接的完成源、自动启动标记或设置状态。
            AppLog.Info("忽略已被后续启动取代的 RDP 登录完成事件。");
            return;
        }

        bool sessionConfirmationSucceeded;
        try
        {
            // 登录回调可能晚于一次异常断开：宿主已不再连接，或子会话已经退出时，
            // 不能把迟到的登录结果提交成一次成功连接。
            var confirmedSessionId = ChildSessionNativeMethods.TryGetChildSessionId();
            sessionConfirmationSucceeded = HasConfirmedLoginSession(
                confirmedSessionId,
                () => _desktopWindow?.RdpHost.ConnectedState ?? 0,
                ChildSessionNativeMethods.IsSessionActive);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            // RDP 已发出 OnLoginComplete，确认查询异常不能反过来把已成功的登录判失败，
            // 也不能让等待源悬空到 60 秒后被连接超时强制断开。
            AppLog.Warn("登录完成后查询会话确认状态异常，按已登录继续完成连接：", exception);
            sessionConfirmationSucceeded = true;
        }

        if (!sessionConfirmationSucceeded)
        {
            AppLog.Warn("登录完成时宿主连接已断开或子会话不再活动，按连接失败处理。");
            if (attemptCompletion is not { Task.IsCompleted: true })
            {
                CompleteConnectionFailure(new ChildSessionConnectionFailedEventArgs(
                    Locale.Get("Rdp.Error.ConnectionLostAfterLogin"),
                    0,
                    0));
            }

            return;
        }

        // 输入与外壳隔离只记录日志，不再拦截连接成功。
        _lastConnectionFailure = null;
        _initialConnectionRetriesRemaining = 0;
        _connectionRetryInProgress = false;
        _credentialFailureSuspected = false;
        // 登录成功之后一切照旧：下一次连接该自动填还是自动填。
        _suppressCredentialDialogFill = false;
        TryRunLoginCompletionStep(
            "清除环境检查失败记录",
            ChildSessionEnvironmentCheck.ClearConnectionFailure);

        attemptCompletion?.TrySetResult(true);
        Volatile.Write(ref _sessionEstablished, 1);
        // 登录成功后这次连接已经不再是“启动失败”路径，后续断开/设置重连失败
        // 仍应恢复正常诊断窗口提示。
        _suppressConnectionFailureDiagnostics = false;

        // 如果 MCP 是在连接过程中（状态 0/2）开启的，连接建立时按旧设置放开了
        // 剪贴板重定向。这里补一次隔离，避免 MCP 剪贴板工具桥接主桌面。
        if (!TryRunClipboardIsolationBestEffort(
                () =>
                {
                    if (_settings.Current.Mcp.ShouldIsolateClipboard
                        && _desktopWindow?.RdpHost.ClipboardIsolationApplied != true
                        && !TryStopRdpClipForClipboardIsolation(out var clipboardIsolationError))
                    {
                        AppLog.Warn("MCP 剪贴板隔离未完成：" + clipboardIsolationError);
                    }
                },
                out var clipboardIsolationFailure)
            && clipboardIsolationFailure is not null)
        {
            AppLog.Warn(
                "MCP 剪贴板隔离执行异常，继续使用当前连接："
                + clipboardIsolationFailure.GetBaseException().Message,
                clipboardIsolationFailure);
        }

        // 仅当 MCP 真正需要 RDP 截图时才预热 WGC；纯文本模式或关闭允许截图时
        // 不应保留常驻捕获会话，否则窗口会一直显示 Windows.Graphics.Capture 黄框。
        RefreshMcpCaptureWarmup();

        var completedSettingChanges = _pendingRdpSettingChanges;
        var settingsReconnectDeferred = rdpHost.NeedsDeferredReconnect;
        // 只有实时回调才能证明目标尺寸已经生效；连接初始的桌面属性读回
        // 可能正是我们写进去的配置值，不能拿来当确认。
        var resolutionUnconfirmed = (completedSettingChanges & RdpSettingChange.Resolution) != 0
                                    && !AutomaticDesktopSizeEnabled
                                    && !(rdpHost.ReportedDesktopSizeIsLive
                                         && rdpHost.ReportedDesktopSize is { } reportedSize
                                         && reportedSize.Width == DesktopSize.Width
                                         && reportedSize.Height == DesktopSize.Height);
        if (completedSettingChanges != RdpSettingChange.None && !settingsReconnectDeferred)
        {
            var appliedChanges = resolutionUnconfirmed
                ? completedSettingChanges & ~RdpSettingChange.Resolution
                : completedSettingChanges;
            // 只有分辨率重连才能改写“分辨率待确认”状态；音频等无关重连
            // 完成时不能把仍然有效的固定分辨率待确认标记清掉。
            if ((completedSettingChanges & RdpSettingChange.Resolution) != 0)
            {
                _resolutionConfirmationPendingFor = resolutionUnconfirmed
                    ? new DrawingSize(DesktopSize.Width, DesktopSize.Height)
                    : null;
            }

            _pendingRdpSettingChanges = RdpSettingChange.None;
            _rdpSettingsReconnectRetriesRemaining = 0;
            _rdpSettingsReconnectRetryInProgress = false;
            // 音频等无关重连完成时，不能把仍未确认的分辨率状态换成
            // “设置已生效”；等匹配的实时报告到达或用户换目标再撤掉。
            var unresolvedPending = resolutionUnconfirmed
                ? new DrawingSize(DesktopSize.Width, DesktopSize.Height)
                : _resolutionConfirmationPendingFor;
            RefreshState(unresolvedPending is { } pending
                ? Locale.Format(
                    "Svc.Status.ResolutionUnconfirmed",
                    pending.Width,
                    pending.Height)
                : Locale.Get("Svc.Status.RdpSettingsApplied"));

            if (appliedChanges.HasFlag(RdpSettingChange.SystemShortcuts))
            {
                SystemShortcutsReconnectCompleted?.Invoke(this, EventArgs.Empty);
            }

            if (appliedChanges.HasFlag(RdpSettingChange.Audio))
            {
                // 两份读回一致且与请求一致才算确认；读回未知或不符时
                // 只报告“已保存”，不要显示成音频已生效。
                var audioConfirmed =
                    rdpHost.AudioRedirectionDisabledForCurrentConnection == AudioMuted;
                if (!audioConfirmed)
                {
                    RefreshState(Locale.Get("Svc.Status.AudioUnconfirmed"));
                }

                AudioReconnectCompleted?.Invoke(this, audioConfirmed);
            }
        }
        else
        {
            // 设置重连还在宿主里排队：等它真正登录后才会清除/上报完成。
            // 若有遗留的未确认固定分辨率，登录成功也不能把提示覆盖掉。
            RefreshState(_resolutionConfirmationPendingFor is { } pending
                ? Locale.Format(
                    "Svc.Status.ResolutionUnconfirmed",
                    pending.Width,
                    pending.Height)
                : Locale.Get("Svc.Status.LoginInitialized"));
        }

        if (!IsCurrentLoginGeneration(
                loginGeneration,
                Volatile.Read(ref _startGeneration))
            || !_autoLaunchPending)
        {
            return;
        }

        _autoLaunchPending = false;
        await Task.Yield();
        if (_disposed
            || !IsCurrentLoginGeneration(
                loginGeneration,
                Volatile.Read(ref _startGeneration)))
        {
            // 让出 UI 队列后可能已经注销、重启；旧续体不能
            // 消费新一轮的 _autoLaunchPending，更不能把目标程序拉进新会话。
            return;
        }

        try
        {
            RefreshState();
            if (ConnectedState == 1 && ChildSessionId is not null)
            {
                var skipped = new List<string>();
                var targets = _settings.Current.Launch.Targets
                    .Where(target => target.LaunchOnConnect && !string.IsNullOrWhiteSpace(target.Path))
                    .ToList();
                foreach (var target in targets)
                {
                    // 注销会等待启动锁并推进代际；每个目标启动前复核，
                    // 已经失效的批次不再启动剩余程序。
                    if (!IsCurrentLoginGeneration(
                            loginGeneration,
                            Volatile.Read(ref _startGeneration)))
                    {
                        AppLog.Info("登录代际已变化，停止剩余自动启动目标。");
                        return;
                    }

                    var fileName = Path.GetFileName(target.Path);
                    try
                    {
                        if (target.RunAsAdministrator)
                        {
                            // 自动 + 提权：必须有「用户针对该目标亲自确认过」的授权。
                            // 授权与路径/参数绑定，改了目标就得重新确认——不能只凭
                            // settings.json 里的一个 true 就在管理员上下文里执行任意程序。
                            if (ElevatedLaunchConsent.IsValid(
                                    target.ElevatedLaunchConsent,
                                    target.Path,
                                    target.Arguments,
                                    target.WorkingDirectory))
                            {
                                if (!await LaunchProgramCoreAsync(
                                        target.Path,
                                        target.Arguments,
                                        runAsAdministrator: true,
                                        isAutomatic: true,
                                        expectedLoginGeneration: loginGeneration,
                                        workingDirectory: target.WorkingDirectory))
                                {
                                    return;
                                }
                            }
                            else
                            {
                                skipped.Add(Locale.Format(
                                    "Svc.Status.AutoLaunchSkippedAdminItem",
                                    fileName));
                            }
                        }
                        else
                        {
                            // 关闭 UAC 的环境本来就允许任意提权，不需要为了
                            // 「防止变相提权」跳过普通权限的自动启动。
                            if (!await LaunchProgramCoreAsync(
                                    target.Path,
                                    target.Arguments,
                                    runAsAdministrator: false,
                                    isAutomatic: true,
                                    expectedLoginGeneration: loginGeneration,
                                    workingDirectory: target.WorkingDirectory))
                            {
                                return;
                            }
                        }
                    }
                    catch (Exception exception) when (IsExpectedChildSessionException(exception))
                    {
                        // 单个程序失败不影响其余目标继续自动启动。
                        skipped.Add(Locale.Format(
                            "Svc.Status.AutoLaunchFailedItem",
                            fileName,
                            exception.GetBaseException().Message));
                    }
                }

                if (skipped.Count > 0)
                {
                    var summary = string.Join("；", skipped);
                    RefreshState(summary);
                    AutoLaunchSkipped?.Invoke(this, summary);
                }
            }
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            RefreshState(Locale.Format("Svc.Status.AutoLaunchFailed", exception.GetBaseException().Message));
        }
    }

    private async void RetryRdpSettingsReconnectAsync(
        ChildSessionConnectionFailedEventArgs firstFailure)
    {
        using var operation = BeginSessionOperation(_disposeCancellationTokenSource.Token);
        _rdpSettingsReconnectRetryInProgress = true;
        ChildSessionConnectionFailedEventArgs? retryFailure = null;

        // 记下代际：等待期间可能切到主桌面，那次重试就不该再发起了。
        var generation = _settingsReconnectGeneration;
        var retryNumber = RdpSettingsReconnectRetryCount
                          - _rdpSettingsReconnectRetriesRemaining
                          + 1;
        _rdpSettingsReconnectRetriesRemaining--;
        var retryDelay = TimeSpan.FromSeconds(1 << retryNumber);

        AppLog.Warn(
            $"RDP 设置切换后的自动重连失败，将在 {retryDelay.TotalSeconds:0} 秒后进行第 {retryNumber} 次重试。"
            + $"错误：{firstFailure.Message}，错误代码：{firstFailure.ErrorCode}，"
            + $"扩展错误代码：{firstFailure.ExtendedErrorCode}");
        RefreshState(
            Locale.Format(
                "Svc.Status.RdpReconnectRetrying",
                retryDelay.TotalSeconds,
                retryNumber,
                RdpSettingsReconnectRetryCount));

        try
        {
            await WaitForSessionEndAsync(operation.Token);
            await Task.Delay(retryDelay, operation.Token);
            if (_disposed
                || generation != _settingsReconnectGeneration
                || _pendingRdpSettingChanges == RdpSettingChange.None)
            {
                return;
            }

            if (SessionStartsSuspended)
            {
                // 暂停可能发生在延时期间，不能绕过暂停直接重建连接。
                return;
            }

            RefreshState(
                Locale.Format("Svc.Status.RdpReconnectRetryNow", retryNumber, RdpSettingsReconnectRetryCount));
            _rdpSettingsReconnectRetryInProgress = false;
            EnsureDesktopWindow().RdpHost.ReconnectToChildSession(
                DesktopSize,
                // 仅分辨率在重试时，如果登录后的尺寸已经匹配就不要再断开。
                requireSettingsReconnect:
                    (_pendingRdpSettingChanges & ~RdpSettingChange.Resolution) != RdpSettingChange.None,
                // 固定分辨率重试也必须精确匹配，不能沿用 2px 容差。
                exactDesktopSize: !AutomaticDesktopSizeEnabled);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            var actualException = exception.GetBaseException();
            var errorCode = actualException is COMException comException
                ? comException.ErrorCode
                : 0;
            retryFailure = new ChildSessionConnectionFailedEventArgs(
                Locale.Format("Svc.Error.RdpReconnectFailed", actualException.Message),
                errorCode);
        }
        finally
        {
            if (generation == _settingsReconnectGeneration)
            {
                _rdpSettingsReconnectRetryInProgress = false;
            }
        }

        if (retryFailure is not null)
        {
            OnRdpConnectionFailed(this, retryFailure);
        }
    }

    private async void RetryInitialConnectionAsync(ChildSessionConnectionFailedEventArgs firstFailure)
    {
        using var operation = BeginSessionOperation(_disposeCancellationTokenSource.Token);
        _connectionRetryInProgress = true;
        ChildSessionConnectionFailedEventArgs? retryFailure = null;

        // 这一轮不自动填弹窗：留空的凭据框等用户自己输。要在等待之前就置位，
        // 否则断开过程中状态还是「连接中」，轮询可能抢先把监听重新挂上。
        _suppressCredentialDialogFill = true;

        var retryNumber = ConnectionRetryCount - _initialConnectionRetriesRemaining + 1;
        _initialConnectionRetriesRemaining--;
        var retryDelay = ConnectionRetryDelay;
        // 记下发起时的启动代际：延时期间用户注销过或重新启动过的话，代际已变，
        // 这次重试只是旧尝试的遗孤——按代际放弃，不能让它动新尝试的连接。
        var startAttempt = _connectionAttemptCompletionSource;

        AppLog.Warn(
            $"分身 RDP 连接失败，将在 {retryDelay.TotalSeconds:0} 秒后重试"
            + $"（第 {retryNumber} 次，共 {ConnectionRetryCount} 次）。"
            + $"错误：{firstFailure.Message}，错误代码：{firstFailure.ErrorCode}，"
            + $"扩展错误代码：{firstFailure.ExtendedErrorCode}");
        RefreshState(
            Locale.Format(
                "Svc.Status.InitialRetrying",
                retryDelay.TotalSeconds,
                retryNumber,
                ConnectionRetryCount));

        try
        {
            await WaitForSessionEndAsync(operation.Token);
            await Task.Delay(retryDelay, operation.Token);
            if (_disposed
                || !ReferenceEquals(_connectionAttemptCompletionSource, startAttempt)
                || _connectionAttemptCompletionSource is null
                || _connectionAttemptCompletionSource.Task.IsCompleted)
            {
                return;
            }

            RefreshState();
            if (_desktopWindow is null)
            {
                return;
            }

            RefreshState(
                Locale.Format("Svc.Status.InitialRetryNow", retryNumber, ConnectionRetryCount));
            _connectionRetryInProgress = false;
            // 新的一次尝试有自己的超时预算，否则总超时会把刚开始的重试掐掉。
            MarkAttemptStarted();
            // OnLogonError 触发后 ActiveX 可能仍处于连接状态，必须先断开再重连。
            // 否则这里直接退出会丢失已捕获的真实错误，最终只剩外层连接超时。
            _desktopWindow.RdpHost.ReconnectToChildSession(DesktopSize);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            var actualException = exception.GetBaseException();
            var errorCode = actualException is COMException comException
                ? comException.ErrorCode
                : 0;
            retryFailure = new ChildSessionConnectionFailedEventArgs(
                Locale.Format("Svc.Error.InitialRetryFailed", actualException.Message),
                errorCode);
        }
        finally
        {
            _connectionRetryInProgress = false;
        }

        if (retryFailure is not null)
        {
            OnRdpConnectionFailed(this, retryFailure);
        }
    }

    /// <summary>
    /// 连接失败的统一收尾：「重试耗尽」与「连接超时」两条路径都经由这里附加诊断信息，
    /// 再更新状态并通知订阅者。
    /// </summary>
    private void CompleteConnectionFailure(ChildSessionConnectionFailedEventArgs e)
    {
        // 统一在这里补充诊断，让「重试耗尽」和「连接超时」两条失败路径给出同样的信息。
        var diagnosed = new ChildSessionConnectionFailedEventArgs(
            $"{e.Message}{BuildFailureDiagnosis()}",
            e.ErrorCode,
            e.ExtendedErrorCode)
        {
            IsLogonFailure = e.IsLogonFailure,
            RecoverableByRecreatingHost = e.RecoverableByRecreatingHost,
            IsInteractiveLogon = e.IsInteractiveLogon,
            SuppressDiagnostics = e.SuppressDiagnostics || _suppressConnectionFailureDiagnostics
        };
        _lastConnectionFailure = diagnosed;
        _autoLaunchPending = false;
        _initialConnectionRetriesRemaining = 0;
        _credentialFailureSuspected = e.IsLogonFailure || IsLikelyCredentialFailure(diagnosed);

        // 连接失败不等于子会话已经消失。启动项仍由孤儿恢复逻辑在确认会话
        // 不存在后写回；那之前必须保留守卫，防止断线的子会话继续拉起启动程序。

        // 留给「复制环境信息」：环境全绿却连不上时，这一行通常才是关键。
        // 用 e.Message 而不是 diagnosed.Message：后者带上了整段环境诊断，不适合塞进一行。
        ChildSessionEnvironmentCheck.RecordConnectionFailure(
            e.ErrorCode,
            e.ExtendedErrorCode,
            e.Message);

        _connectionAttemptCompletionSource?.TrySetResult(false);
        AppLog.Error(
            $"分身 RDP 连接失败：{diagnosed.Message}，错误代码：{diagnosed.ErrorCode}，"
            + $"扩展错误代码：{diagnosed.ExtendedErrorCode}");
        RefreshState(diagnosed.Message);
        ConnectionFailed?.Invoke(this, diagnosed);
    }

    /// <summary>
    /// 这次失败像不像「凭据被拒」。
    ///
    /// RDP 在凭据被拒时只回报「发生了内部错误」(1) 并把连接断开，没有专用错误码；
    /// 反过来说，超时、客户端致命错误（内存不足 / 窗口创建失败 / 无效状态等）
    /// 和「取消登录」这类事件都能明确排除。剩下的一律按「可能」，措辞上也留了余地。
    /// </summary>
    private static bool IsLikelyCredentialFailure(ChildSessionConnectionFailedEventArgs e)
    {
        // 2 内存不足、3 窗口创建失败、5 无效状态、6/7 不可恢复、100 套接字初始化失败。
        if (e.ErrorCode is 2 or 3 or 5 or 6 or 7 or 100 or ErrorTimeout)
        {
            return false;
        }

        // 负数来自 OnLogonError：-3 及以下是取消/无权限一类的交互事件，不是密码问题。
        // 0 表示没有可用错误码（例如登录后连接失效），也不能据此怀疑凭据。
        if (e.ErrorCode <= 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 构造连接超时的失败信息，并附上 RDP ActiveX 最后报告的失败原因（如果有）。
    /// </summary>
    private ChildSessionConnectionFailedEventArgs CreateConnectionTimeoutFailure()
    {
        var timeoutMessage =
            Locale.Format("Svc.Error.Timeout", ConnectionTimeout.TotalSeconds);
        var lastDiagnostic =
            _desktopWindow?.RdpHost.LastConnectionDiagnostic
            ?? _lastConnectionFailure;
        if (lastDiagnostic is null)
        {
            return new ChildSessionConnectionFailedEventArgs(
                Locale.Format("Svc.Error.Timeout.NoDetail", timeoutMessage),
                ErrorTimeout);
        }

        return new ChildSessionConnectionFailedEventArgs(
            Locale.Format("Svc.Error.Timeout.LastReport", timeoutMessage, lastDiagnostic.Message),
            lastDiagnostic.ErrorCode,
            lastDiagnostic.ExtendedErrorCode);
    }

    /// <summary>
    /// 连接失败后的补充诊断：报告是否存在分身会话，并附上环境预检结论。
    /// RDP ActiveX 自身只回报「发生内部错误」和断开原因，单独看这些信息无法定位问题。
    /// </summary>
    private string BuildFailureDiagnosis()
    {
        var builder = new StringBuilder();

        if (ChildSessionNativeMethods.TryGetChildSessionId() is null)
        {
            builder.AppendLine().AppendLine();
            builder.Append(
                Locale.Get("Svc.Diag.NoSession"));
        }

        if (_environmentIssues.Count > 0)
        {
            builder.AppendLine().AppendLine();
            builder.Append(ChildSessionEnvironmentCheck.BuildSummary(_environmentIssues));
        }

        return builder.ToString();
    }

    /// <summary>
    /// 尝试断开 RDP 主机连接。ActiveX 正在自行断开时可能返回 COM 错误，忽略后仍继续注销会话。
    /// </summary>
    private void TryDisconnectRdpHost()
    {
        try
        {
            _desktopWindow?.RdpHost.DisconnectSession();
        }
        catch (Exception exception) when (exception is COMException or TargetInvocationException)
        {
            // ActiveX 正在自行断开时可能返回 COM 错误，仍可继续注销分身会话。
        }
    }

    private static bool IsExpectedChildSessionException(Exception exception)
    {
        return exception is Win32Exception
            or COMException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
            or EntryPointNotFoundException
            or TargetInvocationException
            or InvalidCastException
            or InvalidOperationException
            or FileNotFoundException
            or ArgumentException;
    }

    internal static bool ShouldAcceptRdpConnectionFailure(
        bool disposed,
        bool isolationFailureInProgress,
        bool senderIsForeign,
        bool connectionAttemptPending,
        bool settingsReconnectPending,
        bool sessionEstablished = false)
    {
        return !disposed
               && !isolationFailureInProgress
               && !senderIsForeign
               && (connectionAttemptPending || settingsReconnectPending || sessionEstablished);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private bool ReconnectForRdpSettingChange(
        MainWindow window,
        RdpSettingChange settingChange,
        string operationMessage)
    {
        if (SessionStartsSuspended)
        {
            AppLog.Info("会话启动已暂停，忽略本次设置重连请求。");
            return false;
        }

        RefreshState();
        if (window.RdpHost.ConnectedState == 0 && ChildSessionId is null)
        {
            RefreshState(Locale.Format("Svc.Status.SettingAppliedNextConnect", operationMessage));
            return false;
        }

        // 新一次设置切换作废上一轮还在等待/延时中的重试，避免两次重连叠加；
        // 新的重连会带上当前所有待应用设置。
        // 若还有在途的固定分辨率，由这次设置重连接管：把 Resolution 一起
        // 带上，让重连后的登录流程用实时报告确认它，而不是等旧等待者
        // 恢复后再补记（那时可能已经错过正确时机）。
        DrawingSize? transferredFixedTarget = null;
        if (!settingChange.HasFlag(RdpSettingChange.Resolution)
            && _inFlightFixedSizeTarget is { } fixedTarget
            && _inFlightFixedSizeGeneration == _fixedDesktopSizeGeneration)
        {
            transferredFixedTarget = fixedTarget;
            settingChange |= RdpSettingChange.Resolution;
            _resolutionConfirmationPendingFor = fixedTarget;
            _inFlightFixedSizeTarget = null;
        }

        var previousGeneration = _settingsReconnectGeneration;
        var previousRetryInProgress = _rdpSettingsReconnectRetryInProgress;
        var previousRetriesRemaining = _rdpSettingsReconnectRetriesRemaining;
        _settingsReconnectGeneration++;
        var previousSettingChanges = _pendingRdpSettingChanges;
        _pendingRdpSettingChanges |= settingChange;
        _rdpSettingsReconnectRetriesRemaining = RdpSettingsReconnectRetryCount;
        _rdpSettingsReconnectRetryInProgress = false;
        try
        {
            window.RdpHost.ReconnectToChildSession(
                DesktopSize,
                requireSettingsReconnect: (settingChange & ~RdpSettingChange.Resolution) != RdpSettingChange.None,
                exactDesktopSize: !AutomaticDesktopSizeEnabled);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            _pendingRdpSettingChanges = previousSettingChanges;
            // 替代重连没有启动成功：恢复旧代次、旧的设置重试状态，
            // 让之前仍在等待的设置重试继续有效；设置本身保留，不因失败回退。
            if (transferredFixedTarget is { } transferred)
            {
                _resolutionConfirmationPendingFor = null;
                _inFlightFixedSizeTarget = transferred;
            }

            _settingsReconnectGeneration = previousGeneration;
            _rdpSettingsReconnectRetryInProgress = previousRetryInProgress;
            _rdpSettingsReconnectRetriesRemaining = previousRetriesRemaining;
            if (_pendingRdpSettingChanges == RdpSettingChange.None)
            {
                _rdpSettingsReconnectRetriesRemaining = 0;
            }

            AppLog.Warn(
                "RDP 设置重连未能启动，设置已保存并继续使用当前连接："
                + exception.GetBaseException().Message,
                exception);
            return false;
        }

        RefreshState(Locale.Format("Svc.Status.SettingAppliedReconnecting", operationMessage));
        return true;
    }

    [Flags]
    private enum RdpSettingChange
    {
        None = 0,
        SystemShortcuts = 1,
        Audio = 2,
        Resolution = 4,
        LocalGraphics = 8,
        Clipboard = 16
    }
}

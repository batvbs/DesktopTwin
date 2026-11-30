using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using DesktopTwin.Interop;
using DesktopTwin.Models;
using DesktopTwin.View;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingSize = System.Drawing.Size;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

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
    private int _rdpSettingsReconnectRetriesRemaining;
    private bool _rdpSettingsReconnectRetryInProgress;
    private bool _statusTickInProgress;
    private bool _disposed;
    private string? _lastOperationMessage;
    private System.Collections.Generic.IReadOnlyList<ChildSessionEnvironmentCheck.Issue> _environmentIssues = [];

    /// <summary>
    /// 界面需要刷新的状态发生变化。
    /// </summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// RDP 连接失败或被意外断开。
    /// </summary>
    public event EventHandler<ChildSessionConnectionFailedEventArgs>? ConnectionFailed;

    /// <summary>
    /// 「系统组合键发送位置」切换后的自动重连已完成。
    /// </summary>
    public event EventHandler? SystemShortcutsReconnectCompleted;

    /// <summary>
    /// 音频静音切换后的自动重连已完成。
    /// </summary>
    public event EventHandler? AudioReconnectCompleted;

    /// <summary>
    /// 因为目标程序要求管理员权限，自动启动被跳过，需要用户手动确认。
    /// </summary>
    public event EventHandler? AutoLaunchSkipped;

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
    /// 是否保持宽高比。
    /// </summary>
    public bool KeepAspectRatio => _settings.Current.Session.KeepAspectRatio;

    /// <summary>
    /// 分身声音是否关闭。
    /// </summary>
    public bool AudioMuted => _settings.Current.Session.AudioMuted;

    /// <summary>
    /// 是否处于观看模式。
    /// </summary>
    public bool WatchModeEnabled => _settings.Current.Session.WatchMode;

    /// <summary>
    /// 分身桌面的逻辑分辨率。
    /// </summary>
    public DrawingSize DesktopSize => new(
        _settings.Current.Session.DesktopWidth,
        _settings.Current.Session.DesktopHeight);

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
    internal ChildSessionService(SettingsService settings, AutoLoginService? autoLogin)
    {
        _settings = settings;
        _autoLogin = autoLogin;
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
    /// 启动桌面分身：环境预检只用于诊断展示，不参与启动决策；随后确保 Child Sessions
    /// 已启用并建立 RDP 连接。已经处于已连接状态时直接返回。
    /// </summary>
    public Task<bool> StartAsync(CancellationToken cancellationToken) =>
        StartAsync(cancellationToken, background: true);

    internal CancellationTokenSource BeginSessionOperation(CancellationToken cancellationToken = default) =>
        _operations.Begin(cancellationToken);

    internal Task WaitForSessionEndAsync(CancellationToken cancellationToken) =>
        _operations.WaitForSessionEndAsync(cancellationToken);

    internal async Task<bool> StartAsync(
        CancellationToken cancellationToken,
        bool background)
    {
        ThrowIfDisposed();
        using var operation = BeginSessionOperation(cancellationToken);
        var token = operation.Token;
        if (_dispatcher.CheckAccess())
        {
            return await _operations.StartAsync(ct => StartCoreAsync(ct, background), token);
        }

        return await _dispatcher.InvokeAsync(
                () => _operations.StartAsync(ct => StartCoreAsync(ct, background), token),
                DispatcherPriority.Normal, token)
            .Task.Unwrap().ConfigureAwait(false);
    }

    private async Task<bool> StartCoreAsync(
        CancellationToken cancellationToken,
        bool background)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        _connectionAttemptGeneration++;
        _controlRecreatedForAttempt = false;
        RefreshState();
        if (ConnectedState == 1) return true;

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
        if (ConnectedState == 1) return true;

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectionAttemptCompletionSource = completion;
        _lastConnectionFailure = null;
        _credentialFailureSuspected = false;
        MarkAttemptStarted();
        try
        {
            ConnectCore(Locale.Get("Svc.Status.Starting"), background: background);
            return await WaitForConnectionAttemptAsync(completion, cancellationToken);
        }
        catch
        {
            // 取消或启动异常只收掉自己的连接，旧操作不能清掉注销后新启动的连接。
            if (ReferenceEquals(_connectionAttemptCompletionSource, completion))
            {
                _autoLaunchPending = false;
                _initialConnectionRetriesRemaining = 0;
                _autoLogin?.StopWatching();
                TryDisconnectRdpHost();
            }
            throw;
        }
        finally
        {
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
            if (ChildSessionNativeMethods.TryGetChildSessionId() is null)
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
            if (window.RdpHost.ConnectedState == 1)
            {
                return true;
            }

            await Task.Delay(400, cancellationToken).ConfigureAwait(true);
        }

        return window.RdpHost.ConnectedState == 1;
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
    /// 切换是否保持宽高比。
    /// </summary>
    public void SetKeepAspectRatio(bool enabled)
    {
        ThrowIfDisposed();
        _settings.Current.Session.KeepAspectRatio = enabled;
        _settings.SaveSoon();
        RefreshState(enabled ? Locale.Get("Svc.Status.KeepAspect") : Locale.Get("Svc.Status.NoAspect"));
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
    /// 切换分身声音。需要重连 RDP 才生效。
    /// </summary>
    /// <returns>是否触发了自动重连。</returns>
    public bool SetAudioMuted(bool muted)
    {
        ThrowIfDisposed();
        if (AudioMuted == muted)
        {
            return false;
        }

        _settings.Current.Session.AudioMuted = muted;
        _settings.SaveSoon();
        var window = EnsureDesktopWindow();
        window.RdpHost.SetAudioMuted(muted);
        return ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.Audio,
            muted ? Locale.Get("Svc.Status.AudioOff") : Locale.Get("Svc.Status.AudioOn"));
    }

    /// <summary>
    /// 切换观看模式：开启后本机键鼠不会进入分身。
    /// </summary>
    public void SetWatchModeEnabled(bool enabled)
    {
        ThrowIfDisposed();
        _settings.Current.Session.WatchMode = enabled;
        _settings.SaveSoon();
        // 切回控制模式时 SetInputBlocked 会把焦点还给输入窗口：观看模式期间
        // 被系统移走的焦点不会自动回来，画面看着像还在观看模式。
        _desktopWindow?.RdpHost.SetInputBlocked(enabled);
        RefreshState(enabled
            ? Locale.Get("Svc.Status.WatchModeOn")
            : Locale.Get("Svc.Status.WatchModeOff"));
    }

    /// <summary>
    /// 切换分身桌面分辨率。需要重连 RDP 才生效。
    /// </summary>
    public void SetDesktopSize(int width, int height)
    {
        ThrowIfDisposed();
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

        _settings.Current.Session.DesktopWidth = width;
        _settings.Current.Session.DesktopHeight = height;
        _settings.SaveSoon();

        // 分辨率变了，全屏下「1:1 还是自适应」的判定前提也变了，通知界面重新算。
        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);

        var window = EnsureDesktopWindow();
        if (window.RdpHost.ConnectedState == 0 && ChildSessionId is null)
        {
            RefreshState(Locale.Format("Svc.Status.ResolutionSetNext", width, height));
            return;
        }

        // 走和音频/快捷键同一套「带重试的设置重连」：单独直连一次失败就直接判死，
        // 还会把诊断面板弹到用户脸上——而实际只是重连的时机太早，重试一次就好。
        ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.Resolution,
            Locale.Format("Svc.Status.ResolutionApplied", width, height));
    }

    /// <summary>
    /// 在分身中启动当前配置的目标程序。
    /// </summary>
    public Task LaunchTargetAsync()
    {
        ThrowIfDisposed();
        var launch = _settings.Current.Launch;
        if (string.IsNullOrWhiteSpace(launch.TargetPath))
        {
            throw new InvalidOperationException(Locale.Get("Svc.Error.NoTargetProgram"));
        }

        return LaunchProgramCoreAsync(
            launch.TargetPath,
            launch.TargetArguments,
            launch.RunAsAdministrator,
            isAutomatic: false);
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
        ThrowIfDisposed();

        await _launchSemaphore.WaitAsync();
        try
        {
            var activeSessionId = ChildSessionNativeMethods.TryGetChildSessionId();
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
                _autoLaunchPending = false;
                _initialConnectionRetriesRemaining = 0;
                _pendingRdpSettingChanges = RdpSettingChange.None;
                _rdpSettingsReconnectRetriesRemaining = 0;

                // 注销也是主动断开：作废还在延时里的控件重建，别让它把刚注销的会话又连回来。
                _settingsReconnectGeneration++;
                _connectionAttemptCompletionSource?.TrySetResult(false);

                TryDisconnectRdpHost();
                RefreshState(Locale.Get("Svc.Status.LoggingOff"));

                var terminatedSessionId = await Task.Run(() =>
                    expectedSessionId is { } targetSessionId
                        ? ChildSessionNativeMethods.TerminateChildSession(targetSessionId)
                        : ChildSessionNativeMethods.TerminateChildSession());
                _desktopWindow?.Hide();
                RefreshState(terminatedSessionId is null
                    ? Locale.Get("Svc.Status.NoSessionHidden")
                    : Locale.Format("Svc.Status.SessionLoggedOff", terminatedSessionId.Value));
            });
        }
        finally
        {
            _launchSemaphore.Release();
        }
    }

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
            var enabled = ChildSessionNativeMethods.IsChildSessionsEnabled();
            ChildSessionId = ChildSessionNativeMethods.TryGetChildSessionId();
            ConnectedState = _desktopWindow?.RdpHost.ConnectedState ?? 0;

            var connectionText = ConnectedState switch
            {
                0 => Locale.Get("Svc.Conn.None"),
                1 => Locale.Get("Svc.Conn.Connected"),
                2 => Locale.Get("Svc.Conn.Connecting"),
                _ => Locale.Format("Svc.Conn.Unknown", ConnectedState)
            };
            var sessionText = ChildSessionId?.ToString() ?? Locale.Get("Check.None");
            var mainText = _lastOperationMessage ?? connectionText;
            var enabledText = enabled ? Locale.Get("Svc.Status.On") : Locale.Get("Svc.Status.Off");

            // 服务正常时不占用状态栏；只有「没启动」或「被禁用」才追加一段，
            // 让用户在点启动之前就能看出是环境问题、而不是连接问题。
            StatusText = Locale.Format("Svc.Status.Bar", mainText, connectionText, sessionText, enabledText)
                         + DescribeTermServiceForStatus();
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            StatusText = exception.GetBaseException().Message;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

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
            TryDisconnectRdpHost();
        }

        try
        {
            // 应用正在退出，注销失败不应阻止主程序关闭；但会话残留会占着第二个桌面，必须尝试。
            // 带上当前会话号：若期间会话已被重建，宁可残留也不要误注销别人的会话。
            var sessionId = ChildSessionNativeMethods.TryGetChildSessionId();
            _ = sessionId is null
                ? ChildSessionNativeMethods.TerminateChildSession(wait: false)
                : ChildSessionNativeMethods.TerminateChildSession(sessionId.Value, wait: false);
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            AppLog.Warn("退出时注销分身会话失败。", exception);
        }

        if (_desktopWindow is not null)
        {
            _desktopWindow.AllowClose = true;
            _desktopWindow.Close();
            _desktopWindow = null;
        }

        _launchSemaphore.Dispose();
        _disposeCancellationTokenSource.Dispose();
    }

    private void ConnectCore(string operationMessage, bool background = false)
    {
        var existingSessionId = ChildSessionNativeMethods.TryGetChildSessionId();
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
            // 会话是新建的才需要自动拉起目标程序；接管已有会话时不能替用户再开一份。
            _autoLaunchPending = existingSessionId is null
                                 && _settings.Current.Launch.AutoLaunchOnConnect
                                 && !string.IsNullOrWhiteSpace(_settings.Current.Launch.TargetPath);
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
        return _desktopWindow;
    }

    private void AttachRdpHost(MainWindow window)
    {
        window.RdpHost.SetCredentialProvider(ProvideAutoLoginCredential);
        window.RdpHost.SetSmartSizing(_settings.Current.Session.SmartSizing);
        window.RdpHost.SetSendSystemShortcutsToRemote(SendSystemShortcutsToRemote);
        window.RdpHost.SetAudioMuted(AudioMuted);
        window.RdpHost.SetInputBlocked(WatchModeEnabled);

        // 配置完再订阅：配置中途抛异常时，重建流程才能安全地把订阅补回去。
        SubscribeRdpHostEvents(window);
    }

    private void SubscribeRdpHostEvents(MainWindow window)
    {
        window.RdpHost.ConnectionFailed += OnRdpConnectionFailed;
        window.RdpHost.LoginCompleted += OnRdpLoginCompleted;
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
    private bool IsConnectionAttemptInProgress()
    {
        return ConnectedState == 2
               || _connectionAttemptCompletionSource is { Task.IsCompleted: false }
               || _pendingRdpSettingChanges != RdpSettingChange.None;
    }

    private void OnStatusTimerTick(object? sender, EventArgs e)
    {
        if (_statusTickInProgress || _disposed)
        {
            return;
        }

        _statusTickInProgress = true;
        try
        {
            RefreshState();

            // 连接中且开了自动登录：开始盯着可能出现的凭据弹窗。
            // 放在状态轮询里而不是每个连接入口各写一遍，重连、重试、设置变更全覆盖。
            // 重试这一轮例外：它的意义就是让用户重新输一次，自动填会把同一份（很可能
            // 已经失效的）密码再提交一遍，白白多一次失败登录。
            if (ConnectedState == 2
                && _autoLogin is { IsEnabled: true }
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
            RefreshState(exception.GetBaseException().Message);
        }
        finally
        {
            _statusTickInProgress = false;
        }
    }

    private async Task LaunchProgramCoreAsync(
        string executablePath,
        string arguments,
        bool runAsAdministrator,
        bool isAutomatic)
    {
        await _launchSemaphore.WaitAsync();
        try
        {
            var childSessionId = GetRequiredChildSessionId();

            // 目标程序可能读取同一个程序目录下的配置，启动前先把设置刷到磁盘。
            _settings.Flush();

            var fileName = Path.GetFileName(executablePath);
            RefreshState(isAutomatic
                ? Locale.Format("Svc.Status.ReadyAutoLaunching", fileName)
                : Locale.Format("Svc.Status.Launching", fileName));
            await ChildSessionProcessLauncher.LaunchAsync(
                childSessionId,
                executablePath,
                arguments,
                runAsAdministrator);
            RefreshState(
                Locale.Format("Svc.Status.Launched", childSessionId, fileName)
                + (runAsAdministrator ? Locale.Get("Svc.Status.LaunchedElevated") : string.Empty));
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

    /// <summary>
    /// 判断「普通权限运行」是否真的会降权。
    ///
    /// 计划任务的 TASK_RUNLEVEL_LUA 只在 UAC 启用时才产生受限令牌；
    /// UAC 关闭（EnableLUA=0）或使用内置 Administrator 账户时，LUA 等同于最高权限。
    /// 读不到注册表时按「不降权」处理，宁可多弹一次确认也不要静默提权。
    /// </summary>
    private static bool IsLeastPrivilegeEnforced()
    {
        try
        {
            using var policiesKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
            return policiesKey?.GetValue("EnableLUA") is int enableLua && enableLua != 0;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            return false;
        }
    }

    private void OnDesktopWindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        RefreshState();
    }

    private void OnRdpConnectionFailed(
        object? sender,
        ChildSessionConnectionFailedEventArgs e)
    {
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

    // RDP 报告连接成功后稍作等待，让新分身会话的桌面初始化完成。
    // 使用 OnLoginComplete 等待实际登录完成，避免依赖固定时长的延时。
    private async void OnRdpLoginCompleted(object? sender, EventArgs e)
    {
        _lastConnectionFailure = null;
        _initialConnectionRetriesRemaining = 0;
        _connectionRetryInProgress = false;
        _credentialFailureSuspected = false;
        // 登录成功之后一切照旧：下一次连接该自动填还是自动填。
        _suppressCredentialDialogFill = false;
        ChildSessionEnvironmentCheck.ClearConnectionFailure();
        _connectionAttemptCompletionSource?.TrySetResult(true);

        // 登录已经完成，再盯着凭据弹窗只会误填下一个（比如用户手动打开的安全对话框）。
        _autoLogin?.StopWatching();

        // 输入窗口每次连接都会新建，观看模式需要重新施加到新窗口上。
        _desktopWindow?.RdpHost.SetInputBlocked(WatchModeEnabled);

        var completedSettingChanges = _pendingRdpSettingChanges;
        if (completedSettingChanges != RdpSettingChange.None)
        {
            _pendingRdpSettingChanges = RdpSettingChange.None;
            _rdpSettingsReconnectRetriesRemaining = 0;
            _rdpSettingsReconnectRetryInProgress = false;
            RefreshState(Locale.Get("Svc.Status.RdpSettingsApplied"));

            if (completedSettingChanges.HasFlag(RdpSettingChange.SystemShortcuts))
            {
                SystemShortcutsReconnectCompleted?.Invoke(this, EventArgs.Empty);
            }

            if (completedSettingChanges.HasFlag(RdpSettingChange.Audio))
            {
                AudioReconnectCompleted?.Invoke(this, EventArgs.Empty);
            }
        }
        else
        {
            RefreshState(Locale.Get("Svc.Status.LoginInitialized"));
        }

        if (!_autoLaunchPending)
        {
            return;
        }

        _autoLaunchPending = false;
        await Task.Yield();
        if (_disposed)
        {
            return;
        }

        try
        {
            RefreshState();
            if (ConnectedState == 1 && ChildSessionId is not null)
            {
                var launch = _settings.Current.Launch;
                if (!string.IsNullOrWhiteSpace(launch.TargetPath))
                {
                    if (launch.RunAsAdministrator)
                    {
                        // 自动 + 提权：必须有「用户针对这个目标程序亲自确认过」的授权。
                        // 授权与路径/参数绑定，改了目标就得重新确认——不能只凭 settings.json
                        // 里的一个 true 就在管理员上下文里执行任意程序。
                        if (ElevatedLaunchConsent.IsValid(
                                launch.ElevatedAutoLaunchConsent,
                                launch.TargetPath,
                                launch.TargetArguments))
                        {
                            await LaunchProgramCoreAsync(
                                launch.TargetPath,
                                launch.TargetArguments,
                                runAsAdministrator: true,
                                isAutomatic: true);
                        }
                        else
                        {
                            RefreshState(Locale.Get("Svc.Status.AutoLaunchSkippedAdmin"));
                            AutoLaunchSkipped?.Invoke(this, EventArgs.Empty);
                        }
                    }
                    else if (!IsLeastPrivilegeEnforced())
                    {
                        // 安全边界：UAC 关闭时 TASK_RUNLEVEL_LUA 不降权，普通权限的目标程序
                        // 仍然以高完整性运行，等于变相提权。这里判断的是「实际会不会降权」
                        // 而不是 RunAsAdministrator 标志，只看标志会被绕过去。
                        RefreshState(Locale.Get("Svc.Status.AutoLaunchSkippedNoUac"));
                        AutoLaunchSkipped?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        await LaunchProgramCoreAsync(
                            launch.TargetPath,
                            launch.TargetArguments,
                            runAsAdministrator: false,
                            isAutomatic: true);
                    }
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

            RefreshState(
                Locale.Format("Svc.Status.RdpReconnectRetryNow", retryNumber, RdpSettingsReconnectRetryCount));
            _rdpSettingsReconnectRetryInProgress = false;
            EnsureDesktopWindow().RdpHost.ReconnectToChildSession(DesktopSize);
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
            _rdpSettingsReconnectRetryInProgress = false;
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
            IsInteractiveLogon = e.IsInteractiveLogon
        };
        _lastConnectionFailure = diagnosed;
        _autoLaunchPending = false;
        _initialConnectionRetriesRemaining = 0;
        _credentialFailureSuspected = e.IsLogonFailure || IsLikelyCredentialFailure(diagnosed);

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
        if (e.ErrorCode <= -3)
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

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private bool ReconnectForRdpSettingChange(
        MainWindow window,
        RdpSettingChange settingChange,
        string operationMessage)
    {
        RefreshState();
        if (window.RdpHost.ConnectedState == 0 && ChildSessionId is null)
        {
            RefreshState(Locale.Format("Svc.Status.SettingAppliedNextConnect", operationMessage));
            return false;
        }

        var previousSettingChanges = _pendingRdpSettingChanges;
        _pendingRdpSettingChanges |= settingChange;
        _rdpSettingsReconnectRetriesRemaining = RdpSettingsReconnectRetryCount;
        try
        {
            window.RdpHost.ReconnectToChildSession(DesktopSize);
        }
        catch
        {
            _pendingRdpSettingChanges = previousSettingChanges;
            if (_pendingRdpSettingChanges == RdpSettingChange.None)
            {
                _rdpSettingsReconnectRetriesRemaining = 0;
            }

            throw;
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
        Resolution = 4
    }
}

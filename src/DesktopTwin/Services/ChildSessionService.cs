using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Models;
using DesktopTwin.Contracts;
using DrawingSize = System.Drawing.Size;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

public sealed class ChildSessionService : IDisposable
{
    private const int ErrorTimeout = 1460;

    private readonly SettingsService _settings;
    private readonly ISessionAutoLogin? _autoLogin;
    private readonly IChildSessionPlatform _platform;
    private readonly ISessionDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly SessionConnection _connection;
    private readonly SemaphoreSlim _launchSemaphore = new(1, 1);

    private Task? _startOperation;

    private int _startOperationGeneration = -1;

    private int _environmentGeneration;

    private int _environmentPublishedGeneration;

    private readonly object _environmentGate = new();
    private readonly CancellationTokenSource _disposeCancellationTokenSource = new();
    private CancellationTokenSource _sessionCancellation = new();
    private bool _sessionClosing;
    private Task? _logoffOperation;
    private Task<uint?>? _logoffRequest;
    private bool _exitRequested;
    private SessionViewState? _publishedState;
    private long? _environmentCheckedTick;

    private readonly record struct SessionViewState(string Text, uint? SessionId, int Connection,
        bool Visible, bool Topmost, bool SmartSizing, bool Shortcuts,
        bool Muted, bool WatchMode, bool RelativeMouse, DrawingSize Size);

    private bool _windowHiddenByUser;

    private readonly DesktopSessionHost _desktopHost;
    private bool _autoLaunchPending;

    private ChildSessionConnectionFailedEventArgs? _lastConnectionFailure;

    private bool _credentialFailureSuspected;

    private RdpSettingChange _pendingRdpSettingChanges;

    private bool _disposed;
    private string? _lastOperationMessage;
    private SessionEnvironment _environment = SessionEnvironment.Empty;

    private int _startGeneration;

    public event EventHandler? StateChanged;

    public event EventHandler<ChildSessionConnectionFailedEventArgs>? ConnectionFailed;

    public event EventHandler? SystemShortcutsReconnectCompleted;

    public event EventHandler? AudioReconnectCompleted;

    public event EventHandler? AutoLaunchSkipped;

    public event EventHandler? DesktopSizeChanged;

    public string StatusText { get; private set; } = Locale.Get("Main.Status.NotStarted");

    public bool IsDesktopVisible => _desktopHost.Current?.IsVisible == true;

    public int ConnectedState { get; private set; }

    public uint? ChildSessionId { get; private set; }

    public bool SendSystemShortcutsToRemote { get; private set; }

    public bool TopmostEnabled => _settings.Current.Session.Topmost;

    public bool SmartSizingEnabled => _settings.Current.Session.SmartSizing;

    public bool AudioMuted => _settings.Current.Session.AudioMuted;

    public bool RelativeMouseModeEnabled => _settings.Current.Session.RelativeMouseMode;

    public bool WatchModeEnabled => _settings.Current.Session.WatchMode;

    public DrawingSize DesktopSize => _settings.Current.Session.AutomaticDesktopSize
        && _desktopHost.Current?.AvailableDesktopSize is { } available
        ? available
        : new(_settings.Current.Session.DesktopWidth, _settings.Current.Session.DesktopHeight);

    public DrawingSize RenderedDesktopSize => _desktopHost.Current?.ReportedDesktopSize ?? DesktopSize;

    public void UseAutomaticDesktopSize()
    {
        ThrowIfDisposed();
        _settings.Update(s => s with { Session = s.Session with { AutomaticDesktopSize = true, SmartSizing = true } });
        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);
        RefreshState(Locale.Get("Svc.Status.AutomaticResolution"));
    }

    private void OnRdpDesktopSizeChanged(object? sender, EventArgs e) =>
        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);

    public WindowPosition? NormalWindowPosition
    {
        get => _settings.Current.Window.NormalPosition;
        set
        {
            _settings.Update(s => s with { Window = s.Window with { NormalPosition = value } });
        }
    }

    public WindowPosition? SmallWindowPosition
    {
        get => _settings.Current.Window.SmallPosition;
        set
        {
            _settings.Update(s => s with { Window = s.Window with { SmallPosition = value } });
        }
    }

    public bool HasEnvironmentIssue => _environment.HasIssues;

    public bool HasBlockingEnvironmentIssue => _environment.HasBlockingIssues;

    public bool CredentialFailureSuspected => _credentialFailureSuspected;

    public void ClearCredentialFailureSuspected() => _credentialFailureSuspected = false;

    public string EnvironmentIssueSummary => _environment.Summary;

    internal ChildSessionService(SettingsService settings,
        Func<ChildSessionService, IDesktopSessionView> createView,
        IChildSessionPlatform platform, ISessionDispatcher dispatcher, TimeProvider timeProvider,
        ISessionAutoLogin? autoLogin = null)
    {
        _settings = settings;
        _platform = platform;
        _dispatcher = dispatcher;
        _timeProvider = timeProvider;
        _autoLogin = autoLogin;
        _desktopHost = new DesktopSessionHost(() => createView(this), () => settings.Current.Session,
            () => _autoLogin?.GetCredential());
        _desktopHost.VisibilityChanged += OnDesktopWindowVisibilityChanged;
        _desktopHost.ConnectionFailed += OnRdpConnectionFailed;
        _desktopHost.LoginCompleted += OnRdpLoginCompleted;
        _desktopHost.ConnectionStateChanged += OnRdpConnectionStateChanged;
        _desktopHost.DesktopSizeChanged += OnRdpDesktopSizeChanged;
        _connection = new SessionConnection(dispatcher, timeProvider,
            () => EnsureDesktopWindow().RdpHost, () => DesktopSize,
            () => _platform.TryGetChildSessionId() is { } id && _platform.IsSessionActive(id),
            CreateConnectionTimeoutFailure);
        _connection.Failed += (_, error) => CompleteConnectionFailure(error);
        _connection.Retrying += OnConnectionRetrying;
        SendSystemShortcutsToRemote = settings.Current.Session.SendSystemShortcutsToRemote;
        RefreshState();
    }

    public bool HasActiveChildSession()
    {
        RefreshState();
        return ChildSessionId is not null;
    }

    public Task StartAsync() => StartAsync(null);

    public Task StartAsync(int expectedGeneration) => StartAsync((int?)expectedGeneration);

    private Task StartAsync(int? expectedGeneration)
    {
        ThrowIfDisposed();
        return _dispatcher.InvokeAsync(() => StartSharedAsync(expectedGeneration));
    }

    public int StartGeneration
    {
        get
        {
            lock (_environmentGate)
            {
                return _startGeneration;
            }
        }
    }

    internal CancellationToken SessionCancellationToken
    {
        get { lock (_environmentGate) return _sessionCancellation.Token; }
    }

    private void InvalidateSessionOperations()
    {
        CancellationTokenSource previous;
        lock (_environmentGate)
        {
            _startGeneration++;
            previous = _sessionCancellation;
            _sessionCancellation = new CancellationTokenSource();
        }
        previous.Cancel();
        previous.Dispose();
        _connection.Cancel();
    }

    private Task StartSharedAsync(int? expectedGeneration)
    {
        if (_disposed || _sessionClosing || (expectedGeneration is { } expected && expected != StartGeneration))
            return Task.CompletedTask;
        if (_startOperation is { IsCompleted: false } running && _startOperationGeneration == StartGeneration)
            return running;
        _startOperationGeneration = StartGeneration;
        return _startOperation = StartCoreAsync(expectedGeneration);
    }

    private async Task StartCoreAsync(int? expectedGeneration)
    {
        ThrowIfDisposed();
        using var timing = new PerformanceTrace("启动分身（预检至登录结果，含重试/取消）");

        if (expectedGeneration is { } expected && expected != StartGeneration)
        {
            AppLog.Info("启动请求已过期（期间桌面分身被关闭），放弃。");
            return;
        }

        var startGeneration = _startGeneration;

        RefreshState();
        if (ConnectedState == 1 && ChildSessionId is { } connectedId
            && _platform.IsSessionActive(connectedId)) return;

        int environmentGeneration;
        lock (_environmentGate)
        {
            environmentGeneration = ++_environmentGeneration;
        }

        var issues = ChildSessionId is null
            && (_environmentCheckedTick is not { } checkedAt || _timeProvider.GetElapsedTime(checkedAt) > TimeSpan.FromSeconds(30))
            ? await _platform.CollectConnectionIssuesAsync().ConfigureAwait(true)
            : _environment;

        if (_disposed || _sessionClosing || startGeneration != _startGeneration)
        {
            AppLog.Info("环境预检期间启动已被注销或释放取代，放弃后续步骤。");
            return;
        }

        _ = PublishEnvironmentIssuesIfCurrent(issues, environmentGeneration);
        EnsureChildSessionsEnabled();
        RefreshState();

        if (ConnectedState == 1 && ChildSessionId is { } activeId
            && _platform.IsSessionActive(activeId))
        {
            return;
        }

        _lastConnectionFailure = null;
        _credentialFailureSuspected = false;
        await ConnectCoreAsync(Locale.Get("Svc.Status.Starting"));
    }

    public void ShowWindow()
    {
        ThrowIfDisposed();
        _windowHiddenByUser = false;
        ShowDesktopWindow(EnsureDesktopWindow());
        RefreshState();
    }

    public void HideWindow()
    {
        ThrowIfDisposed();
        _windowHiddenByUser = true;
        _desktopHost.Current?.Hide();
        RefreshState(Locale.Get("Svc.Status.Hidden"));
    }

    public void ShowChildSessionDesktop()
    {
        ThrowIfDisposed();
        _windowHiddenByUser = false;
        var window = EnsureDesktopWindow();
        ShowDesktopWindow(window);
        window.RdpHost.SendShowDesktopShortcut();
        RefreshState(Locale.Get("Svc.Status.SentWinD"));
    }

    public void ShowChildSessionTaskView()
    {
        ThrowIfDisposed();
        _windowHiddenByUser = false;
        var window = EnsureDesktopWindow();
        ShowDesktopWindow(window);
        window.RdpHost.SendTaskViewShortcut();
        RefreshState(Locale.Get("Svc.Status.SentWinTab"));
    }

    public void SetSmartSizing(bool enabled, bool persist = true)
    {
        ThrowIfDisposed();
        EnsureDesktopWindow().RdpHost.SetSmartSizing(enabled);

        if (persist)
        {
            _settings.Update(s => s with { Session = s.Session with { SmartSizing = enabled } });
        }

        RefreshState(enabled ? Locale.Get("Svc.Status.Adaptive") : Locale.Get("Svc.Status.OneToOne"));
    }

    public void SetTopmost(bool enabled)
    {
        ThrowIfDisposed();
        _settings.Update(s => s with { Session = s.Session with { Topmost = enabled } });
        RefreshState(enabled ? Locale.Get("Svc.Status.Topmost") : Locale.Get("Svc.Status.NotTopmost"));
    }

    public void SetAutoLoginEnabled(bool enabled)
    {
        ThrowIfDisposed();
        _settings.Update(settings => settings with { Automation = settings.Automation with { AutoLoginEnabled = enabled } });
        UpdateCredentialDialogWatch();
    }

    public bool SetSendSystemShortcutsToRemote(bool enabled)
    {
        ThrowIfDisposed();
        if (SendSystemShortcutsToRemote == enabled)
        {
            return false;
        }

        SendSystemShortcutsToRemote = enabled;
        _settings.Update(s => s with { Session = s.Session with { SendSystemShortcutsToRemote = enabled } });
        var window = EnsureDesktopWindow();
        window.RdpHost.SetSendSystemShortcutsToRemote(enabled);
        var target = enabled ? Locale.Get("Svc.Target.Child") : Locale.Get("Svc.Target.Local");
        return ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.SystemShortcuts,
            Locale.Format("Svc.Status.SystemShortcuts", target));
    }

    public bool SetAudioMuted(bool muted)
    {
        ThrowIfDisposed();
        if (AudioMuted == muted)
        {
            return false;
        }

        _settings.Update(s => s with { Session = s.Session with { AudioMuted = muted } });
        var window = EnsureDesktopWindow();
        window.RdpHost.SetAudioMuted(muted);
        return ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.Audio,
            muted ? Locale.Get("Svc.Status.AudioOff") : Locale.Get("Svc.Status.AudioOn"));
    }

    public void SetRelativeMouseMode(bool enabled)
    {
        ThrowIfDisposed();
        if (RelativeMouseModeEnabled == enabled)
        {
            return;
        }

        _settings.Update(s => s with { Session = s.Session with { RelativeMouseMode = enabled } });
        RefreshState(enabled ? Locale.Get("Svc.Status.RelativeMouseOn") : Locale.Get("Svc.Status.RelativeMouseOff"));
    }

    public void SetWatchModeEnabled(bool enabled)
    {
        ThrowIfDisposed();
        _settings.Update(s => s with { Session = s.Session with { WatchMode = enabled } });
        _desktopHost.Current?.RdpHost.SetInputBlocked(enabled);
        RefreshState(enabled
            ? Locale.Get("Svc.Status.WatchModeOn")
            : Locale.Get("Svc.Status.WatchModeOff"));
    }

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

        _settings.Update(s => s with
        {
            Session = s.Session with { AutomaticDesktopSize = false, DesktopWidth = width, DesktopHeight = height }
        });

        DesktopSizeChanged?.Invoke(this, EventArgs.Empty);

        var window = EnsureDesktopWindow();
        if (window.RdpHost.ConnectedState == 0 && ChildSessionId is null)
        {
            RefreshState(Locale.Format("Svc.Status.ResolutionSetNext", width, height));
            return;
        }

        ReconnectForRdpSettingChange(
            window,
            RdpSettingChange.Resolution,
            Locale.Format("Svc.Status.ResolutionApplied", width, height));
    }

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

    public Task LaunchProgramAsync(string executablePath, bool runAsAdministrator)
    {
        ThrowIfDisposed();
        return LaunchProgramCoreAsync(executablePath, string.Empty, runAsAdministrator, isAutomatic: false);
    }

    public Task LogoffAndHideAsync(uint? expectedSessionId = null)
    {
        ThrowIfDisposed();
        if (!_dispatcher.CheckAccess())
            return _dispatcher.InvokeAsync(() => LogoffAndHideAsync(expectedSessionId));
        if (_logoffOperation is { IsCompleted: false } running) return running;
        _logoffRequest = null;
        return _logoffOperation = LogoffCoreAsync(expectedSessionId);
    }

    internal async Task RequestLogoffForExitAsync()
    {
        ThrowIfDisposed();
        if (!_dispatcher.CheckAccess())
        {
            await _dispatcher.InvokeAsync(RequestLogoffForExitAsync);
            return;
        }

        _exitRequested = true;
        var completion = LogoffAndHideAsync();
        _ = ObserveExitLogoffAsync(completion);
        await (_logoffRequest is { } request ? request : completion);
    }

    private static async Task ObserveExitLogoffAsync(Task completion)
    {
        try { await completion; }
        catch (OperationCanceledException) { }
        catch (Exception exception) { AppLog.Warn("退出时未确认分身注销完成。", exception); }
    }

    private async Task LogoffCoreAsync(uint? expectedSessionId)
    {
        ThrowIfDisposed();
        using var timing = new PerformanceTrace("分身注销（下发与完成观察）");
        var activeSessionId = _platform.TryGetChildSessionId();
        if (expectedSessionId is { } expected && activeSessionId is { } active && active != expected)
            throw new InvalidOperationException(Locale.Format("Svc.Status.SessionChanged", expected, active));

        _sessionClosing = true;
        InvalidateSessionOperations();
        try
        {
            _autoLaunchPending = false;
            _pendingRdpSettingChanges = RdpSettingChange.None;

            TryDisconnectRdpHost();
            RefreshState(Locale.Get("Svc.Status.LoggingOff"));

            _autoLogin?.StopWatching();
            _logoffRequest = (expectedSessionId ?? activeSessionId) is { } targetSessionId
                ? _platform.RequestLogoffAsync(targetSessionId) : Task.FromResult<uint?>(null);
            var operation = new SessionLogoffOperation(_logoffRequest,
                _platform.TryGetChildSessionId, TimeSpan.FromSeconds(15),
                _timeProvider, _disposeCancellationTokenSource.Token);
            await operation.Completion;
            var terminatedSessionId = await operation.Request;
            _desktopHost.Current?.Hide();
            RefreshState(terminatedSessionId is null
                ? Locale.Get("Svc.Status.NoSessionHidden")
                : Locale.Format("Svc.Status.SessionLoggedOff", terminatedSessionId.Value));
        }
        finally
        {
            _sessionClosing = _exitRequested;
        }
    }

    public void DisableChildSessionsFeature()
    {
        ThrowIfDisposed();
        _platform.DisableChildSessions();
        RefreshState(Locale.Get("Svc.Status.ChildSessionsDisabled"));
    }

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
            var enabled = _platform.IsChildSessionsEnabled();
            ChildSessionId = _platform.TryGetChildSessionId();
            ConnectedState = _desktopHost.Current?.RdpHost.ConnectedState ?? 0;

            var connectionText = ConnectedState switch
            {
                0 => Locale.Get("Svc.Conn.None"),
                1 => Locale.Get("Svc.Conn.Connected"),
                2 => Locale.Get("Svc.Conn.Connecting"),
                _ => Locale.Format("Svc.Conn.Unknown", ConnectedState)
            };
            var sessionText = ChildSessionId?.ToString(CultureInfo.InvariantCulture) ?? Locale.Get("Check.None");
            var mainText = _lastOperationMessage ?? connectionText;
            var enabledText = enabled ? Locale.Get("Svc.Status.On") : Locale.Get("Svc.Status.Off");

            StatusText = Locale.Format("Svc.Status.Bar", mainText, connectionText, sessionText, enabledText)
                         + DescribeTermServiceForStatus();
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            StatusText = exception.GetBaseException().Message;
        }

        var state = new SessionViewState(StatusText, ChildSessionId, ConnectedState, IsDesktopVisible,
            TopmostEnabled, SmartSizingEnabled, SendSystemShortcutsToRemote,
            AudioMuted, WatchModeEnabled, RelativeMouseModeEnabled, DesktopSize);
        if (_publishedState != state)
        {
            _publishedState = state;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private string DescribeTermServiceForStatus()
    {
        var (state, startType) = _platform.QueryTermService();

        if (startType == "Disabled")
        {
            return Locale.Get("Svc.Status.TermDisabled");
        }

        return state is "Stopped" or "StopPending" ? Locale.Get("Svc.Status.TermStopped") : string.Empty;
    }

    public Task<bool> TryStartTermServiceIfStoppedAsync() =>
        _platform.TryStartTermServiceIfStoppedAsync(_disposeCancellationTokenSource.Token);

    public async Task RefreshEnvironmentCheckAsync()
    {
        ThrowIfDisposed();

        int generation;
        lock (_environmentGate)
        {
            generation = ++_environmentGeneration;
        }

        using var timing = new PerformanceTrace("连接必要预检");
        var issues = await _platform.CollectConnectionIssuesAsync().ConfigureAwait(false);
        await PublishEnvironmentIssuesIfCurrent(issues, generation).ConfigureAwait(false);
    }

    private Task PublishEnvironmentIssuesIfCurrent(
        SessionEnvironment issues, int generation) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            lock (_environmentGate)
            {
                if (generation < _environmentPublishedGeneration) return;
                _environmentPublishedGeneration = generation;
            }
            PublishEnvironmentIssues(issues);
        });

    private void PublishEnvironmentIssues(SessionEnvironment issues)
    {
        _environment = issues;
        _environmentCheckedTick = _timeProvider.GetTimestamp();
        if (issues.HasIssues) AppLog.Warn($"环境预检：{issues.Summary}");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        InvalidateSessionOperations();

        _disposed = true;
        _connection.Dispose();
        _autoLogin?.StopWatching();
        _disposeCancellationTokenSource.Cancel();
        _autoLaunchPending = false;
        _pendingRdpSettingChanges = RdpSettingChange.None;

        if (_desktopHost.Current is not null)
        {
            _desktopHost.VisibilityChanged -= OnDesktopWindowVisibilityChanged;
            _desktopHost.ConnectionFailed -= OnRdpConnectionFailed;
            _desktopHost.LoginCompleted -= OnRdpLoginCompleted;
            _desktopHost.ConnectionStateChanged -= OnRdpConnectionStateChanged;
            _desktopHost.DesktopSizeChanged -= OnRdpDesktopSizeChanged;
            TryDisconnectRdpHost();
        }

        try
        {
            if (!_exitRequested || _logoffRequest is not { IsCompletedSuccessfully: true })
            {
                if (_platform.TryGetChildSessionId() is { } sessionId)
                    _platform.RequestLogoffAsync(sessionId).GetAwaiter().GetResult();
            }
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            AppLog.Warn("退出时注销分身会话失败。", exception);
        }

        _desktopHost.Dispose();

        _sessionCancellation.Cancel();
        _sessionCancellation.Dispose();
        _disposeCancellationTokenSource.Dispose();
    }

    private Task ConnectCoreAsync(string operationMessage)
    {
        var existingSessionId = _platform.TryGetChildSessionId();
        var window = EnsureDesktopWindow();
        if (!_windowHiddenByUser) ShowDesktopWindow(window);
        _autoLaunchPending = existingSessionId is null
            && _settings.Current.Launch.AutoLaunchOnConnect
            && !string.IsNullOrWhiteSpace(_settings.Current.Launch.TargetPath);
        _lastOperationMessage = operationMessage;
        var task = _connection.Start(reconnect: window.RdpHost.ConnectedState != 0);
        RefreshState();
        return task;
    }

    private IDesktopSessionView EnsureDesktopWindow() => _desktopHost.GetOrCreate();

    private static void ShowDesktopWindow(IDesktopSessionView window) => window.ShowAndActivate();

    private void OnRdpConnectionStateChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        try
        {
            RefreshState();
            UpdateCredentialDialogWatch();
        }
        catch (Exception exception) when (IsExpectedChildSessionException(exception))
        {
            RefreshState(exception.GetBaseException().Message);
        }
    }

    private void UpdateCredentialDialogWatch()
    {
        if (_connection.Phase == SessionConnectionPhase.Connecting && ConnectedState == 2
            && _autoLogin is { IsEnabled: true }
            && !_connection.SuppressCredentialDialogFill)
        {
            _autoLogin.StartWatching();
        }
        else
        {
            _autoLogin?.StopWatching();
        }
    }

    private async Task LaunchProgramCoreAsync(
        string executablePath,
        string arguments,
        bool runAsAdministrator,
        bool isAutomatic)
    {
        var generation = StartGeneration;
        var cancellationToken = SessionCancellationToken;
        if (_sessionClosing) return;
        try
        {
            await _launchSemaphore.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        try
        {
            if (_disposed || _sessionClosing || generation != StartGeneration) return;
            var childSessionId = GetRequiredChildSessionId();

            var fileName = Path.GetFileName(executablePath);
            RefreshState(isAutomatic
                ? Locale.Format("Svc.Status.ReadyAutoLaunching", fileName)
                : Locale.Format("Svc.Status.Launching", fileName));
            await _platform.LaunchAsync(
                childSessionId,
                executablePath,
                arguments,
                runAsAdministrator, cancellationToken);
            if (_disposed || generation != StartGeneration) return;
            RefreshState(
                Locale.Format("Svc.Status.Launched", childSessionId, fileName)
                + (runAsAdministrator ? Locale.Get("Svc.Status.LaunchedElevated") : string.Empty));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsExpectedChildSessionException(error))
        {
            if (!_disposed && generation == StartGeneration)
                RefreshState(Locale.Format("Svc.Status.LaunchUnconfirmed", error.Message));
            throw;
        }
        finally
        {
            _launchSemaphore.Release();
        }
    }

    private uint GetRequiredChildSessionId()
    {
        var childSessionId = _platform.TryGetChildSessionId();
        if (childSessionId is null)
        {
            throw new InvalidOperationException(Locale.Get("Svc.Error.NoSession"));
        }

        return childSessionId.Value;
    }

    private void EnsureChildSessionsEnabled()
    {
        if (!_platform.IsChildSessionsEnabled())
        {
            _platform.EnableChildSessions();
        }
    }

    private void OnDesktopWindowVisibilityChanged(object? sender, EventArgs e)
    {
        RefreshState();
    }

    private void OnRdpConnectionFailed(object? sender, ChildSessionConnectionFailedEventArgs error)
    {
        if (_disposed || _sessionClosing) return;
        _lastConnectionFailure = error;
        _autoLogin?.StopWatching();
        _connection.ReportFailure(error);
    }

    private async void OnRdpLoginCompleted(object? sender, EventArgs e)
    {
        if (_disposed || _sessionClosing || !_connection.CompleteLogin()) return;
        var generation = StartGeneration;
        _lastConnectionFailure = null;
        _credentialFailureSuspected = false;
        _platform.ClearConnectionFailure();

        _autoLogin?.StopWatching();

        _desktopHost.Current?.RdpHost.SetInputBlocked(WatchModeEnabled);

        var completedSettingChanges = _pendingRdpSettingChanges;
        if (completedSettingChanges != RdpSettingChange.None)
        {
            _pendingRdpSettingChanges = RdpSettingChange.None;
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
        if (_disposed || _sessionClosing || generation != StartGeneration) return;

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
                    else if (!_platform.IsLeastPrivilegeEnforced())
                    {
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

    private void OnConnectionRetrying(int number, int maximum, TimeSpan delay, bool settingsChange)
    {
        _autoLogin?.StopWatching();
        AppLog.Warn($"RDP 连接将在 {delay.TotalSeconds:0} 秒后重试（第 {number} 次）。");
        RefreshState(Locale.Format(settingsChange ? "Svc.Status.RdpReconnectRetrying" : "Svc.Status.InitialRetrying",
            delay.TotalSeconds, number, maximum));
    }

    private void CompleteConnectionFailure(ChildSessionConnectionFailedEventArgs e)
    {
        _autoLogin?.StopWatching();
        var diagnosed = new ChildSessionConnectionFailedEventArgs(
            $"{e.Message}{BuildFailureDiagnosis()}",
            e.ErrorCode,
            e.ExtendedErrorCode);
        _lastConnectionFailure = diagnosed;
        _autoLaunchPending = false;
        _credentialFailureSuspected = IsLikelyCredentialFailure(diagnosed);

        _platform.RecordConnectionFailure(
            e.ErrorCode,
            e.ExtendedErrorCode,
            e.Message);

        AppLog.Error(
            $"分身 RDP 连接失败：{diagnosed.Message}，错误代码：{diagnosed.ErrorCode}，"
            + $"扩展错误代码：{diagnosed.ExtendedErrorCode}");
        RefreshState(diagnosed.Message);
        ConnectionFailed?.Invoke(this, diagnosed);
    }

    private static bool IsLikelyCredentialFailure(ChildSessionConnectionFailedEventArgs e)
    {
        if (e.ErrorCode is 2 or 3 or 5 or 6 or 7 or 100 or ErrorTimeout)
        {
            return false;
        }

        if (e.ErrorCode <= -3)
        {
            return false;
        }

        return true;
    }

    private ChildSessionConnectionFailedEventArgs CreateConnectionTimeoutFailure(SessionConnectionPhase phase, TimeSpan budget)
    {
        var key = phase switch
        {
            SessionConnectionPhase.Disconnecting => "Svc.Error.DisconnectTimeout",
            SessionConnectionPhase.WaitingForRelease => "Svc.Error.ReleaseTimeout",
            _ => "Svc.Error.Timeout"
        };
        var timeoutMessage = Locale.Format(key, budget.TotalSeconds);
        var lastDiagnostic =
            _desktopHost.Current?.RdpHost.LastConnectionDiagnostic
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

    private string BuildFailureDiagnosis()
    {
        var builder = new StringBuilder();

        if (_platform.TryGetChildSessionId() is null)
        {
            builder.AppendLine().AppendLine();
            builder.Append(
                Locale.Get("Svc.Diag.NoSession"));
        }

        if (_environment.HasIssues)
        {
            builder.AppendLine().AppendLine();
            builder.Append(_environment.Summary);
        }

        return builder.ToString();
    }

    private void TryDisconnectRdpHost()
    {
        try
        {
            _desktopHost.Current?.RdpHost.DisconnectSession();
        }
        catch (Exception exception) when (exception is COMException or TargetInvocationException)
        {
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
            or TimeoutException
            or IOException
            or ArgumentException;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private bool ReconnectForRdpSettingChange(
        IDesktopSessionView window, RdpSettingChange settingChange, string operationMessage)
    {
        if (_sessionClosing) return false;
        RefreshState();
        _pendingRdpSettingChanges |= settingChange;
        if (window.RdpHost.ConnectedState == 0 && ChildSessionId is null && !_connection.IsActive)
        {
            RefreshState(Locale.Format("Svc.Status.SettingAppliedNextConnect", operationMessage));
            return false;
        }
        _autoLogin?.StopWatching();
        _lastOperationMessage = Locale.Format("Svc.Status.SettingAppliedReconnecting", operationMessage);
        _ = _connection.Start(reconnect: true, settingsChange: true);
        RefreshState();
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

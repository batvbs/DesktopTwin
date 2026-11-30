using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using DesktopTwin.Localization;
using DesktopTwin.Diagnostics;
using DesktopTwin.Interop;
using DesktopTwin.Services;
using DesktopTwin.View;
using DesktopTwin.ViewModel;

using AppLocale = DesktopTwin.Localization.Locale;

namespace DesktopTwin;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "WPF owns the application lifetime; OnExit disposes all owned resources.")]
public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Global\DesktopTwin.SingleInstance";

    private const string ActivateEventName = @"Global\DesktopTwin.Activate";

    private SettingsService? _settings;
    private ChildSessionService? _childSessionService;
    private MainWindow? _mainWindow;
    private LocalControlBridge? _controlBridge;
    private TrayIconController? _trayIcon;
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;
    private readonly long _startupTick = Stopwatch.GetTimestamp();

    protected override void OnStartup(StartupEventArgs e)
    {
        using var timing = new PerformanceTrace("应用初始化（OnStartup）");
        base.OnStartup(e);

        if (LocalizationCommandLine.TryHandle(e.Args))
        {
            Shutdown();
            return;
        }

        AppLocale.Initialize();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            AppLog.Info("进程退出（ProcessExit 回调触发：正常退出路径）");

        var createdNew = false;
        try
        {
            _singleInstanceMutex = new Mutex(
                initiallyOwned: true,
                SingleInstanceMutexName,
                out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            createdNew = false;
        }

        if (!createdNew)
        {
            if (TrySignalExistingInstance())
            {
                Shutdown();
                return;
            }

            MessageBox.Show(
                Locale.Get("App.AlreadyRunning"),
                "桌面分身",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _ownsSingleInstanceMutex = true;

        var assembly = typeof(App).Assembly;
        var build = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        AppLog.Info($"DesktopTwin 启动，版本 {assembly.GetName().Version}，构建 {build ?? "未知"}");

        StartActivationListener();

        _settings = new SettingsService();

        if (_settings.SettingsFileProtected)
        {
            MessageBox.Show(
                AppLocale.Format("App.SettingsProtected", _settings.SettingsPath),
                AppLocale.Get("Main.Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        ChildSessionEnvironmentCheck.RestoreDeepScanObligation(
            _settings.Current.PersistenceDeepScanPending);

        var settingsForDeepScan = _settings;
        ChildSessionEnvironmentCheck.DeepScanObligationChanged = pending =>
        {
            settingsForDeepScan.Update(s => s with { PersistenceDeepScanPending = pending });

            if (pending)
            {
                settingsForDeepScan.Flush();
            }
        };

        _childSessionService = ComposeSession(_settings);

        using (new PerformanceTrace("主窗口构造与显示"))
            _childSessionService.ShowWindow();
        MainWindow = _mainWindow;
        StartControlBridge(e.Args);
        if (_mainWindow is not null)
            _mainWindow.ContentRendered += OnFirstContentRendered;

        _trayIcon = new TrayIconController(_childSessionService, () => _mainWindow);
    }

    private void StartControlBridge(string[] args)
    {
        var pipe = LocalControlBridge.ReadPipeArgument(args);
        if (pipe is null || _mainWindow is null || _settings is null) return;
        var target = new DesktopControlTarget(_mainWindow, _settings);
        _controlBridge = new LocalControlBridge(pipe, target.HandleControlRequestAsync);
    }

    private void OnFirstContentRendered(object? sender, EventArgs e)
    {
        if (sender is Window window) window.ContentRendered -= OnFirstContentRendered;
        AppLog.Info($"性能计时：App 创建至首帧 = {Stopwatch.GetElapsedTime(_startupTick).TotalMilliseconds:F0} ms");
        _ = Task.Run(() =>
        {
            LegacyUuAgentCleanup.Run();
            ChildSessionProcessLauncher.SweepOrphanTasks();
        });
    }

    private ChildSessionService ComposeSession(SettingsService settings)
    {
        return new ChildSessionService(settings, service =>
        {
            _mainWindow = new MainWindow(service, settings, new MainWindowViewModel(service, settings));
            return new WpfDesktopSessionView(_mainWindow);
        }, new WindowsChildSessionPlatform(),
            new WpfSessionDispatcher(Dispatcher), TimeProvider.System);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        using var timing = new PerformanceTrace("退出资源清理（OnExit）");
        try { ChildSessionProcessLauncher.StopAsync().GetAwaiter().GetResult(); }
        catch (Exception error) { AppLog.Error("退出时未能确认临时启动任务已全部清理。", error); }
        AppLog.Info("DesktopTwin 退出");

        _trayIcon?.Dispose();
        _trayIcon = null;
        _controlBridge?.Dispose();
        _controlBridge = null;

        _childSessionService?.Dispose();
        _settings?.Dispose();

        if (_ownsSingleInstanceMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
            _ownsSingleInstanceMutex = false;
        }

        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        _activateRegistration?.Unregister(waitObject: null);
        _activateRegistration = null;
        _activateEvent?.Dispose();
        _activateEvent = null;

        base.OnExit(e);
    }

    private void StartActivationListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(
                initialState: false,
                EventResetMode.AutoReset,
                ActivateEventName);

            _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
                waitObject: _activateEvent,
                callBack: static (state, _) =>
                {
                    if (state is App app)
                    {
                        app.BringToForeground();
                    }
                },
                state: this,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or IOException
                                              or NotSupportedException)
        {
            AppLog.Warn("无法创建单实例通知事件，再次启动时将只提示而不唤起窗口。", exception);
            _activateEvent?.Dispose();
            _activateEvent = null;
        }
    }

    private static bool TrySignalExistingInstance()
    {
        try
        {
            using var activateEvent = EventWaitHandle.OpenExisting(ActivateEventName);
            activateEvent.Set();
            return true;
        }
        catch (Exception exception) when (exception is WaitHandleCannotBeOpenedException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            AppLog.Warn("无法通知已运行的实例显示窗口。", exception);
            return false;
        }
    }

    private void BringToForeground()
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_childSessionService is null)
            {
                return;
            }

            _childSessionService.ShowWindow();

            var window = _mainWindow;
            if (window is null)
            {
                return;
            }

            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Activate();
            ForceForeground(window);
        }));
    }

    private static void ForceForeground(Window window)
    {
        var original = window.Topmost;
        window.SetCurrentValue(Window.TopmostProperty, true);
        window.SetCurrentValue(Window.TopmostProperty, original);
    }

    private static void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        if (IsWpfPopupHandleRace(e.Exception))
        {
            AppLog.Warn("忽略 WPF 弹层句柄竞态：窗口已销毁但仍有一次鼠标移动消息。", e.Exception);
            e.Handled = true;
            return;
        }

        AppLog.Error("界面线程未处理异常。", e.Exception);

        MessageBox.Show(
            Locale.Format("App.UnhandledError", e.Exception.GetBaseException().Message),
            "DesktopTwin",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static bool IsWpfPopupHandleRace(Exception? exception)
    {
        var root = exception?.GetBaseException() ?? exception;
        return root is Win32Exception { NativeErrorCode: 1400 }
               && root.StackTrace?.Contains("PopupControlService", StringComparison.Ordinal) == true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            AppLog.Error("后台线程未处理异常。", exception);
        }
    }
}

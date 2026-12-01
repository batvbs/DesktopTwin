using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DesktopTwin.Tests;
using DesktopTwin.View;
using DesktopTwin.ViewModel;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--presentation-lifecycle") return CheckPresentationLifecycle();
            if (args.Length == 1 && args[0] == "--launcher-shutdown") return CheckLauncherShutdown().GetAwaiter().GetResult();
            if (args.Length == 1 && args[0] == "--close-confirmation") return CloseConfirmationProbe.Run();
            if (args.Length == 1 && args[0] == "--settings-save-exit") return CloseConfirmationProbe.Run(failSave: true);
            if (args.Length == 1 && args[0] == "--fullscreen-window") return FullscreenWindowProbe.Run(smallWindow: false);
            if (args.Length == 1 && args[0] == "--fullscreen-small-window") return FullscreenWindowProbe.Run(smallWindow: true);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var assembly = typeof(DesktopTwin.Models.AppSettings).Assembly;
            var type = assembly.GetType("DesktopTwin.Interop.RdpActiveXHost", throwOnError: true)!;
            using var form = new Form();
            using var host = (AxHost)Activator.CreateInstance(type, nonPublic: true)!;
            ((ISupportInitialize)host).BeginInit();
            form.Controls.Add(host);
            ((ISupportInitialize)host).EndInit();
            form.CreateControl();
            host.CreateControl();
            var client = type.GetMethod("GetRequiredOcx", flags)!.Invoke(host, null)!;
            var advanced = client.GetType().InvokeMember("AdvancedSettings7", BindingFlags.GetProperty,
                null, client, null, CultureInfo.InvariantCulture)!;
            var extended = (IExtendedSettings)client;
            Console.WriteLine("Assembly=" + assembly.GetName().Version);
            Console.WriteLine("Windows=" + Environment.OSVersion.Version);
            Console.WriteLine("MsTscAx=" + FileVersionInfo.GetVersionInfo(Environment.SystemDirectory + "\\mstscax.dll").FileVersion);

            advanced.GetType().InvokeMember("EnableAutoReconnect", BindingFlags.SetProperty,
                null, advanced, new object[] { true }, CultureInfo.InvariantCulture);
            type.GetMethod("ApplyReconnectPolicy", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new[] { advanced });
            var autoReconnect = Convert.ToBoolean(advanced.GetType().InvokeMember("EnableAutoReconnect",
                BindingFlags.GetProperty, null, advanced, null, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            Console.WriteLine($"EnableAutoReconnect={autoReconnect}");
            if (autoReconnect) throw new InvalidOperationException("Native reconnect must be owned by the session lifecycle.");

            foreach (var staleRelative in new[] { false, true, true, false })
            {
                object stale = staleRelative;
                extended.Set("AllowRelativeMouseMode", ref stale);
                advanced.GetType().InvokeMember("RelativeMouseMode", BindingFlags.SetProperty,
                    null, advanced, new object[] { staleRelative }, CultureInfo.InvariantCulture);
                type.GetMethod("ApplyAbsoluteMouseMode", flags)!.Invoke(host, new[] { client, advanced });
                var accepted = (bool)type.GetProperty("AbsoluteMouseModeResetAccepted", flags)!.GetValue(host)!;
                var allow = Convert.ToBoolean(extended.Get("AllowRelativeMouseMode"), CultureInfo.InvariantCulture);
                var relative = Convert.ToBoolean(advanced.GetType().InvokeMember("RelativeMouseMode",
                    BindingFlags.GetProperty, null, advanced, null, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                Console.WriteLine($"StaleRelative={staleRelative}; ResetAccepted={accepted}; AllowRelativeMouseMode={allow}; RelativeMouseMode={relative}");
                if (!accepted || allow || relative)
                    throw new InvalidOperationException("Production configuration and native readback disagree.");
            }

            var connected = Convert.ToInt32(client.GetType().InvokeMember("Connected", BindingFlags.GetProperty,
                null, client, null, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            if (connected != 0) throw new InvalidOperationException("Probe unexpectedly established a connection.");
            Console.WriteLine("PASS: production properties verified; Connected=0; no child session created.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.GetBaseException());
            return 1;
        }
    }

    private static async Task<int> CheckLauncherShutdown()
    {
        var started = new TaskCompletionSource<CancellationToken>();
        var release = new TaskCompletionSource();
        var launch = DesktopTwin.Services.ChildSessionProcessLauncher.TrackLaunch(async token =>
        {
            started.SetResult(token);
            await release.Task;
        }, CancellationToken.None);
        var cancellation = await started.Task;
        var cancelled = new TaskCompletionSource();
        using var registration = cancellation.Register(() => cancelled.TrySetResult());
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var stop = DesktopTwin.Services.ChildSessionProcessLauncher.StopAsync(TimeSpan.FromMilliseconds(100));
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await stop;
                throw new InvalidOperationException("Shutdown reported completion while the launch was still running.");
            }
            catch (TimeoutException) { }
        }
        var denied = DesktopTwin.Services.ChildSessionProcessLauncher.TrackLaunch(
            _ => throw new InvalidOperationException("A new launch ran during shutdown."), CancellationToken.None);
        if (!denied.IsCanceled) throw new InvalidOperationException("Shutdown accepted a new launch.");
        release.SetResult();
        await launch;
        await DesktopTwin.Services.ChildSessionProcessLauncher.StopAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine("PASS: shutdown remains bounded and joins the same unfinished launch.");
        return 0;
    }

    private static int CheckPresentationLifecycle()
    {
        var application = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        application.Resources["BooleanToVisibilityConverter"] = new System.Windows.Controls.BooleanToVisibilityConverter();
        application.Resources["BooleanToVisibilityRevertConverter"] = new DesktopTwin.View.Converters.BooleanToVisibilityRevertConverter();
        using var rig = new SessionTestRig();
        var viewModel = new MainWindowViewModel(rig.Service, rig.Settings);
        var window = new MainWindow(rig.Service, rig.Settings, viewModel);
        try
        {
            window.EnterFullscreen();
            if (window.IsVisible || window.Topmost)
                throw new InvalidOperationException("Disconnected fullscreen must not force topmost.");
            window.Hide();
            window.ExitFullscreen();
            rig.View.Client.ConnectError = new ArgumentException("synthetic configuration error");
            rig.Settings.Update(settings => settings with { ChildSessionNoticeAccepted = true });
            var command = viewModel.StartCommand.ExecuteAsync(null);
            application.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            if (!command.IsCompletedSuccessfully || !viewModel.IsNotificationActive)
                throw new InvalidOperationException("Start command did not report the connection failure.");
            if (application.Windows.OfType<DiagnosticsWindow>().Any())
                throw new InvalidOperationException("Connection failure opened diagnostics without a user request.");

            if (!rig.Service.StartAsync().IsCompletedSuccessfully)
                throw new InvalidOperationException("Synchronous configuration failure was not completed.");
            viewModel.Dispose();
            application.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            if (viewModel.IsNotificationActive || application.Windows.OfType<DiagnosticsWindow>().Any())
                throw new InvalidOperationException("Disposed presentation received a queued failure.");
            if (window.RdpHost.ConnectedState != 0)
                throw new InvalidOperationException("Probe unexpectedly established a connection.");
            Console.WriteLine("PASS: disconnected fullscreen, explicit diagnostics and disposed notifications; Connected=0.");
            return 0;
        }
        finally
        {
            window.AllowClose = true;
            window.Close();
            application.Shutdown();
        }
    }
}

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IExtendedSettings
{
    void Set([MarshalAs(UnmanagedType.BStr)] string name, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
    [return: MarshalAs(UnmanagedType.Struct)] object Get([MarshalAs(UnmanagedType.BStr)] string name);
}

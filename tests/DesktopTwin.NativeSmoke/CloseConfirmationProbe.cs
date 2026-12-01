using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DesktopTwin.Tests;
using DesktopTwin.View;
using DesktopTwin.ViewModel;
using Application = System.Windows.Application;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;

internal static class CloseConfirmationProbe
{
    internal static int Run(bool failSave = false)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
        app.Resources["BooleanToVisibilityRevertConverter"] = new DesktopTwin.View.Converters.BooleanToVisibilityRevertConverter();
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var viewModel = new MainWindowViewModel(rig.Service, rig.Settings);
        var window = new MainWindow(rig.Service, rig.Settings, viewModel);
        try
        {
            if (failSave) ExerciseSaveFailure(app, rig, window, viewModel);
            else ExerciseConfirmation(app, rig, window);
            Console.WriteLine("PASS: close confirmation preserved the current session.");
            return 0;
        }
        finally
        {
            rig.Platform.SessionId = null;
            window.AllowClose = true;
            window.Close();
            app.Shutdown();
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    private static void ExerciseSaveFailure(Application app, SessionTestRig rig, MainWindow window, MainWindowViewModel viewModel)
    {
        var blocked = rig.Settings.SettingsPath + ".tmp";
        System.IO.Directory.CreateDirectory(blocked);
        try
        {
            rig.Settings.Update(settings => settings with { ChildSessionNoticeAccepted = true });
            var exit = window.ExitImmediatelyAsync(rig.Service.CaptureSession());
            PumpUntil(app.Dispatcher, () => app.Windows.OfType<Window>().Any(item => item != window && item.IsVisible));
            var prompt = app.Windows.OfType<Window>().Single(item => item != window && item.IsVisible);
            var layout = (StackPanel)prompt.Content;
            var buttons = (StackPanel)layout.Children[layout.Children.Count - 1];
            buttons.Children.OfType<ButtonBase>().Last().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(app.Dispatcher, () => exit.IsCompleted);
            exit.GetAwaiter().GetResult();
            if (rig.Platform.Logoffs.Count != 0 || viewModel.IsSessionClosing ||
                !rig.Settings.Current.ChildSessionNoticeAccepted || System.IO.File.Exists(rig.Settings.SettingsPath))
                throw new InvalidOperationException("Declining to discard unsaved settings did not leave the session intact.");
        }
        finally
        {
            if (System.IO.Directory.Exists(blocked)) System.IO.Directory.Delete(blocked);
        }
        rig.Settings.Flush();
        using var saved = new DesktopTwin.Services.SettingsService(rig.Settings.SettingsDirectory);
        if (!saved.Current.ChildSessionNoticeAccepted)
            throw new InvalidOperationException("The retained setting could not be saved after the error was fixed.");
    }

    private static void ExerciseConfirmation(Application app, SessionTestRig rig, MainWindow window)
    {
        var method = typeof(MainWindow).GetMethod("ConfirmAndLogoffAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("Close confirmation is unavailable.");
        var close = (Task)method.Invoke(window, null)!;
        var prompt = app.Windows.OfType<Window>().Single(item => item != window && item.IsVisible);
        rig.Platform.SessionId = 18;
        var layout = (StackPanel)prompt.Content;
        var buttons = (StackPanel)layout.Children[layout.Children.Count - 1];
        var confirm = buttons.Children.OfType<ButtonBase>().First();
        confirm.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        PumpUntil(app.Dispatcher, () => app.Windows.OfType<Window>().Any(item => item != window && item.IsVisible));
        var error = app.Windows.OfType<Window>().Single(item => item != window && item.IsVisible);
        var message = ((StackPanel)error.Content).Children.OfType<TextBlock>().First().Text;
        if (!message.Contains("17", StringComparison.Ordinal) || !message.Contains("18", StringComparison.Ordinal))
            throw new InvalidOperationException("The replacement-session error was not shown.");
        error.Close();
        PumpUntil(app.Dispatcher, () => close.IsCompleted);
        close.GetAwaiter().GetResult();
        if (rig.Platform.Logoffs.Count != 0 || rig.Platform.SessionId != 18)
            throw new InvalidOperationException("Close confirmation signed out a replacement session.");
    }

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> complete)
    {
        var started = Stopwatch.StartNew();
        while (!complete())
        {
            if (started.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException("Close confirmation did not finish.");
            dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
        }
    }
}

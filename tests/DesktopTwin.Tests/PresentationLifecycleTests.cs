using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.IO;
using DesktopTwin.Services;
using DesktopTwin.ViewModel;

namespace DesktopTwin.Tests;

[Collection(WindowsDesktopTestGroup.Name)]
public sealed class PresentationLifecycleTests
{
    [Fact]
    public void DisposedViewModelIsReleasedWhileTheSessionServiceLives() => RunOnSta(() =>
    {
        using var rig = new SessionTestRig();
        var reference = CreateDisposedViewModel(rig);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(reference.IsAlive);
        rig.Service.SetTopmost(!rig.Service.TopmostEnabled);
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateDisposedViewModel(SessionTestRig rig)
    {
        var viewModel = new MainWindowViewModel(rig.Service, rig.Settings);
        viewModel.Dispose();
        viewModel.Dispose();
        return new WeakReference(viewModel);
    }

    [Fact]
    public void AutoLoginCommandsUpdateCredentialProvider() => RunOnSta(() =>
    {
        using var rig = new SessionTestRig();
        rig.Settings.Update(settings => settings with { Automation = settings.Automation with { AutoLoginEnabled = false } });
        var credentials = new AutoLoginService(rig.Settings);
        Assert.True(credentials.SavePassword("synthetic-test-password"));
        using var viewModel = new MainWindowViewModel(rig.Service, rig.Settings, credentials);
        Assert.False(credentials.TryGetCredential(out _));
        Assert.True(viewModel.ToggleAutoLoginCommand.ExecuteAsync(null).IsCompletedSuccessfully);
        Assert.True(credentials.TryGetCredential(out var supplied));
        Assert.Equal("synthetic-test-password", supplied.Password);
        Assert.Equal("synthetic-test-password", credentials.GetCredential()?.Password);
        Assert.True(viewModel.ToggleAutoLoginCommand.ExecuteAsync(null).IsCompletedSuccessfully);
        Assert.False(credentials.TryGetCredential(out _));
        Assert.Null(credentials.GetCredential());
        Assert.True(viewModel.ToggleAutoLoginCommand.ExecuteAsync(null).IsCompletedSuccessfully);
        viewModel.ClearAutoLoginPasswordCommand.Execute(null);
        Assert.False(credentials.TryGetCredential(out _));
        Assert.False(credentials.HasStoredPassword);
    });

    [Fact]
    public async Task DisconnectedFullscreenDoesNotForceTopmost()
    {
        // WPF Application.Shutdown is process-wide; keep it out of the shared native test host.
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
            ?? throw new DirectoryNotFoundException("Missing test configuration directory.");
        var probe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "DesktopTwin.NativeSmoke", "bin", configuration, "net10.0-windows", "DesktopTwin.NativeSmoke.dll"));
        Assert.True(File.Exists(probe), "Build the presentation probe with the test project.");
        var result = await BoundedProcessRunner.RunAsync("dotnet", $"\"{probe}\" --presentation-lifecycle", TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, result.Output ?? "Presentation probe failed or exceeded its deadline.");
    }

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "Presentation lifecycle did not complete.");
        failure?.Throw();
    }
}

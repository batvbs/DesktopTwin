using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.IO;
using DesktopTwin.Services;
using DesktopTwin.ViewModel;

namespace DesktopTwin.Tests;

[Collection(WindowsDesktopTestGroup.Name)]
public sealed class PresentationLifecycleTests
{
    [Theory]
    [InlineData(false, "target")]
    [InlineData(false, "arguments")]
    [InlineData(false, "privilege")]
    [InlineData(true, "target")]
    [InlineData(true, "arguments")]
    [InlineData(true, "privilege")]
    [InlineData(true, "automatic")]
    public void ChangedTargetCannotUseAnEarlierAdministratorConfirmation(bool automatic, string change) => RunOnSta(() =>
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        rig.Settings.Update(s => s with { Launch = s.Launch with
        {
            TargetPath = @"C:\first.exe", TargetArguments = "--first",
            RunAsAdministrator = true, AutoLaunchOnConnect = true
        }});
        var answer = new TaskCompletionSource<bool>();
        using var viewModel = new MainWindowViewModel(rig.Service, rig.Settings, (_, _) => answer.Task);
        var operation = automatic
            ? viewModel.EnsureElevatedAutoLaunchConsentAsync(false, launchImmediately: true)
            : viewModel.LaunchTargetCommand.ExecuteAsync(null);
        Assert.False(operation.IsCompleted);
        rig.Settings.Update(s => s with { Launch = change switch
        {
            "target" => s.Launch with { TargetPath = @"C:\second.exe" },
            "arguments" => s.Launch with { TargetArguments = "--second" },
            "privilege" => s.Launch with { RunAsAdministrator = false },
            _ => s.Launch with { AutoLaunchOnConnect = false }
        }});
        answer.SetResult(true);
        operation.GetAwaiter().GetResult();
        Assert.Empty(rig.Platform.Launches);
        Assert.Null(rig.Settings.Current.Launch.ElevatedAutoLaunchConsent);
        Assert.True(viewModel.IsNotificationOpen);
    });

    [Fact]
    public void UnchangedAutomaticAdministratorConsentIsSaved() => RunOnSta(() =>
    {
        using var rig = new SessionTestRig();
        rig.Settings.Update(s => s with { Launch = s.Launch with
        {
            TargetPath = @"C:\first.exe", TargetArguments = "--first",
            RunAsAdministrator = true, AutoLaunchOnConnect = true
        }});
        using var viewModel = new MainWindowViewModel(rig.Service, rig.Settings, (_, _) => Task.FromResult(true));
        viewModel.EnsureElevatedAutoLaunchConsentAsync(false).GetAwaiter().GetResult();
        var launch = rig.Settings.Current.Launch;
        Assert.True(ElevatedLaunchConsent.IsValid(launch.ElevatedAutoLaunchConsent, launch.TargetPath!, launch.TargetArguments));
    });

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
    public async Task DisconnectedFullscreenDoesNotForceTopmost()
    {
        var result = await BoundedProcessRunner.RunAsync("dotnet", $"\"{NativeSmokePath()}\" --presentation-lifecycle", TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, result.Output ?? "Presentation probe failed or exceeded its deadline.");
    }

    [Fact]
    public async Task LauncherShutdownTimesOutWithoutClaimingCleanupCompleted()
    {
        var result = await BoundedProcessRunner.RunAsync("dotnet", $"\"{NativeSmokePath()}\" --launcher-shutdown", TimeSpan.FromSeconds(15));
        Assert.True(result.ExitCode == 0, result.Output ?? "Shutdown probe failed or exceeded its deadline.");
    }

    [Fact]
    public async Task CloseConfirmationDoesNotLogOffAReplacementSession()
    {
        var result = await BoundedProcessRunner.RunAsync("dotnet", $"\"{NativeSmokePath()}\" --close-confirmation", TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, result.Output ?? "Close confirmation probe failed or exceeded its deadline.");
    }

    private static string NativeSmokePath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
            ?? throw new DirectoryNotFoundException("Missing test configuration directory.");
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "DesktopTwin.NativeSmoke", "bin", configuration, "net10.0-windows", "DesktopTwin.NativeSmoke.dll"));
        Assert.True(File.Exists(path), "Build the presentation probe with the test project.");
        return path;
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

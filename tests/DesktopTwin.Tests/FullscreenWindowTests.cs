using System.IO;

namespace DesktopTwin.Tests;

[Collection(WindowsDesktopTestGroup.Name)]
public sealed class FullscreenWindowTests
{
    [Fact]
    public Task FullscreenRoundTripsKeepPlacementAndUserDisplayPreferences() => RunProbeAsync("--fullscreen-window");

    [Fact]
    public Task SmallFullscreenRoundTripsKeepPlacementAndUserDisplayPreferences() => RunProbeAsync("--fullscreen-small-window");

    private static async Task RunProbeAsync(string option)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
            ?? throw new DirectoryNotFoundException("Missing test configuration directory.");
        var probe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "DesktopTwin.NativeSmoke", "bin", configuration, new DirectoryInfo(AppContext.BaseDirectory).Name, "DesktopTwin.NativeSmoke.dll"));
        Assert.True(File.Exists(probe), "Build the fullscreen probe with the test project.");
        var result = await BoundedProcessRunner.RunAsync("dotnet", $"\"{probe}\" {option}", TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, $"Fullscreen probe exit code {result.ExitCode}. {result.Output}");
    }
}

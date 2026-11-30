using System.Reflection;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class DiagnosticSnapshotTests
{
    [Fact]
    public async Task ExistingDiagnosticIssuesAvoidASecondScanAndExcludeInactiveItems()
    {
        var scanGate = typeof(ChildSessionEnvironmentCheck)
            .GetField("ScanGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() => { lock (scanGate) { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); } });
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            ChildSessionEnvironmentCheck.Issue[] issues =
            [
                new("active", "active-review-issue", "summary", "active-review-detail", ChildSessionEnvironmentCheck.Severity.Warning, false),
                new("inactive", "inactive-review-issue", "summary", "inactive-review-detail", ChildSessionEnvironmentCheck.Severity.Inactive, false)
            ];
            var result = await Task.Run(() => ChildSessionEnvironmentCheck.BuildDiagnosticSnapshot(issues))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("active-review-detail", result);
            Assert.DoesNotContain("inactive-review-detail", result);
        }
        finally
        {
            release.Set();
            await holder.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}

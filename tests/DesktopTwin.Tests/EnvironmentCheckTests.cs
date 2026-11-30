using System;
using System.IO;
using DesktopTwin.Interop;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class EnvironmentCheckTests
{
    [Fact]
    public void ServiceRepairProtectsActiveAndDisconnectedRemoteSessions()
    {
        Assert.True(EnvironmentFixer.HasActiveNonConsoleSession([new SessionInfo(7, "RDP-Tcp#1", 0)]));
        Assert.True(EnvironmentFixer.HasActiveNonConsoleSession([new SessionInfo(7, "RDP-Tcp#1", 4)]));
        Assert.False(EnvironmentFixer.HasActiveNonConsoleSession([
            new SessionInfo(0, "Services", 0), new SessionInfo(1, "Console", 4),
            new SessionInfo(2, "RDP-Tcp", 6)]));
    }

    [Fact]
    public void GenericUpdaterNameDoesNotIdentifyAnRdpTool()
    {
        Assert.False(ChildSessionEnvironmentCheck.ContainsKeyword(@"C:\Program Files\PhotoBackup\autoupdate.bat"));
        Assert.True(ChildSessionEnvironmentCheck.ContainsKeyword(@"C:\Tools\RDPWrap\autoupdate.bat"));
    }

    [Fact]
    public async Task SuspectedPersistenceRequiresManualReview()
    {
        var issues = new List<ChildSessionEnvironmentCheck.Issue>();
        ChildSessionEnvironmentCheck.CollectToolPersistenceIssue(issues,
            [new ChildSessionEnvironmentCheck.ToolPersistenceHit("task", @"\Example", "rdpwrap")], true);
        var persistence = Assert.Single(issues, issue => issue.Id == "rdp-tool-persistence");
        Assert.False(persistence.CanAutoFix);
        Assert.Contains("扫描不完整", persistence.Summary);
        Assert.Single(issues);
        var result = await EnvironmentFixer.FixAsync("rdp-tool-persistence", CancellationToken.None);
        Assert.False(result.Success);
    }

    [Fact]
    public void ReadingTermsrvSnapshotDoesNotStartSystemVerification()
    {
        ChildSessionEnvironmentCheck.InvalidateTermsrvCache();
        var snapshot = ChildSessionEnvironmentCheck.GetTermsrvState();
        Assert.False(snapshot.Verified);
        Assert.False(ChildSessionEnvironmentCheck.IsTermsrvVerifying);
        Assert.Equal(System.IO.File.Exists(NativePath), snapshot.Exists);
    }

    private static string NativePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "termsrv.dll");

    [Fact]
    public void 原生路径不算被劫持()
    {
        Assert.False(ChildSessionEnvironmentCheck.IsServiceDllHijacked(NativePath));
    }

    [Fact]
    public void 原生路径大小写不同不算被劫持()
    {
        var variant = NativePath.Replace("termsrv.dll", "Termsrv.DLL");
        Assert.False(ChildSessionEnvironmentCheck.IsServiceDllHijacked(variant));
    }

    [Fact]
    public void 环境变量形式不算被劫持()
    {
        Assert.False(ChildSessionEnvironmentCheck.IsServiceDllHijacked(@"%SystemRoot%\System32\termsrv.dll"));
    }

    [Theory]
    [InlineData(@"C:\Program Files\RDP Wrapper\rdpwrap.dll")]
    [InlineData(@"C:\Windows\System32\rdpwrap.dll")]
    [InlineData(@"C:\Windows\System32\superrdp.dll")]
    [InlineData(@"C:\Windows\System32\RDPWrappers.dll")]
    [InlineData(@"D:\tools\whatever.dll")]
    public void 任何非原生DLL都算被劫持(string serviceDll)
    {
        Assert.True(ChildSessionEnvironmentCheck.IsServiceDllHijacked(serviceDll));
    }

    [Fact]
    public void 空值表示读不到而不是被劫持()
    {
        Assert.False(ChildSessionEnvironmentCheck.IsServiceDllHijacked(null));
        Assert.False(ChildSessionEnvironmentCheck.IsServiceDllHijacked(string.Empty));
        Assert.False(ChildSessionEnvironmentCheck.IsServiceDllHijacked("   "));
    }

    [Fact]
    public void 原生DLL路径来自系统目录()
    {
        var path = ChildSessionEnvironmentCheck.GetNativeServiceDllPath();
        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Equal("termsrv.dll", Path.GetFileName(path), ignoreCase: true);
        Assert.StartsWith(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            path,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 收集结论时标识唯一且可枚举()
    {
        var issues = ChildSessionEnvironmentCheck.Collect();
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

        foreach (var issue in issues)
        {
            Assert.False(string.IsNullOrWhiteSpace(issue.Id));
            Assert.True(seen.Add(issue.Id), $"问题标识重复：{issue.Id}");
            Assert.False(string.IsNullOrWhiteSpace(issue.Title));
            Assert.False(string.IsNullOrWhiteSpace(issue.Detail));
        }
    }

    [Fact]
    public void DiagnosticScopeMatchesBetterGiBaseline()
    {
        var active = ChildSessionEnvironmentCheck.Collect();
        var all = ChildSessionEnvironmentCheck.CollectAll();

        foreach (var issue in active)
        {
            var match = Assert.Single(all, x => x.Id == issue.Id);
            Assert.Equal(issue.IssueSeverity, match.IssueSeverity);
            Assert.Equal(issue.Title, match.Title);
        }

        var ids = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var issue in all)
        {
            Assert.True(ids.Add(issue.Id), $"全量检查项里出现重复 id：{issue.Id}");
        }

        Assert.Equal(new[] {
            "child-session-api-missing", "hello-only", "rdp-disabled", "rdp-tool-persistence",
            "rdp-wrapper", "termservice-disabled", "termservice-dll-type", "termservice-key-broken",
            "termservice-stopped", "termsrv-dll-tampered"
        }, all.Select(issue => issue.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void 未触发的检查项不会给出修复按钮()
    {
        var all = ChildSessionEnvironmentCheck.CollectAll();
        foreach (var issue in all)
        {
            if (issue.IssueSeverity != ChildSessionEnvironmentCheck.Severity.Inactive)
            {
                continue;
            }

            Assert.False(issue.CanAutoFix);
            Assert.Contains("未触发", issue.Summary);
            Assert.NotEmpty(issue.Detail);
        }
    }

    [Fact]
    public void WindowsHelloIsReferenceOnly()
    {
        var all = ChildSessionEnvironmentCheck.CollectAll();
        var hello = Assert.Single(all, issue => issue.Id == "hello-only");
        Assert.Equal(ChildSessionEnvironmentCheck.Severity.Inactive, hello.IssueSeverity);
        Assert.False(hello.CanAutoFix);
        Assert.DoesNotContain(ChildSessionEnvironmentCheck.Collect(), issue => issue.Id == "hello-only");
    }

    [Theory]
    [InlineData("hello-only")]
    [InlineData("home-edition")]
    [InlineData("rdp-security-downgraded")]
    [InlineData("credential-rejected")]
    [InlineData("termsrv-dll-tampered")]
    public async Task RemovedDiagnosticsDoNotOfferSystemRepairs(string issueId)
    {
        var result = await EnvironmentFixer.FixAsync(issueId, CancellationToken.None);
        Assert.False(result.Success);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void DamagedOrMissingSystemFileOffersManualRepairOnly()
    {
        var states = new[]
        {
            new ChildSessionEnvironmentCheck.TermsrvFileState(true, false, true),
            new ChildSessionEnvironmentCheck.TermsrvFileState(false, false, false)
        };
        foreach (var state in states)
        {
            var issue = Assert.IsType<ChildSessionEnvironmentCheck.Issue>(ChildSessionEnvironmentCheck.CreateTermsrvIssue(state));
            Assert.False(issue.CanAutoFix);
            Assert.Contains("sfc /scannow", issue.Detail);
        }
        Assert.Null(ChildSessionEnvironmentCheck.CreateTermsrvIssue(new(true, true, true)));
        Assert.Null(ChildSessionEnvironmentCheck.CreateTermsrvIssue(new(true, false, false)));
    }

    [Fact]
    public void IncompletePersistenceScanWithNoHitsRemainsVisible()
    {
        var issues = new List<ChildSessionEnvironmentCheck.Issue>();
        ChildSessionEnvironmentCheck.CollectToolPersistenceIssue(issues, [], true);
        var issue = Assert.Single(issues);
        Assert.Equal("rdp-tool-persistence", issue.Id);
        Assert.Equal(ChildSessionEnvironmentCheck.Severity.Notice, issue.IssueSeverity);
        Assert.False(issue.CanAutoFix);
        Assert.NotEmpty(issue.Summary);
    }
}

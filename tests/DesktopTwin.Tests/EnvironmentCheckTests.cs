using System;
using System.IO;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class EnvironmentCheckTests
{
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
        Assert.Contains(issues, issue => issue.Id == "rdp-tool-persistence-incomplete");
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

    [Fact]
    public async Task ConnectionPreflightDoesNotWaitForDiagnosticScans()
    {
        var type = typeof(ChildSessionEnvironmentCheck);
        var scanGate = type.GetField("ScanGate", System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static)?.GetValue(null)
            ?? throw new MissingFieldException("ScanGate");
        var termsrvGate = type.GetField("TermsrvGate", System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static)?.GetValue(null)
            ?? throw new MissingFieldException("TermsrvGate");
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new Thread(() =>
        {
            lock (scanGate)
            lock (termsrvGate)
            {
                held.SetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        }) { IsBackground = true };
        holder.Start();

        try
        {
            await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var issues = await Task.Run(ChildSessionEnvironmentCheck.CollectForConnection)
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.DoesNotContain(issues, issue => issue.Id.StartsWith("rdp-tool-persistence",
                StringComparison.Ordinal) || issue.Id == "termsrv-dll-tampered");
        }
        finally { release.Set(); }
    }

    [Fact]
    public void ConnectionPreflightRetainsAllBlockingDiagnostics()
    {
        var quick = ChildSessionEnvironmentCheck.CollectForConnection();
        var full = ChildSessionEnvironmentCheck.Collect();
        foreach (var issue in full.Where(issue => issue.IsBlocking))
            Assert.Contains(quick, candidate => candidate.Id == issue.Id && candidate.IsBlocking);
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
    public void 家庭版属于提示而不是阻塞()
    {
        var issues = ChildSessionEnvironmentCheck.Collect();
        foreach (var issue in issues)
        {
            if (issue.Id == "home-edition")
            {
                Assert.Equal(ChildSessionEnvironmentCheck.Severity.Notice, issue.IssueSeverity);
                Assert.False(issue.IsBlocking);
                Assert.False(issue.CanAutoFix);
            }
        }
    }

    [Fact]
    public void 全部检查项包含每一个已知结论()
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

        Assert.Equal(14, all.Count);
        Assert.Contains(all, x => x.Id == "credential-rejected");
        Assert.Contains(all, x => x.Id == "rdp-tool-persistence-incomplete");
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
    public void 未触发项不参与阻塞判定()
    {
        var all = ChildSessionEnvironmentCheck.CollectAll();
        var inactive = new System.Collections.Generic.List<ChildSessionEnvironmentCheck.Issue>();
        foreach (var issue in all)
        {
            if (issue.IssueSeverity != ChildSessionEnvironmentCheck.Severity.Inactive)
            {
                continue;
            }

            Assert.False(issue.IsBlocking);
            inactive.Add(issue);
        }

        Assert.False(ChildSessionEnvironmentCheck.HasBlockingIssue(inactive));
    }
}

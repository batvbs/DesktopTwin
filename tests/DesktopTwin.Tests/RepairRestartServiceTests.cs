using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

/// <summary>
/// 重启/开机修复脚本的保护测试。
///
/// 脚本是独立进程执行的，主程序没法在单元测试里真的停服务或重启；
/// 至少要保证 PowerShell 能把它解析通过，别等用户点了「重启电脑」才发现语法错误。
/// </summary>
public sealed class RepairRestartServiceTests
{
    [Fact]
    public void 重启脚本能被PowerShell解析()
    {
        var script = ReadRepairScript();

        var path = Path.Combine(
            Path.GetTempPath(),
            "desktoptwin-repair-" + Guid.NewGuid().ToString("N") + ".ps1");

        try
        {
            // 与生产代码一致：带 BOM 的 UTF-8，Windows PowerShell 5.1 才能正确识别中文。
            File.WriteAllText(path, script, new System.Text.UTF8Encoding(true));

            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(
                "[void][scriptblock]::Create((Get-Content -Raw -Encoding UTF8 -LiteralPath '"
                + path.Replace("'", "''")
                + "'))");

            using var process = Process.Start(startInfo);
            Assert.NotNull(process);

            Assert.True(process!.WaitForExit(30_000), "PowerShell 解析超时。");
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(process.ExitCode == 0, stderr);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 重启脚本包含停服回滚和文件修复步骤()
    {
        var script = ReadRepairScript();

        Assert.Contains("Stop-Service -Name TermService -Force", script, StringComparison.Ordinal);
        Assert.Contains("Start-Service -Name TermService", script, StringComparison.Ordinal);
        Assert.Contains("reg.exe import", script, StringComparison.Ordinal);
        Assert.Contains("sfc.exe", script, StringComparison.Ordinal);
        Assert.Contains("Remove-PendingMarker", script, StringComparison.Ordinal);
        Assert.Contains("backup copy failed", script, StringComparison.Ordinal);
        Assert.Contains("$restoreFailures", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 只有真正触发的termsrv问题才安排文件修复()
    {
        var inactive = new ChildSessionEnvironmentCheck.Issue(
            "termsrv-dll-tampered",
            "title",
            "summary",
            "detail",
            ChildSessionEnvironmentCheck.Severity.Inactive,
            IsBlocking: true,
            CanAutoFix: true);
        var active = inactive with
        {
            IssueSeverity = ChildSessionEnvironmentCheck.Severity.Warning
        };

        Assert.False(RepairRestartService.RequiresTermsrvFileRepair([inactive]));
        Assert.True(RepairRestartService.RequiresTermsrvFileRepair([active]));
        Assert.False(RepairRestartService.RequiresTermsrvFileRepair([]));
    }

    private static string ReadRepairScript()
    {
        var field = typeof(RepairRestartService).GetField(
            "RepairScript",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(field);
        return Assert.IsType<string>(field!.GetValue(null));
    }
}

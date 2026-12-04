using System;
using System.IO;
using System.Text;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

/// <summary>
/// 终端脚本与输出读取的纯逻辑测试：不启动计划任务，也不触碰真实分身会话。
/// </summary>
public sealed class ChildSessionTerminalRunnerTests
{
    [Fact]
    public void 终端脚本用子shell执行并原子发布退出码()
    {
        var script = ChildSessionTerminalRunner.BuildScript(
            @"C:\work",
            @"C:\temp\command.cmd",
            @"C:\temp\output.txt",
            @"C:\temp\exit.txt");

        Assert.Contains("cmd.exe", script);
        Assert.Contains("/d /s /c", script);
        Assert.Contains(@"command.cmd", script);
        Assert.Contains(@"exit.txt.tmp", script);
        Assert.Contains("move /y", script);
        Assert.DoesNotContain(":desktoptwin_run", script);
    }

    [Fact]
    public void 终端脚本转义工作目录中的百分号并检查cd失败()
    {
        var script = ChildSessionTerminalRunner.BuildScript(
            @"C:\100%\work",
            @"C:\temp\command.cmd",
            @"C:\temp\output.txt",
            @"C:\temp\exit.txt");

        Assert.Contains(@"cd /d ""C:\100%%\work""", script);
        Assert.Contains("if errorlevel 1", script);
    }

    [Fact]
    public void 输出读取在字符上限处截断()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, new string('a', 250_000), Encoding.ASCII);

            var text = ChildSessionTerminalRunner.ReadOutput(path, out var truncated);

            Assert.True(truncated);
            Assert.Equal(200_000, text.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 输出读取不会因为文件过大而整体载入()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, new string('a', 2_000_000), Encoding.ASCII);

            var text = ChildSessionTerminalRunner.ReadOutput(path, out var truncated);

            Assert.True(truncated);
            Assert.Equal(200_000, text.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-number")]
    public void 无效退出码不会被当成成功(string content)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, content, Encoding.ASCII);

            Assert.Throws<InvalidOperationException>(
                () =>
                {
                    _ = ChildSessionTerminalRunner.ReadExitCode(path);
                });
        }
        finally
        {
            File.Delete(path);
        }
    }
}

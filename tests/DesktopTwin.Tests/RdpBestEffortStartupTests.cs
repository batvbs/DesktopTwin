using System;
using System.Runtime.InteropServices;
using DesktopTwin.Interop;
using DesktopTwin.Services;
using Xunit;

namespace DesktopTwin.Tests;

public sealed class RdpBestEffortStartupTests
{
    [Fact]
    public void 非关键RDP设置失败只记录并继续后续设置()
    {
        var continued = false;

        RdpActiveXHost.RunNonCriticalSetting(
            "连接中提示文字",
            () => throw new COMException("blocked"));
        RdpActiveXHost.RunNonCriticalSetting(
            "远程 Windows 键",
            () => throw new InvalidOperationException("blocked"));
        RdpActiveXHost.RunNonCriticalSetting("RDP 自适应缩放", () => continued = true);

        Assert.True(continued);
    }

    [Fact]
    public void 非关键RDP设置不吞掉致命异常()
    {
        Assert.Throws<OutOfMemoryException>(() =>
            RdpActiveXHost.RunNonCriticalSetting(
                "连接中提示文字",
                () => throw new OutOfMemoryException()));
        Assert.Throws<StackOverflowException>(() =>
            RdpActiveXHost.RunNonCriticalSetting(
                "连接中提示文字",
                () => throw new StackOverflowException()));
    }

    [Fact]
    public void 剪贴板隔离清理异常按尽力而为处理()
    {
        var ran = false;

        Assert.True(ChildSessionService.TryRunClipboardIsolationBestEffort(
            () => ran = true,
            out var successFailure));
        Assert.True(ran);
        Assert.Null(successFailure);

        Assert.False(ChildSessionService.TryRunClipboardIsolationBestEffort(
            () => throw new COMException("blocked"),
            out var failure));
        Assert.IsType<COMException>(failure);
    }

    [Fact]
    public void 剪贴板隔离清理不吞掉致命异常()
    {
        Assert.Throws<OutOfMemoryException>(() =>
            ChildSessionService.TryRunClipboardIsolationBestEffort(
                () => throw new OutOfMemoryException(),
                out _));
        Assert.Throws<StackOverflowException>(() =>
            ChildSessionService.TryRunClipboardIsolationBestEffort(
                () => throw new StackOverflowException(),
                out _));
    }
}

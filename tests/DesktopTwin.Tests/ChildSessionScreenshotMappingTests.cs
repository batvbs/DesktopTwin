using System.Drawing;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

/// <summary>
/// 截图区域从分身桌面坐标到 RDP 控件像素坐标的映射。
/// 1:1 和自适应缩放必须使用不同的换算方式。
/// </summary>
public sealed class ChildSessionScreenshotMappingTests
{
    [Fact]
    public void 自适应缩放按比例映射区域()
    {
        var ok = ChildSessionService.TryMapScreenshotRegion(
            smartSizing: true,
            desktopWidth: 1920,
            desktopHeight: 1080,
            hostWidth: 960,
            hostHeight: 540,
            left: 400,
            top: 200,
            width: 400,
            height: 200,
            out var region,
            out var viewportOnly,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.False(viewportOnly);
        Assert.Equal(new Rectangle(200, 100, 200, 100), region);
    }

    [Fact]
    public void 一比一模式不按比例缩放()
    {
        var ok = ChildSessionService.TryMapScreenshotRegion(
            smartSizing: false,
            desktopWidth: 1920,
            desktopHeight: 1080,
            hostWidth: 960,
            hostHeight: 540,
            left: 400,
            top: 200,
            width: 200,
            height: 100,
            out var region,
            out var viewportOnly,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.False(viewportOnly);
        Assert.Equal(new Rectangle(400, 200, 200, 100), region);
    }

    [Fact]
    public void 一比一全桌面在窗口较小时退化为可见视口()
    {
        var ok = ChildSessionService.TryMapScreenshotRegion(
            smartSizing: false,
            desktopWidth: 1920,
            desktopHeight: 1080,
            hostWidth: 960,
            hostHeight: 540,
            left: 0,
            top: 0,
            width: 1920,
            height: 1080,
            out var region,
            out var viewportOnly,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.True(viewportOnly);
        Assert.Equal(new Rectangle(0, 0, 960, 540), region);
    }

    [Fact]
    public void 一比一全桌面在控件略大于桌面时仍返回完整桌面()
    {
        var ok = ChildSessionService.TryMapScreenshotRegion(
            smartSizing: false,
            desktopWidth: 1600,
            desktopHeight: 900,
            hostWidth: 1601,
            hostHeight: 901,
            left: 0,
            top: 0,
            width: 1600,
            height: 900,
            out var region,
            out var viewportOnly,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.False(viewportOnly);
        Assert.Equal(new Rectangle(0, 0, 1600, 900), region);
    }

    [Fact]
    public void 一比一超出视口的区域被拒绝()
    {
        var ok = ChildSessionService.TryMapScreenshotRegion(
            smartSizing: false,
            desktopWidth: 1920,
            desktopHeight: 1080,
            hostWidth: 960,
            hostHeight: 540,
            left: 800,
            top: 400,
            width: 400,
            height: 200,
            out _,
            out _,
            out var error);

        Assert.False(ok);
        Assert.Contains("1:1", error);
    }
}

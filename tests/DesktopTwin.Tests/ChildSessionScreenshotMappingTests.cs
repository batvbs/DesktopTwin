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

    [Theory]
    [InlineData(1920, 1080, 2.25)]
    [InlineData(1600, 900, 1.5)]
    [InlineData(1366, 768, 208d / 96d)]
    public void 自适应原生截图目标在取整误差下于重试次数内收敛(
        int desktopWidth,
        int desktopHeight,
        double scale)
    {
        var desktop = new Size(desktopWidth, desktopHeight);
        var clientWidth = 1000d;
        var clientHeight = 800d;
        var aspectRatio = (double)desktopWidth / desktopHeight;
        var reached = false;

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var availableWidthDip = Math.Max(0, clientWidth / scale - 6);
            var availableHeightDip = Math.Max(0, clientHeight / scale - 3);
            var contentWidthDip = Math.Min(availableWidthDip, availableHeightDip * aspectRatio);
            var contentHeightDip = contentWidthDip / aspectRatio;
            var hostWidth = (int)Math.Floor(contentWidthDip * scale);
            var hostHeight = (int)Math.Floor(contentHeightDip * scale);
            var hostLeft = Math.Max(0, (int)Math.Floor((clientWidth - hostWidth) / 2));
            var hostTop = Math.Max(0, (int)Math.Floor((clientHeight - hostHeight) / 2));
            var hostRight = Math.Max(0, (int)Math.Ceiling(clientWidth - hostWidth - hostLeft));
            var hostBottom = Math.Max(0, (int)Math.Ceiling(clientHeight - hostHeight - hostTop));

            if (ChildSessionService.IsHostReadyForNativeCapture(
                    hostWidth,
                    hostHeight,
                    hostWidth,
                    hostHeight,
                    desktop))
            {
                reached = true;
                break;
            }

            var target = ChildSessionService.CalculateNativeCaptureClientSize(
                desktop,
                hostLeft,
                hostTop,
                hostRight,
                hostBottom,
                smartSizing: true);
            clientWidth = target.Width;
            clientHeight = target.Height;
        }

        Assert.True(reached, $"{desktopWidth}×{desktopHeight}@{scale:0.###} 未在 4 次内收敛");
    }

    [Fact]
    public void 原生截图客户区目标仅在自适应模式增加取整余量()
    {
        var desktop = new Size(1600, 900);
        var smart = ChildSessionService.CalculateNativeCaptureClientSize(
            desktop, 4, 2, 4, 2, smartSizing: true);
        var oneToOne = ChildSessionService.CalculateNativeCaptureClientSize(
            desktop, 4, 2, 4, 2, smartSizing: false);

        Assert.Equal(new Size(1609, 905), smart);
        Assert.Equal(new Size(1608, 904), oneToOne);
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

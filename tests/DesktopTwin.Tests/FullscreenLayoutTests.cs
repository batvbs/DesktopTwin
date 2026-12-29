using System.Windows;
using DesktopTwin.View;

namespace DesktopTwin.Tests;

public sealed class FullscreenLayoutTests
{
    [Theory]
    [InlineData(1280, 2620, 1276, 2616, 1.0, 1.0, 0d, 0d, -5d, -5d)]
    [InlineData(1920, 1200, 1920, 1200, 1.0, 1.0, 0d, 0d, -1d, -1d)]
    [InlineData(1280, 2620, 1276, 2616, 2.0, 2.0, 0d, 0d, -2.5d, -2.5d)]
    [InlineData(1280, 2620, 1280, 2616, 1.0, 1.0, 0d, 0d, -1d, -5d)]
    [InlineData(1280, 2620, 1284, 2624, 1.0, 1.0, 1.5d, 1.5d, 1.5d, 1.5d)]
    [InlineData(1280, 2620, 1284, 2616, 1.0, 1.0, 1.5d, 0d, 1.5d, -5d)]
    public void OneToOneMarginCentersOrCrops(
        int desktopWidth,
        int desktopHeight,
        int availableWidth,
        int availableHeight,
        double dpiX,
        double dpiY,
        double expectedLeft,
        double expectedTop,
        double expectedRight,
        double expectedBottom)
    {
        var margin = MainWindow.ComputeFullscreenOneToOneMargin(
            desktopWidth,
            desktopHeight,
            availableWidth,
            availableHeight,
            new DpiScale(dpiX, dpiY));

        Assert.Equal(expectedLeft, margin.Left);
        Assert.Equal(expectedTop, margin.Top);
        Assert.Equal(expectedRight, margin.Right);
        Assert.Equal(expectedBottom, margin.Bottom);
    }

    [Theory]
    [InlineData(0, 2620, 1276, 2616)]
    [InlineData(1280, 0, 1276, 2616)]
    [InlineData(1280, 2620, 0, 2616)]
    [InlineData(1280, 2620, 1276, 0)]
    public void OneToOneCropIgnoresInvalidSizes(
        int desktopWidth,
        int desktopHeight,
        int clientWidth,
        int clientHeight)
    {
        var margin = MainWindow.ComputeFullscreenOneToOneMargin(
            desktopWidth,
            desktopHeight,
            clientWidth,
            clientHeight,
            new DpiScale(1, 1));

        Assert.Equal(new Thickness(0), margin);
    }

    [Theory]
    [InlineData(1365, 768, 1.0, true, 1364, 768)]
    [InlineData(1365, 768, 1.0, false, 1364, 768)]
    [InlineData(1365, 768, 2.25, true, 1364, 768)]
    [InlineData(1365, 768, 2.25, false, 1364, 768)]
    [InlineData(1366, 768, 2.25, false, 1366, 768)]
    public void AutomaticFullscreenTargetUsesNormalizedEvenWidth(
        int monitorWidth,
        int monitorHeight,
        double dpiScale,
        bool usesMainDesktopAutomaticSize,
        int expectedWidth,
        int expectedHeight)
    {
        var target = MainWindow.ResolveFullscreenAutomaticTarget(
            usesMainDesktopAutomaticSize,
            monitorWidth,
            monitorHeight,
            new DpiScale(dpiScale, dpiScale),
            usesMainDesktopAutomaticSize
                ? new System.Drawing.Size(monitorWidth, monitorHeight)
                : null);

        Assert.Equal(expectedWidth, target.Width);
        Assert.Equal(expectedHeight, target.Height);
    }

    [Fact]
    public void OneToOneMarginKeepsControlAtLeastDesktopPixelsAcrossAllDpi()
    {
        for (var dpi = 96; dpi <= 480; dpi++)
        {
            var scale = dpi / 96d;
            foreach (var delta in new[] { -4, -1, 0, 1, 2, 7, 120 })
            {
                var desktopWidth = 1600;
                var desktopHeight = 900;
                var availableWidth = desktopWidth + delta;
                var availableHeight = desktopHeight + delta;
                var margin = MainWindow.ComputeFullscreenOneToOneMargin(
                    desktopWidth,
                    desktopHeight,
                    availableWidth,
                    availableHeight,
                    new DpiScale(scale, scale));
                var hostWidth = (int)Math.Floor(
                    (availableWidth / scale - margin.Left - margin.Right) * scale + 1e-6);
                var hostHeight = (int)Math.Floor(
                    (availableHeight / scale - margin.Top - margin.Bottom) * scale + 1e-6);

                Assert.True(hostWidth >= desktopWidth, $"dpi={dpi}, delta={delta}, width={hostWidth}");
                Assert.True(hostHeight >= desktopHeight, $"dpi={dpi}, delta={delta}, height={hostHeight}");
            }
        }
    }

    [Theory]
    [InlineData(1280, 1280, 1276, 1276)]
    [InlineData(1280, 1284, 1280, 1276)]
    [InlineData(1276, 1276, 1276, 1276)]
    [InlineData(1280, 1280, 1280, 1280)]
    [InlineData(100, 120, 120, 100)]
    [InlineData(0, 1280, 1276, 0)]
    public void EffectiveClientSubtractsHostChrome(
        int availablePixels,
        int hostPixels,
        int controlPixels,
        int expected)
    {
        Assert.Equal(
            expected,
            MainWindow.ComputeEffectiveFullscreenClientPixels(
                availablePixels,
                hostPixels,
                controlPixels));
    }
}

using System.Windows;
using DesktopTwin.View;

namespace DesktopTwin.Tests;

public sealed class FullscreenLayoutTests
{
    [Theory]
    [InlineData(1280, 2620, 1276, 2616, 1.0, 1.0, 0d, 0d, -4d, -4d)]
    [InlineData(1920, 1200, 1920, 1200, 1.0, 1.0, 0d, 0d, 0d, 0d)]
    [InlineData(1280, 2620, 1276, 2616, 2.0, 2.0, 0d, 0d, -2d, -2d)]
    [InlineData(1280, 2620, 1280, 2616, 1.0, 1.0, 0d, 0d, 0d, -4d)]
    [InlineData(1280, 2620, 1284, 2624, 1.0, 1.0, 2d, 2d, 2d, 2d)]
    [InlineData(1280, 2620, 1284, 2616, 1.0, 1.0, 2d, 0d, 2d, -4d)]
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

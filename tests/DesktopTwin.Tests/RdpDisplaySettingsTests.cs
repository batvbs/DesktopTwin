using DesktopTwin.Interop;

namespace DesktopTwin.Tests;

public sealed class RdpDisplaySettingsTests
{
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(1680, 1050)]
    public void FixedModeRequestsExactPhysicalPixelsAtOneHundredPercent(int width, int height)
    {
        var settings = RdpDisplaySettings.FromFixedSize(width, height);

        Assert.Equal(new System.Drawing.Size(width, height), settings.DesktopSize);
        Assert.Equal(100u, settings.ScaleFactor);
    }

    [Theory]
    [InlineData(954, 1005, 1, 954, 1005, 100)]
    // 954 × 1.5 = 1431；RDP 显示器布局要求宽度为偶数，向下取到 1430。
    [InlineData(954, 650, 1.5, 1430, 975, 150)]
    // 四舍五入会得到 1322×702，向下取整后必须停在 1320×701。
    [InlineData(1321.6, 701.7, 1, 1320, 701, 100)]
    [InlineData(1000.9, 800.9, 1.5, 1500, 1201, 150)]
    [InlineData(2559, 1439, 1, 2558, 1439, 100)]
    [InlineData(1321, 700, 1, 1320, 700, 100)]
    [InlineData(750, 450, 2, 1500, 900, 200)]
    [InlineData(200, 100, 1, 640, 480, 100)]
    [InlineData(10000, 10000, 2, 7680, 4320, 200)]
    public void RemoteResolutionUsesTheAvailablePhysicalPixelsAndLocalDpi(double width, double height,
        double dpi, int expectedWidth, int expectedHeight, uint expectedScale)
    {
        var settings = RdpDisplaySettings.FromViewport(width, height, dpi);
        Assert.Equal(expectedWidth, settings.DesktopSize.Width);
        Assert.Equal(expectedHeight, settings.DesktopSize.Height);
        Assert.Equal(expectedScale, settings.ScaleFactor);
        Assert.InRange(settings.PhysicalWidth, 10u, 10000u);
        Assert.InRange(settings.PhysicalHeight, 10u, 10000u);
    }

    [Theory]
    [InlineData(1321, 701, 1, 1320, 701, 100)]
    [InlineData(1322, 702, 1, 1322, 702, 100)]
    [InlineData(2559, 1439, 1.5, 2558, 1439, 150)]
    [InlineData(2560, 1440, 1, 2560, 1440, 100)]
    [InlineData(100, 100, 1, 640, 480, 100)]
    [InlineData(10000, 10000, 2, 7680, 4320, 200)]
    public void ClientPixelsAreFlooredToEvenWidthAndNeverExceedTheControl(
        int width, int height, double dpi, int expectedWidth, int expectedHeight, uint expectedScale)
    {
        var settings = RdpDisplaySettings.FromClientPixels(width, height, dpi);

        Assert.Equal(expectedWidth, settings.DesktopSize.Width);
        Assert.Equal(expectedHeight, settings.DesktopSize.Height);
        Assert.Equal(expectedScale, settings.ScaleFactor);
        Assert.Equal(0, settings.DesktopSize.Width & 1);
    }

    [Theory]
    [InlineData(1321, 701)]
    [InlineData(2559, 1439)]
    [InlineData(1921, 1081)]
    public void ClientPixelSizeNeverExceedsTheControl(int width, int height)
    {
        var settings = RdpDisplaySettings.FromClientPixels(width, height, 1);

        Assert.True(settings.DesktopSize.Width <= width);
        Assert.True(settings.DesktopSize.Height <= height);
    }
}

using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DesktopTwin.View;

namespace DesktopTwin.Tests;

public sealed class DesktopViewportTests
{
    [Theory]
    [InlineData(960, 1000, 16, 9, 960, 540, 0, 230)]
    [InlineData(2560, 1080, 16, 9, 1920, 1080, 320, 0)]
    [InlineData(960, 1000, 16, 10, 960, 600, 0, 200)]
    [InlineData(640, 960, 4, 3, 640, 480, 0, 240)]
    [InlineData(960, 1000, 9, 16, 562.5, 1000, 198.75, 0)]
    [InlineData(1920, 1080, 16, 9, 1920, 1080, 0, 0)]
    [InlineData(0, 1000, 16, 9, 0, 0, 0, 500)]
    [InlineData(960, 0, 16, 9, 0, 0, 480, 0)]
    public void DesktopFitsWithoutStretchingOrCropping(
        double width,
        double height,
        double ratioWidth,
        double ratioHeight,
        double expectedWidth,
        double expectedHeight,
        double expectedX,
        double expectedY) => RunOnSta(() =>
    {
        var child = new Border();
        var viewport = new DesktopViewport
        {
            Child = child,
            AspectRatio = ratioWidth / ratioHeight
        };
        var size = new Size(width, height);
        viewport.Measure(size);
        viewport.Arrange(new Rect(size));

        AssertClose(expectedWidth, child.ActualWidth);
        AssertClose(expectedHeight, child.ActualHeight);
        var origin = child.TranslatePoint(new Point(), viewport);
        AssertClose(expectedX, origin.X);
        AssertClose(expectedY, origin.Y);
        Assert.Equal(size, viewport.RenderSize);
    });

    [Fact]
    public void KeepAspectRatioDisabledFillsAvailableArea() => RunOnSta(() =>
    {
        var child = new Border();
        var viewport = new DesktopViewport
        {
            Child = child,
            KeepAspectRatio = false
        };
        var size = new Size(960, 1000);
        viewport.Measure(size);
        viewport.Arrange(new Rect(size));

        AssertClose(960, child.ActualWidth);
        AssertClose(1000, child.ActualHeight);
    });

    private static void AssertClose(double expected, double actual) =>
        Assert.InRange(Math.Abs(expected - actual), 0, 0.01);

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "WPF layout test did not complete.");
        failure?.Throw();
    }
}

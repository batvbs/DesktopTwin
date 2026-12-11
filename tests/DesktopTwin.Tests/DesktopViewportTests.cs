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

    [Theory]
    [InlineData(2560, 1080, 1280, 0, 1280, 720, 640, 180)]
    [InlineData(2560, 1080, 0, 720, 1280, 720, 640, 180)]
    [InlineData(1000, 1000, 800, 0, 800, 450, 100, 275)]
    public void ContentLimitsAreAppliedBeforeAspectFitting(
        double width,
        double height,
        double maxWidth,
        double maxHeight,
        double expectedWidth,
        double expectedHeight,
        double expectedX,
        double expectedY) => RunOnSta(() =>
    {
        var child = new Border();
        var viewport = new DesktopViewport
        {
            Child = child,
            AspectRatio = 16d / 9d,
            MaxContentWidth = maxWidth > 0 ? maxWidth : double.PositiveInfinity,
            MaxContentHeight = maxHeight > 0 ? maxHeight : double.PositiveInfinity
        };
        var size = new Size(width, height);
        viewport.Measure(size);
        viewport.Arrange(new Rect(size));

        AssertClose(expectedWidth, child.ActualWidth);
        AssertClose(expectedHeight, child.ActualHeight);
        var origin = child.TranslatePoint(new Point(), viewport);
        AssertClose(expectedX, origin.X);
        AssertClose(expectedY, origin.Y);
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

    [Fact]
    public void NegativeMarginExpandsChildBeyondViewport() => RunOnSta(() =>
    {
        var child = new Border
        {
            Margin = new Thickness(0, 0, -4, -4)
        };
        var viewport = new DesktopViewport
        {
            Child = child,
            KeepAspectRatio = false
        };
        var size = new Size(100, 100);
        viewport.Measure(size);
        viewport.Arrange(new Rect(size));

        AssertClose(104, child.ActualWidth);
        AssertClose(104, child.ActualHeight);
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

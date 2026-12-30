using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using DesktopTwin.View;

namespace DesktopTwin.Tests;

public sealed class WindowViewportContentFitTests
{
    [Fact]
    public void ExactFitAt225PercentGetsOnePixelRoundingSlack()
    {
        var fit = WindowViewportContentFit.Calculate(
            desktopWidthPx: 1600,
            desktopHeightPx: 900,
            viewportWidthDip: 1600d / 2.25,
            viewportHeightDip: 900d / 2.25,
            dpiScaleX: 2.25,
            dpiScaleY: 2.25,
            horizontalScrollBarHeightPx: 38,
            verticalScrollBarWidthPx: 38);

        Assert.False(fit.HorizontalOverflow);
        Assert.False(fit.VerticalOverflow);
        Assert.True((int)(fit.WidthDip * 2.25) >= 1600);
        Assert.True((int)(fit.HeightDip * 2.25) >= 900);
    }

    [Fact]
    public void OnePixelShortfallIsTreatedAsRounding()
    {
        var fit = WindowViewportContentFit.Calculate(
            desktopWidthPx: 1600,
            desktopHeightPx: 900,
            viewportWidthDip: 1599d / 2.25,
            viewportHeightDip: 899d / 2.25,
            dpiScaleX: 2.25,
            dpiScaleY: 2.25,
            horizontalScrollBarHeightPx: 38,
            verticalScrollBarWidthPx: 38);

        Assert.False(fit.HorizontalOverflow);
        Assert.False(fit.VerticalOverflow);
    }

    [Fact]
    public void WidthOverflowOnlyReservesBottomBarHeightInPixels()
    {
        var fit = WindowViewportContentFit.Calculate(
            desktopWidthPx: 1600,
            desktopHeightPx: 900,
            viewportWidthDip: 1000d / 2.25,
            viewportHeightDip: 1500d / 2.25,
            dpiScaleX: 2.25,
            dpiScaleY: 2.25,
            horizontalScrollBarHeightPx: 38,
            verticalScrollBarWidthPx: 38);

        Assert.True(fit.HorizontalOverflow);
        Assert.False(fit.VerticalOverflow);
        Assert.Equal(1000d / 2.25, fit.WidthDip, 6);
        Assert.True((int)(fit.HeightDip * 2.25) >= 900 + 38);
    }

    [Fact]
    public void HeightOverflowOnlyReservesRightBarWidthInPixels()
    {
        var fit = WindowViewportContentFit.Calculate(
            desktopWidthPx: 1600,
            desktopHeightPx: 900,
            viewportWidthDip: 1700d / 2.25,
            viewportHeightDip: 500d / 2.25,
            dpiScaleX: 2.25,
            dpiScaleY: 2.25,
            horizontalScrollBarHeightPx: 38,
            verticalScrollBarWidthPx: 38);

        Assert.False(fit.HorizontalOverflow);
        Assert.True(fit.VerticalOverflow);
        Assert.Equal(500d / 2.25, fit.HeightDip, 6);
        Assert.True((int)(fit.WidthDip * 2.25) >= 1600 + 38);
    }

    [Fact]
    public void BothDirectionsOverflowUsesViewportSizeWithoutExtraReservation()
    {
        var fit = WindowViewportContentFit.Calculate(
            desktopWidthPx: 1600,
            desktopHeightPx: 900,
            viewportWidthDip: 1000d / 2.25,
            viewportHeightDip: 500d / 2.25,
            dpiScaleX: 2.25,
            dpiScaleY: 2.25,
            horizontalScrollBarHeightPx: 38,
            verticalScrollBarWidthPx: 38);

        Assert.True(fit.HorizontalOverflow);
        Assert.True(fit.VerticalOverflow);
        Assert.Equal(1000d / 2.25, fit.WidthDip, 6);
        Assert.Equal(500d / 2.25, fit.HeightDip, 6);
    }

    [Fact]
    public void EveryDpiAndLegalEvenWidthFitsWithoutHorizontalScrollBar()
    {
        for (var dpi = 96; dpi <= 480; dpi++)
        {
            var scale = dpi / 96d;
            var scrollBar = (int)Math.Ceiling(17d * dpi / 96d);
            for (var width = 640; width <= 7680; width += 2)
            {
                var fit = WindowViewportContentFit.Calculate(
                    desktopWidthPx: width,
                    desktopHeightPx: 900,
                    viewportWidthDip: width / scale,
                    viewportHeightDip: 900 / scale,
                    dpiScaleX: scale,
                    dpiScaleY: scale,
                    horizontalScrollBarHeightPx: scrollBar,
                    verticalScrollBarWidthPx: scrollBar);

                Assert.False(fit.HorizontalOverflow, $"dpi={dpi}, width={width}");
                Assert.False(fit.VerticalOverflow, $"dpi={dpi}, width={width}");
                Assert.True((int)(fit.WidthDip * scale) >= width, $"dpi={dpi}, width={width}");
                Assert.True((int)(fit.HeightDip * scale) >= 900, $"dpi={dpi}, width={width}");
            }
        }
    }

    [Fact]
    public void EveryDpiAndLegalHeightFitsWithoutVerticalScrollBar()
    {
        for (var dpi = 96; dpi <= 480; dpi++)
        {
            var scale = dpi / 96d;
            var scrollBar = (int)Math.Ceiling(17d * dpi / 96d);
            for (var height = 480; height <= 4320; height++)
            {
                var fit = WindowViewportContentFit.Calculate(
                    desktopWidthPx: 1600,
                    desktopHeightPx: height,
                    viewportWidthDip: 1600 / scale,
                    viewportHeightDip: height / scale,
                    dpiScaleX: scale,
                    dpiScaleY: scale,
                    horizontalScrollBarHeightPx: scrollBar,
                    verticalScrollBarWidthPx: scrollBar);

                Assert.False(fit.HorizontalOverflow, $"dpi={dpi}, height={height}");
                Assert.False(fit.VerticalOverflow, $"dpi={dpi}, height={height}");
                Assert.True((int)(fit.WidthDip * scale) >= 1600, $"dpi={dpi}, height={height}");
                Assert.True((int)(fit.HeightDip * scale) >= height, $"dpi={dpi}, height={height}");
            }
        }
    }

    [Fact]
    public void EveryDpiReservesActualScrollBarPixelsOnSingleAxisOverflow()
    {
        int[] heights = [480, 720, 900, 1080, 1440, 2160, 4320];
        for (var dpi = 96; dpi <= 480; dpi++)
        {
            var scale = dpi / 96d;
            var scrollBar = (int)Math.Ceiling(17d * dpi / 96d);
            foreach (var height in heights)
            {
                // 宽度少 10px：只溢出宽度，高度留足空间。
                var fitHorizontal = WindowViewportContentFit.Calculate(
                    desktopWidthPx: 1600,
                    desktopHeightPx: height,
                    viewportWidthDip: 1590 / scale,
                    viewportHeightDip: (height + scrollBar + 20) / scale,
                    dpiScaleX: scale,
                    dpiScaleY: scale,
                    horizontalScrollBarHeightPx: scrollBar,
                    verticalScrollBarWidthPx: scrollBar);
                Assert.True(fitHorizontal.HorizontalOverflow);
                Assert.False(fitHorizontal.VerticalOverflow);
                Assert.True((int)(fitHorizontal.HeightDip * scale) >= height + scrollBar,
                    $"dpi={dpi}, height={height}");

                // 高度少 10px：只溢出高度，宽度留足空间。
                var fitVertical = WindowViewportContentFit.Calculate(
                    desktopWidthPx: 1600,
                    desktopHeightPx: height,
                    viewportWidthDip: (1600 + scrollBar + 20) / scale,
                    viewportHeightDip: (height - 10) / scale,
                    dpiScaleX: scale,
                    dpiScaleY: scale,
                    horizontalScrollBarHeightPx: scrollBar,
                    verticalScrollBarWidthPx: scrollBar);
                Assert.False(fitVertical.HorizontalOverflow);
                Assert.True(fitVertical.VerticalOverflow);
                Assert.True((int)(fitVertical.WidthDip * scale) >= 1600 + scrollBar,
                    $"dpi={dpi}, height={height}");
            }
        }
    }

    [Fact]
    public void SingleAxisReservationNeverPushesContentBeyondViewport()
    {
        var fit = WindowViewportContentFit.Calculate(
            desktopWidthPx: 1600,
            desktopHeightPx: 900,
            viewportWidthDip: 1000,
            viewportHeightDip: 900,
            dpiScaleX: 1,
            dpiScaleY: 1,
            horizontalScrollBarHeightPx: 17,
            verticalScrollBarWidthPx: 17);

        Assert.True(fit.HorizontalOverflow);
        Assert.False(fit.VerticalOverflow);
        Assert.True(fit.HeightDip <= 900);
        Assert.Equal(900, fit.HeightDip, 3);

        var vertical = WindowViewportContentFit.Calculate(
            desktopWidthPx: 1600,
            desktopHeightPx: 900,
            viewportWidthDip: 1600,
            viewportHeightDip: 500,
            dpiScaleX: 1,
            dpiScaleY: 1,
            horizontalScrollBarHeightPx: 17,
            verticalScrollBarWidthPx: 17);

        Assert.False(vertical.HorizontalOverflow);
        Assert.True(vertical.VerticalOverflow);
        Assert.True(vertical.WidthDip <= 1600);
        Assert.Equal(1600, vertical.WidthDip, 3);
    }

    [Fact]
    public void WindowDesktopViewportUsesExactContentSizeWithRoundingSlack() => RunOnSta(() =>
    {
        var child = new System.Windows.Controls.Border();
        var viewport = new DesktopViewport
        {
            Child = child,
            KeepAspectRatio = false,
            MaxContentWidth = 711.55,
            MaxContentHeight = 400.45
        };
        var size = new Size(711.1, 400.0);

        viewport.Measure(size);
        viewport.Arrange(new Rect(size));

        Assert.Equal(711.55, child.ActualWidth, 3);
        Assert.Equal(400.45, child.ActualHeight, 3);
    });

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "WPF layout test did not complete.");
        failure?.Throw();
    }
}

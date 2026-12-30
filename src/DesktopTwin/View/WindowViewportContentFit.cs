using System;

namespace DesktopTwin.View;

/// <summary>
/// 窗口模式 1:1 显示时，给 DesktopViewport 的内容尺寸上限（DIP）。
/// </summary>
internal readonly record struct WindowViewportContentFitResult(
    double WidthDip,
    double HeightDip,
    bool HorizontalOverflow,
    bool VerticalOverflow);

/// <summary>
/// 窗口模式 1:1 的内容尺寸计算。
///
/// 只解决两件事：
/// 1. WindowsFormsHost 把 DIP 乘 DPI 时向下取整，225% 下会少 1px，
///    所以完整放下时按远端桌面物理像素多留 1px 取整余量；
/// 2. 只有一个方向装不下时，原生 ActiveX 会显示对应方向的滚动条，
///    该滚动条会占用另一方向的空间，所以给另一方向预留这条滚动条的物理像素，
///    避免把第二条滚动条也挤出来。预留值按当前 DPI 的真实系统滚动条厚度计算。
/// </summary>
internal static class WindowViewportContentFit
{
    /// <summary>
    /// 1px 以内的差异视为布局取整误差，不触发滚动条。
    /// </summary>
    internal const int RoundingTolerancePixels = 1;

    internal static WindowViewportContentFitResult Calculate(
        int desktopWidthPx,
        int desktopHeightPx,
        double viewportWidthDip,
        double viewportHeightDip,
        double dpiScaleX,
        double dpiScaleY,
        int horizontalScrollBarHeightPx,
        int verticalScrollBarWidthPx)
    {
        if (!double.IsFinite(dpiScaleX) || dpiScaleX <= 0)
        {
            dpiScaleX = 1;
        }

        if (!double.IsFinite(dpiScaleY) || dpiScaleY <= 0)
        {
            dpiScaleY = 1;
        }

        if (desktopWidthPx <= 0 || desktopHeightPx <= 0)
        {
            return default;
        }

        if (!double.IsFinite(viewportWidthDip) || viewportWidthDip <= 0
            || !double.IsFinite(viewportHeightDip) || viewportHeightDip <= 0)
        {
            return new WindowViewportContentFitResult(
                (desktopWidthPx + 1d) / dpiScaleX,
                (desktopHeightPx + 1d) / dpiScaleY,
                false,
                false);
        }

        var viewportWidthPx = (int)Math.Round(
            viewportWidthDip * dpiScaleX,
            MidpointRounding.AwayFromZero);
        var viewportHeightPx = (int)Math.Round(
            viewportHeightDip * dpiScaleY,
            MidpointRounding.AwayFromZero);
        var horizontalOverflow = desktopWidthPx > viewportWidthPx + RoundingTolerancePixels;
        var verticalOverflow = desktopHeightPx > viewportHeightPx + RoundingTolerancePixels;

        var widthDip = horizontalOverflow
            ? viewportWidthDip
            : (desktopWidthPx + 1d) / dpiScaleX;
        double heightDip;
        if (verticalOverflow)
        {
            heightDip = viewportHeightDip;
        }
        else if (horizontalOverflow)
        {
            // 只有预留滚动条的空间确实放得下时才扩大内容高度；放不下就按视口
            // 实际高度布局，让第二条滚动条出现，而不是把控件顶到视口外面。
            var reservedHeightDip = (desktopHeightPx + 1d + horizontalScrollBarHeightPx) / dpiScaleY;
            heightDip = Math.Min(reservedHeightDip, viewportHeightDip);
        }
        else
        {
            heightDip = (desktopHeightPx + 1d) / dpiScaleY;
        }

        if (verticalOverflow && !horizontalOverflow)
        {
            var reservedWidthDip = (desktopWidthPx + 1d + verticalScrollBarWidthPx) / dpiScaleX;
            widthDip = Math.Min(reservedWidthDip, viewportWidthDip);
        }

        return new WindowViewportContentFitResult(
            widthDip,
            heightDip,
            horizontalOverflow,
            verticalOverflow);
    }
}

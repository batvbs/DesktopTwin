using System;
using System.Drawing;
using DesktopTwin.Models;

namespace DesktopTwin.Interop;

internal readonly record struct RdpDisplaySettings(Size DesktopSize, uint ScaleFactor)
{
    /// <summary>
    /// 固定分辨率：用户设置的宽高就是远端桌面的物理像素，不能再乘本机 DPI。
    /// 始终按 100% 提交，否则控件会用缩放后的尺寸覆盖固定值。
    /// </summary>
    internal static RdpDisplaySettings FromFixedSize(int width, int height) =>
        FromPixels(width, height, 1);

    internal static RdpDisplaySettings FromViewport(double width, double height, double dpiScale)
    {
        if (!double.IsFinite(dpiScale) || dpiScale <= 0) dpiScale = 1;
        return FromPixels(
            Pixels(Math.Max(0, width) * dpiScale),
            Pixels(Math.Max(0, height) * dpiScale),
            dpiScale);
    }

    /// <summary>
    /// 直接用 RDP 控件的客户区像素计算远端桌面尺寸。
    /// 像素尺寸只能向下取整，绝不能比控件客户区大 1px，否则 1:1 显示会出滚动条。
    /// </summary>
    internal static RdpDisplaySettings FromClientPixels(int pixelWidth, int pixelHeight, double dpiScale)
    {
        if (!double.IsFinite(dpiScale) || dpiScale <= 0) dpiScale = 1;
        return FromPixels(pixelWidth, pixelHeight, dpiScale);
    }

    private static RdpDisplaySettings FromPixels(int pixelWidth, int pixelHeight, double dpiScale)
    {
        var width = EvenWithinBounds(
            Math.Clamp(pixelWidth, SessionSettings.MinDesktopWidth, SessionSettings.MaxDesktopWidth),
            SessionSettings.MinDesktopWidth,
            SessionSettings.MaxDesktopWidth);
        var height = Math.Clamp(pixelHeight,
            SessionSettings.MinDesktopHeight, SessionSettings.MaxDesktopHeight);
        return new(new Size(width, height), (uint)Math.Clamp(Math.Round(dpiScale * 100), 100, 500));
    }

    private static int Pixels(double value) =>
        (int)Math.Clamp(Math.Floor(double.IsFinite(value) ? value : 0), 0, int.MaxValue);

    // MS-RDPEDISP 的 DISPLAYCONTROL_MONITOR_LAYOUT.Width 必须是偶数。
    // 先向下取偶；只有下限本身是奇数且已经贴住下限时才向上取偶。
    private static int EvenWithinBounds(int value, int min, int max)
        => (value & 1) == 0
            ? value
            : Math.Min(value - 1 >= min ? value - 1 : value + 1, max);

    internal uint PhysicalWidth => (uint)Math.Max(10, Math.Round(DesktopSize.Width * 25.4 / (96 * ScaleFactor / 100d)));
    internal uint PhysicalHeight => (uint)Math.Max(10, Math.Round(DesktopSize.Height * 25.4 / (96 * ScaleFactor / 100d)));
}

using System;
using System.Windows;
using System.Windows.Controls;

namespace DesktopTwin.View;

/// <summary>
/// 把子元素按固定宽高比居中放进可用区域，多余部分留黑边。
///
/// 与「把窗口本身锁成 16:9」不同，窗口可以自由拖动/最大化，画面始终不变形。
/// </summary>
public sealed class DesktopViewport : Decorator
{
    public static readonly DependencyProperty AspectRatioProperty = DependencyProperty.Register(
        nameof(AspectRatio), typeof(double), typeof(DesktopViewport),
        new FrameworkPropertyMetadata(16d / 9d,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange),
        value => value is double ratio && double.IsFinite(ratio) && ratio > 0);

    public double AspectRatio
    {
        get => (double)GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        Child?.Measure(FitSize(constraint));
        return Child?.DesiredSize ?? new Size();
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var contentSize = FitSize(arrangeSize);
        Child?.Arrange(new Rect(
            new Point((arrangeSize.Width - contentSize.Width) / 2,
                (arrangeSize.Height - contentSize.Height) / 2), contentSize));
        return arrangeSize;
    }

    private Size FitSize(Size available)
    {
        if (double.IsPositiveInfinity(available.Width))
        {
            return double.IsPositiveInfinity(available.Height)
                ? available
                : new Size(available.Height * AspectRatio, available.Height);
        }

        var width = Math.Min(available.Width, available.Height * AspectRatio);
        return new Size(width, width / AspectRatio);
    }
}

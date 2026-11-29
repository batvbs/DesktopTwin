using System;
using System.Windows;
using System.Windows.Controls;

namespace DesktopTwin.View;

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

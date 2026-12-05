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

    /// <summary>
    /// 是否按 <see cref="AspectRatio"/> 居中留黑边。关闭时子元素直接铺满可用区域。
    /// 全屏下由既有的 1:1/letterbox margin 逻辑接管，会临时关闭它。
    /// </summary>
    public static readonly DependencyProperty KeepAspectRatioProperty = DependencyProperty.Register(
        nameof(KeepAspectRatio), typeof(bool), typeof(DesktopViewport),
        new FrameworkPropertyMetadata(true,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public double AspectRatio
    {
        get => (double)GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
    }

    public bool KeepAspectRatio
    {
        get => (bool)GetValue(KeepAspectRatioProperty);
        set => SetValue(KeepAspectRatioProperty, value);
    }

    /// <summary>
    /// 内容最大宽度（DIP）。用于 1:1 显示时把 RDP 控件限制在桌面原生尺寸，
    /// 避免控件比桌面大而露出 ActiveX 的灰色空白区。
    /// </summary>
    public static readonly DependencyProperty MaxContentWidthProperty = DependencyProperty.Register(
        nameof(MaxContentWidth), typeof(double), typeof(DesktopViewport),
        new FrameworkPropertyMetadata(double.PositiveInfinity,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty MaxContentHeightProperty = DependencyProperty.Register(
        nameof(MaxContentHeight), typeof(double), typeof(DesktopViewport),
        new FrameworkPropertyMetadata(double.PositiveInfinity,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public double MaxContentWidth
    {
        get => (double)GetValue(MaxContentWidthProperty);
        set => SetValue(MaxContentWidthProperty, value);
    }

    public double MaxContentHeight
    {
        get => (double)GetValue(MaxContentHeightProperty);
        set => SetValue(MaxContentHeightProperty, value);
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
        Size fitted;
        if (!KeepAspectRatio)
        {
            fitted = available;
        }
        else if (double.IsPositiveInfinity(available.Width))
        {
            fitted = double.IsPositiveInfinity(available.Height)
                ? available
                : new Size(available.Height * AspectRatio, available.Height);
        }
        else
        {
            var width = Math.Min(available.Width, available.Height * AspectRatio);
            fitted = new Size(width, width / AspectRatio);
        }

        // 1:1 显示时限制在桌面原生尺寸；窗口更大就居中留黑边，
        // 不再把控件放大到露出 ActiveX 灰色空白区。
        if (double.IsFinite(MaxContentWidth) && MaxContentWidth > 0)
        {
            fitted.Width = Math.Min(fitted.Width, MaxContentWidth);
        }

        if (double.IsFinite(MaxContentHeight) && MaxContentHeight > 0)
        {
            fitted.Height = Math.Min(fitted.Height, MaxContentHeight);
        }

        return fitted;
    }
}

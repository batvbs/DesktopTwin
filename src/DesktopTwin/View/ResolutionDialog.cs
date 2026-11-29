using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopTwin.Models;
using Wpf.Ui.Controls;

using TextBlock = System.Windows.Controls.TextBlock;
using DesktopTwin.Localization;

namespace DesktopTwin.View;

internal static class ResolutionDialog
{
    internal static Task<(int Width, int Height)?> ShowAsync(int width, int height)
    {
        var completion = new TaskCompletionSource<(int Width, int Height)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var widthBox = CreateSizeBox(width);
        var heightBox = CreateSizeBox(height);
        var errorText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B)),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var dialog = Dialogs.CreateWindow(Locale.Get("Resolution.Title"), 400);

        var applyButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Common.Apply"),
            Appearance = ControlAppearance.Primary,
            MinWidth = 80,
            IsDefault = true
        };

        var cancelButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Common.Cancel"),
            MinWidth = 80,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var sizePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0)
        };
        sizePanel.Children.Add(widthBox);
        sizePanel.Children.Add(new TextBlock
        {
            Text = "×",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 10, 0)
        });
        sizePanel.Children.Add(heightBox);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        buttonPanel.Children.Add(cancelButton);
        buttonPanel.Children.Add(applyButton);

        var panel = new StackPanel { Margin = new Thickness(24, 16, 24, 20) };
        panel.Children.Add(new TextBlock
        {
            Text = Locale.Get("Resolution.Intro"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(sizePanel);
        panel.Children.Add(new TextBlock
        {
            Text = Locale.Format(
                "Resolution.Range",
                SessionSettings.MinDesktopWidth,
                SessionSettings.MinDesktopHeight,
                SessionSettings.MaxDesktopWidth,
                SessionSettings.MaxDesktopHeight),
            Opacity = 0.7,
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 0)
        });
        panel.Children.Add(errorText);
        panel.Children.Add(buttonPanel);

        dialog.Content = panel;

        applyButton.Click += (_, _) =>
        {
            if (!TryParseSize(widthBox.Text, out var newWidth)
                || !TryParseSize(heightBox.Text, out var newHeight))
            {
                errorText.Text = Locale.Get("Resolution.Error.NotInteger");
                errorText.Visibility = Visibility.Visible;
                return;
            }

            if (!SessionSettings.IsValidDesktopSize(newWidth, newHeight))
            {
                errorText.Text = Locale.Format(
                    "Resolution.Error.OutOfRange",
                    SessionSettings.MinDesktopWidth,
                    SessionSettings.MinDesktopHeight,
                    SessionSettings.MaxDesktopWidth,
                    SessionSettings.MaxDesktopHeight);
                errorText.Visibility = Visibility.Visible;
                return;
            }

            completion.TrySetResult((newWidth, newHeight));
            dialog.Close();
        };

        cancelButton.Click += (_, _) =>
        {
            completion.TrySetResult(null);
            dialog.Close();
        };

        dialog.Closed += (_, _) => completion.TrySetResult(null);

        dialog.Loaded += (_, _) =>
        {
            widthBox.Focus();
            widthBox.SelectAll();
        };

        Dialogs.Show(dialog);
        return completion.Task;
    }

    private static Wpf.Ui.Controls.TextBox CreateSizeBox(int value) => new()
    {
        Text = value.ToString(CultureInfo.InvariantCulture),
        Width = 100,
        MaxLength = 4,
        VerticalContentAlignment = VerticalAlignment.Center
    };

    private static bool TryParseSize(string? text, out int value) =>
        int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}

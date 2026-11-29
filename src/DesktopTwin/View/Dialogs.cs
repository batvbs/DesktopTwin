using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;

using DesktopTwin.Localization;

using TextBlock = System.Windows.Controls.TextBlock;

namespace DesktopTwin.View;

internal static class Dialogs
{
    internal static Task<bool> ConfirmAsync(
        string message,
        string title,
        string? primaryText = null,
        string? cancelText = null)
    {
        primaryText ??= Locale.Get("Common.Continue");
        cancelText ??= Locale.Get("Common.Cancel");

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var primary = new Wpf.Ui.Controls.Button
        {
            Content = primaryText,
            Appearance = ControlAppearance.Primary,
            MinWidth = 84
        };

        var cancel = new Wpf.Ui.Controls.Button
        {
            Content = cancelText,
            MinWidth = 84,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };

        var window = CreateWindow(title, 520);
        window.Content = BuildLayout(message, primary, cancel);

        primary.Click += (_, _) =>
        {
            completion.TrySetResult(true);
            window.Close();
        };

        cancel.Click += (_, _) =>
        {
            completion.TrySetResult(false);
            window.Close();
        };

        window.Closed += (_, _) => completion.TrySetResult(false);

        Show(window);
        return completion.Task;
    }

    internal static Task ErrorAsync(string message, string title)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var close = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Common.GotIt"),
            Appearance = ControlAppearance.Primary,
            MinWidth = 84,
            IsCancel = true
        };

        var window = CreateWindow(title, 520);
        window.Content = BuildLayout(message, close);

        close.Click += (_, _) =>
        {
            completion.TrySetResult(true);
            window.Close();
        };

        window.Closed += (_, _) => completion.TrySetResult(true);

        Show(window);
        return completion.Task;
    }

    internal static void ShowError(string message, string title)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(() => ShowError(message, title)));
            return;
        }

        _ = ErrorAsync(message, title);
    }

    internal static FluentWindow CreateWindow(string title, double width)
    {
        var window = new FluentWindow
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        AttachOwner(window);
        return window;
    }

    internal static void AttachOwner(Window window)
    {
        var owner = Application.Current?.MainWindow;
        if (owner is not null && !ReferenceEquals(owner, window) && owner.IsVisible)
        {
            window.Owner = owner;
            return;
        }

        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    internal static void Show(Window window)
    {
        try
        {
            window.Show();
        }
        catch (InvalidOperationException)
        {
            window.Owner = null;
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.Show();
        }
    }

    private static StackPanel BuildLayout(string message, params Wpf.Ui.Controls.Button[] buttons)
    {
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        });

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };

        foreach (var button in buttons)
        {
            buttonRow.Children.Add(button);
        }

        panel.Children.Add(buttonRow);

        return panel;
    }
}

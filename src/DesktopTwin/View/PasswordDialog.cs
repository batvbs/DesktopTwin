using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;

using TextBlock = System.Windows.Controls.TextBlock;
using DesktopTwin.Localization;

namespace DesktopTwin.View;

internal static class PasswordDialog
{
    internal static Task<string?> ShowAsync(
        string userName,
        string? confirmText = null,
        IReadOnlyList<string>? storedAccounts = null,
        Func<string, Task<PasswordValidationResult>>? validator = null)
    {
        var completion = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var dialog = Dialogs.CreateWindow(Locale.Get("Password.Title"), 460);

        var passwordBox = new Wpf.Ui.Controls.PasswordBox
        {
            Margin = new Thickness(0, 8, 0, 0),
            PlaceholderText = Locale.Get("Password.Placeholder")
        };

        var errorText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B)),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var statusText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var applyButton = new Wpf.Ui.Controls.Button
        {
            Content = confirmText ?? Locale.Get("Password.Confirm.Default"),
            Appearance = ControlAppearance.Primary,
            MinWidth = 110,
            IsDefault = true
        };

        var cancelButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Common.Cancel"),
            MinWidth = 80,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(applyButton);

        var panel = new StackPanel { Margin = new Thickness(24, 18, 24, 20) };
        panel.Children.Add(new TextBlock
        {
            Text = Locale.Format("Password.Intro", userName),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = Locale.Get("Password.Note"),
            Opacity = 0.7,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        });

        if (storedAccounts is { Count: > 0 })
        {
            var others = new List<string>(storedAccounts.Count);
            foreach (var account in storedAccounts)
            {
                if (!string.Equals(account, userName, StringComparison.OrdinalIgnoreCase))
                {
                    others.Add(account);
                }
            }

            var hint = others.Count == 0
                ? Locale.Format("Password.Accounts.Single", userName)
                : Locale.Format(
                    "Password.Accounts.Many",
                    string.Join(Locale.Get("Common.ListSeparator"), storedAccounts));

            panel.Children.Add(new TextBlock
            {
                Text = hint,
                Opacity = 0.7,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }

        panel.Children.Add(passwordBox);
        panel.Children.Add(errorText);
        panel.Children.Add(statusText);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        var busy = false;

        void SetBusy(bool value, string? message)
        {
            busy = value;
            applyButton.IsEnabled = !value;
            cancelButton.IsEnabled = !value;

            passwordBox.IsEnabled = !value;
            statusText.Text = message ?? string.Empty;
            statusText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        applyButton.Click += async (_, _) =>
        {
            if (busy)
            {
                return;
            }

            var password = passwordBox.Password;
            if (string.IsNullOrEmpty(password))
            {
                errorText.Text = Locale.Get("Password.Error.Empty");
                errorText.Visibility = Visibility.Visible;
                return;
            }

            if (validator is null)
            {
                completion.TrySetResult(password);
                dialog.Close();
                return;
            }

            errorText.Visibility = Visibility.Collapsed;
            SetBusy(true, Locale.Get("Password.Verifying"));

            PasswordValidationResult result;
            try
            {
                result = await validator(password);
            }
            catch (Exception exception)
            {
                result = PasswordValidationResult.Fail(exception.GetBaseException().Message);
            }

            if (result.IsValid)
            {
                completion.TrySetResult(password);
                dialog.Close();
                return;
            }

            SetBusy(false, null);
            errorText.Text = result.Message;
            errorText.Visibility = Visibility.Visible;
            passwordBox.Focus();
            passwordBox.SelectAll();
        };

        passwordBox.PasswordChanged += (_, _) =>
        {
            if (!busy)
            {
                errorText.Visibility = Visibility.Collapsed;
            }
        };

        cancelButton.Click += (_, _) =>
        {
            completion.TrySetResult(null);
            dialog.Close();
        };

        dialog.Closed += (_, _) => completion.TrySetResult(null);
        dialog.Loaded += (_, _) => passwordBox.Focus();

        Dialogs.Show(dialog);
        return completion.Task;
    }
}

internal readonly record struct PasswordValidationResult(bool IsValid, string Message)
{
    public static PasswordValidationResult Ok() => new(true, string.Empty);

    public static PasswordValidationResult Fail(string message) => new(false, message);
}

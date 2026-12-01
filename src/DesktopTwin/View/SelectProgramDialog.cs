using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopTwin.Localization;
using DesktopTwin.Services;
using Microsoft.Win32;
using Wpf.Ui.Controls;

// WPF-UI 也有一个 TextBlock，同时引入两个命名空间会歧义。这里明确用 WPF 原生的。
using TextBlock = System.Windows.Controls.TextBlock;

namespace DesktopTwin.View;

/// <summary>选择程序对话框的结果。</summary>
internal readonly record struct SelectProgramResult(string Path, bool RunAsAdministrator);

/// <summary>
/// 选择要在分身内运行的程序。左下角可以选择是否以管理员权限启动。
/// </summary>
internal static class SelectProgramDialog
{
    internal static Task<SelectProgramResult?> ShowAsync(
        Window? owner,
        string? initialPath,
        bool initialRunAsAdministrator)
    {
        var completion = new TaskCompletionSource<SelectProgramResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var dialog = Dialogs.CreateWindow(Locale.Get("Dialog.SelectProgram.Title"), 560);
        if (owner is not null)
        {
            dialog.Owner = owner;
        }

        var pathBox = new Wpf.Ui.Controls.TextBox
        {
            Text = initialPath ?? string.Empty,
            PlaceholderText = Locale.Get("Dialog.SelectProgram.PathPlaceholder"),
            Margin = new Thickness(0)
        };

        var browseButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("LaunchManager.Browse"),
            MinWidth = 88,
            Margin = new Thickness(8, 0, 0, 0)
        };

        var pathRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(browseButton, Dock.Right);
        pathRow.Children.Add(browseButton);
        pathRow.Children.Add(pathBox);

        var errorText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B)),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var adminBox = new CheckBox
        {
            Content = Locale.Get("Dialog.SelectProgram.RunAsAdmin"),
            IsChecked = initialRunAsAdministrator,
            VerticalAlignment = VerticalAlignment.Center
        };

        var okButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("LaunchManager.Add"),
            Appearance = ControlAppearance.Primary,
            MinWidth = 96,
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
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(okButton);

        var bottomRow = new DockPanel { Margin = new Thickness(0, 18, 0, 0), LastChildFill = false };
        DockPanel.SetDock(buttons, Dock.Right);
        bottomRow.Children.Add(buttons);
        bottomRow.Children.Add(adminBox);

        var panel = new StackPanel { Margin = new Thickness(24, 18, 24, 20) };
        panel.Children.Add(new TextBlock
        {
            Text = Locale.Get("Dialog.SelectProgram.Intro"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = Locale.Get("Dialog.SelectProgram.PathLabel"),
            Margin = new Thickness(0, 12, 0, 0)
        });
        panel.Children.Add(pathRow);
        panel.Children.Add(errorText);
        panel.Children.Add(bottomRow);
        dialog.Content = panel;

        void Commit()
        {
            var path = pathBox.Text.Trim();
            string fullPath;
            try
            {
                // 与真正启动时共用同一套规则，避免选到存在的 .txt 或 UNC
                // 路径后在启动阶段才失败。
                fullPath = ChildSessionProcessLauncher.ValidateExecutablePath(path);
            }
            catch (FileNotFoundException)
            {
                errorText.Text = Locale.Get("LaunchManager.FileNotFound");
                errorText.Visibility = Visibility.Visible;
                return;
            }
            catch (Exception exception) when (exception is ArgumentException
                                                  or NotSupportedException
                                                  or PathTooLongException)
            {
                errorText.Text = Locale.Get("LaunchManager.InvalidExecutable");
                errorText.Visibility = Visibility.Visible;
                return;
            }

            completion.TrySetResult(new SelectProgramResult(
                fullPath,
                adminBox.IsChecked == true));
            dialog.Close();
        }

        browseButton.Click += (_, _) =>
        {
            var fileDialog = new OpenFileDialog
            {
                Title = Locale.Get("Dialog.SelectProgram.Title"),
                Filter = Locale.Get("Dialog.SelectProgram.Filter"),
                CheckFileExists = true,
                CheckPathExists = true,
                DereferenceLinks = true,
                Multiselect = false
            };

            if (fileDialog.ShowDialog(dialog) == true)
            {
                pathBox.Text = fileDialog.FileName;
                errorText.Visibility = Visibility.Collapsed;
            }
        };

        okButton.Click += (_, _) => Commit();
        cancelButton.Click += (_, _) =>
        {
            completion.TrySetResult(null);
            dialog.Close();
        };

        pathBox.TextChanged += (_, _) => errorText.Visibility = Visibility.Collapsed;
        dialog.Closed += (_, _) => completion.TrySetResult(null);
        dialog.Loaded += (_, _) =>
        {
            pathBox.Focus();
            pathBox.SelectAll();
        };

        Dialogs.Show(dialog);
        return completion.Task;
    }
}

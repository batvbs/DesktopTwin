using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DesktopTwin.Localization;
using DesktopTwin.Services;
using DesktopTwin.ViewModel;
using Wpf.Ui.Controls;

// WPF-UI 也有一个 TextBlock，同时引入两个命名空间会歧义。这里明确用 WPF 原生的。
using TextBlock = System.Windows.Controls.TextBlock;

namespace DesktopTwin.View;

/// <summary>
/// 启动管理：配置分身内启动的程序、阻止启动项，并预览会被禁用的项目。
///
/// 目标列表只显示文件名；双击文件名原地切换为编辑框，显示完整路径并允许
/// 追加命令行参数。阻止开关对应 <c>Session.StartupAppsEnabled</c> 的取反。
/// </summary>
internal sealed class LaunchManagerWindow : FluentWindow
{
    private readonly MainWindowViewModel _viewModel;
    private readonly StackPanel _targetPanel = new();
    private readonly CheckBox _autoStartToggle;
    private readonly CheckBox _connectOnLaunchToggle;
    private readonly CheckBox _blockToggle;
    private readonly TextBlock _previewStatus = new();
    private readonly StackPanel _previewPanel = new();
    private CancellationTokenSource? _previewCancellation;

    private LaunchManagerWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;

        Title = Locale.Get("LaunchManager.Title");
        Width = 660;
        Height = 770;
        MinWidth = 560;
        MinHeight = 560;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Dialogs.AttachOwner(this);

        _autoStartToggle = new CheckBox
        {
            Content = Locale.Get("LaunchManager.AutoStartDesktopTwin"),
            IsChecked = _viewModel.AutoStartWithWindows,
            ToolTip = Locale.Get("LaunchManager.AutoStartDesktopTwin.ToolTip")
        };
        _autoStartToggle.Click += async (_, _) => await ApplyAutoStartToggleAsync();

        _connectOnLaunchToggle = new CheckBox
        {
            Content = Locale.Get("LaunchManager.ConnectOnLaunch"),
            IsChecked = _viewModel.ConnectOnLaunch,
            ToolTip = Locale.Get("LaunchManager.ConnectOnLaunch.ToolTip"),
            Margin = new Thickness(0, 8, 0, 0)
        };
        _connectOnLaunchToggle.Click += (_, _) =>
            _viewModel.SetConnectOnLaunch(_connectOnLaunchToggle.IsChecked == true);

        var startupOptions = new StackPanel
        {
            Margin = new Thickness(0, 12, 0, 0)
        };
        startupOptions.Children.Add(_autoStartToggle);
        startupOptions.Children.Add(_connectOnLaunchToggle);

        _blockToggle = new CheckBox
        {
            Content = Locale.Get("LaunchManager.BlockToggle"),
            IsChecked = !_viewModel.StartupAppsEnabled,
            Margin = new Thickness(0, 18, 0, 0)
        };
        _blockToggle.Click += (_, _) =>
        {
            _viewModel.StartupAppsEnabled = _blockToggle.IsChecked != true;
            _ = RefreshPreviewAsync();
        };

        _previewStatus.TextWrapping = TextWrapping.Wrap;
        _previewStatus.Opacity = 0.7;
        _previewStatus.FontSize = 12;
        _previewStatus.Margin = new Thickness(0, 6, 0, 0);

        var addButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("LaunchManager.Add"),
            Appearance = ControlAppearance.Primary,
            MinWidth = 96
        };
        addButton.Click += async (_, _) => await AddTargetAsync();

        var closeButton = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("Common.Close"),
            MinWidth = 80,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        closeButton.Click += (_, _) => Close();

        var introRow = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(closeButton, Dock.Right);
        introRow.Children.Add(closeButton);
        introRow.Children.Add(new TextBlock
        {
            Text = Locale.Get("LaunchManager.Intro"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });

        var headerRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(addButton, Dock.Right);
        headerRow.Children.Add(addButton);
        headerRow.Children.Add(new TextBlock
        {
            Text = Locale.Get("LaunchManager.TargetsHeader"),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var targetScroll = new ScrollViewer
        {
            Content = _targetPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 240,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var previewScroll = new ScrollViewer
        {
            Content = _previewPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 220,
            Margin = new Thickness(0, 6, 0, 0)
        };

        var panel = new StackPanel { Margin = new Thickness(24, 18, 24, 20) };
        panel.Children.Add(introRow);
        panel.Children.Add(startupOptions);
        panel.Children.Add(headerRow);
        panel.Children.Add(new TextBlock
        {
            Text = Locale.Get("LaunchManager.ClickToEditHint"),
            Opacity = 0.65,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(targetScroll);
        panel.Children.Add(_blockToggle);
        panel.Children.Add(_previewStatus);
        panel.Children.Add(previewScroll);
        Content = panel;

        RefreshTargets();
        Loaded += (_, _) => _ = RefreshPreviewAsync();
        Closed += (_, _) =>
        {
            _previewCancellation?.Cancel();
            _previewCancellation?.Dispose();
            _previewCancellation = null;
        };
    }

    internal static LaunchManagerWindow Create(MainWindowViewModel viewModel) => new(viewModel);

    private async Task ApplyAutoStartToggleAsync()
    {
        var target = _autoStartToggle.IsChecked == true;
        if (target == _viewModel.AutoStartWithWindows)
        {
            return;
        }

        _autoStartToggle.IsEnabled = false;
        try
        {
            var (success, error) = await _viewModel.SetAutoStartWithWindowsAsync(target);
            if (!success)
            {
                _autoStartToggle.IsChecked = _viewModel.AutoStartWithWindows;
                Dialogs.ShowError(
                    Locale.Format(
                        target
                            ? "LaunchManager.AutoStartEnableFailed"
                            : "LaunchManager.AutoStartDisableFailed",
                        error),
                    Locale.Get("LaunchManager.AutoStartFailed.Title"));
            }
        }
        finally
        {
            _autoStartToggle.IsEnabled = true;
        }
    }

    private async Task AddTargetAsync()
    {
        var selection = await SelectProgramDialog.ShowAsync(this, null, false);
        if (selection is not { } picked)
        {
            return;
        }

        await _viewModel.AddLaunchTargetAsync(picked.Path, picked.RunAsAdministrator);        RefreshTargets();
    }

    private void RefreshTargets()
    {
        _targetPanel.Children.Clear();
        if (_viewModel.LaunchTargets.Count == 0)
        {
            _targetPanel.Children.Add(new TextBlock
            {
                Text = Locale.Get("LaunchManager.EmptyTargets"),
                Opacity = 0.7,
                Margin = new Thickness(0, 6, 0, 6)
            });
            return;
        }

        foreach (var item in _viewModel.LaunchTargets.ToList())
        {
            _targetPanel.Children.Add(BuildTargetRow(item));
        }
    }

    private FrameworkElement BuildTargetRow(LaunchTargetItem item)
    {
        var row = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };

        var name = new TextBlock
        {
            Text = item.FileName,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            ToolTip = item.Path
        };
        name.MouseLeftButtonDown += (_, _) =>
        {
            item.BeginEdit();
            RefreshTargets();
        };

        var admin = new CheckBox
        {
            Content = Locale.Get("LaunchManager.Admin"),
            IsChecked = item.RunAsAdministrator,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        admin.Click += async (_, _) =>
        {
            item.RunAsAdministrator = admin.IsChecked == true;
            if (item.RunAsAdministrator
                && item.LaunchOnConnect
                && !await _viewModel.ConfirmTargetLaunchOptionsAsync(item))
            {
                admin.IsChecked = false;
                item.RunAsAdministrator = false;
            }
        };

        var launch = new CheckBox
        {
            Content = Locale.Get("LaunchManager.LaunchOnConnect"),
            IsChecked = item.LaunchOnConnect,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        launch.Click += async (_, _) =>
        {
            item.LaunchOnConnect = launch.IsChecked == true;
            if (item.LaunchOnConnect
                && item.RunAsAdministrator
                && !await _viewModel.ConfirmTargetLaunchOptionsAsync(item))
            {
                launch.IsChecked = false;
                item.LaunchOnConnect = false;
            }
        };

        var edit = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("LaunchManager.Edit"),
            MinWidth = 56,
            Margin = new Thickness(8, 0, 0, 0)
        };
        edit.Click += (_, _) =>
        {
            item.BeginEdit();
            RefreshTargets();
        };

        var remove = new Wpf.Ui.Controls.Button
        {
            Content = Locale.Get("LaunchManager.Remove"),
            MinWidth = 64,
            Margin = new Thickness(8, 0, 0, 0)
        };
        remove.Click += (_, _) =>
        {
            _viewModel.RemoveLaunchTarget(item);
            RefreshTargets();
        };

        var line = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(edit, Dock.Right);
        DockPanel.SetDock(launch, Dock.Right);
        DockPanel.SetDock(admin, Dock.Right);
        line.Children.Add(remove);
        line.Children.Add(edit);
        line.Children.Add(launch);
        line.Children.Add(admin);
        line.Children.Add(name);
        row.Children.Add(line);

        if (item.IsEditing)
        {
            var pathBox = new Wpf.Ui.Controls.TextBox
            {
                Text = item.EditPath,
                Margin = new Thickness(0, 8, 0, 0)
            };
            pathBox.TextChanged += (_, _) => item.EditPath = pathBox.Text;

            var argumentsBox = new Wpf.Ui.Controls.TextBox
            {
                Text = item.EditArguments,
                PlaceholderText = Locale.Get("LaunchManager.ArgumentsPlaceholder"),
                Margin = new Thickness(0, 6, 0, 0)
            };
            argumentsBox.TextChanged += (_, _) => item.EditArguments = argumentsBox.Text;

            var directoryBox = new Wpf.Ui.Controls.TextBox
            {
                Text = item.EditWorkingDirectory,
                PlaceholderText = Locale.Get("LaunchManager.WorkingDirectory"),
                Margin = new Thickness(0, 6, 0, 0)
            };
            directoryBox.TextChanged += (_, _) => item.EditWorkingDirectory = directoryBox.Text;

            var error = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B)),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };

            var save = new Wpf.Ui.Controls.Button
            {
                Content = Locale.Get("LaunchManager.Save"),
                Appearance = ControlAppearance.Primary,
                MinWidth = 72,
                Margin = new Thickness(0, 6, 0, 0)
            };
            var cancel = new Wpf.Ui.Controls.Button
            {
                Content = Locale.Get("Common.Cancel"),
                MinWidth = 72,
                Margin = new Thickness(8, 6, 0, 0)
            };
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            actions.Children.Add(save);
            actions.Children.Add(cancel);

            save.Click += async (_, _) =>
            {
                if (!_viewModel.TryCommitLaunchTargetEdit(item, out var message))
                {
                    error.Text = message;
                    error.Visibility = Visibility.Visible;
                    return;
                }

                // 改完路径后原授权已失效；「管理员 + 自动启动」要再确认一次。
                if (item.RunAsAdministrator
                    && item.LaunchOnConnect
                    && !await _viewModel.ConfirmTargetLaunchOptionsAsync(item))
                {
                    item.RunAsAdministrator = false;
                }

                RefreshTargets();
            };
            cancel.Click += (_, _) =>
            {
                item.CancelEdit();
                RefreshTargets();
            };

            row.Children.Add(pathBox);
            row.Children.Add(argumentsBox);
            row.Children.Add(directoryBox);
            row.Children.Add(error);
            row.Children.Add(actions);
        }

        return row;
    }

    private async Task RefreshPreviewAsync()
    {
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = null;

        _previewPanel.Children.Clear();
        if (_blockToggle.IsChecked != true)
        {
            _previewStatus.Text = Locale.Get("LaunchManager.PreviewDisabledHint");
            return;
        }

        _previewStatus.Text = Locale.Get("LaunchManager.PreviewLoading");
        var cancellation = new CancellationTokenSource();
        _previewCancellation = cancellation;

        StartupIsolationPreview preview;
        try
        {
            preview = await _viewModel.LoadStartupIsolationPreviewAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            // 关闭开关后取消的旧请求可能以普通异常返回，不能覆盖当前提示。
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            _previewStatus.Text = Locale.Format(
                "LaunchManager.PreviewFailed",
                exception.GetBaseException().Message);
            return;
        }

        if (cancellation.IsCancellationRequested)
        {
            return;
        }

        if (preview.Items.Count == 0)
        {
            _previewStatus.Text = Locale.Get("LaunchManager.PreviewEmpty");
            AppendPreviewWarnings(preview);
            return;
        }

        var breakdown = string.Join(
            "，",
            preview.Items
                .GroupBy(item => item.Category)
                .Select(group => group.Key + " " + group.Count()));
        _previewStatus.Text = Locale.Format(
            "LaunchManager.PreviewCount",
            preview.Items.Count,
            breakdown);
        foreach (var group in preview.Items.GroupBy(item => item.Category))
        {
            _previewPanel.Children.Add(new TextBlock
            {
                Text = group.Key + "（" + group.Count() + "）",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 2)
            });

            foreach (var item in group)
            {
                var detail = string.IsNullOrWhiteSpace(item.Detail)
                    ? item.Name
                    : item.Name + "  —  " + item.Detail;
                _previewPanel.Children.Add(new TextBlock
                {
                    Text = detail,
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.85,
                    Margin = new Thickness(10, 1, 0, 1)
                });
            }
        }

        AppendPreviewWarnings(preview);
    }

    private void AppendPreviewWarnings(StartupIsolationPreview preview)
    {
        foreach (var warning in preview.Warnings)
        {
            _previewPanel.Children.Add(new TextBlock
            {
                Text = warning,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x3D)),
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
    }
}

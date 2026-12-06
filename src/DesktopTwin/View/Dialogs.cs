using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Controls;

using DesktopTwin.Localization;

// WPF-UI 也有一个 TextBlock，同时引入两个命名空间会歧义。这里明确用 WPF 原生的。
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace DesktopTwin.View;

/// <summary>三选一对话框的结果。</summary>
internal enum DialogChoice
{
    Cancel,
    Primary,
    Secondary
}

/// <summary>带“不再询问”复选框的确认结果。</summary>
internal readonly record struct CheckboxConfirmResult(bool Confirmed, bool Checked);

/// <summary>
/// 统一的对话框入口。
///
/// **全部使用非模态 <c>Show()</c>，不用 <c>ShowDialog()</c>。**
/// WPF 的 <c>ShowDialog</c> 会禁用整个应用的其它窗口，而分身画面是嵌在主窗口里的
/// WindowsFormsHost——主窗口被禁用，里面的 RDP 控件也跟着失效。
/// 表现就是「弹了个设置框，分身里点什么都没反应」。
///
/// 非模态之后结果通过 <see cref="TaskCompletionSource{TResult}"/> 回传，
/// 调用方照旧 <c>await</c>，只是界面消息循环一直在跑，分身窗口始终可用。
/// </summary>
internal static class Dialogs
{
    /// <summary>
    /// 询问用户是否继续。返回 true 表示用户选择了继续。
    /// </summary>
    /// <param name="message">正文。</param>
    /// <param name="title">标题。</param>
    /// <param name="primaryText">继续按钮文字。</param>
    /// <param name="cancelText">取消按钮文字。</param>
    internal static Task<bool> ConfirmAsync(
        string message,
        string title,
        string? primaryText = null,
        string? cancelText = null)
    {
        // 默认按钮文字要等语言文件加载后才能取，所以不能写成默认参数。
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

        // 用户直接点右上角关闭时按「取消」处理。
        window.Closed += (_, _) => completion.TrySetResult(false);

        Show(window);
        return completion.Task;
    }

    /// <summary>
    /// 带“不再询问”复选框的确认。用于 MCP 提权授权。
    /// 窗口关闭、取消或超时都按拒绝处理。
    /// </summary>
    internal static Task<CheckboxConfirmResult> ConfirmWithCheckboxAsync(
        string message,
        string detail,
        string title,
        string primaryText,
        string checkboxText,
        string? cancelText = null,
        CancellationToken cancellationToken = default)
    {
        cancelText ??= Locale.Get("Common.Cancel");
        cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<CheckboxConfirmResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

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

        var checkbox = new CheckBox
        {
            Content = checkboxText,
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left
        };

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        });
        panel.Children.Add(new TextBox
        {
            Text = detail,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 12, 0, 0)
        });
        panel.Children.Add(checkbox);

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        buttonRow.Children.Add(cancel);
        buttonRow.Children.Add(primary);
        panel.Children.Add(buttonRow);

        var window = CreateWindow(title, 620);
        window.Topmost = true;
        window.Content = panel;

        var registration = cancellationToken.Register(() =>
        {
            // 先在 UI 线程关闭窗口，再完成任务；否则下一个请求可能在
            // 旧窗口关闭前就拿到授权门并叠加第二个弹窗。
            try
            {
                var operation = window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    window.Close();
                    completion.TrySetResult(new CheckboxConfirmResult(false, false));
                }));
                operation.Aborted += (_, _) =>
                    completion.TrySetResult(new CheckboxConfirmResult(false, false));
                if (operation.Status == DispatcherOperationStatus.Aborted)
                {
                    completion.TrySetResult(new CheckboxConfirmResult(false, false));
                }
            }
            catch (InvalidOperationException)
            {
                completion.TrySetResult(new CheckboxConfirmResult(false, false));
            }
        });

        primary.Click += (_, _) =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetResult(new CheckboxConfirmResult(false, false));
                window.Close();
                return;
            }

            completion.TrySetResult(new CheckboxConfirmResult(
                true,
                checkbox.IsChecked == true));
            window.Close();
        };

        cancel.Click += (_, _) =>
        {
            completion.TrySetResult(new CheckboxConfirmResult(false, false));
            window.Close();
        };

        window.Closed += (_, _) =>
        {
            registration.Dispose();
            completion.TrySetResult(new CheckboxConfirmResult(false, false));
        };

        Show(window);
        cancel.Focus();
        return completion.Task;
    }

    /// <summary>
    /// 三选一：主操作、次操作、取消。
    ///
    /// 用于「重启服务 / 重启电脑」这种两个都算继续、但风险不同的场景。
    /// </summary>
    internal static Task<DialogChoice> ChooseAsync(
        string message,
        string title,
        string primaryText,
        string secondaryText,
        string? cancelText = null)
    {
        cancelText ??= Locale.Get("Common.Cancel");

        var completion = new TaskCompletionSource<DialogChoice>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var primary = new Wpf.Ui.Controls.Button
        {
            Content = primaryText,
            Appearance = ControlAppearance.Primary,
            MinWidth = 132
        };

        var secondary = new Wpf.Ui.Controls.Button
        {
            Content = secondaryText,
            Appearance = ControlAppearance.Danger,
            MinWidth = 132,
            Margin = new Thickness(8, 0, 0, 0)
        };

        var cancel = new Wpf.Ui.Controls.Button
        {
            Content = cancelText,
            MinWidth = 84,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };

        var window = CreateWindow(title, 540);
        window.Content = BuildLayout(message, cancel, secondary, primary);

        primary.Click += (_, _) =>
        {
            completion.TrySetResult(DialogChoice.Primary);
            window.Close();
        };

        secondary.Click += (_, _) =>
        {
            completion.TrySetResult(DialogChoice.Secondary);
            window.Close();
        };

        cancel.Click += (_, _) =>
        {
            completion.TrySetResult(DialogChoice.Cancel);
            window.Close();
        };

        window.Closed += (_, _) => completion.TrySetResult(DialogChoice.Cancel);

        Show(window);
        return completion.Task;
    }

    /// <summary>
    /// 展示一条错误信息。
    /// </summary>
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

    /// <summary>
    /// 在非异步上下文中展示错误信息（例如界面命令的兜底分支）。
    /// </summary>
    internal static void ShowError(string message, string title)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(() => ShowError(message, title)));
            return;
        }

        _ = ErrorAsync(message, title);
    }

    /// <summary>
    /// 创建一个统一样式的对话框窗口。调用方负责填内容并 <see cref="Show"/>。
    /// </summary>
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

    /// <summary>
    /// 给对话框挂上主窗口作为 Owner。
    ///
    /// Owner 只影响 Z 序与「随主窗口关闭」，不会像 <c>ShowDialog</c> 那样禁用输入，
    /// 所以分身窗口仍然可以点。主窗口被隐藏时不能设 Owner（WPF 会抛异常）。
    /// </summary>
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

    /// <summary>
    /// 显示对话框。窗口已关闭时忽略。
    /// </summary>
    internal static void Show(Window window)
    {
        try
        {
            window.Show();
        }
        catch (InvalidOperationException)
        {
            // Owner 在显示前被关掉等极端情况，退化为无 Owner 显示。
            window.Owner = null;
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.Show();
        }
    }

    /// <summary>
    /// 正文 + 按钮行的标准布局。
    /// </summary>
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

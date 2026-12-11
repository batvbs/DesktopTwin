using System;
using System.Drawing;
using System.IO;
using System.Linq;
using DesktopTwin.Models;
using DesktopTwin.ViewModel;
using System.Windows;
using DesktopTwin.Localization;
using DesktopTwin.View;
using Forms = System.Windows.Forms;

namespace DesktopTwin.Services;

/// <summary>
/// 托盘图标。
///
/// 存在的理由：窗口被「隐藏」之后，本程序没有任务栏按钮、也没有别的入口，
/// 用户只能靠再次启动程序来唤回。托盘图标给这条路径一个看得见的落点，
/// 顺便把「显示 / 隐藏 / 退出」三个动作放到右键菜单里。
/// </summary>
internal sealed class TrayIconService : IDisposable
{
    private const string IconResourceUri = "pack://application:,,,/Assets/DesktopTwin.ico";

    private readonly ChildSessionService _childSessionService;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _showItem;
    private readonly Forms.ToolStripMenuItem _hideItem;
    private readonly Forms.ToolStripMenuItem _disconnectItem;
    private readonly Forms.ToolStripMenuItem _programsItem;
    private readonly Forms.ToolStripMenuItem _muteItem;
    private readonly Forms.ToolStripMenuItem _reconnectItem;
    private readonly Forms.ToolStripMenuItem _performanceItem;
    private readonly Icon _icon;
    private bool _disposed;

    /// <summary>
    /// 创建托盘图标并立即显示。
    /// </summary>
    /// <param name="childSessionService">用于显示/隐藏窗口。</param>
    public TrayIconService(ChildSessionService childSessionService)
    {
        _childSessionService = childSessionService;

        _showItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Show"), image: null, OnShowClicked);
        _hideItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Hide"), image: null, OnHideClicked);
        _programsItem = new Forms.ToolStripMenuItem(Locale.Get("Workspace.Programs"));
        _muteItem = new Forms.ToolStripMenuItem(Locale.Get("Workspace.Mute"), null, (_, _) =>
            _childSessionService.Window?.ToggleWorkspaceMute());
        _reconnectItem = new Forms.ToolStripMenuItem(Locale.Get("Workspace.Reconnect"), null, (_, _) =>
            _ = _childSessionService.RecoverWorkspaceAsync());
        _performanceItem = new Forms.ToolStripMenuItem(Locale.Get("Workspace.Performance"));
        foreach (var mode in Enum.GetValues<WorkspacePerformance>())
        {
            var item = new Forms.ToolStripMenuItem(WorkspacePreferencesWindow.PerformanceLabel(mode))
            {
                Tag = mode
            };
            item.Click += (_, _) =>
            {
                _childSessionService.SetWorkspacePerformance(mode);
                UpdateMenuState();
            };
            _performanceItem.DropDownItems.Add(item);
        }

        var settingsItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Settings"), image: null, OnSettingsClicked);
        _disconnectItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Disconnect"), image: null, OnDisconnectClicked);
        var exitItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Exit"), image: null, OnExitClicked);

        _menu = new Forms.ContextMenuStrip();
        _menu.Items.Add(_showItem);
        _menu.Items.Add(_hideItem);
        _menu.Items.Add(_programsItem);
        _menu.Items.Add(_performanceItem);
        _menu.Items.Add(_muteItem);
        _menu.Items.Add(settingsItem);
        _menu.Items.Add(_reconnectItem);
        _menu.Items.Add(_disconnectItem);
        _menu.Opening += (_, _) => UpdateProgramMenu();
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _icon = LoadTrayIcon();
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _icon,
            Text = Locale.Get("Main.Title"),
            Visible = true,
            ContextMenuStrip = _menu
        };
        _notifyIcon.MouseDoubleClick += OnIconDoubleClick;

        _childSessionService.StateChanged += OnStateChanged;
        UpdateMenuState();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _childSessionService.StateChanged -= OnStateChanged;

        // 先隐藏再释放：否则图标会一直留到用户把鼠标划过通知区域才消失。
        _notifyIcon.Visible = false;
        _notifyIcon.MouseDoubleClick -= OnIconDoubleClick;
        _notifyIcon.Dispose();
        _menu.Dispose();
        if (_icon != SystemIcons.Application)
        {
            _icon.Dispose();
        }
    }

    /// <summary>
    /// 弹一条托盘气泡通知。
    ///
    /// 用途：视角切换的收尾会把分身窗口最小化（分身挂后台），
    /// 此时窗口里的 InfoBar 用户看不见，托盘气泡是唯一还可见的提示通道。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <param name="message">正文。</param>
    public void ShowBalloon(string title, string message)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = message;
            _notifyIcon.BalloonTipIcon = Forms.ToolTipIcon.Info;
            _notifyIcon.ShowBalloonTip(4000);
        }
        catch (Exception exception) when (exception is ObjectDisposedException
                                              or InvalidOperationException)
        {
            // 焦点助手/系统策略可能吞掉气泡；提示失败不影响功能本身。
            AppLog.Warn("托盘气泡显示失败。", exception);
        }
    }

    private void OnIconDoubleClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left)
        {
            ShowWindow();
        }
    }

    private void OnShowClicked(object? sender, EventArgs e)
    {
        ShowWindow();
    }

    private void OnHideClicked(object? sender, EventArgs e)
    {
        try
        {
            _childSessionService.HideWindow();
        }
        catch (Exception exception) when (exception is ObjectDisposedException
                                              or InvalidOperationException)
        {
            AppLog.Warn("从托盘隐藏窗口失败。", exception);
        }
    }

    private void OnSettingsClicked(object? sender, EventArgs e)
    {
        ShowWindow();
        _childSessionService.Window?.ShowWorkspaceSettings();
    }

    private void OnDisconnectClicked(object? sender, EventArgs e)
    {
        try
        {
            _childSessionService.DisconnectDesktopForSwitch(System.Threading.CancellationToken.None);
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.Runtime.InteropServices.COMException)
        {
            AppLog.Warn("从托盘断开分身连接失败。", exception);
            ShowBalloon(Locale.Get("Tray.Disconnect"), Locale.Get("Svc.Status.DisconnectFailed"));
        }
    }

    private void OnExitClicked(object? sender, EventArgs e)
    {
        // 托盘里的「退出」按用户要求直接退出，不再弹确认框——
        // 托盘是常驻入口，用户点它就是要走，反复确认反而碍事。
        // 注意：这仍然会注销分身会话，里面的程序会被关闭。
        var window = _childSessionService.Window;
        if (window is null)
        {
            Application.Current?.Shutdown();
            return;
        }

        _ = window.ExitImmediatelyAsync();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        // 状态事件理论上都在界面线程上发出，但服务里也有 Task.Run 之后回调的路径。
        // 托盘菜单属于 WinForms 对象，统一回到界面线程再改，省得排查跨线程问题。
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(UpdateMenuState));
            return;
        }

        UpdateMenuState();
    }

    private MainWindowViewModel? WindowViewModel => _childSessionService.Window?.DataContext as MainWindowViewModel;

    private void UpdateProgramMenu()
    {
        foreach (var item in _programsItem.DropDownItems.Cast<Forms.ToolStripItem>().ToArray())
            item.Dispose();
        _programsItem.DropDownItems.Clear();
        if (WindowViewModel is not { } model)
            return;

        foreach (var target in model.LaunchTargets)
        {
            var item = new Forms.ToolStripMenuItem(target.MenuHeader.Replace("&", "&&"));
            item.Enabled = _childSessionService.ChildSessionId.HasValue;
            item.Click += (_, _) => model.LaunchConfiguredTargetCommand.Execute(target);
            _programsItem.DropDownItems.Add(item);
        }
        _programsItem.Enabled = _programsItem.DropDownItems.Count != 0;
    }

    private void UpdateMenuState()
    {
        if (_disposed)
        {
            return;
        }

        var visible = _childSessionService.IsDesktopVisible;
        _showItem.Enabled = !visible;
        _hideItem.Enabled = visible;
        _disconnectItem.Enabled = _childSessionService.ConnectedState != 0 || _childSessionService.WorkspaceRecovering;
        _reconnectItem.Enabled = _childSessionService.ChildSessionId.HasValue && !_childSessionService.WorkspaceRecovering;
        _muteItem.Checked = _childSessionService.AudioMuted;
        foreach (var item in _performanceItem.DropDownItems.OfType<Forms.ToolStripMenuItem>())
            item.Checked = item.Tag is WorkspacePerformance mode && mode == _childSessionService.Workspace.Performance;
        _notifyIcon.Text = visible
            ? Locale.Get("Tray.ToolTip.Visible")
            : Locale.Get("Tray.ToolTip.Hidden");
    }

    private void ShowWindow()
    {
        try
        {
            _childSessionService.ShowWindow();
        }
        catch (Exception exception) when (exception is ObjectDisposedException
                                              or InvalidOperationException)
        {
            AppLog.Warn("从托盘显示窗口失败。", exception);
        }
    }

    /// <summary>
    /// 取托盘图标。
    ///
    /// 和任务栏使用同一份多尺寸图标。
    /// </summary>
    private static Icon LoadTrayIcon()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri(IconResourceUri, UriKind.Absolute));
            if (resource?.Stream is { } stream)
            {
                using (stream)
                {
                    return new Icon(stream, new System.Drawing.Size(32, 32));
                }
            }
        }
        catch (Exception exception) when (exception is IOException
                                              or ArgumentException
                                              or UriFormatException)
        {
            AppLog.Warn("读取内置图标失败，改用可执行文件自带的图标。", exception);
        }

        // 兜底：exe 的 Win32 图标资源（csproj 的 ApplicationIcon 写入）由 shell 直接解出。
        var executablePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(executablePath)
            && Icon.ExtractAssociatedIcon(executablePath) is { } extracted)
        {
            return extracted;
        }

        return SystemIcons.Application;
    }
}

using System;
using System.Drawing;
using System.IO;
using System.Windows;
using DesktopTwin.Localization;
using DesktopTwin.Services;
using Forms = System.Windows.Forms;

namespace DesktopTwin.View;

internal sealed class TrayIconController : IDisposable
{
    private const string IconResourceUri = "pack://application:,,,/Assets/DesktopTwin.ico";

    private readonly ChildSessionService _childSessionService;
    private readonly Func<MainWindow?> _getWindow;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _showItem;
    private readonly Forms.ToolStripMenuItem _hideItem;
    private bool _disposed;

    public TrayIconController(ChildSessionService childSessionService, Func<MainWindow?> getWindow)
    {
        _childSessionService = childSessionService;
        _getWindow = getWindow;

        _showItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Show"), image: null, OnShowClicked);
        _hideItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Hide"), image: null, OnHideClicked);
        var fullscreenItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Fullscreen"), image: null, OnFullscreenClicked);
        var exitItem = new Forms.ToolStripMenuItem(Locale.Get("Tray.Exit"), image: null, OnExitClicked);

        _menu = new Forms.ContextMenuStrip();
        _menu.Items.Add(_showItem);
        _menu.Items.Add(_hideItem);
        _menu.Items.Add(fullscreenItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = Locale.Get("Main.Title"),
            Visible = true,
            ContextMenuStrip = _menu
        };
        _notifyIcon.MouseClick += OnIconMouseClick;
        _notifyIcon.DoubleClick += OnIconDoubleClick;

        _childSessionService.StateChanged += OnStateChanged;
        UpdateMenuState();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _childSessionService.StateChanged -= OnStateChanged;

        _notifyIcon.Visible = false;
        _notifyIcon.MouseClick -= OnIconMouseClick;
        _notifyIcon.DoubleClick -= OnIconDoubleClick;
        _notifyIcon.Dispose();
        _menu.Dispose();
    }

    private void OnIconMouseClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left)
        {
            ShowWindow();
        }
    }

    private void OnIconDoubleClick(object? sender, EventArgs e)
    {
        ShowWindow();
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

    private void OnFullscreenClicked(object? sender, EventArgs e)
    {
        try
        {
            _childSessionService.ShowWindow();
            _getWindow()?.EnterFullscreen();
        }
        catch (Exception exception) when (exception is ObjectDisposedException
                                              or InvalidOperationException)
        {
            AppLog.Warn("从托盘进入全屏失败。", exception);
        }
    }

    private async void OnExitClicked(object? sender, EventArgs e)
    {
        var window = _getWindow();
        if (window is null)
        {
            try { await ChildSessionProcessLauncher.StopAsync(); }
            catch (Exception error)
            {
                AppLog.Error("退出时清理临时任务失败。", error);
                await Dialogs.ErrorAsync(error.Message, Locale.Get("Main.Title"));
                return;
            }
            Application.Current?.Shutdown();
            return;
        }

        await window.ExitImmediatelyAsync();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(UpdateMenuState));
            return;
        }

        UpdateMenuState();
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
        _notifyIcon.Text = visible
            ? Locale.Get("Tray.ToolTip.Visible")
            : Locale.Get("Tray.ToolTip.Hidden");
    }

    private void ShowWindow()
    {
        try
        {
            _childSessionService.ShowWindow();
            var window = _getWindow();
            if (window is not null)
            {
                window.Activate();
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException
                                              or InvalidOperationException)
        {
            AppLog.Warn("从托盘显示窗口失败。", exception);
        }
    }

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

        var executablePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(executablePath)
            && Icon.ExtractAssociatedIcon(executablePath) is { } extracted)
        {
            return extracted;
        }

        return SystemIcons.Application;
    }
}

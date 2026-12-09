using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopTwin.Localization;
using DesktopTwin.Models;
using DesktopTwin.Services;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace DesktopTwin.View;

internal sealed class WorkspacePreferencesWindow : FluentWindow
{
    private readonly MainWindow _host;
    private readonly ChildSessionService _session;
    private readonly SettingsService _settings;
    private readonly StackPanel _panel = new() { Margin = new Thickness(20, 14, 20, 20) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    internal static string PerformanceLabel(WorkspacePerformance performance) => Locale.Get($"Workspace.Profile.{performance}");

    internal WorkspacePreferencesWindow(MainWindow host, ChildSessionService session, SettingsService settings, string[] shortcutLabels)
    {
        _host = host;
        _session = session;
        _settings = settings;
        Title = Locale.Get("Workspace.Settings");
        ExtendsContentIntoTitleBar = true;
        Width = 580;
        Height = 650;
        MinWidth = 470;
        MinHeight = 380;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Dialogs.AttachOwner(this);

        var model = session.Workspace;
        var profiles = Enum.GetValues<WorkspacePerformance>();
        var profile = new ComboBox { ItemsSource = profiles.Select(PerformanceLabel), SelectedIndex = Array.IndexOf(profiles, model.Performance) };
        AddRow(Locale.Get("Workspace.Performance"), profile);
        var automatic = AddToggle("Workspace.AutoReconnect", model.AutoReconnect);
        var monitor = AddToggle("Workspace.ShowResources", model.ShowResources);
        var clipboard = AddToggle("Workspace.Clipboard", model.ClipboardSharing);
        if (settings.Current.Mcp.Enabled)
            clipboard.ToolTip = Locale.Get("Workspace.ClipboardMcp");
        var drives = AddToggle("Workspace.Drives", model.RedirectDrives);
        var printers = AddToggle("Workspace.Printers", model.RedirectPrinters);
        var percentage = new TextBox { Text = model.Volume.ToString(CultureInfo.InvariantCulture), Width = 60, HorizontalAlignment = HorizontalAlignment.Left };
        AddRow(Locale.Get("Workspace.Volume"), percentage);
        AddHeading("Workspace.Shortcuts");
        _panel.Children.Add(new TextBlock { Text = Locale.Get("Workspace.ShortcutHint"), Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 3) });

        var shortcuts = MainWindow.WorkspaceHotkeys(model).Select(value => new TextBox { Text = value, MinWidth = 140 }).ToArray();
        for (var index = 0; index < shortcutLabels.Length; index++)
            AddRow(Locale.Get(shortcutLabels[index]), shortcuts[index]);

        var apply = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        AddAction(apply, "Common.Apply", () =>
        {
            if (!int.TryParse(percentage.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var volume)
                || volume is < 0 or > 100 || profile.SelectedIndex < 0)
            {
                _status.Text = Locale.Get("Workspace.VolumeRange");
                return;
            }
            model.AutoReconnect = automatic.IsChecked == true;
            model.ShowResources = monitor.IsChecked == true;
            var errors = _host.ApplyWorkspaceHotkeys(shortcuts.Select(box => box.Text).ToArray());
            _session.SetWorkspacePerformance(profiles[profile.SelectedIndex]);
            _session.ChangeWorkspaceRedirection(clipboard.IsChecked == true, drives.IsChecked == true, printers.IsChecked == true);
            _session.SetWorkspaceVolume(volume);
            _host.RefreshWorkspaceResources();
            _settings.SaveSoon();
            _status.Text = string.IsNullOrEmpty(errors) ? Locale.Get("Notify.SettingsSaved") : errors;
        });
        _panel.Children.Add(apply);

        AddHeading("Workspace.Configuration");
        var files = new WrapPanel();
        AddAction(files, "Workspace.ExportConfig", () => SaveFile("JSON (*.json)|*.json", "DesktopTwin-settings.json",
            path => PortableWorkspaceConfiguration.From(_settings.Current).Write(path)));
        AddAction(files, "Workspace.ImportConfig", () =>
        {
            var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
            if (dialog.ShowDialog(this) == true)
                Stage(PortableWorkspaceConfiguration.Read(dialog.FileName));
        });
        AddAction(files, "Workspace.ResetConfig", () => Stage(PortableWorkspaceConfiguration.From(new AppSettings())));
        _panel.Children.Add(files);

        AddHeading("Workspace.Logs");
        var logs = new WrapPanel();
        AddAction(logs, "Workspace.ViewLogs", () =>
        {
            var dialog = Dialogs.CreateWindow(Locale.Get("Workspace.Logs"), 790);
            dialog.Height = 480;
            dialog.Content = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, Text = AppLog.ReadRecent(),
                FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Dialogs.Show(dialog);
        });
        AddAction(logs, "Workspace.ExportLogs", () => SaveFile("Log (*.log)|*.log", "DesktopTwin-recent.log",
            path => File.WriteAllText(path, AppLog.ReadRecent())));
        _panel.Children.Add(logs);
        _panel.Children.Add(_status);
        var titleBar = new TitleBar { Title = Title, ShowClose = true, ShowMinimize = false, ShowMaximize = false };
        var layout = new DockPanel();
        DockPanel.SetDock(titleBar, Dock.Top);
        layout.Children.Add(titleBar);
        layout.Children.Add(new ScrollViewer { Content = _panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;
    }

    private void SaveFile(string filter, string fileName, Action<string> save)
    {
        var dialog = new SaveFileDialog { Filter = filter, FileName = fileName, AddExtension = true };
        if (dialog.ShowDialog(this) == true)
        {
            save(dialog.FileName);
            _status.Text = Locale.Get("Notify.SettingsSaved");
        }
    }

    private async void Stage(PortableWorkspaceConfiguration configuration)
    {
        if (!await Dialogs.ConfirmAsync(Locale.Get("Workspace.ImportConfirm"), Locale.Get("Workspace.Configuration")))
            return;

        Run(() =>
        {
            _settings.StageWorkspaceConfiguration(configuration);
            _status.Text = Locale.Get("Workspace.ApplyNextStart");
        });
    }

    private CheckBox AddToggle(string key, bool enabled)
    {
        var checkbox = new CheckBox { Content = Locale.Get(key), IsChecked = enabled, Margin = new Thickness(0, 4, 0, 0) };
        _panel.Children.Add(checkbox);
        return checkbox;
    }

    private void AddRow(string label, FrameworkElement field)
    {
        var row = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
        var text = new TextBlock { Text = label, Width = 185, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(text, Dock.Left);
        row.Children.Add(text);
        row.Children.Add(field);
        _panel.Children.Add(row);
    }

    private void AddHeading(string key) => _panel.Children.Add(new TextBlock
    {
        Text = Locale.Get(key), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 2)
    });

    private void AddAction(Panel container, string key, Action action)
    {
        var button = new Wpf.Ui.Controls.Button { Content = Locale.Get(key), Margin = new Thickness(0, 3, 8, 0) };
        button.Click += (_, _) => Run(action);
        container.Children.Add(button);
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _status.Text = error.GetBaseException().Message;
        }
    }
}

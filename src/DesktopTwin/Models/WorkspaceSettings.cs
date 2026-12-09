namespace DesktopTwin.Models;

public enum WorkspacePerformance
{
    Balanced,
    High,
    Saver,
    Automatic
}

public sealed class WorkspaceSettings
{
    public WorkspacePerformance Performance { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public bool ShowResources { get; set; } = true;
    public bool ClipboardSharing { get; set; } = true;
    public bool RedirectDrives { get; set; }
    public bool RedirectPrinters { get; set; }
    public int Volume { get; set; } = 100;
    public string ShowHotkey { get; set; } = "Ctrl+Alt+D";
    public string FullscreenHotkey { get; set; } = "Ctrl+Alt+F";
    public string SwitchHotkey { get; set; } = "Ctrl+Alt+S";
    public string MuteHotkey { get; set; } = "Ctrl+Alt+M";
    public string ReconnectHotkey { get; set; } = "Ctrl+Alt+R";
}

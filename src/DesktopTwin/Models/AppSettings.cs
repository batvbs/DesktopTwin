using System;
using System.Collections.Immutable;

namespace DesktopTwin.Models;

public sealed record AppSettings
{
    public const int CurrentVersion = 2;

    public int SettingsVersion { get; init; }

    public SessionSettings Session { get; init; } = new();

    public LaunchSettings Launch { get; init; } = new();

    public WindowSettings Window { get; init; } = new();

    public AutomationSettings Automation { get; init; } = new();

    public bool ChildSessionNoticeAccepted { get; init; }

    public bool PersistenceDeepScanPending { get; init; }
}

public sealed record SessionSettings
{
    public const int MinDesktopWidth = 640;

    public const int MaxDesktopWidth = 7680;

    public const int MinDesktopHeight = 480;

    public const int MaxDesktopHeight = 4320;

    public static bool IsValidDesktopSize(int width, int height) =>
        width >= MinDesktopWidth && width <= MaxDesktopWidth
        && height >= MinDesktopHeight && height <= MaxDesktopHeight;

    public int DesktopWidth { get; init; } = 1920;

    public int DesktopHeight { get; init; } = 1080;

    public bool SmartSizing { get; init; } = true;

    public bool AutomaticDesktopSize { get; init; } = true;

    public bool SendSystemShortcutsToRemote { get; init; } = true;

    public bool AudioMuted { get; init; }

    public bool RelativeMouseMode { get; init; }

    public bool WatchMode { get; init; }

    public bool Topmost { get; init; }
}

public sealed record LaunchSettings
{
    public const int MaxRecentTargets = 8;

    public string? TargetPath { get; init; }

    public string TargetArguments { get; init; } = string.Empty;

    public bool AutoLaunchOnConnect { get; init; } = true;

    public bool RunAsAdministrator { get; init; }

    public string? ElevatedAutoLaunchConsent { get; init; }

    public ImmutableList<string> RecentTargets { get; init; } = [];
}

public sealed record WindowSettings
{
    public WindowPosition? NormalPosition { get; init; }

    public WindowPosition? SmallPosition { get; init; }

    public bool SmallWindowMode { get; init; }

    public bool FullscreenBarPinned { get; init; }
}

public sealed record AutomationSettings
{
    public bool AutoLoginEnabled { get; init; } = true;

    public string? AutoLoginUserName { get; init; }

    public ImmutableDictionary<string, string> AutoLoginPasswords { get; init; } =
        ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase);

    [System.Text.Json.Serialization.JsonPropertyName("AutoLoginPassword")]
    public string? LegacyAutoLoginPassword { get; init; }
}

public sealed record WindowPosition
{
    public WindowPosition()
    {
    }

    public WindowPosition(int left, int top)
    {
        Left = left;
        Top = top;
    }

    public int Left { get; init; }

    public int Top { get; init; }

    public bool Matches(WindowPosition? other)
    {
        return other is not null && other.Left == Left && other.Top == Top;
    }
}

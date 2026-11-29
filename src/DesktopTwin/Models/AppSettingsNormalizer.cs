using System;
using System.Collections.Immutable;
using System.Linq;

namespace DesktopTwin.Models;

internal static class AppSettingsNormalizer
{
    internal static bool NormalizeAndMigrate(ref AppSettings settings)
    {
        var changed = settings.Session is null || settings.Launch is null || settings.Window is null;
        var launch = settings.Launch ?? new LaunchSettings();
        if (launch.RecentTargets is null)
        {
            launch = launch with { RecentTargets = [] };
            changed = true;
        }
        var recent = launch.RecentTargets.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(LaunchSettings.MaxRecentTargets).ToImmutableList();
        if (!launch.RecentTargets.SequenceEqual(recent)) changed = true;
        launch = launch with { RecentTargets = recent };
        settings = settings with
        {
            Session = settings.Session ?? new SessionSettings(), Launch = launch,
            Window = settings.Window ?? new WindowSettings()
        };
        if (settings.SettingsVersion >= AppSettings.CurrentVersion) return changed;

        if (settings.SettingsVersion < 1) settings = settings with { Session = settings.Session with { SmartSizing = false } };
        if (settings.SettingsVersion < 2)
        {
            settings = settings with
            {
                Session = settings.Session with { AutomaticDesktopSize = true, SmartSizing = true },
                Window = settings.Window with { SmallWindowMode = false }
            };
        }
        settings = settings with { SettingsVersion = AppSettings.CurrentVersion };
        return true;
    }
}

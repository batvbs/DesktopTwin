using System;
using System.Collections.Immutable;
using System.Linq;

namespace DesktopTwin.Models;

/// <summary>Repairs deserialized settings and migrates defaults without accessing storage or UI.</summary>
internal static class AppSettingsNormalizer
{
    /// <summary>Returns whether repaired or migrated values need to be persisted.</summary>
    internal static bool NormalizeAndMigrate(ref AppSettings settings)
    {
        var changed = settings.Session is null || settings.Launch is null || settings.Window is null;
        var launch = settings.Launch ?? new LaunchSettings();
        if (launch.RecentTargets is null)
        {
            launch = launch with { RecentTargets = [] };
            changed = true;
        }
        // Repair snapshots already damaged by an older concurrent writer.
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

        // Version 1 changed the default from smart sizing to native resolution.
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

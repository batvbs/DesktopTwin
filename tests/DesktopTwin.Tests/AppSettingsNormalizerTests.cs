using System.Text.Json;
using DesktopTwin.Models;

namespace DesktopTwin.Tests;

public sealed class AppSettingsNormalizerTests
{
    [Fact]
    public void MigrationIsIdempotentAndPreservesLegacyAutomation()
    {
        using var legacy = JsonDocument.Parse("""{"AutoLoginPassword":"old","AutoLoginPasswords":{"USER":"new"}}""");
        var settings = new AppSettings
        {
            Session = new() { SmartSizing = true },
            LegacyAutomation = legacy.RootElement.Clone()
        };

        Assert.True(AppSettingsNormalizer.NormalizeAndMigrate(ref settings));
        Assert.True(settings.Session.SmartSizing);
        Assert.True(settings.Session.AutomaticDesktopSize);
        Assert.True(JsonElement.DeepEquals(legacy.RootElement, settings.LegacyAutomation!.Value));
        Assert.Equal(AppSettings.CurrentVersion, settings.SettingsVersion);
        Assert.False(AppSettingsNormalizer.NormalizeAndMigrate(ref settings));
    }

    [Fact]
    public void FutureVersionIsNotDowngradedAndUserChoicesRemain()
    {
        var settings = new AppSettings
        {
            SettingsVersion = AppSettings.CurrentVersion + 10,
            Session = new() { SmartSizing = true }
        };
        Assert.False(AppSettingsNormalizer.NormalizeAndMigrate(ref settings));
        Assert.True(settings.Session.SmartSizing);
        Assert.Equal(AppSettings.CurrentVersion + 10, settings.SettingsVersion);
    }
}

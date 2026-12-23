using System;
using System.IO;
using DesktopTwin.Models;
using DesktopTwin.Services;
using Xunit;

namespace DesktopTwin.Tests;

public sealed class MaaPetitIntegrationTests
{
    [Theory]
    [InlineData("--maa-petit", true)]
    [InlineData("--MAA-PETIT", true)]
    [InlineData("--unrelated", false)]
    [InlineData("maa-petit", false)]
    [InlineData("", false)]
    public void 集成开关仅按精确选项匹配且不区分大小写(string argument, bool expected)
    {
        Assert.Equal(
            expected,
            MaaPetitIntegration.IsRequested(["DesktopTwin.exe", argument]));
        Assert.False(MaaPetitIntegration.IsRequested([]));
    }

    [Fact]
    public void 集成模式仅准备同目录隔离客户端并关闭自动启动其它应用()
    {
        var root = Path.Combine(Path.GetTempPath(), "desktop-twin-maapetit-" + Guid.NewGuid().ToString("N"));
        var isolated = Path.Combine(root, "MaaPetitTwinInstance");
        Directory.CreateDirectory(isolated);
        var client = Path.Combine(isolated, "MaaPetit.exe");
        File.WriteAllText(client, string.Empty);

        using var settings = new SettingsService(Path.Combine(root, "settings"));
        settings.Current.Launch.Targets.Add(new LaunchTarget { Path = @"C:\Games\other.exe" });
        settings.Current.Session.StartupAppsEnabled = true;
        try
        {
            var connected = MaaPetitIntegration.ConfigureForCurrentClient(settings, root);

            Assert.True(connected);
            Assert.False(settings.Current.Session.StartupAppsEnabled);
            var target = Assert.Single(settings.Current.Launch.Targets);
            Assert.Equal(Path.GetFullPath(client), target.Path);
            Assert.Equal(string.Empty, target.Arguments);
            Assert.Equal(isolated, target.WorkingDirectory);
            Assert.True(target.RunAsAdministrator);
            Assert.True(target.LaunchOnConnect);
            Assert.True(ElevatedLaunchConsent.IsValid(
                target.ElevatedLaunchConsent,
                target.Path,
                target.Arguments,
                target.WorkingDirectory));
        }
        finally
        {
            settings.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void 缺少隔离客户端时不改动已有启动目标()
    {
        var root = Path.Combine(Path.GetTempPath(), "desktop-twin-maapetit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var settings = new SettingsService(Path.Combine(root, "settings"));
        settings.Current.Launch.Targets.Add(new LaunchTarget { Path = @"C:\Games\other.exe" });
        try
        {
            Assert.False(MaaPetitIntegration.ConfigureForCurrentClient(settings, root));
            Assert.Equal(@"C:\Games\other.exe", Assert.Single(settings.Current.Launch.Targets).Path);
        }
        finally
        {
            settings.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }
}

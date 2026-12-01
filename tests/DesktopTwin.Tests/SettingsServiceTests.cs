using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using DesktopTwin.Models;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _directory;

    public SettingsServiceTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "desktop-twin-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void 默认值符合预期()
    {
        using var service = new SettingsService(_directory);
        var settings = service.Current;

        Assert.Equal(1920, settings.Session.DesktopWidth);
        Assert.Equal(1080, settings.Session.DesktopHeight);

        Assert.True(settings.Session.SmartSizing);
        Assert.True(settings.Session.AutomaticDesktopSize);
        Assert.False(settings.Window.SmallWindowMode);
        Assert.False(settings.Session.RelativeMouseMode);
        Assert.True(settings.Launch.AutoLaunchOnConnect);

        Assert.False(settings.Launch.RunAsAdministrator);

        Assert.False(settings.ChildSessionNoticeAccepted);

        Assert.Null(settings.LegacyAutomation);

        Assert.False(settings.Window.FullscreenBarPinned);
    }

    [Fact]
    public void 旧版拉伸开关被忽略且保存时移除()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"),
            """{"SettingsVersion":1,"Session":{"KeepAspectRatio":false,"DesktopWidth":1600,"DesktopHeight":1000,"SmartSizing":true}}""");

        using var service = new SettingsService(_directory);
        Assert.Equal(1600, service.Current.Session.DesktopWidth);
        Assert.Equal(1000, service.Current.Session.DesktopHeight);
        Assert.True(service.Current.Session.SmartSizing);
        service.Flush();
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(service.SettingsPath));
        Assert.False(document.RootElement.GetProperty("Session").TryGetProperty("KeepAspectRatio", out _));
    }

    [Fact]
    public void 升级时恢复可读的自动分辨率且不再自动进入旧小窗()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"),
            """{"SettingsVersion":1,"Session":{"SmartSizing":false},"Window":{"SmallWindowMode":true,"SmallPosition":{"Left":581,"Top":-59}}}""");
        using var service = new SettingsService(_directory);
        Assert.True(service.Current.Session.AutomaticDesktopSize);
        Assert.True(service.Current.Session.SmartSizing);
        Assert.False(service.Current.Window.SmallWindowMode);
        Assert.Equal(2, service.Current.SettingsVersion);
    }

    [Fact]
    public void 新版显式选择固定分辨率与小窗在下次启动仍被保留()
    {
        using (var service = new SettingsService(_directory))
        {
            service.Update(s => s with
            {
                Session = s.Session with { AutomaticDesktopSize = false, SmartSizing = false },
                Window = s.Window with { SmallWindowMode = true }
            });
            service.Flush();
        }
        using var reader = new SettingsService(_directory);
        Assert.False(reader.Current.Session.AutomaticDesktopSize);
        Assert.False(reader.Current.Session.SmartSizing);
        Assert.True(reader.Current.Window.SmallWindowMode);
    }

    [Fact]
    public void 写入后能被新实例读回()
    {
        using (var writer = new SettingsService(_directory))
        {
            writer.Update(s => s with { Session = s.Session with { DesktopWidth = 2560 } });
            writer.Update(s => s with { Session = s.Session with { DesktopHeight = 1440 } });
            writer.Update(s => s with { Session = s.Session with { AudioMuted = true } });
            writer.Update(s => s with { Session = s.Session with { RelativeMouseMode = true } });
            writer.Update(s => s with { Launch = s.Launch with { TargetPath = @"C:\Games\game.exe" } });
            writer.Update(s => s with { Launch = s.Launch with { RunAsAdministrator = true } });
            writer.Update(s => s with { ChildSessionNoticeAccepted = true });
            writer.Update(s => s with { Window = s.Window with { FullscreenBarPinned = true } });
            writer.Flush();
        }

        using var reader = new SettingsService(_directory);
        Assert.Equal(2560, reader.Current.Session.DesktopWidth);
        Assert.Equal(1440, reader.Current.Session.DesktopHeight);
        Assert.True(reader.Current.Session.AudioMuted);
        Assert.True(reader.Current.Session.RelativeMouseMode);
        Assert.Equal(@"C:\Games\game.exe", reader.Current.Launch.TargetPath);
        Assert.True(reader.Current.Launch.RunAsAdministrator);
        Assert.True(reader.Current.ChildSessionNoticeAccepted);

        Assert.True(reader.Current.Window.FullscreenBarPinned);
    }

    [Fact]
    public void 设置文件损坏时回退到默认值()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"), "{ 这不是合法 JSON");

        using var service = new SettingsService(_directory);

        Assert.Equal(1920, service.Current.Session.DesktopWidth);
    }

    [Fact]
    public void InvalidOrNewerSettingsAreNeverOverwritten()
    {
        var path = Path.Combine(_directory, "settings.json");
        foreach (var original in new[]
        {
            "{ broken JSON", "null",
            "{\"SettingsVersion\":3,\"Future\":42,\"Session\":{\"FutureNested\":true}}"
        })
        {
            File.WriteAllText(path, original);
            using (var service = new SettingsService(_directory))
            {
                Assert.True(service.SettingsFileProtected);
                service.Update(s => s with { ChildSessionNoticeAccepted = true });
                Assert.Throws<IOException>(service.Flush);
            }
            Assert.Equal(original, File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
    }

    [Fact]
    public void UnreadableSettingsAreNotReplacedAfterTheReadLockIsReleased()
    {
        var path = Path.Combine(_directory, "settings.json");
        const string original = "{\"SettingsVersion\":2}";
        File.WriteAllText(path, original);
        using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        using var service = new SettingsService(_directory);
        Assert.True(service.SettingsFileProtected);
        locked.Dispose();
        service.Update(s => s with { ChildSessionNoticeAccepted = true });
        Assert.Throws<IOException>(service.Flush);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void FailedFlushReportsErrorAndPreservesTheSnapshotForExit()
    {
        using var service = new SettingsService(_directory);
        service.Flush();
        using (var locked = new FileStream(service.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            service.Update(s => s with { ChildSessionNoticeAccepted = true });
            Assert.True(Record.Exception(service.Flush) is IOException or UnauthorizedAccessException);
        }
        service.Dispose();
        using var reader = new SettingsService(_directory);
        Assert.True(reader.Current.ChildSessionNoticeAccepted);
    }

    [Fact]
    public async Task FailedDeferredSaveRetainsTheLatestSnapshotForExit()
    {
        using var service = new SettingsService(_directory);
        Directory.CreateDirectory(service.SettingsPath);
        service.Update(s => s with { Session = s.Session with { DesktopWidth = 3840 } });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(service.SettingsPath + ".tmp")) await Task.Delay(25, timeout.Token);
        Assert.True(Record.Exception(service.Flush) is IOException or UnauthorizedAccessException);
        Directory.Delete(service.SettingsPath);
        service.Dispose();
        using var reader = new SettingsService(_directory);
        Assert.Equal(3840, reader.Current.Session.DesktopWidth);
    }

    [Fact]
    public async Task DeferredSaveFailureIsReportedAndANewChangeRetries()
    {
        using var service = new SettingsService(_directory);
        var blocked = service.SettingsPath + ".tmp";
        Directory.CreateDirectory(blocked);
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.SaveStatusChanged += () =>
        {
            if (service.SaveFailure is { } error) failed.TrySetResult(error);
            else recovered.TrySetResult();
        };
        try
        {
            service.Update(s => s with { Session = s.Session with { DesktopWidth = 3840 } });
            var error = await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.False(File.Exists(service.SettingsPath));
            Directory.Delete(blocked);
            service.Update(s => s with { ChildSessionNoticeAccepted = true });
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(service.SaveFailure);
            using var reader = new SettingsService(_directory);
            Assert.Equal(3840, reader.Current.Session.DesktopWidth);
            Assert.True(reader.Current.ChildSessionNoticeAccepted);
        }
        finally
        {
            if (Directory.Exists(blocked)) Directory.Delete(blocked);
        }
    }

    [Fact]
    public async Task PendingFlushWritesOnlyWhenThereAreUnsavedChanges()
    {
        using var service = new SettingsService(_directory);
        var blocked = service.SettingsPath + ".tmp";
        Directory.CreateDirectory(blocked);
        try
        {
            Assert.True(await service.FlushPendingAsync(TimeSpan.FromSeconds(5)));
            Assert.False(File.Exists(service.SettingsPath));
            service.Update(s => s with { ChildSessionNoticeAccepted = true });
            Assert.True(await Record.ExceptionAsync(() => service.FlushPendingAsync(TimeSpan.FromSeconds(5)))
                is IOException or UnauthorizedAccessException);
            Directory.Delete(blocked);
            Assert.True(await service.FlushPendingAsync(TimeSpan.FromSeconds(5)));
            using var reader = new SettingsService(_directory);
            Assert.True(reader.Current.ChildSessionNoticeAccepted);
            Directory.CreateDirectory(blocked);
            Assert.True(await service.FlushPendingAsync(TimeSpan.FromSeconds(5)));
        }
        finally { if (Directory.Exists(blocked)) Directory.Delete(blocked); }
    }

    [Fact]
    public async Task TimedOutExitSaveJoinsTheSameInFlightWrite()
    {
        using var service = new SettingsService(_directory);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = typeof(SettingsService).GetField("_writeLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        var owner = Task.Run(() =>
        {
            lock (gate)
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test did not release the write lock.");
            }
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            service.Update(s => s with { ChildSessionNoticeAccepted = true });
            Assert.False(await service.FlushPendingAsync(TimeSpan.FromMilliseconds(100)));
            var operation = typeof(SettingsService).GetField("_flushOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service);
            Assert.False(await service.FlushPendingAsync(TimeSpan.FromMilliseconds(100)));
            Assert.Same(operation, typeof(SettingsService).GetField("_flushOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service));
        }
        finally
        {
            release.Set();
            await owner.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(await service.FlushPendingAsync(TimeSpan.FromSeconds(5)));
        using var reader = new SettingsService(_directory);
        Assert.True(reader.Current.ChildSessionNoticeAccepted);
    }

    [Fact]
    public async Task ExitSaveLeavesProtectedSettingsUntouched()
    {
        var path = Path.Combine(_directory, "settings.json");
        const string original = "{ invalid JSON";
        File.WriteAllText(path, original);
        using var service = new SettingsService(_directory);
        service.Update(s => s with { ChildSessionNoticeAccepted = true });
        Assert.True(service.SettingsFileProtected);
        Assert.True(await service.FlushPendingAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void NullSectionsAndCollectionsAreRepairedAndPersisted()
    {
        var path = Path.Combine(_directory, "settings.json");
        File.WriteAllText(path, """
            { "SettingsVersion": 1, "Session": null, "Launch": null,
              "Window": null, "Automation": null }
            """);
        using (var service = new SettingsService(_directory))
        {
            Assert.NotNull(service.Current.Session);
            Assert.NotNull(service.Current.Launch.RecentTargets);
            Assert.NotNull(service.Current.Window);
            Assert.Null(service.Current.LegacyAutomation);
        }
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        foreach (var section in new[] { "Session", "Launch", "Window" })
            Assert.Equal(System.Text.Json.JsonValueKind.Object, json.RootElement.GetProperty(section).ValueKind);
        using var reloaded = new SettingsService(_directory);
        Assert.NotNull(reloaded.Current.Launch.RecentTargets);
    }

    [Fact]
    public void NullPasswordTableDoesNotLoseLegacyPassword()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """
            { "SettingsVersion": 1,
              "Launch": { "RecentTargets": null },
              "Automation": { "AutoLoginPasswords": null,
                "AutoLoginPassword": "legacy", "AutoLoginUserName": " Example " } }
            """);
        using var service = new SettingsService(_directory);
        Assert.Empty(service.Current.Launch.RecentTargets);
        Assert.Equal("legacy", service.Current.LegacyAutomation!.Value.GetProperty("AutoLoginPassword").GetString());
        Assert.Equal(JsonValueKind.Null, service.Current.LegacyAutomation.Value.GetProperty("AutoLoginPasswords").ValueKind);
    }

    [Fact]
    public void FlushAfterDisposeHasNoSideEffects()
    {
        var service = new SettingsService(_directory);
        service.Dispose();
        Assert.Throws<ObjectDisposedException>(service.Flush);
        Assert.False(File.Exists(service.SettingsPath));
    }

    [Fact]
    public async Task DeferredSavePersistsTheLatestChange()
    {
        using var service = new SettingsService(_directory);
        service.Update(s => s with { Session = s.Session with { DesktopWidth = 2560 } });
        service.Update(s => s with { Session = s.Session with { DesktopWidth = 3840 } });
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(service.SettingsPath)) await Task.Delay(25, timeout.Token);
        using var reader = new SettingsService(_directory);
        Assert.Equal(3840, reader.Current.Session.DesktopWidth);
    }

    [Fact]
    public void UpdateAfterDisposeDoesNotPublishOrScheduleSave()
    {
        var service = new SettingsService(_directory);
        service.Dispose();
        var before = service.Current;
        service.Update(_ => throw new InvalidOperationException("Late callback must not execute."));
        Assert.Same(before, service.Current);
        service.Dispose();
        Assert.False(File.Exists(service.SettingsPath));
    }

    [Fact]
    public async Task PublishedSettingsRemainImmutableAndUpdatesAreAtomic()
    {
        using var service = new SettingsService(_directory);
        var before = service.Current;
        using var building = new ManualResetEventSlim();
        using var publish = new ManualResetEventSlim();
        var update = Task.Run(() => service.Update(s =>
        {
            var next = s with { Session = s.Session with { DesktopWidth = 2560 } };
            building.Set();
            Assert.True(publish.Wait(TimeSpan.FromSeconds(10)));
            return next with { Session = next.Session with { DesktopHeight = 1440 },
                Launch = next.Launch with { TargetPath = "target", RecentTargets = ["target"] } };
        }));
        try
        {
            Assert.True(building.Wait(TimeSpan.FromSeconds(10)));
            Assert.Same(before, service.Current);
            Assert.Equal(1920, before.Session.DesktopWidth);
            Assert.Empty(before.Launch.RecentTargets);
        }
        finally { publish.Set(); }
        await update.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2560, service.Current.Session.DesktopWidth);
        Assert.Equal(1440, service.Current.Session.DesktopHeight);
        Assert.Empty(before.Launch.RecentTargets);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)service.Current.Launch.RecentTargets).Add("mutation"));
        service.Flush();
        using var reloaded = new SettingsService(_directory);
        Assert.Equal("target", Assert.Single(reloaded.Current.Launch.RecentTargets));
        Assert.Equal(1440, reloaded.Current.Session.DesktopHeight);
    }

    [Fact]
    public async Task ConcurrentFlushPersistsOneCompleteSnapshot()
    {
        using var service = new SettingsService(_directory);
        service.Update(s => s with { Launch = s.Launch with { TargetPath = "0", RecentTargets = ["0"] } });
        using var start = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            Assert.True(start.Wait(TimeSpan.FromSeconds(10)));
            for (var i = 0; i < 500; i++)
            {
                var target = (i % 4).ToString(System.Globalization.CultureInfo.InvariantCulture);
                service.Update(s => s with { Launch = s.Launch with
                {
                    TargetPath = target,
                    RecentTargets = s.Launch.RecentTargets.RemoveAll(p => p == target).Insert(0, target)
                } });
            }
        });
        start.Set();
        for (var i = 0; i < 100; i++)
        {
            service.Flush();
            var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(service.SettingsPath))!;
            Assert.Equal(saved.Launch.TargetPath, saved.Launch.RecentTargets[0]);
            Assert.InRange(saved.Launch.RecentTargets.Count, 1, 4);
            Assert.All(saved.Launch.RecentTargets, item => Assert.False(string.IsNullOrWhiteSpace(item)));
            Assert.Equal(saved.Launch.RecentTargets.Count, saved.Launch.RecentTargets.Distinct().Count());
        }
        await writer.WaitAsync(TimeSpan.FromSeconds(10));
        service.Flush();
        using var reader = new SettingsService(_directory);
        Assert.Equal(service.Current.Launch.TargetPath, reader.Current.Launch.TargetPath);
    }

    [Fact]
    public void FailedUpdateLeavesThePublishedSnapshotIntact()
    {
        using var service = new SettingsService(_directory);
        var before = service.Current;
        Assert.Throws<ArgumentNullException>(() => service.Update(null!));
        Assert.Throws<InvalidOperationException>(() => service.Update(_ => null!));
        Assert.Throws<IOException>(() => service.Update(s =>
        {
            _ = s with { ChildSessionNoticeAccepted = true };
            throw new IOException("synthetic update failure");
        }));
        Assert.Same(before, service.Current);
        service.Dispose();
        Assert.False(File.Exists(service.SettingsPath));
    }

    [Fact]
    public void PreviouslyDamagedHistoryIsRepairedAndPersisted()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """
            { "SettingsVersion": 1, "Launch": { "RecentTargets":
              ["Target3", "Target2", "target3", null, " ", "4", "5", "6", "7", "8", "9", "10"] } }
            """);
        using (var service = new SettingsService(_directory))
            Assert.Equal(new[] { "Target3", "Target2", "4", "5", "6", "7", "8", "9" }, service.Current.Launch.RecentTargets);
        using var reader = new SettingsService(_directory);
        Assert.Equal(LaunchSettings.MaxRecentTargets, reader.Current.Launch.RecentTargets.Count);
        Assert.DoesNotContain("target3", reader.Current.Launch.RecentTargets);
        Assert.All(reader.Current.Launch.RecentTargets, item => Assert.False(string.IsNullOrWhiteSpace(item)));
    }

    [Fact]
    public void JsonNullRootUsesDefaults()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"), "null");
        using var service = new SettingsService(_directory);
        Assert.Equal(1920, service.Current.Session.DesktopWidth);
    }

    [Fact]
    public void 最近使用列表去重后置顶由界面负责_此处只验证可序列化()
    {
        using (var writer = new SettingsService(_directory))
        {
            writer.Update(s => s with { Launch = s.Launch with { RecentTargets = [@"C:\a.exe", @"C:\b.exe"] } });
            writer.Flush();
        }

        using var reader = new SettingsService(_directory);
        Assert.Equal(2, reader.Current.Launch.RecentTargets.Count);
        Assert.Equal(@"C:\a.exe", reader.Current.Launch.RecentTargets[0]);
    }

    [Fact]
    public void LegacyCredentialDataIsPreservedWithoutActivation()
    {
        var path = Path.Combine(_directory, "settings.json");
        var original = """
            {
              "SettingsVersion": 2,
              "Automation": {
                "AutoLoginEnabled": true,
                "AutoLoginUserName": "ExistingUser",
                "AutoLoginPassword": "legacy-cipher",
                "AutoLoginPasswords": { "User": "cipher-a", "USER": "cipher-b" },
                "OtherLegacySetting": { "value": 42 }
              }
            }
            """;
        File.WriteAllText(path, original);
        using var before = JsonDocument.Parse(original);
        using (var service = new SettingsService(_directory))
        {
            Assert.NotNull(service.Current.LegacyAutomation);
            service.Update(settings => settings with { Session = settings.Session with { Topmost = true } });
            service.Flush();
        }
        using var after = JsonDocument.Parse(File.ReadAllText(path));
        Assert.True(JsonElement.DeepEquals(before.RootElement.GetProperty("Automation"),
            after.RootElement.GetProperty("Automation")));
    }

    [Fact]
    public void 提权自动启动的授权与目标程序绑定()
    {
        var path = @"C:\Games\game.exe";
        var consent = ElevatedLaunchConsent.Issue(path, "--windowed");

        Assert.NotNull(consent);
        Assert.True(ElevatedLaunchConsent.IsValid(consent, path, "--windowed"));

        Assert.True(ElevatedLaunchConsent.IsValid(consent, @"C:\games\GAME.EXE", "--windowed"));

        Assert.False(ElevatedLaunchConsent.IsValid(consent, @"C:\Games\other.exe", "--windowed"));
        Assert.False(ElevatedLaunchConsent.IsValid(consent, path, "--fullscreen"));
        Assert.False(ElevatedLaunchConsent.IsValid(null, path, "--windowed"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using DesktopTwin.Models;

namespace DesktopTwin.Services;

public sealed class SettingsService : IDisposable
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(800);
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _syncRoot = new();
    private readonly object _writeLock = new();
    private volatile AppSettings _current;
    private readonly Timer _saveTimer;
    private AppSettings? _persisted;
    private bool _disposed;
    private bool _migrated;

    public SettingsService(string? settingsDirectory = null)
    {
        SettingsDirectory = settingsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DesktopTwin");
        SettingsPath = Path.Combine(SettingsDirectory, "settings.json");
        _saveTimer = new Timer(OnSaveTimerElapsed, state: null, Timeout.Infinite, Timeout.Infinite);
        _current = Load();
        _persisted = _migrated ? null : _current;

        if (_migrated)
        {
            ScheduleSave();
        }
    }

    public AppSettings Current => _current;

    public string SettingsDirectory { get; }

    public string SettingsPath { get; }

    public bool SettingsFileProtected { get; private set; }

    public void Update(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_syncRoot)
        {
            if (_disposed) return;
            var next = change(_current) ?? throw new InvalidOperationException("A settings update must return a snapshot.");
            if (ReferenceEquals(next, _current)) return;
            _current = next;
            if (!SettingsFileProtected) ScheduleSave();
        }
    }

    private void ScheduleSave()
    {
        _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
    }

    public void Flush()
    {
        lock (_writeLock)
        {
            AppSettings snapshot;
            lock (_syncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
                snapshot = _current;
            }
            WriteToDisk(snapshot);
        }
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            AppSettings? snapshot;
            lock (_syncRoot)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = ReferenceEquals(_persisted, _current) ? null : _current;
                _saveTimer.Dispose();
            }
            if (snapshot is not null) TryWriteToDisk(snapshot);
        }
    }

    private void OnSaveTimerElapsed(object? state)
    {
        lock (_writeLock)
        {
            AppSettings snapshot;
            lock (_syncRoot)
            {
                if (_disposed || ReferenceEquals(_persisted, _current)) return;
                snapshot = _current;
            }
            TryWriteToDisk(snapshot);
        }
    }

    private AppSettings Load()
    {
        try
        {
            var json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions)
                ?? throw new JsonException("Settings must be a JSON object.");

            if (settings.SettingsVersion > AppSettings.CurrentVersion)
            {
                SettingsFileProtected = true;
                AppLog.Warn($"设置文件来自较新版本，已禁止覆盖：{SettingsPath}");
            }

            _migrated = AppSettingsNormalizer.NormalizeAndMigrate(ref settings);
            if (SettingsFileProtected) _migrated = false;
            return settings;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AppSettings { SettingsVersion = AppSettings.CurrentVersion };
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or JsonException)
        {
            SettingsFileProtected = true;
            AppLog.Warn($"读取设置失败，保留原文件并使用默认设置：{SettingsPath}", exception);
            return new AppSettings { SettingsVersion = AppSettings.CurrentVersion };
        }
    }

    private void TryWriteToDisk(AppSettings snapshot)
    {
        try
        {
            WriteToDisk(snapshot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"保存设置失败：{SettingsPath}", exception);
        }
    }

    private void WriteToDisk(AppSettings snapshot)
    {
        if (SettingsFileProtected)
            throw new IOException("设置文件受保护，当前更改不能保存；请修复文件或使用较新版本后重新启动。");
        Directory.CreateDirectory(SettingsDirectory);
        var temporaryPath = SettingsPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(snapshot, SerializerOptions));
        File.Move(temporaryPath, SettingsPath, overwrite: true);
        lock (_syncRoot) _persisted = snapshot;
    }
}

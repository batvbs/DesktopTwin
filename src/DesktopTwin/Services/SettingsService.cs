using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Models;

namespace DesktopTwin.Services;

public sealed class SettingsService : IDisposable
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);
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
    private bool _retryAttempted;
    private Exception? _saveFailure;
    private Task? _flushOperation;

    internal event Action? SaveStatusChanged;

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

    internal Exception? SaveFailure => Volatile.Read(ref _saveFailure);

    internal bool HasPendingChanges
    {
        get { lock (_syncRoot) return !SettingsFileProtected && !ReferenceEquals(_persisted, _current); }
    }

    public void Update(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_syncRoot)
        {
            if (_disposed) return;
            var next = change(_current) ?? throw new InvalidOperationException("A settings update must return a snapshot.");
            if (ReferenceEquals(next, _current)) return;
            _current = next;
            _retryAttempted = false;
            if (!SettingsFileProtected) ScheduleSave();
        }
    }

    private void ScheduleSave()
    {
        _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
    }

    public void Flush() => FlushCore(pendingOnly: false);

    internal void FlushPending() => FlushCore(pendingOnly: true);

    internal async Task<bool> FlushPendingAsync(TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (true)
        {
            Task operation;
            lock (_syncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_flushOperation is { IsCompleted: true } completed)
                {
                    _ = completed.Exception;
                    _flushOperation = null;
                }
                if ((SettingsFileProtected || ReferenceEquals(_persisted, _current)) && _flushOperation is null)
                    return true;
                operation = _flushOperation ??= Task.Run(FlushPending);
            }
            try { await operation.WaitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return false; }
        }
    }

    internal static bool IsSaveFailure(Exception error) => error is IOException or UnauthorizedAccessException;

    private void FlushCore(bool pendingOnly)
    {
        var notify = false;
        try
        {
            lock (_writeLock)
            {
                AppSettings snapshot;
                lock (_syncRoot)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (pendingOnly && (SettingsFileProtected || ReferenceEquals(_persisted, _current))) return;
                    _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    snapshot = _current;
                }
                try
                {
                    WriteToDisk(snapshot);
                    notify = SetSaveFailure(null);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    notify = SetSaveFailure(error);
                    throw;
                }
            }
        }
        finally { if (notify) SaveStatusChanged?.Invoke(); }
    }

    public void Dispose()
    {
        var notify = false;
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
            if (snapshot is not null) _ = TryWriteToDisk(snapshot, out notify);
        }
        if (notify) SaveStatusChanged?.Invoke();
    }

    private void OnSaveTimerElapsed(object? state)
    {
        bool notify;
        lock (_writeLock)
        {
            AppSettings snapshot;
            lock (_syncRoot)
            {
                if (_disposed || ReferenceEquals(_persisted, _current)) return;
                snapshot = _current;
            }
            if (!TryWriteToDisk(snapshot, out notify))
            {
                lock (_syncRoot)
                {
                    if (!_retryAttempted && ReferenceEquals(_current, snapshot))
                    {
                        _retryAttempted = true;
                        _saveTimer.Change(RetryDelay, Timeout.InfiniteTimeSpan);
                    }
                }
            }
        }
        if (notify) SaveStatusChanged?.Invoke();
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

    private bool TryWriteToDisk(AppSettings snapshot, out bool notify)
    {
        try
        {
            WriteToDisk(snapshot);
            notify = SetSaveFailure(null);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"保存设置失败：{SettingsPath}", exception);
            notify = SetSaveFailure(exception);
            return false;
        }
    }

    private bool SetSaveFailure(Exception? failure)
    {
        var previous = Interlocked.Exchange(ref _saveFailure, failure);
        return (previous is null) != (failure is null);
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

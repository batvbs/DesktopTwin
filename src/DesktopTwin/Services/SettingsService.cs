using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using DesktopTwin.Models;

namespace DesktopTwin.Services;

/// <summary>
/// 设置读写服务。
///
/// 写盘采用「延迟合并 + 显式冲刷」策略：界面上的每次开关都会调用 <see cref="SaveSoon"/>，
/// 800 毫秒内的连续改动只写一次盘；需要立刻落盘的场景（例如在分身里启动新进程前）调用 <see cref="Flush"/>。
/// </summary>
public sealed class SettingsService : IDisposable
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan DeferredSaveRetryDelay = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _syncRoot = new();
    private readonly Timer _saveTimer;
    private bool _savePending;
    private bool _disposed;
    private bool _migrated;
    private bool _legacyTokenMigrationPending;
    private bool _recoveryPendingDelete;

    /// <summary>
    /// 创建设置服务并立即加载已有配置。
    /// </summary>
    /// <param name="settingsDirectory">
    /// 设置目录。默认 <c>%AppData%\DesktopTwin</c>；传入其他路径主要用于测试。
    /// </param>
    public SettingsService(string? settingsDirectory = null)
    {
        SettingsDirectory = settingsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DesktopTwin");
        SettingsPath = Path.Combine(SettingsDirectory, "settings.json");
        RecoveryPath = SettingsPath + ".recovery";

        _saveTimer = new Timer(OnSaveTimerElapsed, state: null, Timeout.Infinite, Timeout.Infinite);
        Current = Load();

        // MCP 关闭时不检查令牌目录，也不阻止设置写回；旧令牌随设置文件
        // 一起丢弃是可接受的风险。MCP 启用时才做迁移/安全修复。
        if (Current.Mcp.Enabled)
        {
            try
            {
                if (McpSecretStore.IsSafeToken(McpTokenStore.TryReadLegacyToken(SettingsPath)))
                {
                    var migrated = McpTokenStore.Ensure(
                        SettingsPath,
                        createIfMissing: false);
                    if (!McpSecretStore.IsSafeToken(migrated.Token))
                    {
                        _legacyTokenMigrationPending = true;
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                                                  and not StackOverflowException)
            {
                _legacyTokenMigrationPending = true;
                AppLog.Warn("迁移旧 MCP 令牌失败，暂缓重写设置文件。", exception);
            }
        }

        // 上次退出时因令牌迁移失败而暂缓的设置编辑保存在独立恢复文件里。
        if (TryRestoreRecovery())
        {
            SaveSoon();
        }

        ApplyStagedWorkspaceConfiguration();

        // 迁移过就立刻写回，否则每次启动都要再迁一遍，而且用户看到的是被临时改过的值。
        if (_migrated)
        {
            SaveSoon();
        }
    }

    /// <summary>
    /// 当前生效的设置对象。界面直接改它的属性，然后调用 <see cref="SaveSoon"/>。
    /// </summary>
    public AppSettings Current { get; private set; }

    /// <summary>
    /// 设置文件所在目录。
    /// </summary>
    public string SettingsDirectory { get; }

    /// <summary>
    /// 设置文件完整路径。
    /// </summary>
    public string SettingsPath { get; }

    /// <summary>令牌迁移暂缓时保存本次运行设置的恢复文件。</summary>
    private string RecoveryPath { get; }

    /// <summary>
    /// 标记有改动，稍后合并写盘。
    /// </summary>
    public void SaveSoon()
    {
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _savePending = true;
            _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// 在保存锁内修改启动目标列表。计时器会在同一把锁内序列化 Current，
    /// 避免 UI 的 Add/Remove 与写盘枚举重叠。
    /// </summary>
    public void UpdateLaunchTargets(Action<List<LaunchTarget>> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            update(Current.Launch.Targets);
            _savePending = true;
            _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// 立即写盘，用于「改完马上就要被别的进程读到」的场景。
    /// </summary>
    public bool Flush()
    {
        lock (_syncRoot)
        {
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            var written = WriteToDisk();
            _savePending = !written;
            if (!written)
            {
                _saveTimer.Change(DeferredSaveRetryDelay, Timeout.InfiniteTimeSpan);
            }

            return written;
        }
    }

    /// <summary>
    /// 停止计时器并做最后一次写盘。
    /// </summary>
    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_savePending)
            {
                try
                {
                    if (!WriteToDisk())
                    {
                        // 旧令牌迁移暂缓时不能重写 settings.json；把不含令牌
                        // 的当前设置写入独立恢复文件，下次启动时补写。
                        if (!TryWriteRecovery())
                        {
                            AppLog.Warn($"退出时保存设置未完成：{SettingsPath}");
                        }
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException
                                                      and not StackOverflowException)
                {
                    AppLog.Warn($"退出时保存设置失败：{SettingsPath}", exception);
                    _ = TryWriteRecovery();
                }

                _savePending = false;
            }

            _saveTimer.Dispose();
        }
    }

    private void OnSaveTimerElapsed(object? state)
    {
        lock (_syncRoot)
        {
            if (_disposed || !_savePending)
            {
                return;
            }

            try
            {
                if (WriteToDisk())
                {
                    _savePending = false;
                }
                else
                {
                    // 旧令牌迁移仍未成功：保留待写标记并稍后重试，
                    // 避免 Dispose 时误以为没有改动而丢掉本次设置。
                    _saveTimer.Change(DeferredSaveRetryDelay, Timeout.InfiniteTimeSpan);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                                                  and not StackOverflowException)
            {
                // 计时器回调里的异常会逃到线程池；保存失败只记录，不能让进程退出。
                _savePending = false;
                AppLog.Warn($"保存设置失败：{SettingsPath}", exception);
            }
        }
    }

    private string StagedWorkspacePath => Path.Combine(SettingsDirectory, "workspace.pending.json");

    internal void StageWorkspaceConfiguration(PortableWorkspaceConfiguration configuration)
    {
        Directory.CreateDirectory(SettingsDirectory);
        var temporary = StagedWorkspacePath + ".tmp";
        configuration.Write(temporary);
        File.Move(temporary, StagedWorkspacePath, overwrite: true);
    }

    private void ApplyStagedWorkspaceConfiguration()
    {
        if (!File.Exists(StagedWorkspacePath))
            return;
        try
        {
            var configuration = PortableWorkspaceConfiguration.Read(StagedWorkspacePath);
            configuration.ApplyTo(Current);
            if (!_legacyTokenMigrationPending && WriteToDisk())
                File.Delete(StagedWorkspacePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Warn("应用暂存工作空间配置失败。", error);
        }
    }

    private AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new AppSettings { SettingsVersion = AppSettings.CurrentVersion };
            }

            var json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions)
                ?? new AppSettings { SettingsVersion = AppSettings.CurrentVersion };

            _migrated = Migrate(settings);
            return settings;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or JsonException)
        {
            if (exception is JsonException)
            {
                BackupCorruptSettings();
                _legacyTokenMigrationPending = false;
                _migrated = true;
            }

            AppLog.Warn($"读取设置失败，已回退到默认设置：{SettingsPath}", exception);
            return new AppSettings { SettingsVersion = AppSettings.CurrentVersion };
        }
    }

    /// <summary>
    /// 把旧版本写下的设置迁移到当前默认值。
    ///
    /// 默认值一改，旧文件里存的仍是按旧默认值记下的值——用户升级后看不到任何变化。
    /// 所以凡是「改默认值」都要在这里补一条迁移，并把 <see cref="AppSettings.CurrentVersion"/> 加一。
    /// </summary>
    /// <returns>有改动时返回 true，调用方据此立刻写回。</returns>
    private static bool Migrate(AppSettings settings)
    {
        var changed = false;

        // 反序列化后可能为 null（JSON 里显式写了 "Session": null），先补齐再谈迁移。
        // 这一步不能放在版本判断之后：已是当前版本的文件照样可能带着 null。
        if (settings.Session is null)
        {
            settings.Session = new SessionSettings();
            changed = true;
        }

        if (settings.Automation is null)
        {
            settings.Automation = new AutomationSettings();
            changed = true;
        }

        if (settings.Workspace is null)
        {
            settings.Workspace = new WorkspaceSettings();
            changed = true;
        }

        if (settings.Mcp is null)
        {
            settings.Mcp = new McpSettings();
            changed = true;
        }

        if (settings.Launch is null)
        {
            settings.Launch = new LaunchSettings();
            changed = true;
        }

        // 非空引用注解不会阻止 JSON 把集合显式写成 null；补齐后再进入
        // 版本判断，避免 Targets.Count / RecentTargets.Clear 直接 NRE。
        if (settings.Launch.Targets is null)
        {
            settings.Launch.Targets = [];
            changed = true;
        }

        // JSON 里的 [null] 会让集合非空，但消费方仍会在 target.LaunchOnConnect
        // 处 NRE；加载时就丢弃空元素，并标记需要写回修复。
        if (settings.Launch.Targets.RemoveAll(target => target is null) > 0)
        {
            changed = true;
        }

        if (settings.Launch.RecentTargets is null)
        {
            settings.Launch.RecentTargets = [];
            changed = true;
        }

        if (settings.Launch.RecentTargets.RemoveAll(string.IsNullOrWhiteSpace) > 0)
        {
            changed = true;
        }

        if (settings.SettingsVersion >= AppSettings.CurrentVersion)
        {
            return changed;
        }

        // v1：画面显示比例默认值由「自适应缩放」改为 1:1。
        if (settings.SettingsVersion < 1)
        {
            settings.Session.SmartSizing = false;
        }

        // v2：启动项隔离改为默认不启用（StartupAppsEnabled 默认开启）。
        // 旧文件里没有这一项，反序列化后是 false——按新默认改回 true，
        // 避免升级后悄悄开始关闭用户的开机自启动项。
        if (settings.SettingsVersion < 2)
        {
            settings.Session.StartupAppsEnabled = true;
        }

        // v3：单目标启动设置迁移为多目标列表；旧字段清空，避免两套数据并存。
        if (settings.SettingsVersion < 3)
        {
            var launch = settings.Launch;
            if (launch.Targets.Count == 0 && !string.IsNullOrWhiteSpace(launch.TargetPath))
            {
                launch.Targets.Add(new LaunchTarget
                {
                    Path = launch.TargetPath!,
                    Arguments = launch.TargetArguments,
                    RunAsAdministrator = launch.RunAsAdministrator,
                    LaunchOnConnect = launch.AutoLaunchOnConnect ?? true,
                    ElevatedLaunchConsent = launch.ElevatedAutoLaunchConsent
                });
            }

            launch.TargetPath = null;
            launch.TargetArguments = string.Empty;
            launch.AutoLaunchOnConnect = null;
            launch.RunAsAdministrator = false;
            launch.ElevatedAutoLaunchConsent = null;
            launch.RecentTargets.Clear();
        }

        // 旧版的 true 是共享启动项处理模式的默认值。升级为分身专属模式时启用抑制。
        if (settings.SettingsVersion < 4)
        {
            settings.Session.StartupAppsEnabled = false;
        }

        settings.SettingsVersion = AppSettings.CurrentVersion;
        return true;
    }

    private void BackupCorruptSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return;
            }

            var backup = SettingsPath + ".corrupt-"
                         + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            File.Move(SettingsPath, backup);
            AppLog.Warn($"设置文件已损坏，已备份为 {backup}。");
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException)
        {
            AppLog.Warn("备份损坏的设置文件失败。", exception);
        }
    }

    private bool TryWriteRecovery()
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            var temporaryPath = RecoveryPath + ".tmp";
            File.WriteAllText(
                temporaryPath,
                JsonSerializer.Serialize(Current, SerializerOptions));
            File.Move(temporaryPath, RecoveryPath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or InvalidOperationException)
        {
            AppLog.Warn($"写入设置恢复文件失败：{RecoveryPath}", exception);
            return false;
        }
    }

    private bool TryRestoreRecovery()
    {
        if (!File.Exists(RecoveryPath))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(RecoveryPath);
            var recovered = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            if (recovered is null)
            {
                File.Delete(RecoveryPath);
                return false;
            }

            _migrated |= Migrate(recovered);
            Current = recovered;
            _recoveryPendingDelete = true;
            AppLog.Info("已从设置恢复文件载入上次退出时未保存的设置。");
            return true;
        }
        catch (JsonException exception)
        {
            // 只有确认格式损坏才隔离；暂时读不到时保留文件，下一轮重试。
            AppLog.Warn($"设置恢复文件内容损坏，已隔离：{RecoveryPath}", exception);
            try
            {
                File.Delete(RecoveryPath);
            }
            catch
            {
            }

            return false;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException)
        {
            // 共享冲突或权限问题不代表内容损坏，不能删除唯一的新设置。
            AppLog.Warn($"暂时无法读取设置恢复文件，保留待重试：{RecoveryPath}", exception);
            return false;
        }
    }

    private bool WriteToDisk()
    {
        // 旧令牌尚未安全迁移时不要写回：序列化会丢掉 [JsonIgnore] 的 AccessToken，
        // 用户现有的 MCP 客户端会失去凭据。迁移成功后这里会自然放行。
        if (_legacyTokenMigrationPending && !TryCompleteLegacyTokenMigration())
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(SettingsDirectory);

            // 先写临时文件再替换，避免写到一半被中断后留下损坏的 settings.json。
            var temporaryPath = SettingsPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(Current, SerializerOptions));
            File.Move(temporaryPath, SettingsPath, overwrite: true);
            if (_recoveryPendingDelete)
            {
                try
                {
                    File.Delete(RecoveryPath);
                    _recoveryPendingDelete = false;
                }
                catch (Exception exception) when (exception is IOException
                                                      or UnauthorizedAccessException)
                {
                    // 删除失败时用当前设置覆盖恢复文件，避免下次启动
                    // 回放已经退役的旧快照。
                    try
                    {
                        File.WriteAllText(
                            RecoveryPath,
                            JsonSerializer.Serialize(Current, SerializerOptions));
                        _recoveryPendingDelete = false;
                    }
                    catch (Exception overwriteException) when (overwriteException is IOException
                                                                    or UnauthorizedAccessException)
                    {
                        AppLog.Warn(
                            $"删除或更新设置恢复文件失败：{RecoveryPath}",
                            overwriteException);
                    }

                    AppLog.Warn($"删除设置恢复文件失败：{RecoveryPath}", exception);
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or InvalidOperationException)
        {
            // 写盘失败必须让调用方知道；Flush/Dispose 据此保留待写状态，
            // 启动流程也不会让目标程序读到旧设置。
            AppLog.Warn($"保存设置失败：{SettingsPath}", exception);
            return false;
        }
    }

    /// <summary>
    /// 重试把 settings.json 里的旧令牌迁移到独立令牌文件。
    /// 只有确认旧令牌已经安全落盘（或本来就不存在）才允许重写设置文件。
    /// </summary>
    private bool TryCompleteLegacyTokenMigration()
    {
        if (!Current.Mcp.Enabled)
        {
            // MCP 关闭时不检查令牌目录；允许直接写回设置。
            _legacyTokenMigrationPending = false;
            return true;
        }

        try
        {
            if (!McpSecretStore.IsSafeToken(McpTokenStore.TryReadLegacyToken(SettingsPath)))
            {
                _legacyTokenMigrationPending = false;
                return true;
            }

            var migrated = McpTokenStore.Ensure(SettingsPath, createIfMissing: false);
            if (!McpSecretStore.IsSafeToken(migrated.Token))
            {
                // 目录修复期间没有生成新令牌；旧令牌仍在 settings.json，
                // 继续阻止写回，等 MCP 启用后再完成迁移。
                _legacyTokenMigrationPending = true;
                return false;
            }

            _legacyTokenMigrationPending = false;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            AppLog.Warn("旧 MCP 令牌仍未迁移成功，继续保留设置文件中的令牌。", exception);
            return false;
        }
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;
using Microsoft.Win32;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

/// <summary>
/// 环境问题的一键修复。
///
/// 与检测（<see cref="ChildSessionEnvironmentCheck"/>）分开实现，是为了让「看」和「改」
/// 各自可以被独立审查——这里的每个方法都会真实改动系统设置。
///
/// 几条硬约束（改这里之前请先读一遍）：
/// 1. 只改注册表 / 服务；重启服务或电脑必须由用户在「重启…」里显式选择；
/// 2. 改之前备份原值，改之后回读确认；
/// 3. 重启服务之前检查有没有活动会话；有活动会话时只写配置并标记待重启，不停止服务；
/// 4. 需要重启才生效的修复，必须在返回消息里说清楚。
/// </summary>
public static partial class EnvironmentFixer
{
    /// <summary>
    /// 修复结果。
    /// </summary>
    /// <param name="Success">是否成功。</param>
    /// <param name="Message">给用户看的一句话说明。</param>
    /// <param name="PendingRestart">
    /// 配置已写入，但要等重启远程桌面服务或电脑后才生效。
    /// 这类结果算成功，但界面上不能当成「已完全生效」。
    /// </param>
    public sealed record Result(bool Success, string Message, bool PendingRestart = false);

    /// <summary>
    /// 是否有已写入、但还没生效的修复。
    ///
    /// 用文件而不是内存标记：重启服务会让当前进程结束，下次打开面板时还要能看到提示。
    /// 重启任务成功或回滚后会删除这个标记。
    /// </summary>
    internal static bool HasPendingRestart =>
        File.Exists(RepairRestartPaths.PendingMarker);

    /// <summary>
    /// 在改注册表之前导出旧值，供重启失败时自动回滚。
    /// 只写候选文件，不标记「待重启」——真正需要重启时才由 <see cref="MarkPendingRestart"/> 提升。
    /// </summary>
    private static void PreparePendingRestart()
    {
        try
        {
            var root = RepairRestartPaths.EnsureRoot();
            var directory = Path.Combine(
                root,
                "pending-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            Directory.CreateDirectory(directory);
            RepairRestartPaths.Harden(directory);

            var regBackup = Path.Combine(directory, "TermService.reg");
            var paramsBackup = Path.Combine(directory, "TermService.Parameters.reg");
            var regExported = TryExportRegistry(
                @"HKLM\SYSTEM\CurrentControlSet\Services\TermService",
                regBackup);
            var paramsExported = TryExportRegistry(
                @"HKLM\SYSTEM\CurrentControlSet\Services\TermService\Parameters",
                paramsBackup);

            var state = new PendingRestartState(
                DateTime.Now.ToString("o"),
                regExported ? regBackup : null,
                paramsExported ? paramsBackup : null);

            File.WriteAllText(
                RepairRestartPaths.PendingCandidate,
                JsonSerializer.Serialize(state));
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or PlatformNotSupportedException
                                              or System.Security.AccessControl.PrivilegeNotHeldException)
        {
            AppLog.Warn("备份待重启修改的旧值失败。", exception);
        }
    }

    private static void MarkPendingRestart()
    {
        try
        {
            if (File.Exists(RepairRestartPaths.PendingCandidate))
            {
                File.Move(
                    RepairRestartPaths.PendingCandidate,
                    RepairRestartPaths.PendingMarker,
                    overwrite: true);
                return;
            }

            // 备份失败时仍然标记待重启；回滚只能退到任务开始时导出的快照。
            File.WriteAllText(
                RepairRestartPaths.PendingMarker,
                JsonSerializer.Serialize(new PendingRestartState(
                    DateTime.Now.ToString("o"),
                    null,
                    null)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("写入待重启标记失败。", exception);
        }
    }

    private static bool TryExportRegistry(string key, string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "reg.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList =
                {
                    "export",
                    key,
                    path,
                    "/y"
                }
            });

            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(15_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is InvalidOperationException
                                                      or System.ComponentModel.Win32Exception)
                {
                    // 已退出。
                }

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                              or InvalidOperationException
                                              or IOException)
        {
            AppLog.Warn("导出注册表备份失败。", exception);
            return false;
        }
    }

    /// <summary>重启服务/电脑的任务已经接管，恢复提示由任务结果决定。</summary>
    internal static void ClearPendingRestart()
    {
        try
        {
            File.Delete(RepairRestartPaths.PendingMarker);
            File.Delete(RepairRestartPaths.PendingCandidate);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("删除待重启标记失败。", exception);
        }
    }

    /// <summary>
    /// 生成「配置已写入，重启后生效」的结果，并记下待生效状态。
    /// </summary>
    private static Result PendingRestartResult(string messageKey, string? backupPath = null)
    {
        MarkPendingRestart();

        var message = Locale.Get(messageKey);
        if (backupPath is not null)
        {
            message += Locale.Format("Fix.BackupSaved", backupPath);
        }

        return new Result(true, message, PendingRestart: true);
    }

    /// <summary>
    /// 对指定问题执行一键修复。不支持自动修复的问题返回失败并说明原因。
    /// </summary>
    /// <param name="issueId">问题标识，见 <see cref="ChildSessionEnvironmentCheck.Collect"/>。</param>
    /// <param name="cancellationToken">取消标记。</param>
    public static Task<Result> FixAsync(string issueId, CancellationToken cancellationToken)
    {
        return Task.Run(() => Fix(issueId, cancellationToken), cancellationToken);
    }

    private static Result Fix(string issueId, CancellationToken cancellationToken)
    {
        switch (issueId)
        {
            case "termservice-stopped":
                return FixTermServiceStopped();

            case "termservice-disabled":
                return FixTermServiceDisabled();

            case "rdp-disabled":
                return FixRdpDisabled(cancellationToken);

            case "rdp-wrapper":
                return FixRdpWrapper(cancellationToken);

            case "hello-only":
                return FixHelloOnly();

            case "termservice-dll-type":
                return FixServiceDllType(cancellationToken);

            case "termservice-key-broken":
                return FixServiceKey(cancellationToken);

            case "rdp-tool-persistence":
                return FixToolPersistence();

            case "rdp-security-downgraded":
                return FixRdpSecurity();

            case "termsrv-dll-tampered":
                return FixTermsrvDll(cancellationToken);

            default:
                return new Result(false, Locale.Get("Fix.NoAutoFix"));
        }
    }

    /// <summary>
    /// 启动停止的 TermService。
    /// </summary>
    private static Result FixTermServiceStopped()
    {
        if (!ServiceNativeMethods.TryStart("TermService", out var error))
        {
            return new Result(false, error);
        }

        return new Result(true, Locale.Get("Fix.ServiceStarted"));
    }

    /// <summary>
    /// 把被禁用的 TermService 改回「手动」并启动。
    /// </summary>
    private static Result FixTermServiceDisabled()
    {
        if (!ServiceNativeMethods.TrySetStartTypeToManual("TermService", out var configError))
        {
            return new Result(false, configError);
        }

        if (!ServiceNativeMethods.TryStart("TermService", out var startError))
        {
            return new Result(false, Locale.Format("Fix.StartTypeChangedButError", startError));
        }

        return new Result(true, Locale.Get("Fix.StartTypeChanged"));
    }

    /// <summary>
    /// 打开远程桌面主机：fDenyTSConnections 改 0，然后重启 TermService 让监听器生效。
    /// </summary>
    private static Result FixRdpDisabled(CancellationToken cancellationToken)
    {
        // 组策略下发时改本机值没有意义，直接拒绝，避免造成「改过了但没用」的错觉。
        var policyValue = ChildSessionEnvironmentCheck.ReadInt(
            RegistryHive.LocalMachine,
            ChildSessionEnvironmentCheck.TerminalServerPolicyRegistryPath,
            "fDenyTSConnections");
        if (policyValue is not null)
        {
            return new Result(false, Locale.Get("Fix.GroupPolicyOverrides"));
        }

        PreparePendingRestart();

        if (!TryWriteDword(
                ChildSessionEnvironmentCheck.TerminalServerRegistryPath,
                "fDenyTSConnections",
                0,
                out var writeError))
        {
            ClearPendingRestart();
            return new Result(false, writeError);
        }

        // 回读确认：写入成功不等于生效。
        var after = ChildSessionEnvironmentCheck.ReadInt(
            RegistryHive.LocalMachine,
            ChildSessionEnvironmentCheck.TerminalServerRegistryPath,
            "fDenyTSConnections");
        if (after != 0)
        {
            ClearPendingRestart();
            return new Result(false, Locale.Get("Fix.RegistryReadBackNotZero"));
        }

        if (HasActiveNonConsoleSession())
        {
            return PendingRestartResult("Fix.PendingRestart.RdpEnabled");
        }

        var restart = RestartTermService(cancellationToken);
        if (restart.Success)
        {
            ClearPendingRestart();
            return new Result(true, Locale.Get("Fix.RdpEnabledNeedRestart"));
        }

        if (HasActiveNonConsoleSession())
        {
            return PendingRestartResult("Fix.PendingRestart.RdpEnabled");
        }

        // 服务没起来：保留旧值备份和待重启标记，用户可以再用「重启…」重试/回滚。
        MarkPendingRestart();
        return new Result(false, Locale.Format("Fix.RdpRestoreFailed", restart.Message));
    }

    /// <summary>
    /// 还原被补丁接管的 TermService：备份 → 改回原生 DLL → 停用自动更新任务 → 重启服务。
    /// </summary>
    private static Result FixRdpWrapper(CancellationToken cancellationToken)
    {
        var current = ChildSessionEnvironmentCheck.ReadServiceDll();
        if (!ChildSessionEnvironmentCheck.IsServiceDllHijacked(current))
        {
            return new Result(true, Locale.Get("Fix.AlreadyNativeDll"));
        }

        PreparePendingRestart();
        var backupPath = WriteBackup(current);

        if (!TryWriteString(
                ChildSessionEnvironmentCheck.TermServiceParametersRegistryPath,
                "ServiceDll",
                ChildSessionEnvironmentCheck.GetNativeServiceDllPath(),
                RegistryValueKind.ExpandString,
                out var writeError))
        {
            ClearPendingRestart();
            return new Result(false, writeError);
        }

        var after = ChildSessionEnvironmentCheck.ReadServiceDll();
        if (ChildSessionEnvironmentCheck.IsServiceDllHijacked(after))
        {
            ClearPendingRestart();
            return new Result(false, Locale.Get("Fix.RegistryStillForeignDll"));
        }

        // 先断持久化再重启服务：这类工具的开机任务会在下次启动时把 DLL 写回去，
        // 不清理它们，这次修复看起来成功了，用户重启后又是坏的。
        var persistence = FixToolPersistence();

        if (HasActiveNonConsoleSession())
        {
            var pending = PendingRestartResult("Fix.PendingRestart.RdpWrapper", backupPath);
            return pending with { Message = pending.Message + " " + persistence.Message };
        }

        var restart = RestartTermService(cancellationToken);

        if (!restart.Success)
        {
            if (HasActiveNonConsoleSession())
            {
                var pending = PendingRestartResult("Fix.PendingRestart.RdpWrapper", backupPath);
                return pending with { Message = pending.Message + " " + persistence.Message };
            }

            // 服务没起来：保留旧值备份和待重启标记，用户可以再用「重启…」重试/回滚。
            MarkPendingRestart();
            return new Result(false, Locale.Format("Fix.RestoreFailed", restart.Message));
        }

        ClearPendingRestart();
        var message = Locale.Get("Fix.RestoredNative");
        message += " " + persistence.Message;
        message += backupPath is null
            ? string.Empty
            : Locale.Format("Fix.BackupSaved", backupPath);
        message += Locale.Get("Fix.ConcurrentGone");

        return new Result(true, message);
    }

    /// <summary>
    /// 关闭「仅允许 Windows Hello 登录」。改完需要用户自己注销或重启才生效。
    /// </summary>
    private static Result FixHelloOnly()
    {
        if (!TryWriteDword(
                ChildSessionEnvironmentCheck.PasswordLessRegistryPath,
                "DevicePasswordLessBuildVersion",
                0,
                out var error))
        {
            return new Result(false, error);
        }

        var after = ChildSessionEnvironmentCheck.ReadInt(
            RegistryHive.LocalMachine,
            ChildSessionEnvironmentCheck.PasswordLessRegistryPath,
            "DevicePasswordLessBuildVersion");
        if (after == ChildSessionEnvironmentCheck.PasswordLessHelloOnlyValue)
        {
            return new Result(false, Locale.Get("Fix.RegistryStillTwo"));
        }

        return new Result(
            true,
            Locale.Get("Fix.HelloOnlyOff"));
    }

    /// <summary>
    /// 重启 TermService。先确认没有活动会话，避免打断正在用的分身。
    /// </summary>
    private static Result RestartTermService(CancellationToken cancellationToken)
    {
        if (HasActiveNonConsoleSession())
        {
            return new Result(
                false,
                Locale.Get("Fix.SessionsRunning"));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!ServiceNativeMethods.TryStop("TermService", out var stopError))
        {
            return new Result(false, Locale.Format("Fix.StopFailed", stopError));
        }

        if (!ServiceNativeMethods.TryStart("TermService", out var startError))
        {
            return new Result(false, Locale.Format("Fix.RestartFailed", startError));
        }

        return new Result(true, Locale.Get("Fix.ServiceRestarted"));
    }

    /// <summary>
    /// 是否存在除 Console 之外的活动会话。
    /// </summary>
    private static bool HasActiveNonConsoleSession()
    {
        // 枚举失败时不能当成「没有远程会话」：需要重启 TermService 的修复一旦误判，
        // 在 Server 上可能直接断开唯一的远程入口。宁可拒绝修复（fail closed）。
        if (!ChildSessionNativeMethods.TryEnumerateSessions(out var sessions))
        {
            AppLog.Warn("枚举本机会话失败，按存在活动会话处理，跳过需要重启服务的修复。");
            return true;
        }

        var console = ChildSessionNativeMethods.TryGetConsoleSessionId(sessions);

        foreach (var session in sessions)
        {
            if (session.SessionId == console)
            {
                continue;
            }

            if (session.SessionId == 0)
            {
                continue;
            }

            if (session.State == 0)
            {
                return true;
            }
        }

        return false;
    }


    /// <summary>
    /// 把当前的 ServiceDll 备份到设置目录。返回备份文件路径，失败返回 null。
    /// </summary>
    private static string? WriteBackup(string? serviceDll)
    {
        if (string.IsNullOrWhiteSpace(serviceDll))
        {
            return null;
        }

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DesktopTwin");
            Directory.CreateDirectory(directory);

            var path = Path.Combine(directory, "service-dll-backup.txt");
            File.WriteAllText(
                path,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{serviceDll}{Environment.NewLine}");
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("备份 ServiceDll 失败。", exception);
            return null;
        }
    }

    private static bool TryWriteDword(string path, string name, int value, out string error)
    {
        error = string.Empty;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path, writable: true);
            if (key is null)
            {
                error = Locale.Format("Fix.RegistryOpenFailed", path);
                return false;
            }

            key.SetValue(name, value, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or System.Security.SecurityException
                                              or IOException)
        {
            error = Locale.Format("Fix.RegistryWriteFailed", exception.Message);
            return false;
        }
    }

    private static bool TryWriteString(
        string path,
        string name,
        string value,
        RegistryValueKind kind,
        out string error)
    {
        error = string.Empty;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path, writable: true);
            if (key is null)
            {
                error = Locale.Format("Fix.RegistryOpenFailed", path);
                return false;
            }

            key.SetValue(name, value, kind);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or System.Security.SecurityException
                                              or IOException)
        {
            error = Locale.Format("Fix.RegistryWriteFailed", exception.Message);
            return false;
        }
    }
}

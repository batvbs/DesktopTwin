using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using DesktopTwin.Interop;
using DesktopTwin.Localization;
using Microsoft.Win32;

namespace DesktopTwin.Services;

public static partial class EnvironmentFixer
{
    private static Result FixServiceDllType(CancellationToken cancellationToken)
    {
        var entry = ChildSessionEnvironmentCheck.GetServiceDllEntry();
        if (entry.Exists
            && entry.Kind == RegistryValueKind.ExpandString
            && !ChildSessionEnvironmentCheck.IsServiceDllHijacked(entry.Value))
        {
            return new Result(true, Locale.Get("Fix.DllType.AlreadyOk"));
        }

        var backupPath = WriteServiceDllState(entry);

        if (!TryWriteString(
                ChildSessionEnvironmentCheck.TermServiceParametersRegistryPath,
                "ServiceDll",
                ChildSessionEnvironmentCheck.GetNativeServiceDllPath(),
                RegistryValueKind.ExpandString,
                out var writeError))
        {
            return new Result(false, writeError);
        }

        var after = ChildSessionEnvironmentCheck.GetServiceDllEntry();
        if (!after.Exists || after.Kind != RegistryValueKind.ExpandString)
        {
            return new Result(false, Locale.Get("Fix.DllType.StillWrong"));
        }

        var restart = RestartTermService(cancellationToken);
        if (!restart.Success)
        {
            return new Result(false, Locale.Format("Fix.DllType.NeedRestart", restart.Message));
        }

        var message = Locale.Get("Fix.DllType.Restored");
        if (backupPath is not null)
        {
            message += Locale.Format("Fix.BackupSaved", backupPath);
        }

        return new Result(true, message);
    }

    private static Result FixServiceKey(CancellationToken cancellationToken)
    {
        var deviations = ChildSessionEnvironmentCheck.GetServiceKeyDeviations();
        if (deviations.Count == 0)
        {
            return new Result(true, Locale.Get("Fix.ServiceKey.AlreadyOk"));
        }

        var backupPath = WriteServiceKeySnapshot(deviations);
        var failures = new List<string>();

        foreach (var deviation in deviations)
        {
            var ok = deviation.Field switch
            {
                "ImagePath" => TryWriteString(
                    ChildSessionEnvironmentCheck.TermServiceKeyPath,
                    "ImagePath",
                    @"%SystemRoot%\System32\svchost.exe -k NetworkService",
                    RegistryValueKind.ExpandString,
                    out _),

                "ObjectName" => TryWriteString(
                    ChildSessionEnvironmentCheck.TermServiceKeyPath,
                    "ObjectName",
                    @"NT AUTHORITY\NetworkService",
                    RegistryValueKind.ExpandString,
                    out _),

                "DependOnService" => TryAppendServiceDependencies(out _),

                _ => true
            };

            if (!ok)
            {
                failures.Add(deviation.Field);
            }
        }

        if (failures.Count > 0)
        {
            return new Result(false, Locale.Format("Fix.ServiceKey.PartialFailed", string.Join(", ", failures)));
        }

        var restart = RestartTermService(cancellationToken);
        if (!restart.Success)
        {
            return new Result(false, Locale.Format("Fix.ServiceKey.NeedRestart", restart.Message));
        }

        var message = Locale.Get("Fix.ServiceKey.Restored");
        if (backupPath is not null)
        {
            message += Locale.Format("Fix.BackupSaved", backupPath);
        }

        return new Result(true, message);
    }

    private static Result FixToolPersistence()
    {
        var hits = ChildSessionEnvironmentCheck.GetToolPersistenceHits(out var scanIncomplete);
        if (hits.Count == 0)
        {
            return scanIncomplete
                ? new Result(false, Locale.Get("Fix.Persistence.Incomplete"))
                : new Result(true, Locale.Get("Fix.Persistence.Nothing"));
        }

        var backupDirectory = CreateToolBackupDirectory();
        var removedTasks = 0;
        var removedValues = 0;
        var failures = new List<string>();

        foreach (var hit in hits)
        {
            if (hit.Kind == "task")
            {
                if (RemoveScheduledTask(hit.TaskPath, backupDirectory))
                {
                    removedTasks++;
                }
                else
                {
                    failures.Add(hit.Target);
                }

                continue;
            }

            if (RemoveRunValue(hit, backupDirectory))
            {
                removedValues++;
            }
            else
            {
                failures.Add(hit.Target);
            }
        }

        ChildSessionEnvironmentCheck.InvalidateScanCache();

        if (failures.Count > 0)
        {
            return new Result(
                false,
                Locale.Format("Fix.Persistence.PartialFailed", string.Join("；", failures)));
        }

        return scanIncomplete
            ? new Result(
                true,
                Locale.Format(
                    "Fix.Persistence.RemovedIncomplete",
                    removedTasks,
                    removedValues,
                    backupDirectory))
            : new Result(
                true,
                Locale.Format("Fix.Persistence.Removed", removedTasks, removedValues, backupDirectory));
    }

    private static Result FixRdpSecurity()
    {
        var downgrades = ChildSessionEnvironmentCheck.GetRdpSecurityDowngrades();
        if (downgrades.Count == 0)
        {
            return new Result(true, Locale.Get("Fix.RdpSecurity.AlreadyOk"));
        }

        var failures = new List<string>();
        foreach (var downgrade in downgrades)
        {
            if (!TryWriteDword(
                    ChildSessionEnvironmentCheck.RdpTcpRegistryPath,
                    downgrade.Name,
                    downgrade.Expect,
                    out _))
            {
                failures.Add(downgrade.Name);
            }
        }

        ChildSessionEnvironmentCheck.InvalidateScanCache();

        if (failures.Count > 0)
        {
            return new Result(false, Locale.Format("Fix.RdpSecurity.PartialFailed", string.Join(", ", failures)));
        }

        return new Result(true, Locale.Get("Fix.RdpSecurity.Restored"));
    }

    private static Result FixTermsrvDll(CancellationToken cancellationToken)
    {
        Result result;
        try
        {
            result = FixTermsrvDllCore(cancellationToken);
        }
        catch (Exception original)
        {
            if (EnsureTermServiceRunning(out var recoveryError))
            {
                throw;
            }

            throw new InvalidOperationException(
                original.Message + Locale.Format("Fix.Termsrv.RestartFailed", recoveryError),
                original);
        }

        if (EnsureTermServiceRunning(out var restartError))
        {
            return result;
        }

        return new Result(
            false,
            result.Message + Locale.Format("Fix.Termsrv.RestartFailed", restartError));
    }

    private static Result FixTermsrvDllCore(CancellationToken cancellationToken)
    {
        ChildSessionEnvironmentCheck.MarkTamperingObserved();

        var state = ChildSessionEnvironmentCheck.GetTermsrvState();
        if (state.Exists && state.Verified && state.Intact)
        {
            return new Result(true, Locale.Get("Fix.Termsrv.AlreadyOk"));
        }

        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var termsrvPath = Path.Combine(system32, "termsrv.dll");

        string? stopFailure = null;
        foreach (var backupName in ChildSessionEnvironmentCheck.CollectBackupsNow())
        {
            var backupPath = Path.Combine(system32, backupName);
            if (!File.Exists(backupPath))
            {
                continue;
            }

            var restore = TryRestoreTermsrvFromBackup(
                termsrvPath, backupPath, cancellationToken, out var restoreStopError);
            stopFailure ??= restoreStopError;

            if (restore is not null)
            {
                return restore;
            }

            if (restoreStopError is not null)
            {
                break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        var scanfileRepair = TryRepairTermsrvWithSfcScanfile(
            termsrvPath, cancellationToken, out var scanfileStopError);
        if (scanfileRepair is not null)
        {
            return scanfileRepair;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var launch = LaunchSfcScannowInConsole(cancellationToken);

        var launchResult = launch switch
        {
            SfcLaunch.Launched => new Result(false, Locale.Get("Fix.Termsrv.ScannowLaunched")),
            SfcLaunch.AlreadyRunning => new Result(false, Locale.Get("Fix.Termsrv.ScannowAlreadyRunning")),
            _ => new Result(false, Locale.Get("Fix.Termsrv.ScannowLaunchFailed"))
        };

        if (stopFailure is not null || scanfileStopError is not null)
        {
            launchResult = launchResult with
            {
                Message = (stopFailure is not null
                              ? Locale.Format("Fix.Termsrv.StopFailed", stopFailure)
                              : string.Empty)
                          + (scanfileStopError is not null
                              ? Locale.Format("Fix.Termsrv.ScanfileStopFailed", scanfileStopError)
                              : string.Empty)
                          + launchResult.Message
            };
        }

        return launchResult;
    }

    private static Result? TryRestoreTermsrvFromBackup(
        string termsrvPath,
        string backupPath,
        CancellationToken cancellationToken,
        out string? stopFailure)
    {
        stopFailure = null;

        if (HasActiveNonConsoleSession())
        {
            return new Result(false, Locale.Get("Fix.SessionsRunning"));
        }

        var safetyCopy = Path.Combine(
            GetDataDirectory(),
            "termsrv.dll.replaced-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));

        try
        {
            if (File.Exists(termsrvPath))
            {
                File.Copy(termsrvPath, safetyCopy, overwrite: true);
            }

            if (!ServiceNativeMethods.TryStop("TermService", out var stopError))
            {
                if (!WaitForServiceStopped("TermService", TimeSpan.FromSeconds(15)))
                {
                    var restartNote = string.Empty;
                    if (!ServiceNativeMethods.TryStart("TermService", out var startError))
                    {
                        AppLog.Warn($"停止失败后恢复 TermService 失败：{startError}");
                        restartNote = Locale.Format("Fix.Termsrv.StopFailedNoRestart", startError);
                    }

                    AppLog.Warn($"停止 TermService 失败，跳过备份还原：{stopError}");
                    stopFailure = stopError + restartNote;
                    return null;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Copy(backupPath, termsrvPath, overwrite: true);
            ServiceNativeMethods.TryStart("TermService", out _);

            var after = ChildSessionEnvironmentCheck.VerifyTermsrvNow();
            if (after.Exists && after.Verified && after.Intact)
            {
                return new Result(
                    true,
                    Locale.Format("Fix.Termsrv.RestoredFromBackup", Path.GetFileName(backupPath), safetyCopy));
            }

            if (File.Exists(safetyCopy))
            {
                ServiceNativeMethods.TryStop("TermService", out _);
                File.Copy(safetyCopy, termsrvPath, overwrite: true);
                ServiceNativeMethods.TryStart("TermService", out _);
            }

            AppLog.Warn($"备份 {Path.GetFileName(backupPath)} 未通过 sfc 校验，已回滚。");
            return null;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or SecurityException)
        {
            AppLog.Warn("从备份还原 termsrv.dll 失败。", exception);
            ServiceNativeMethods.TryStart("TermService", out _);
            return null;
        }
    }

    private const int ServiceStoppedState = 1;
    private const int ServiceStartPendingState = 2;
    private const int ServiceStopPendingState = 3;
    private const int ServiceRunningState = 4;

    private static bool EnsureTermServiceRunning(out string error)
    {
        error = string.Empty;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (!ServiceNativeMethods.TryQueryState("TermService", out var state))
            {
                error = Locale.Get("Fix.Termsrv.StateUnknown");
                return false;
            }

            if (state == ServiceRunningState)
            {
                return true;
            }

            if (state == ServiceStoppedState)
            {
                if (ServiceNativeMethods.TryStart("TermService", out var startError))
                {
                    return true;
                }

                AppLog.Warn($"修复后恢复 TermService 失败：{startError}");
                error = startError;
                return false;
            }

            Thread.Sleep(200);
        }

        error = Locale.Get("Fix.Termsrv.StillPending");
        return false;
    }

    private static bool WaitForServiceStopped(string serviceName, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (ServiceNativeMethods.TryQueryState(serviceName, out var state) && state == ServiceStoppedState)
            {
                return true;
            }

            Thread.Sleep(200);
        }

        return ServiceNativeMethods.TryQueryState(serviceName, out var last) && last == ServiceStoppedState;
    }

    private static Result? TryRepairTermsrvWithSfcScanfile(
        string termsrvPath,
        CancellationToken cancellationToken,
        out string? stopFailure)
    {
        stopFailure = null;

        if (HasActiveNonConsoleSession())
        {
            return new Result(false, Locale.Get("Fix.SessionsRunning"));
        }

        var termServiceStopped = false;

        try
        {
            termServiceStopped = true;
            if (!ServiceNativeMethods.TryStop("TermService", out var stopError)
                && !WaitForServiceStopped("TermService", TimeSpan.FromSeconds(15)))
            {
                AppLog.Warn($"停止 TermService 失败，跳过 sfc /scanfile 修复：{stopError}");
                stopFailure = stopError;
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var outcome = RunSfcScanfile(termsrvPath, cancellationToken);
            AppLog.Info($"sfc /scanfile 结果：{outcome.Description}");

            if (outcome.Deferred)
            {
                return new Result(
                    false,
                    Locale.Format("Fix.Termsrv.ScanfileDeferred", outcome.Description));
            }

            var after = ChildSessionEnvironmentCheck.VerifyTermsrvNow();
            if (after.Exists && after.Verified && after.Intact)
            {
                return new Result(
                    true,
                    Locale.Format("Fix.Termsrv.ScanfileRepaired", outcome.Description));
            }

            AppLog.Warn($"sfc /scanfile 未能修复 termsrv.dll（{outcome.Description}），转入完整扫描。");
            return null;
        }
        finally
        {
            if (termServiceStopped
                && !ServiceNativeMethods.TryStart("TermService", out var startError))
            {
                AppLog.Warn($"sfc /scanfile 结束后重启 TermService 失败：{startError}");
            }
        }
    }

    private readonly record struct SfcOutcome(int ExitCode, string Description, bool Deferred = false);

    private static SfcOutcome RunSfcScanfile(string path, CancellationToken cancellationToken)
    {
        var gate = ChildSessionEnvironmentCheck.SfcGate;

        if (!gate.Wait(TimeSpan.FromSeconds(30), cancellationToken))
        {
            return new SfcOutcome(-1, Locale.Get("Fix.Termsrv.ScanfileBusy"), Deferred: true);
        }

        var gateHandedOver = false;
        Process? process = null;
        try
        {
            if (IsSfcRunning())
            {
                return new SfcOutcome(-1, Locale.Get("Fix.Termsrv.ScanfileBusy"), Deferred: true);
            }

            var sfc = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "sfc.exe");

            if (!File.Exists(sfc))
            {
                return new SfcOutcome(-1, Locale.Get("Fix.Termsrv.SfcMissing"));
            }

            process = Process.Start(new ProcessStartInfo
            {
                FileName = sfc,
                Arguments = $"/scanfile={path}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,

                StandardOutputEncoding = Encoding.Unicode
            });

            if (process is null)
            {
                return new SfcOutcome(-1, Locale.Get("Fix.Termsrv.SfcFailed"));
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var started = process;

            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(2);
            while (!started.WaitForExit(500))
            {
                if (DateTime.UtcNow > deadline)
                {
                    HandOverGateUntilExit(started, gate);
                    gateHandedOver = true;
                    process = null;
                    return new SfcOutcome(-1, Locale.Get("Fix.Termsrv.ScanfileTimeout"), Deferred: true);
                }
            }

            var text = outputTask.GetAwaiter().GetResult();
            return new SfcOutcome(started.ExitCode, DescribeSfcOutput(text, started.ExitCode));
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or IOException)
        {
            AppLog.Warn("运行 sfc /scanfile 失败。", exception);
            return new SfcOutcome(-1, Locale.Get("Fix.Termsrv.SfcFailed"));
        }
        finally
        {
            process?.Dispose();
            if (!gateHandedOver)
            {
                gate.Release();
            }
        }
    }

    private static void HandOverGateUntilExit(Process process, SemaphoreSlim gate)
    {
        _ = Task.Run(() =>
        {
            try
            {
                process.WaitForExit();
            }
            catch (Exception exception) when (exception is InvalidOperationException
                                                  or System.ComponentModel.Win32Exception)
            {
                AppLog.Warn("等待超时的 sfc /scanfile 退出失败。", exception);
            }
            finally
            {
                process.Dispose();
                gate.Release();
            }
        });
    }

    private static string DescribeSfcOutput(string output, int exitCode)
    {
        if (output.Contains("未找到任何完整性违规", StringComparison.Ordinal))
        {
            return Locale.Get("Fix.Termsrv.ScanfileClean");
        }

        if (output.Contains("无法修复", StringComparison.Ordinal))
        {
            return Locale.Get("Fix.Termsrv.ScanfileCannotRepair");
        }

        if (output.Contains("成功修复", StringComparison.Ordinal))
        {
            return Locale.Get("Fix.Termsrv.SfcRepaired");
        }

        if (output.Contains("重新启动", StringComparison.Ordinal)
            || output.Contains("重启", StringComparison.Ordinal))
        {
            return Locale.Get("Fix.Termsrv.ScanfileNeedRestart");
        }

        return Locale.Format("Fix.Termsrv.ScanfileExitCode", exitCode);
    }

    private enum SfcLaunch
    {
        Launched,
        AlreadyRunning,
        Failed
    }

    private static SfcLaunch LaunchSfcScannowInConsole(CancellationToken cancellationToken)
    {
        var gate = ChildSessionEnvironmentCheck.SfcGate;

        bool gateHeld;
        try
        {
            gateHeld = gate.Wait(TimeSpan.FromSeconds(30), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return SfcLaunch.Failed;
        }

        var handedOver = false;
        try
        {
            if (!gateHeld)
            {
                AppLog.Info("本进程的 sfc 校验仍在进行，跳过兜底扫描。");
                return SfcLaunch.AlreadyRunning;
            }

            if (IsSfcRunning())
            {
                AppLog.Info("已有 sfc 进程在运行，跳过兜底扫描。");
                return SfcLaunch.AlreadyRunning;
            }

            var sfc = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "sfc.exe");

            if (!File.Exists(sfc))
            {
                AppLog.Warn("找不到 sfc.exe，无法启动兜底扫描。");
                return SfcLaunch.Failed;
            }

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = $"/d /c start \"\" cmd.exe /d /k \"{sfc}\" /scannow",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory
            });

            if (process is null)
            {
                return SfcLaunch.Failed;
            }

            HandOverGateUntilScanCompletes(gate);
            handedOver = true;

            AppLog.Info("已在独立命令行窗口启动 sfc /scannow。");
            return SfcLaunch.Launched;
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or IOException)
        {
            AppLog.Warn("启动 sfc /scannow 窗口失败。", exception);
            return SfcLaunch.Failed;
        }
        finally
        {
            if (gateHeld && !handedOver)
            {
                gate.Release();
            }
        }
    }

    private static void HandOverGateUntilScanCompletes(SemaphoreSlim gate)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var appearDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (DateTime.UtcNow < appearDeadline && !IsSfcRunning())
                {
                    await Task.Delay(200).ConfigureAwait(false);
                }

                var exitDeadline = DateTime.UtcNow + TimeSpan.FromMinutes(30);
                while (DateTime.UtcNow < exitDeadline && IsSfcRunning())
                {
                    await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        });
    }

    private static bool IsSfcRunning() => ChildSessionEnvironmentCheck.IsSfcProcessRunning();

    private static bool TryAppendServiceDependencies(out string error)
    {
        error = string.Empty;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(ChildSessionEnvironmentCheck.TermServiceKeyPath, writable: true);
            if (key is null)
            {
                error = Locale.Format("Fix.RegistryOpenFailed", ChildSessionEnvironmentCheck.TermServiceKeyPath);
                return false;
            }

            var current = key.GetValue("DependOnService") as string[] ?? Array.Empty<string>();
            var wanted = new List<string>(current);

            void Ensure(string name)
            {
                foreach (var existing in wanted)
                {
                    if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                wanted.Add(name);
            }

            Ensure("RPCSS");

            using (var stateRepository = baseKey.OpenSubKey(
                       @"SYSTEM\CurrentControlSet\Services\StateRepository"))
            {
                if (stateRepository is not null)
                {
                    Ensure("StateRepository");
                }
            }

            if (wanted.Count == current.Length)
            {
                return true;
            }

            key.SetValue("DependOnService", wanted.ToArray(), RegistryValueKind.MultiString);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or SecurityException
                                              or IOException)
        {
            error = Locale.Format("Fix.RegistryWriteFailed", exception.Message);
            return false;
        }
    }

    private static string? WriteServiceDllState(ChildSessionEnvironmentCheck.ServiceDllEntry entry)
    {
        try
        {
            var directory = GetDataDirectory();
            var path = Path.Combine(directory, "service-dll-backup.txt");
            File.WriteAllText(
                path,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                (entry.Exists
                    ? $"Value={entry.Value}{Environment.NewLine}Kind={entry.Kind}{Environment.NewLine}"
                    : "<值不存在>" + Environment.NewLine));
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("备份 ServiceDll 状态失败。", exception);
            return null;
        }
    }

    private static string? WriteServiceKeySnapshot(IReadOnlyList<ChildSessionEnvironmentCheck.ServiceKeyDeviation> deviations)
    {
        try
        {
            var directory = GetDataDirectory();
            var path = Path.Combine(directory, "termservice-key-backup.txt");
            var builder = new StringBuilder();
            builder.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            foreach (var deviation in deviations)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"{deviation.Field}: {deviation.Current}  ->  {deviation.Expect}");
            }

            File.WriteAllText(path, builder.ToString());
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("备份 TermService 服务键失败。", exception);
            return null;
        }
    }

    private static string GetDataDirectory()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DesktopTwin");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string CreateToolBackupDirectory()
    {
        var directory = Path.Combine(
            GetDataDirectory(),
            "rdp-tool-backup",
            DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static bool RemoveScheduledTask(string taskPath, string backupDirectory)
    {
        if (string.IsNullOrWhiteSpace(taskPath))
        {
            return false;
        }

        var schtasks = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "schtasks.exe");

        if (!File.Exists(schtasks))
        {
            return false;
        }

        try
        {
            var query = RunProcess(schtasks, $"/Query /TN \"{taskPath}\" /XML");
            if (query.Output is not null)
            {
                var fileName = MakeSafeFileName(taskPath.Trim('\\')) + ".xml";
                File.WriteAllText(
                    Path.Combine(backupDirectory, fileName),
                    query.Output,
                    Encoding.Unicode);
            }

            var delete = RunProcess(schtasks, $"/Delete /TN \"{taskPath}\" /F");
            return delete.ExitCode == 0;
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or IOException
                                              or UnauthorizedAccessException)
        {
            AppLog.Warn($"删除计划任务 {taskPath} 失败。", exception);
            return false;
        }
    }

    private static bool RemoveRunValue(
        ChildSessionEnvironmentCheck.ToolPersistenceHit hit,
        string backupDirectory)
    {
        try
        {
            var root = hit.RegistryRoot switch
            {
                "HKCU" => Registry.CurrentUser,
                "HKU" => Registry.Users,
                _ => Registry.LocalMachine
            };

            using var key = root.OpenSubKey(hit.RegistryPath, writable: true);
            if (key is null)
            {
                return false;
            }

            var data = key.GetValue(hit.ValueName) as string ?? string.Empty;

            var fileName = MakeSafeFileName(hit.Target) + ".txt";
            File.WriteAllText(
                Path.Combine(backupDirectory, fileName),
                hit.Target + Environment.NewLine + data + Environment.NewLine,
                Encoding.UTF8);

            key.DeleteValue(hit.ValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            AppLog.Warn($"删除自启项 {hit.Target} 失败。", exception);
            return false;
        }
    }

    private const int MaxBackupNameLength = 80;

    private static string MakeSafeFileName(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            builder.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
        }

        var suffix = "_" + StableSuffix(text);
        var limit = MaxBackupNameLength - suffix.Length;
        var safe = builder.ToString();

        return string.Concat(safe.AsSpan(0, Math.Min(safe.Length, limit)), suffix);
    }

    private static string StableSuffix(string text)
    {
        unchecked
        {
            var hash = 14695981039346656037ul;
            foreach (var ch in text)
            {
                hash = (hash ^ ch) * 1099511628211ul;
            }

            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }
    }

    private static (string? Output, int ExitCode) RunProcess(string fileName, string arguments) =>
        BoundedProcessRunner.RunAsync(fileName, arguments, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
}

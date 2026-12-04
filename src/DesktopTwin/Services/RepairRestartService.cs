using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

/// <summary>
/// 需要停掉 TermService 的重启动作。
///
/// 这些动作不能由主程序自己执行：停止 TermService 会断开当前 RDP 会话，
/// 主程序通常也会随之结束。因此统一写成一个一次性 SYSTEM 计划任务：
/// - 重启服务：立即执行，失败时恢复注册表并重新拉起服务；
/// - 重启电脑：在下次开机时执行，先完成 termsrv.dll 等文件级修复，再让系统正常启动。
/// </summary>
internal static class RepairRestartService
{
    private const string ServiceMode = "service";
    private const string RebootMode = "reboot";

    internal static EnvironmentFixer.Result ScheduleServiceRestart() =>
        Schedule(ServiceMode, repairTermsrv: false);

    internal static EnvironmentFixer.Result ScheduleRepairAndReboot(bool repairTermsrv) =>
        Schedule(RebootMode, repairTermsrv);

    /// <summary>
    /// 是否存在真正触发的 termsrv.dll 文件损坏。
    /// 必须排除 Inactive：Shift 打开「全部检查项」时，健康机器也会列出这一项。
    /// </summary>
    internal static bool RequiresTermsrvFileRepair(
        IReadOnlyList<ChildSessionEnvironmentCheck.Issue> issues) =>
        issues.Any(issue =>
            issue.IssueSeverity != ChildSessionEnvironmentCheck.Severity.Inactive
            && string.Equals(issue.Id, "termsrv-dll-tampered", StringComparison.Ordinal));

    private static EnvironmentFixer.Result Schedule(string mode, bool repairTermsrv)
    {
        string root;
        string directory;
        var taskCreated = false;
        try
        {
            root = RepairRestartPaths.EnsureRoot();
            directory = Path.Combine(
                root,
                DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(directory);
            RepairRestartPaths.Harden(directory);
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or PlatformNotSupportedException
                                              or PrivilegeNotHeldException
                                              or InvalidOperationException)
        {
            AppLog.Warn("加固修复目录失败，拒绝创建 SYSTEM 重启任务。", exception);
            return new EnvironmentFixer.Result(
                false,
                Locale.Format("Diag.Status.RestartScheduleFailed", exception.GetBaseException().Message));
        }

        var taskName = "DesktopTwin-Repair-" + Guid.NewGuid().ToString("N")[..8];
        var scriptPath = Path.Combine(directory, "repair.ps1");
        var commandPath = Path.Combine(directory, "repair.cmd");
        var manifestPath = Path.Combine(directory, "manifest.json");
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var pending = PendingRestartState.TryRead();

        var manifest = new Manifest(
            mode,
            taskName,
            Path.Combine(directory, "repair.log"),
            Path.Combine(directory, "result.txt"),
            Path.Combine(directory, "TermService.reg"),
            Path.Combine(directory, "TermService.Parameters.reg"),
            Path.Combine(directory, "TerminalServer.reg"),
            pending?.RegBackupPath,
            pending?.ParamsBackupPath,
            pending?.TerminalServerBackupPath,
            RepairRestartPaths.PendingMarker,
            repairTermsrv,
            Path.Combine(system32, "termsrv.dll"),
            Path.Combine(directory, "termsrv.dll.before-repair"),
            repairTermsrv
                ? ChildSessionEnvironmentCheck.CollectBackupsNow()
                    .Select(name => Path.Combine(system32, name))
                    .Where(File.Exists)
                    .ToArray()
                : []);

        try
        {
            File.WriteAllText(
                scriptPath,
                RepairScript,
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(
                commandPath,
                "@echo off\r\n"
                + "\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" "
                + "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden "
                + "-File \"%~dp0repair.ps1\" \"%~dp0manifest.json\"\r\n",
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.WriteAllText(
                manifestPath,
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (!TryCreateScheduledTask(taskName, commandPath, mode, out var createError))
            {
                return new EnvironmentFixer.Result(
                    false,
                    Locale.Format("Diag.Status.RestartScheduleFailed", createError));
            }

            taskCreated = true;

            if (mode == ServiceMode)
            {
                if (!TryRunScheduledTask(taskName, out var runError))
                {
                    CleanupScheduledTask(taskName);
                    return new EnvironmentFixer.Result(
                        false,
                        Locale.Format("Diag.Status.RestartScheduleFailed", runError));
                }

                AppLog.Info($"已安排重启远程桌面服务：任务 {taskName}，脚本 {scriptPath}。");
                return new EnvironmentFixer.Result(
                    true,
                    Locale.Get("Diag.Status.ServiceRestartScheduled"));
            }

            if (!TryRequestReboot(out var rebootError))
            {
                CleanupScheduledTask(taskName);
                return new EnvironmentFixer.Result(
                    false,
                    Locale.Format("Diag.Status.RebootFailed", rebootError));
            }

            AppLog.Info($"已安排重启电脑并在下次开机修复：任务 {taskName}，脚本 {scriptPath}。");
            return new EnvironmentFixer.Result(
                true,
                Locale.Get("Diag.Status.ComputerRestartScheduled"));
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or InvalidOperationException
                                              or System.ComponentModel.Win32Exception)
        {
            if (taskCreated)
            {
                CleanupScheduledTask(taskName);
            }

            AppLog.Warn("安排重启任务失败。", exception);
            return new EnvironmentFixer.Result(
                false,
                Locale.Format("Diag.Status.RestartScheduleFailed", exception.GetBaseException().Message));
        }
    }

    private static bool TryCreateScheduledTask(
        string taskName,
        string commandPath,
        string mode,
        out string error)
    {
        var startInfo = CreateSchtasksStartInfo();
        startInfo.ArgumentList.Add("/Create");
        startInfo.ArgumentList.Add("/TN");
        startInfo.ArgumentList.Add(taskName);
        startInfo.ArgumentList.Add("/TR");
        startInfo.ArgumentList.Add(commandPath);
        startInfo.ArgumentList.Add("/SC");
        startInfo.ArgumentList.Add(mode == ServiceMode ? "ONCE" : "ONSTART");

        if (mode == ServiceMode)
        {
            // 具体时间不重要：创建后马上用 /Run 触发一次。
            startInfo.ArgumentList.Add("/ST");
            startInfo.ArgumentList.Add(DateTime.Now.AddMinutes(2).ToString("HH:mm"));
        }

        startInfo.ArgumentList.Add("/RU");
        startInfo.ArgumentList.Add("SYSTEM");
        startInfo.ArgumentList.Add("/RL");
        startInfo.ArgumentList.Add("HIGHEST");
        startInfo.ArgumentList.Add("/F");

        return TryRunProcess(startInfo, out _, out error);
    }

    private static bool TryRunScheduledTask(string taskName, out string error)
    {
        var startInfo = CreateSchtasksStartInfo();
        startInfo.ArgumentList.Add("/Run");
        startInfo.ArgumentList.Add("/TN");
        startInfo.ArgumentList.Add(taskName);
        return TryRunProcess(startInfo, out _, out error);
    }

    /// <summary>
    /// 任务安排失败时尽量删掉；删不掉就禁用，避免 /ONCE 的定时触发器在之后自行运行。
    /// </summary>
    private static void CleanupScheduledTask(string taskName)
    {
        if (TryDeleteScheduledTask(taskName))
        {
            return;
        }

        if (!TryDisableScheduledTask(taskName))
        {
            AppLog.Warn($"重启任务 {taskName} 既无法删除也无法禁用，请手动检查计划任务。");
        }
    }

    private static bool TryDeleteScheduledTask(string taskName)
    {
        try
        {
            var startInfo = CreateSchtasksStartInfo();
            startInfo.ArgumentList.Add("/Delete");
            startInfo.ArgumentList.Add("/TN");
            startInfo.ArgumentList.Add(taskName);
            startInfo.ArgumentList.Add("/F");
            if (TryRunProcess(startInfo, out _, out var error))
            {
                return true;
            }

            AppLog.Warn($"删除重启计划任务失败：{error}");
            return false;
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception)
        {
            AppLog.Warn("删除重启计划任务失败。", exception);
            return false;
        }
    }

    private static bool TryDisableScheduledTask(string taskName)
    {
        try
        {
            var startInfo = CreateSchtasksStartInfo();
            startInfo.ArgumentList.Add("/Change");
            startInfo.ArgumentList.Add("/TN");
            startInfo.ArgumentList.Add(taskName);
            startInfo.ArgumentList.Add("/DISABLE");
            if (TryRunProcess(startInfo, out _, out var error))
            {
                AppLog.Warn($"已禁用残留的重启计划任务：{taskName}");
                return true;
            }

            AppLog.Warn($"禁用重启计划任务失败：{error}");
            return false;
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception)
        {
            AppLog.Warn("禁用重启计划任务失败。", exception);
            return false;
        }
    }

    private static bool TryRequestReboot(out string error)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "shutdown.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "/r",
                    "/t",
                    "10",
                    "/c",
                    Locale.Get("Diag.Reboot.Comment")
                }
            });

            if (process is null)
            {
                error = "无法启动 shutdown.exe。";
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

                error = "shutdown.exe 超时。";
                return false;
            }

            var output = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();

            if (process.ExitCode == 0)
            {
                error = string.Empty;
                return true;
            }

            error = string.IsNullOrWhiteSpace(stderr) ? output.Trim() : stderr.Trim();
            if (string.IsNullOrWhiteSpace(error))
            {
                error = $"shutdown.exe 退出码 {process.ExitCode}。";
            }

            return false;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                              or InvalidOperationException
                                              or IOException)
        {
            error = exception.GetBaseException().Message;
            return false;
        }
    }

    private static ProcessStartInfo CreateSchtasksStartInfo() => new()
    {
        FileName = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "schtasks.exe"),
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static bool TryRunProcess(ProcessStartInfo startInfo, out string output, out string error)
    {
        output = string.Empty;
        error = string.Empty;

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            error = "无法启动 schtasks.exe。";
            return false;
        }

        if (!process.WaitForExit(30_000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException
                                                  or System.ComponentModel.Win32Exception)
            {
                // 进程已经退出。
            }

            error = "schtasks.exe 超时。";
            return false;
        }

        output = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();

        if (process.ExitCode != 0)
        {
            error = string.IsNullOrWhiteSpace(stderr) ? output.Trim() : stderr.Trim();
            if (string.IsNullOrWhiteSpace(error))
            {
                error = $"schtasks.exe 退出码 {process.ExitCode}。";
            }

            return false;
        }

        return true;
    }

    private sealed record Manifest(
        string Mode,
        string TaskName,
        string LogPath,
        string ResultPath,
        string RegBackupPath,
        string ParamsBackupPath,
        string TerminalServerBackupPath,
        string? RestoreRegBackupPath,
        string? RestoreParamsBackupPath,
        string? RestoreTerminalServerBackupPath,
        string PendingMarkerPath,
        bool RepairTermsrv,
        string TermsrvPath,
        string SafetyDllPath,
        IReadOnlyList<string> BackupCandidates);

    /// <summary>
    /// 计划任务实际执行的脚本。
    ///
    /// 它是独立进程，所以服务停止、当前 RDP 会话断开都不会影响它；
    /// 失败时按「先回滚文件和注册表，再拉起服务」处理，尽量减少失联风险。
    /// </summary>
    private const string RepairScript = """
        $ErrorActionPreference = 'Stop'

        $manifestPath = $args[0]
        $m = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json

        function Write-Log([string]$Message) {
            # 日志是尽力而为：磁盘满/权限异常时不能让恢复流程也中断。
            try {
                $line = "{0} {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
                Add-Content -LiteralPath $m.LogPath -Value $line -Encoding UTF8
            } catch {
            }
        }

        function Get-TermServiceState {
            $service = Get-Service -Name TermService -ErrorAction SilentlyContinue
            if (-not $service) { return 'MISSING' }
            return [string]$service.Status
        }

        function Wait-TermServiceState([string]$Wanted, [int]$Seconds) {
            for ($i = 0; $i -lt $Seconds; $i++) {
                if ((Get-TermServiceState) -eq $Wanted) { return $true }
                Start-Sleep -Seconds 1
            }
            return $false
        }

        function Stop-TermService {
            if ((Get-TermServiceState) -eq 'Stopped') { return $true }
            # -Force 会一并停掉依赖服务（UmRdpService），否则 SCM 可能拒绝停止。
            Stop-Service -Name TermService -Force -ErrorAction SilentlyContinue
            return (Wait-TermServiceState 'Stopped' 40)
        }

        function Start-TermService {
            Start-Service -Name TermService -ErrorAction SilentlyContinue
            if (-not (Wait-TermServiceState 'Running' 40)) { return $false }

            # 依赖服务不会随 TermService 自动启动，补一次；不存在则忽略。
            Start-Service -Name UmRdpService -ErrorAction SilentlyContinue
            return $true
        }

        function Backup-Registry {
            & reg.exe export 'HKLM\SYSTEM\CurrentControlSet\Services\TermService' $m.RegBackupPath /y | Out-Null
            & reg.exe export 'HKLM\SYSTEM\CurrentControlSet\Services\TermService\Parameters' $m.ParamsBackupPath /y | Out-Null
            & reg.exe export 'HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server' $m.TerminalServerBackupPath /y | Out-Null
        }

        function Restore-Registry {
            # 优先恢复「写入修复之前」导出的旧值；没有就用本次任务开始时导出的快照。
            # 父键导出已经包含 Parameters 子键，不能在用父键恢复后又拿任务开始时的
            # Parameters 快照覆盖回去，否则两份基线会混用。
            $hasRestoreReg = $m.RestoreRegBackupPath -and (Test-Path -LiteralPath $m.RestoreRegBackupPath)
            $hasRestoreParams = $m.RestoreParamsBackupPath -and (Test-Path -LiteralPath $m.RestoreParamsBackupPath)
            $reg = if ($hasRestoreReg) { $m.RestoreRegBackupPath } else { $m.RegBackupPath }
            $params = if ($hasRestoreParams) { $m.RestoreParamsBackupPath }
                      elseif (-not $hasRestoreReg) { $m.ParamsBackupPath }
                      else { $null }
            $terminalServer = if ($m.RestoreTerminalServerBackupPath -and (Test-Path -LiteralPath $m.RestoreTerminalServerBackupPath)) {
                $m.RestoreTerminalServerBackupPath
            } else {
                $m.TerminalServerBackupPath
            }

            $failures = @()
            $attempted = $false
            if ($reg -and (Test-Path -LiteralPath $reg)) {
                $attempted = $true
                & reg.exe import $reg | Out-Null
                if ($LASTEXITCODE -ne 0) { $failures += 'TermService' }
            }
            if ($params -and (Test-Path -LiteralPath $params)) {
                $attempted = $true
                & reg.exe import $params | Out-Null
                if ($LASTEXITCODE -ne 0) { $failures += 'Parameters' }
            }
            if ($terminalServer -and (Test-Path -LiteralPath $terminalServer)) {
                $attempted = $true
                & reg.exe import $terminalServer | Out-Null
                if ($LASTEXITCODE -ne 0) { $failures += 'TerminalServer' }
            }
            if (-not $attempted) { $failures += 'NoBackup' }
            return $failures
        }

        function Remove-PendingMarker {
            if (-not $m.PendingMarkerPath) { return $true }
            if (-not (Test-Path -LiteralPath $m.PendingMarkerPath)) { return $true }

            try {
                Remove-Item -LiteralPath $m.PendingMarkerPath -Force -ErrorAction Stop
                if (Test-Path -LiteralPath $m.PendingMarkerPath) {
                    Write-Log 'pending marker still exists after delete'
                    return $false
                }
                return $true
            } catch {
                Write-Log ("pending marker cleanup failed: {0}" -f $_.Exception.Message)
                return $false
            }
        }

        function Write-Result([string]$Text) {
            # 结果文件写入失败不能让已经成功的修复进入回滚分支。
            try {
                Set-Content -LiteralPath $m.ResultPath -Value $Text -Encoding UTF8
            } catch {
            }
        }

        Write-Log ("begin mode={0} task={1}" -f $m.Mode, $m.TaskName)

        # 计划任务如果没删掉（例如上次脚本被强制结束），不要在每次开机重复停/启服务。
        if (Test-Path -LiteralPath $m.ResultPath) {
            Write-Log 'result already exists; skip'
            & schtasks.exe /Delete /TN $m.TaskName /F | Out-Null
            return
        }

        $dllBackupTaken = $false
        try {
            Backup-Registry

            # 没有任何可用的注册表备份时，宁可不停止服务，避免修坏了却回滚不了。
            $hasBackup = (Test-Path -LiteralPath $m.RegBackupPath) `
                -or (Test-Path -LiteralPath $m.ParamsBackupPath) `
                -or (Test-Path -LiteralPath $m.TerminalServerBackupPath) `
                -or ($m.RestoreRegBackupPath -and (Test-Path -LiteralPath $m.RestoreRegBackupPath)) `
                -or ($m.RestoreParamsBackupPath -and (Test-Path -LiteralPath $m.RestoreParamsBackupPath)) `
                -or ($m.RestoreTerminalServerBackupPath -and (Test-Path -LiteralPath $m.RestoreTerminalServerBackupPath))
            if (-not $hasBackup) { throw 'no registry backup; refuse to stop TermService' }

            if (-not (Stop-TermService)) { throw 'TermService did not stop' }

            if ($m.Mode -eq 'reboot' -and $m.RepairTermsrv) {
                $restored = $false
                if (Test-Path -LiteralPath $m.TermsrvPath) {
                    Copy-Item -LiteralPath $m.TermsrvPath -Destination $m.SafetyDllPath -Force
                    $dllBackupTaken = $true
                }

                foreach ($candidate in @($m.BackupCandidates)) {
                    if (-not $candidate -or -not (Test-Path -LiteralPath $candidate)) { continue }
                    Write-Log "try backup $candidate"
                    try {
                        Copy-Item -LiteralPath $candidate -Destination $m.TermsrvPath -Force
                    } catch {
                        Write-Log ("backup copy failed: {0}" -f $_.Exception.Message)
                        if (Test-Path -LiteralPath $m.SafetyDllPath) {
                            Copy-Item -LiteralPath $m.SafetyDllPath -Destination $m.TermsrvPath -Force -ErrorAction SilentlyContinue
                        }
                        continue
                    }
                    $verify = & sfc.exe "/verifyfile=$($m.TermsrvPath)" 2>&1 | Out-String
                    if ($LASTEXITCODE -eq 0) {
                        Write-Log 'backup verified'
                        $restored = $true
                        break
                    }

                    Write-Log "backup verify failed: $verify"
                    if (Test-Path -LiteralPath $m.SafetyDllPath) {
                        Copy-Item -LiteralPath $m.SafetyDllPath -Destination $m.TermsrvPath -Force
                    }
                }

                if (-not $restored) {
                    Write-Log 'run sfc /scanfile'
                    $scan = & sfc.exe "/scanfile=$($m.TermsrvPath)" 2>&1 | Out-String
                    if ($LASTEXITCODE -eq 0) {
                        Write-Log 'scanfile ok'
                        $restored = $true
                    } else {
                        Write-Log "scanfile failed: $scan"
                        if (Test-Path -LiteralPath $m.SafetyDllPath) {
                            Copy-Item -LiteralPath $m.SafetyDllPath -Destination $m.TermsrvPath -Force
                        }
                    }
                }

                if (-not $restored) { throw 'termsrv.dll repair failed' }
            }

            if (Start-TermService) {
                Write-Log 'TermService running'
                if (-not (Remove-PendingMarker)) {
                    Write-Log 'pending marker cleanup failed; banner will remain'
                }
                Write-Result 'SUCCESS'
            } else {
                throw 'TermService did not start'
            }
        } catch {
            Write-Log ("failure: {0}" -f $_.Exception.Message)

            $dllRestored = $true
            if ($m.Mode -eq 'reboot' -and $m.RepairTermsrv -and $dllBackupTaken) {
                if (Test-Path -LiteralPath $m.SafetyDllPath) {
                    try {
                        Copy-Item -LiteralPath $m.SafetyDllPath -Destination $m.TermsrvPath -Force -ErrorAction Stop
                    } catch {
                        $dllRestored = $false
                        Write-Log ("dll rollback failed: {0}" -f $_.Exception.Message)
                    }
                } else {
                    $dllRestored = $false
                    Write-Log 'dll rollback failed: safety copy is missing'
                }
            }

            $restoreFailures = @(Restore-Registry)
            $started = Start-TermService
            Write-Log ("rollback started={0} regFailures={1} dllRestored={2}" -f $started, ($restoreFailures -join ','), $dllRestored)

            if ($started -and $restoreFailures.Count -eq 0 -and $dllRestored) {
                if (-not (Remove-PendingMarker)) {
                    Write-Log 'pending marker cleanup failed; banner will remain'
                }
                Write-Result 'ROLLBACK started=True'
            } else {
                # 文件/注册表没恢复或服务没起来：保留标记和备份，用户下次还能重试。
                # 任务本身在 finally 删除，避免开机任务反复停服。
                Write-Result ("FAILED started={0} reg={1} dll={2}" -f $started, ($restoreFailures -join ','), $dllRestored)
            }
        } finally {
            & schtasks.exe /Delete /TN $m.TaskName /F | Out-Null
        }
        """;
}

/// <summary>
/// 待重启修复的现场：写入前导出的旧注册表备份。
/// </summary>
internal sealed record PendingRestartState(
    string CreatedAt,
    string? RegBackupPath,
    string? ParamsBackupPath,
    string? TerminalServerBackupPath)
{
    internal static PendingRestartState? TryRead()
    {
        try
        {
            var path = RepairRestartPaths.PendingMarker;
            if (!File.Exists(path))
            {
                return null;
            }

            if (!RepairRestartPaths.IsTrustedFile(path))
            {
                AppLog.Warn($"忽略不可信的待重启标记：{path}");
                return null;
            }

            var state = JsonSerializer.Deserialize<PendingRestartState>(File.ReadAllText(path));
            if (state is null)
            {
                return null;
            }

            // 只接受修复目录下、且所有者为管理员/SYSTEM 的备份文件。
            return state with
            {
                RegBackupPath = RepairRestartPaths.TrustedPath(state.RegBackupPath),
                ParamsBackupPath = RepairRestartPaths.TrustedPath(state.ParamsBackupPath),
                TerminalServerBackupPath = RepairRestartPaths.TrustedPath(
                    state.TerminalServerBackupPath)
            };
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or JsonException)
        {
            AppLog.Warn("读取待重启标记失败。", exception);
            return null;
        }
    }
}

/// <summary>
/// 修复任务与主程序共享的路径。
/// </summary>
internal static class RepairRestartPaths
{
    internal static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DesktopTwin",
        "repair");

    internal static string PendingMarker => Path.Combine(Root, "pending-restart.flag");

    /// <summary>先备份、后写入；确认需要重启时才提升为 <see cref="PendingMarker"/>。</summary>
    internal static string PendingCandidate => Path.Combine(Root, "pending-restart.candidate");

    internal static string EnsureRoot()
    {
        var desktopTwin = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DesktopTwin");
        // 与 MCP 令牌目录共用同一套父目录 ACL，避免两处互相覆盖后
        // 非管理员代理无法遍历 Agent。先确保目录存在并接管所有权，
        // 再设置 ACL。
        if (!Directory.Exists(desktopTwin))
        {
            Directory.CreateDirectory(desktopTwin);
        }

        TakeOwnership(desktopTwin);
        McpTokenStore.HardenDesktopTwinRoot(desktopTwin);
        HardenDirectory(Path.Combine(desktopTwin, "repair"));
        return Root;
    }

    internal static void Harden(string path) => HardenDirectory(path);

    /// <summary>
    /// 文件是否由 SYSTEM/Administrators 拥有，且没有普通用户可写/可改权限的 ACE。
    /// 用于拒绝标准用户在加固前预埋的标记或备份文件。
    /// </summary>
    internal static bool IsTrustedFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                   && (info.Attributes & FileAttributes.ReparsePoint) == 0
                   && HasTrustedSecurity(info.GetAccessControl());
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or PlatformNotSupportedException
                                              or PrivilegeNotHeldException)
        {
            AppLog.Warn($"检查修复文件权限失败：{path}", exception);
            return false;
        }
    }

    internal static bool IsTrustedDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Exists
                   && (info.Attributes & FileAttributes.ReparsePoint) == 0
                   && HasTrustedSecurity(info.GetAccessControl());
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or PlatformNotSupportedException
                                              or PrivilegeNotHeldException)
        {
            AppLog.Warn($"检查修复目录权限失败：{path}", exception);
            return false;
        }
    }

    private static bool HasTrustedSecurity(FileSystemSecurity security)
    {
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (!IsTrustedSid(owner))
        {
            return false;
        }

        const FileSystemRights dangerous = FileSystemRights.Write
                                            | FileSystemRights.Delete
                                            | FileSystemRights.DeleteSubdirectoriesAndFiles
                                            | FileSystemRights.ChangePermissions
                                            | FileSystemRights.TakeOwnership;

        foreach (FileSystemAccessRule rule in security.GetAccessRules(
                     includeExplicit: true,
                     includeInherited: true,
                     targetType: typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow)
            {
                continue;
            }

            if (rule.IdentityReference is SecurityIdentifier sid && IsTrustedSid(sid))
            {
                continue;
            }

            if ((rule.FileSystemRights & dangerous) != 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static string? TrustedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or NotSupportedException
                                              or PathTooLongException)
        {
            return null;
        }

        var root = Root.TrimEnd(Path.DirectorySeparatorChar);
        if (!fullPath.StartsWith(
                root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!IsTrustedFile(fullPath))
        {
            return null;
        }

        // 文件可信还不够：SYSTEM 任务稍后会按路径重新打开它，
        // 从上到 repair 根目录的每一层都必须不可被普通用户替换。
        var directory = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrEmpty(directory))
        {
            if (!IsTrustedDirectory(directory))
            {
                return null;
            }

            if (string.Equals(directory, root, StringComparison.OrdinalIgnoreCase))
            {
                return fullPath;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    private static bool IsTrustedSid(SecurityIdentifier? sid)
    {
        if (sid is null)
        {
            return false;
        }

        if (sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
        {
            return true;
        }

        // 某些环境里文件所有者是当前管理员账户本身，而不是 Administrators 组。
        try
        {
            return WindowsIdentity.GetCurrent().User is { } user && sid.Equals(user);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// 只允许 SYSTEM 和 Administrators 写入。
    ///
    /// 这些文件会被 SYSTEM 计划任务当作脚本执行；如果标准用户能预建目录或改写文件，
    /// 就相当于把任意代码提升到 SYSTEM。这里先接管所有者，再用一个只含两条 ACE 的
    /// 受保护 DACL 覆盖原 ACL（显式 ACE 也一并清掉）。
    /// </summary>
    private static void HardenDirectory(string path)
    {
        if (File.Exists(path))
        {
            throw new IOException($"修复目录被同名文件占用：{path}");
        }

        var info = new DirectoryInfo(path);
        if (!info.Exists)
        {
            info.Create();
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"拒绝使用重解析点目录：{path}");
        }

        TakeOwnership(path);

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(
            WellKnownSidType.BuiltinAdministratorsSid,
            null);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            system,
            FileSystemRights.FullControl,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            administrators,
            FileSystemRights.FullControl,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));

        info.SetAccessControl(security);

        // 设置 ACL 后再确认一次，防止中途被替换成 junction/符号链接。
        if ((new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"修复目录在加固过程中变成了重解析点：{path}");
        }
    }

    private static void TakeOwnership(string path)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "takeown.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/f");
        startInfo.ArgumentList.Add(path);
        startInfo.ArgumentList.Add("/a");

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new IOException($"无法启动 takeown.exe：{path}");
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

            throw new IOException($"接管目录所有者超时：{path}");
        }

        _ = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        if (process.ExitCode != 0)
        {
            throw new IOException(
                $"接管目录所有者失败（{process.ExitCode}）：{path} {error.Trim()}");
        }
    }
}

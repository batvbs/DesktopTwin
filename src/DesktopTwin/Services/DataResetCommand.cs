using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DesktopTwin.Services;

/// <summary>
/// 退出后清空 DesktopTwin 的白名单数据。
///
/// 由主进程在正常退出前启动，等待主进程真正退出后再删除设置/日志/缓存，
/// 避免文件被占用或退出保存又把设置写回来。
/// </summary>
internal static class DataResetCommand
{
    private const string ResetArgument = "--reset-data";
    private const int ParentExitTimeoutMilliseconds = 120_000;
    private const int DeleteAttempts = 20;
    private const int DeleteRetryDelayMilliseconds = 500;

    private static readonly string[] ScheduledTaskPrefixes =
    [
        @"\DesktopTwin-SessionLaunch-",
        @"\DesktopTwin-SessionAgent-",
        @"\DesktopTwin-AppAutoStart",
        @"\DesktopTwin-Repair-"
    ];

    private static readonly string[] DataDirectories =
    [
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DesktopTwin"),
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopTwin"),
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DesktopTwin"),
        Path.Combine(Path.GetTempPath(), "DesktopTwin")
    ];

    public static bool TryHandle(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0
            || !string.Equals(args[0], ResetArgument, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if ((args.Length != 2 && args.Length != 3)
            || !int.TryParse(args[1], out var parentPid)
            || parentPid <= 0
            || parentPid == Environment.ProcessId)
        {
            WriteLog("清空数据命令行参数无效。");
            exitCode = 2;
            return true;
        }

        long parentStartTicks = 0;
        if (args.Length == 3
            && (!long.TryParse(args[2], out parentStartTicks) || parentStartTicks < 0))
        {
            WriteLog("清空数据命令行的父进程启动时间无效。");
            exitCode = 2;
            return true;
        }

        try
        {
            exitCode = Run(parentPid, parentStartTicks);
        }
        catch (Exception exception)
        {
            WriteLog("清空数据时发生未处理异常：" + exception);
            exitCode = 1;
        }

        return true;
    }

    public static bool TryLaunch(int parentPid)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            WriteLog("无法确定 DesktopTwin 可执行文件路径，未能启动清空数据助手。");
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            };
            startInfo.ArgumentList.Add(ResetArgument);
            startInfo.ArgumentList.Add(parentPid.ToString());
            startInfo.ArgumentList.Add(GetProcessStartTicks(parentPid).ToString());

            var process = Process.Start(startInfo);
            if (process is null)
            {
                WriteLog("清空数据助手未能创建。");
                return false;
            }

            process.Dispose();
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or System.Security.SecurityException)
        {
            WriteLog("启动清空数据助手失败：" + exception);
            return false;
        }
    }

    private static int Run(int parentPid, long parentStartTicks)
    {
        if (!WaitForParentExit(parentPid, parentStartTicks))
        {
            WriteLog("主进程未在限时内退出，取消清空数据。");
            return 1;
        }

        var failures = new List<string>();
        DeleteCredentials(failures);
        DeleteScheduledTasks(failures);
        DeleteRegistryEntries(failures);

        foreach (var directory in DataDirectories)
        {
            DeletePath(directory, failures);
        }

        if (failures.Count == 0)
        {
            WriteLog("DesktopTwin 数据已清空。");
            return 0;
        }

        WriteLog("部分数据未能清空：" + string.Join(" | ", failures));
        return 1;
    }

    private static bool WaitForParentExit(int parentPid, long parentStartTicks)
    {
        Process? process;
        try
        {
            process = Process.GetProcessById(parentPid);
        }
        catch (ArgumentException)
        {
            return true;
        }

        using (process)
        {
            try
            {
                if (parentStartTicks > 0
                    && process.StartTime.ToUniversalTime().Ticks != parentStartTicks)
                {
                    return true;
                }

                return process.WaitForExit(ParentExitTimeoutMilliseconds);
            }
            catch (Exception exception) when (exception is InvalidOperationException
                                                  or System.ComponentModel.Win32Exception
                                                  or NotSupportedException)
            {
                // 读取进程信息失败不一定是权限问题：父进程也可能刚在查询后
                // 退出。重新按 PID 确认一次；已不存在才允许继续清理。
                try
                {
                    using var remaining = Process.GetProcessById(parentPid);
                    if (remaining.HasExited)
                    {
                        return true;
                    }
                }
                catch (ArgumentException)
                {
                    return true;
                }
                catch (Exception recheckError)
                {
                    WriteLog(
                        "无法确认原进程是否已退出，取消清理："
                        + $"{recheckError.GetType().Name}: {recheckError.Message}");
                    return false;
                }

                // 进程仍然存在：可能是权限不足或跨会话访问被拒绝。无法确认
                // 时放弃清理，避免删掉仍在运行的应用正在使用的数据。
                WriteLog($"无法确认原进程是否已退出，取消清理：{exception.GetType().Name}: {exception.Message}");
                return false;
            }
        }
    }

    private static long GetProcessStartTicks(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or InvalidOperationException
                                              or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }

    private static void DeleteCredentials(List<string> failures)
    {
        foreach (var target in CredentialManagerHelper.EnumerateTargets(
                     "DesktopTwin:ChildSession:AutoLogin:*"))
        {
            if (CredentialManagerHelper.DeleteCredential(target))
            {
                continue;
            }

            failures.Add("凭据：" + target);
        }
    }

    private static void DeleteScheduledTasks(List<string> failures)
    {
        var output = RunProcess(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"),
            ["/Query", "/FO", "CSV", "/NH"]);
        if (output.ExitCode != 0)
        {
            failures.Add("枚举计划任务失败");
            return;
        }

        foreach (var line in output.Output.Split(
                     ['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var name = ReadFirstCsvField(line);
            var normalized = name.TrimStart('\\');
            if (string.IsNullOrWhiteSpace(normalized)
                || !ScheduledTaskPrefixes.Any(prefix =>
                    normalized.StartsWith(
                        prefix.TrimStart('\\'),
                        StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var delete = RunProcess(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"),
                ["/Delete", "/TN", name, "/F"]);
            if (delete.ExitCode != 0)
            {
                failures.Add("计划任务：" + name);
            }
        }
    }

    private static void DeleteRegistryEntries(List<string> failures)
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                writable: true);
            runKey?.DeleteValue("DesktopTwinSessionAgent", throwOnMissingValue: false);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or IOException
                                              or System.Security.SecurityException)
        {
            failures.Add("HKCU Run 启动项：" + exception.Message);
        }

        DeleteRegistryTree(Registry.CurrentUser, @"Software\DesktopTwin", failures);
        DeleteRegistryTree(Registry.LocalMachine, @"SOFTWARE\DesktopTwin", failures);
    }

    private static void DeleteRegistryTree(RegistryKey root, string path, List<string> failures)
    {
        try
        {
            root.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or IOException
                                              or System.Security.SecurityException)
        {
            failures.Add("注册表：" + path);
        }
    }

    private static void DeletePath(string path, List<string> failures)
    {
        for (var attempt = 0; attempt < DeleteAttempts; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                    return;
                }

                if (File.Exists(path))
                {
                    File.Delete(path);
                    return;
                }

                return;
            }
            catch (Exception exception) when (exception is IOException
                                                  or UnauthorizedAccessException
                                                  or System.Security.SecurityException)
            {
                if (attempt + 1 < DeleteAttempts)
                {
                    Thread.Sleep(DeleteRetryDelayMilliseconds);
                    continue;
                }

                failures.Add(path + "：" + exception.Message);
            }
        }
    }

    private static string ReadFirstCsvField(string line)
    {
        if (line.Length == 0)
        {
            return string.Empty;
        }

        if (line[0] != '"')
        {
            var comma = line.IndexOf(',');
            return (comma < 0 ? line : line[..comma]).Trim();
        }

        var builder = new StringBuilder();
        for (var index = 1; index < line.Length; index++)
        {
            if (line[index] == '"')
            {
                if (index + 1 < line.Length && line[index + 1] == '"')
                {
                    builder.Append('"');
                    index++;
                    continue;
                }

                break;
            }

            builder.Append(line[index]);
        }

        return builder.ToString();
    }

    private static (int ExitCode, string Output) RunProcess(
        string executable,
        IReadOnlyList<string> arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (-1, string.Empty);
            }

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            var outputCompleted = Task.WhenAll(outputTask, errorTask)
                .Wait(TimeSpan.FromSeconds(30));
            var exited = process.WaitForExit(outputCompleted ? 1_000 : 0);
            if (!outputCompleted || !exited)
            {
                // 子进程可能卡在输出管道上；先结束整棵进程树，再给读取
                // 任务一个很短的收尾时间，避免清空流程被永久阻塞。
                try { process.Kill(entireProcessTree: true); } catch { }
                _ = Task.WhenAll(outputTask, errorTask).Wait(TimeSpan.FromSeconds(2));
                return (
                    -1,
                    outputTask.Status == TaskStatus.RanToCompletion
                        ? outputTask.Result
                        : string.Empty);
            }

            _ = errorTask.Result;
            return (process.ExitCode, outputTask.Result);
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or IOException)
        {
            return (-1, string.Empty);
        }
    }

    private static void WriteLog(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "DesktopTwin-reset.log"),
                $"{DateTime.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
            // 清空流程不能因为日志写入失败而中断。
        }
    }
}

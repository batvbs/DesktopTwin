using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;

namespace DesktopTwin.Services;

/// <summary>
/// 一次终端命令的执行结果。
/// </summary>
internal sealed record TerminalExecutionResult(
    int ExitCode,
    bool TimedOut,
    bool Truncated,
    string Output);

/// <summary>
/// 在分身会话里执行终端命令，可选管理员权限。
///
/// 命令通过临时计划任务在目标会话中启动，因此即使分身端代理是普通权限，
/// elevated=true 也能得到管理员令牌。输出重定向到临时文件，主进程轮询读取；
/// 超时后按脚本路径找到对应进程树并强制结束。
/// </summary>
internal static class ChildSessionTerminalRunner
{
    private const int MaxOutputCharacters = 200_000;
    private const int LaunchTimeoutMilliseconds = 20_000;

    private const uint CpOem = 1;
    private const uint MbPrecomposed = 0;

    public static async Task<TerminalExecutionResult> ExecuteAsync(
        string command,
        string? workingDirectory,
        int timeoutMs,
        bool elevated,
        CancellationToken cancellationToken)
    {
        var sessionId = ChildSessionNativeMethods.TryGetChildSessionId();
        if (sessionId is null)
        {
            throw new InvalidOperationException("当前没有已登录的分身会话。");
        }

        var effectiveWorkingDirectory = ResolveWorkingDirectory(workingDirectory);
        var directory = Path.Combine(
            Path.GetTempPath(),
            "DesktopTwin",
            "terminal",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var scriptPath = Path.Combine(directory, "run.cmd");
        var outputPath = Path.Combine(directory, "output.txt");
        var exitPath = Path.Combine(directory, "exit.txt");

        try
        {
            var script = BuildScript(command, effectiveWorkingDirectory, outputPath, exitPath);
            File.WriteAllBytes(scriptPath, EncodeOem(script));
            AppLog.Info($"MCP 终端脚本已写入 {scriptPath}。");

            var cmdPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "cmd.exe");
            var arguments = "/d /s /c \"\"" + scriptPath + "\"\"";

            await Task.Run(
                () => ChildSessionProcessLauncher.RunCommandInSession(
                    sessionId.Value,
                    cmdPath,
                    arguments,
                    elevated),
                cancellationToken).ConfigureAwait(false);

            var launchDeadline = Environment.TickCount64 + LaunchTimeoutMilliseconds;
            while (!File.Exists(outputPath) && !File.Exists(exitPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Environment.TickCount64 >= launchDeadline)
                {
                    var files = Directory.Exists(directory)
                        ? string.Join(", ", Directory.GetFiles(directory))
                        : "(目录不存在)";
                    throw new InvalidOperationException(
                        "终端命令未能在分身会话中启动（等待输出文件超时）。"
                        + $"脚本：{scriptPath}；目录内容：{files}");
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            var executionDeadline = Environment.TickCount64 + Math.Clamp(timeoutMs, 100, 120_000);
            while (!File.Exists(exitPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Environment.TickCount64 >= executionDeadline)
                {
                    KillProcessesUsingScript(scriptPath);
                    var partial = ReadOutput(outputPath, out var partialTruncated);
                    return new TerminalExecutionResult(
                        -1,
                        TimedOut: true,
                        Truncated: partialTruncated,
                        Output: partial);
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            var exitCode = ReadExitCode(exitPath);
            var output = ReadOutput(outputPath, out var truncated);
            return new TerminalExecutionResult(exitCode, TimedOut: false, Truncated: truncated, Output: output);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    private static string ResolveWorkingDirectory(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        var fullPath = Path.GetFullPath(workingDirectory);
        if (!Path.IsPathFullyQualified(fullPath)
            || fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new ArgumentException("工作目录必须是本地绝对路径。", nameof(workingDirectory));
        }

        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException("工作目录不存在：" + fullPath);
        }

        return fullPath;
    }

    private static string BuildScript(
        string command,
        string workingDirectory,
        string outputPath,
        string exitPath)
    {
        // call :label 的重定向覆盖子过程里的全部输出；命令可以包含多行。
        // 退出码由子过程的最后一个命令决定，父过程负责写完成标记。
        return "@echo off\r\n"
               + "cd /d \"" + workingDirectory + "\"\r\n"
               + "call :desktoptwin_run > \"" + outputPath + "\" 2>&1\r\n"
               + "echo %ERRORLEVEL% > \"" + exitPath + "\"\r\n"
               + "exit /b 0\r\n"
               + ":desktoptwin_run\r\n"
               + command + "\r\n"
               + "exit /b %ERRORLEVEL%\r\n";
    }

    private static int ReadExitCode(string exitPath)
    {
        try
        {
            var text = File.ReadAllText(exitPath, Encoding.ASCII).Trim();
            return int.TryParse(text, out var exitCode) ? exitCode : -1;
        }
        catch (IOException)
        {
            return -1;
        }
    }

    private static string ReadOutput(string outputPath, out bool truncated)
    {
        truncated = false;
        try
        {
            if (!File.Exists(outputPath))
            {
                return string.Empty;
            }

            var bytes = File.ReadAllBytes(outputPath);
            var text = DecodeOem(bytes);
            if (text.Length <= MaxOutputCharacters)
            {
                return text;
            }

            truncated = true;
            return text.Substring(0, MaxOutputCharacters);
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private static void KillProcessesUsingScript(string scriptPath)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process");
            var processIds = new List<int>();
            foreach (var item in searcher.Get())
            {
                var commandLine = item["CommandLine"] as string;
                if (commandLine is null
                    || commandLine.IndexOf(scriptPath, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                if (item["ProcessId"] is { } raw
                    && int.TryParse(raw.ToString(), out var processId)
                    && processId > 0)
                {
                    processIds.Add(processId);
                }
            }

            foreach (var processId in processIds)
            {
                KillProcessTree(processId);
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("超时清理终端命令进程失败。", exception);
        }
    }

    private static void KillProcessTree(int processId)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "taskkill.exe",
                Arguments = "/T /F /PID " + processId,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            process?.WaitForExit(3000);
        }
        catch (Exception exception)
        {
            AppLog.Warn($"结束终端命令进程 {processId} 失败。", exception);
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 命令进程可能仍占用文件；临时目录留给系统清理。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static byte[] EncodeOem(string text)
    {
        var length = WideCharToMultiByte(
            CpOem,
            MbPrecomposed,
            text,
            text.Length,
            null,
            0,
            IntPtr.Zero,
            IntPtr.Zero);
        if (length <= 0)
        {
            return Encoding.ASCII.GetBytes(text);
        }

        var bytes = new byte[length];
        _ = WideCharToMultiByte(
            CpOem,
            MbPrecomposed,
            text,
            text.Length,
            bytes,
            bytes.Length,
            IntPtr.Zero,
            IntPtr.Zero);
        return bytes;
    }

    private static string DecodeOem(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        var length = MultiByteToWideChar(
            CpOem,
            MbPrecomposed,
            bytes,
            bytes.Length,
            null,
            0);
        if (length <= 0)
        {
            return Encoding.ASCII.GetString(bytes);
        }

        var characters = new char[length];
        _ = MultiByteToWideChar(
            CpOem,
            MbPrecomposed,
            bytes,
            bytes.Length,
            characters,
            characters.Length);
        return new string(characters);
    }

    // 必须显式指定 Unicode：默认 ANSI 封送会把托管字符串先转成 ANSI 字节，
    // 而 WideCharToMultiByte 会把这些字节当成 UTF-16 再读一遍，生成的脚本是乱码。
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WideCharToMultiByte(
        uint codePage,
        uint flags,
        string wideCharString,
        int wideCharCount,
        byte[]? multiByteString,
        int multiByteCount,
        IntPtr defaultChar,
        IntPtr usedDefaultChar);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage,
        uint flags,
        byte[] multiByteString,
        int multiByteCount,
        [Out] char[]? wideCharString,
        int wideCharCount);
}

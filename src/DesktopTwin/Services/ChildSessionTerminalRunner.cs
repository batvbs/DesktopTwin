using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;
using Microsoft.Win32.SafeHandles;

namespace DesktopTwin.Services;

/// <summary>
/// 一次终端命令的执行结果。
/// </summary>
internal sealed record TerminalExecutionResult(
    int ExitCode,
    bool TimedOut,
    bool Truncated,
    string Output,
    string? Warning = null);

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
    private const int CleanupDiscoveryTimeoutMilliseconds = 3_000;
    private const int CleanupTerminationTimeoutMilliseconds = 8_000;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        int processId);

    private const uint CpOem = 1;
    private const uint MbPrecomposed = 0;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorNotFound = 1168;

    private enum ProcessVerification
    {
        Match,
        NoMatch,
        Unknown
    }

    static ChildSessionTerminalRunner()
    {
        // .NET 只内置 UTF-8/UTF-16/ASCII；OEM 代码页需要显式注册提供器。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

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

        // 会话号会被系统复用；必须把请求时的登录时间一起绑定到任务，
        // 否则任务可能落到重新登录后的同号会话里。
        var logonTimeUtc = ChildSessionNativeMethods.TryGetSessionLogonTime(sessionId.Value);
        if (logonTimeUtc is null)
        {
            throw new InvalidOperationException("无法确认分身会话的登录身份，已拒绝执行终端命令。");
        }

        var effectiveWorkingDirectory = ResolveWorkingDirectory(workingDirectory);
        var directory = CreateTerminalDirectory(elevated);

        var scriptPath = Path.Combine(directory, "run.cmd");
        var commandPath = Path.Combine(directory, "command.cmd");
        var outputPath = Path.Combine(directory, "output.txt");
        var exitPath = Path.Combine(directory, "exit.txt");

        var launched = false;
        var sawExitMarker = false;
        string? taskName = null;
        try
        {
            var script = BuildScript(effectiveWorkingDirectory, commandPath, outputPath, exitPath);
            File.WriteAllBytes(scriptPath, EncodeOem(script));
            // 用户命令单独放在一个批处理里，由子 cmd.exe 执行。这样命令里的
            // exit 只结束子进程，父脚本仍能拿到退出码并写完成标记。
            File.WriteAllBytes(commandPath, EncodeOem("@echo off\r\n" + command + "\r\n"));
            AppLog.Info($"MCP 终端脚本已写入 {scriptPath}。");

            var cmdPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "cmd.exe");
            var arguments = "/d /s /c \"\"" + scriptPath + "\"\"";

            // 不用带取消令牌的 Task.Run：令牌在任务已开始后取消不会停止委托，
            // 反而会让调用方误以为没有启动。启动前显式检查，启动后的取消
            // 交给下面的清理逻辑终止进程树。
            taskName = await Task.Run(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return ChildSessionProcessLauncher.RunCommandInSession(
                        sessionId.Value,
                        logonTimeUtc.Value,
                        cmdPath,
                        arguments,
                        elevated);
                }).ConfigureAwait(false);
            launched = true;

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
                    var cleanupConfirmed = await KillProcessesUsingScriptAsync(scriptPath)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(taskName))
                    {
                        // 计划任务可能还没创建进程；取消任务不能依赖 WMI
                        // 是否找到脚本命令。
                        ChildSessionProcessLauncher.TryCancelTemporaryTask(taskName);
                    }

                    sawExitMarker = cleanupConfirmed;
                    var partial = ReadOutput(outputPath, out var partialTruncated);
                    return new TerminalExecutionResult(
                        -1,
                        TimedOut: true,
                        Truncated: partialTruncated,
                        Output: partial,
                        Warning: cleanupConfirmed
                            ? null
                            : "命令已超时，但进程清理未完成，命令可能仍在运行。");
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            sawExitMarker = true;
            var exitCode = ReadExitCode(exitPath);
            var output = ReadOutput(outputPath, out var truncated);
            return new TerminalExecutionResult(exitCode, TimedOut: false, Truncated: truncated, Output: output);
        }
        finally
        {
            // 取消、异常和启动超时都可能留下仍在运行的计划任务命令；
            // 删除目录之前先终止脚本对应的进程树。
            if (launched && !sawExitMarker)
            {
                if (!string.IsNullOrEmpty(taskName))
                {
                    ChildSessionProcessLauncher.TryCancelTemporaryTask(taskName);
                }

                await KillProcessesUsingScriptAsync(scriptPath).ConfigureAwait(false);
            }

            TryDeleteDirectory(directory);
        }
    }

    private static string CreateTerminalDirectory(bool elevated)
    {
        var root = elevated
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "DesktopTwin",
                "terminal")
            : Path.Combine(Path.GetTempPath(), "DesktopTwin", "terminal");
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        if (!elevated)
        {
            Directory.CreateDirectory(directory);
            return directory;
        }

        // 提权脚本不能被同一用户的普通进程替换，否则可借已授权的提权终端
        // 调用执行任意命令。目录创建时就施加管理员专用 DACL，避免先建后改。
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        var administrators = new SecurityIdentifier(
            WellKnownSidType.BuiltinAdministratorsSid,
            null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.SetOwner(administrators);
        security.AddAccessRule(new FileSystemAccessRule(
            administrators,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            system,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        FileSystemAclExtensions.Create(new DirectoryInfo(directory), security);
        return directory;
    }

    private static string EscapeBatchLiteral(string value) =>
        value.Replace("%", "%%");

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

    internal static string BuildScript(
        string workingDirectory,
        string commandPath,
        string outputPath,
        string exitPath)
    {
        // 用户命令在独立 command.cmd 里执行；父脚本只负责调用、保存退出码
        // 并原子发布完成标记。exit.tmp 写完后重命名，避免主机读到半个文件。
        var systemCmd = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "cmd.exe");
        return "@echo off\r\n"
               + "setlocal EnableExtensions\r\n"
               + "set \"ERRORLEVEL=\"\r\n"
               + "cd /d \"" + EscapeBatchLiteral(workingDirectory) + "\"\r\n"
               + "if errorlevel 1 (\r\n"
               + "> \"" + EscapeBatchLiteral(exitPath) + ".tmp\" echo 1\r\n"
               + "move /y \"" + EscapeBatchLiteral(exitPath) + ".tmp\" \""
               + EscapeBatchLiteral(exitPath) + "\" >nul\r\n"
               + "exit /b 0\r\n"
               + ")\r\n"
               + "\"" + EscapeBatchLiteral(systemCmd) + "\" /d /s /c \"\""
               + EscapeBatchLiteral(commandPath) + "\"\" > \""
               + EscapeBatchLiteral(outputPath) + "\" 2>&1\r\n"
               + "set \"DT_EXIT=%ERRORLEVEL%\"\r\n"
               + "> \"" + EscapeBatchLiteral(exitPath) + ".tmp\" echo %DT_EXIT%\r\n"
               + "move /y \"" + EscapeBatchLiteral(exitPath) + ".tmp\" \""
               + EscapeBatchLiteral(exitPath) + "\" >nul\r\n"
               + "exit /b 0\r\n";
    }

    internal static int ReadExitCode(string exitPath)
    {
        try
        {
            var text = File.ReadAllText(exitPath, Encoding.ASCII).Trim();
            if (!int.TryParse(text, out var exitCode))
            {
                throw new InvalidOperationException(
                    "终端命令退出码文件内容无效：" + text);
            }

            return exitCode;
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException("无法读取终端命令退出码。", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new InvalidOperationException("无法读取终端命令退出码。", exception);
        }
    }

    internal static string ReadOutput(string outputPath, out bool truncated)
    {
        truncated = false;
        try
        {
            if (!File.Exists(outputPath))
            {
                return string.Empty;
            }

            // 先给内存设上限，再解码。OEM 代码页下每个字符最多占几个字节，
            // 读取 4 倍字符上限足够判断是否还需要截断。
            const int maxBytes = (MaxOutputCharacters * 4) + 16;
            using var stream = new FileStream(
                outputPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var byteCount = (int)Math.Min(stream.Length, maxBytes);
            if (stream.Length > maxBytes)
            {
                truncated = true;
            }

            var bytes = new byte[byteCount];
            var read = 0;
            while (read < bytes.Length)
            {
                var count = stream.Read(bytes, read, bytes.Length - read);
                if (count <= 0)
                {
                    break;
                }

                read += count;
            }

            if (read != bytes.Length)
            {
                Array.Resize(ref bytes, read);
            }

            var text = DecodeOem(bytes);
            if (text.Length > MaxOutputCharacters)
            {
                truncated = true;
                return text.Substring(0, MaxOutputCharacters);
            }

            return text;
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static async Task<bool> KillProcessesUsingScriptAsync(string scriptPath)
    {
        // WMI 枚举本身没有硬超时；取消清理不能在这里无限等待。
        // 超时后放弃这次发现，后续也不会再发出终止请求。
        var discovery = Task.Run(() => FindProcessIdsUsingScript(scriptPath));
        var completed = await Task.WhenAny(
            discovery,
            Task.Delay(CleanupDiscoveryTimeoutMilliseconds)).ConfigureAwait(false);
        if (completed != discovery)
        {
            // 调用方不能无限等待，但也不能放弃清理：发现稍后返回时仍在
            // 后台按总时限终止找到的进程。
            AppLog.Warn("枚举终端命令进程超时，转为后台继续清理。");
            _ = Task.Run(async () =>
            {
                try
                {
                    var lateProcessIds = await discovery.ConfigureAwait(false);
                    var lateDeadline = Environment.TickCount64
                                       + CleanupTerminationTimeoutMilliseconds;
                    foreach (var processId in lateProcessIds)
                    {
                        if (Environment.TickCount64 >= lateDeadline)
                        {
                            AppLog.Warn("后台清理终端命令进程总超时。");
                            break;
                        }

                        await KillProcessTreeAsync(
                            processId,
                            scriptPath,
                            lateDeadline).ConfigureAwait(false);
                    }
                }
                catch (Exception exception)
                {
                    AppLog.Warn("后台清理终端命令进程失败。", exception);
                }
            });
            // 清理已经转交后台，当前调用无法确认结果。
            return false;
        }

        List<int> processIds;
        try
        {
            processIds = await discovery.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Warn("枚举终端命令进程失败。", exception);
            return false;
        }

        if (processIds.Count == 0)
        {
            // WMI 可能没返回 CommandLine；在退出标记未写出时不能把空结果
            // 当成已确认清理。
            return false;
        }

        var deadline = Environment.TickCount64 + CleanupTerminationTimeoutMilliseconds;
        var confirmed = true;
        foreach (var processId in processIds)
        {
            if (Environment.TickCount64 >= deadline)
            {
                AppLog.Warn("清理终端命令进程总超时，剩余进程未处理。");
                confirmed = false;
                break;
            }

            if (!await KillProcessTreeAsync(processId, scriptPath, deadline)
                    .ConfigureAwait(false))
            {
                confirmed = false;
            }
        }

        return confirmed;
    }

    private static List<int> FindProcessIdsUsingScript(string scriptPath)
    {
        using var searcher = new ManagementObjectSearcher(
            null,
            new ObjectQuery("SELECT ProcessId, CommandLine FROM Win32_Process"),
            new System.Management.EnumerationOptions
            {
                Timeout = TimeSpan.FromMilliseconds(CleanupDiscoveryTimeoutMilliseconds)
            });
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

        return processIds;
    }

    private static async Task<bool> KillProcessTreeAsync(
        int processId,
        string scriptPath,
        long deadline)
    {
        try
        {
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            // 显式持有原生进程句柄：只要句柄不关闭，系统就不会复用该 PID。
            // Process 包装类不保证一直持有句柄，不能只靠 HasExited。
            using var processHandle = OpenProcess(
                ProcessQueryLimitedInformation,
                false,
                processId);
            if (processHandle.IsInvalid)
            {
                // 只有明确的「进程不存在」才算清理成功；访问被拒绝或其它
                // 错误说明无法确认，必须保留未确认状态。
                var error = Marshal.GetLastWin32Error();
                return error == ErrorInvalidParameter || error == ErrorNotFound;
            }

            // 持有目标进程句柄期间 PID 不会被系统复用；此时再按 PID
            // 核对命令行，避免发现结果过期后误杀复用 PID 的无关进程。
            var verification = await IsProcessUsingScriptAsync(
                    processId,
                    scriptPath,
                    deadline).ConfigureAwait(false);
            if (verification == ProcessVerification.NoMatch)
            {
                AppLog.Info(
                    $"终端命令进程 {processId} 已退出或 PID 已复用，跳过清理。");
                return true;
            }

            if (verification == ProcessVerification.Unknown)
            {
                AppLog.Warn($"无法核验终端命令进程 {processId} 的身份，清理结果未确认。");
                return false;
            }

            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            // 不重定向 taskkill 的输出：调用方不读取管道时，缓冲区写满会让
            // taskkill 阻塞，从而永远等不到退出。
            using var taskkill = Process.Start(new ProcessStartInfo
            {
                FileName = "taskkill.exe",
                Arguments = "/T /F /PID " + processId,
                CreateNoWindow = true,
                UseShellExecute = false
            });
            if (taskkill is null)
            {
                AppLog.Warn($"无法启动 taskkill 结束终端命令进程 {processId}。");
                return false;
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                try
                {
                    if (!taskkill.HasExited)
                    {
                        taskkill.Kill(entireProcessTree: false);
                    }
                }
                catch (Exception exception)
                {
                    AppLog.Warn("预算耗尽时停止 taskkill 失败。", exception);
                }

                AppLog.Warn($"清理预算耗尽，已停止 taskkill（pid={processId}）。");
                return false;
            }

            var wait = (int)Math.Min(3000, remaining);
            using var timeout = new CancellationTokenSource(wait);
            try
            {
                await taskkill.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!taskkill.HasExited)
                    {
                        taskkill.Kill(entireProcessTree: false);
                    }
                }
                catch (Exception exception)
                {
                    AppLog.Warn($"强制结束 taskkill 进程 {taskkill.Id} 失败。", exception);
                }

                var postWait = (int)Math.Min(
                    1000,
                    Math.Max(0, deadline - Environment.TickCount64));
                if (postWait <= 0 || !taskkill.WaitForExit(postWait))
                {
                    AppLog.Warn($"终止终端命令进程 {processId} 超时，taskkill 未退出。");
                    return false;
                }
            }

            // taskkill 对已经不存在的进程返回 128；这不是清理失败。
            if (taskkill.ExitCode != 0 && taskkill.ExitCode != 128)
            {
                AppLog.Warn(
                    $"taskkill 结束终端命令进程 {processId} 返回 {taskkill.ExitCode}。");
                return false;
            }

            return true;
        }
        catch (Exception exception)
        {
            AppLog.Warn($"结束终端命令进程 {processId} 失败。", exception);
            return false;
        }
    }

    private static async Task<ProcessVerification> IsProcessUsingScriptAsync(
        int processId,
        string scriptPath,
        long deadline)
    {
        var query = Task.Run(() =>
        {
            using var searcher = new ManagementObjectSearcher(
                null,
                new ObjectQuery(
                    "SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + processId),
                new System.Management.EnumerationOptions
                {
                    Timeout = TimeSpan.FromMilliseconds(1000)
                });
            foreach (var item in searcher.Get())
            {
                var commandLine = item["CommandLine"] as string;
                if (commandLine != null
                    && commandLine.IndexOf(scriptPath, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return ProcessVerification.Match;
                }
            }

            return ProcessVerification.NoMatch;
        });

        var remaining = deadline - Environment.TickCount64;
        if (remaining <= 0)
        {
            return ProcessVerification.Unknown;
        }

        var completed = await Task.WhenAny(
            query,
            Task.Delay((int)Math.Min(1000, remaining))).ConfigureAwait(false);
        if (completed != query)
        {
            AppLog.Warn($"核对终端命令进程 {processId} 身份超时，清理结果未确认。");
            return ProcessVerification.Unknown;
        }

        try
        {
            return await query.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Warn($"核对终端命令进程 {processId} 身份失败。", exception);
            return ProcessVerification.Unknown;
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
        try
        {
            // 必须与子 cmd.exe 使用同一个系统 OEM 代码页；CP_OEMCP(1)
            // 只是 Win32 别名，不能直接传给 Encoding.GetEncoding。
            var codePage = (int)GetOEMCP();
            if (codePage <= 0)
            {
                throw new InvalidOperationException("无法读取系统 OEM 代码页。");
            }

            var encoding = Encoding.GetEncoding(
                codePage,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            return encoding.GetBytes(text);
        }
        catch (EncoderFallbackException exception)
        {
            // 不能把替换后的命令交给 cmd.exe：字符一旦变成 '?'，用户命令
            // 可能操作错误的文件。宁可拒绝执行并返回明确错误。
            throw new InvalidOperationException(
                "命令包含当前 OEM 代码页无法表示的字符，已拒绝执行。",
                exception);
        }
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

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage,
        uint flags,
        byte[] multiByteString,
        int multiByteCount,
        [Out] char[]? wideCharString,
        int wideCharCount);
}

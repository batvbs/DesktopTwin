using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DesktopTwinSessionAgent
{
    /// <summary>
    /// 分身端在管理员权限下启动普通权限进程、结束进程以及校验管道客户端
    /// 完整性级别所需的 Win32 封装。
    /// </summary>
    internal enum SessionAgentElevationState
    {
        Limited,
        Elevated,
        Unknown
    }

    internal enum LinkedTokenLookupResult
    {
        Found,
        Absent,
        Error
    }

    internal static class SessionAgentTokenHelper
    {
        private const int TokenQuery = 0x0008;
        private const int TokenDuplicate = 0x0002;
        private const int TokenAdjustPrivileges = 0x0020;
        private const int PrivilegeEnabled = 0x00000002;
        private const int MaximumAllowed = 0x02000000;
        private const int TokenLinkedToken = 19;
        private const int TokenIntegrityLevel = 25;
        private const int SecurityImpersonation = 2;
        private const int TokenPrimary = 1;
        private const int SecurityMandatoryHighRid = 0x3000;
        private const int LogonWithProfile = 0x00000001;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint CreateSuspended = 0x00000004;
        private const uint ProcessTerminate = 0x0001;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint Synchronize = 0x00100000;
        private const int ErrorInsufficientBuffer = 122;
        private const int ErrorBadLength = 24;
        private const int ErrorNoSuchLogonSession = 1312;
        private const int ErrorBadImpersonationLevel = 1346;
        private const int ErrorNotFound = 1168;

        /// <summary>
        /// RevertToSelf 失败后为 true；控制管道必须停止执行后续操作。
        /// </summary>
        public static bool IdentityCompromised { get; private set; }

        // CreateProcessWithTokenW 是 W 版本，STARTUPINFO 的字符串字段必须是
        // UTF-16；StructLayout 默认按 ANSI 封送，会让 lpDesktop 变成乱码。
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpReserved;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpDesktop;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int Length;
            public IntPtr SecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)]
            public bool InheritHandle;
        }

        private const uint StartfUseStdHandles = 0x00000100;
        private const uint HandleFlagInherit = 0x00000001;
        private const uint WaitObject0 = 0x00000000;
        private const uint WaitTimeout = 0x00000102;
        private const uint WaitFailed = 0xFFFFFFFF;
        private const int MaxCapturedBytesPerStream = 400000;
        private const int MaxCapturedCharsPerStream = 200000;

        [StructLayout(LayoutKind.Sequential)]
        private struct SidAndAttributes
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenMandatoryLabel
        {
            public SidAndAttributes Label;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenLinkedTokenInfo
        {
            public IntPtr LinkedToken;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(
            IntPtr process,
            int desiredAccess,
            out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            IntPtr token,
            int informationClass,
            IntPtr information,
            int informationLength,
            out int returnLength);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DuplicateTokenEx(
            IntPtr existingToken,
            int desiredAccess,
            IntPtr tokenAttributes,
            int impersonationLevel,
            int tokenType,
            out IntPtr newToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ImpersonateLoggedOnUser(IntPtr token);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeClientProcessId(
            IntPtr pipe,
            out uint clientProcessId);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RevertToSelf();

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct TokenPrivileges
        {
            public int PrivilegeCount;
            public long Luid;
            public int Attributes;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessAsUserW(
            IntPtr token,
            string applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValue(
            string systemName,
            string name,
            out long luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr token,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TokenPrivileges newState,
            int bufferLength,
            IntPtr previousState,
            IntPtr returnLength);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessWithTokenW(
            IntPtr token,
            int logonFlags,
            string applicationName,
            StringBuilder commandLine,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateEnvironmentBlock(
            out IntPtr environment,
            IntPtr token,
            [MarshalAs(UnmanagedType.Bool)] bool inherit);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyEnvironmentBlock(IntPtr environment);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(
            uint desiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
            int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreatePipe(
            out IntPtr readPipe,
            out IntPtr writePipe,
            ref SecurityAttributes securityAttributes,
            uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetHandleInformation(
            IntPtr handle,
            uint mask,
            uint flags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(
            string name,
            uint access,
            uint share,
            ref SecurityAttributes securityAttributes,
            uint creationDisposition,
            uint flags,
            IntPtr templateFile);

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicAccountingInformation
        {
            public long TotalUserTime;
            public long TotalKernelTime;
            public long ThisPeriodTotalUserTime;
            public long ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount;
            public uint TotalProcesses;
            public uint ActiveProcesses;
            public uint TotalTerminatedProcesses;
        }

        private const int JobObjectBasicAccountingInformationClass = 1;
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr thread);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObjectW(
            IntPtr securityAttributes,
            string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObject(
            IntPtr job,
            int informationClass,
            out JobObjectBasicAccountingInformation information,
            uint informationLength,
            out uint returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            IntPtr job,
            int informationClass,
            ref JobObjectExtendedLimitInformation information,
            uint informationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(
            IntPtr job,
            IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(
            IntPtr job,
            uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessTimes(
            IntPtr process,
            out long creationTime,
            out long exitTime,
            out long kernelTime,
            out long userTime);

        public static SessionAgentElevationState GetElevationState()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    bool high;
                    if (identity == null
                        || !TryIsTokenHighIntegrity(identity.Token, out high))
                    {
                        return SessionAgentElevationState.Unknown;
                    }

                    return high
                        ? SessionAgentElevationState.Elevated
                        : SessionAgentElevationState.Limited;
                }
            }
            catch (Exception)
            {
                return SessionAgentElevationState.Unknown;
            }
        }

        public static bool IsCurrentProcessElevated()
        {
            return GetElevationState() == SessionAgentElevationState.Elevated;
        }

        public static LinkedTokenLookupResult TryGetLinkedLimitedToken(
            out IntPtr linkedToken)
        {
            linkedToken = IntPtr.Zero;
            IntPtr currentToken;
            if (!OpenProcessToken(
                    GetCurrentProcess(),
                    TokenQuery | TokenDuplicate,
                    out currentToken))
            {
                return LinkedTokenLookupResult.Error;
            }

            try
            {
                int length;
                if (!GetTokenInformation(
                        currentToken,
                        TokenLinkedToken,
                        IntPtr.Zero,
                        0,
                        out length))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorNoSuchLogonSession || error == ErrorNotFound)
                    {
                        return LinkedTokenLookupResult.Absent;
                    }

                    if (error != ErrorInsufficientBuffer && error != ErrorBadLength)
                    {
                        return LinkedTokenLookupResult.Error;
                    }
                }

                if (length <= 0)
                {
                    return LinkedTokenLookupResult.Absent;
                }

                var buffer = Marshal.AllocHGlobal(length);
                try
                {
                    if (!GetTokenInformation(
                            currentToken,
                            TokenLinkedToken,
                            buffer,
                            length,
                            out length))
                    {
                        var error = Marshal.GetLastWin32Error();
                        return error == ErrorNoSuchLogonSession || error == ErrorNotFound
                            ? LinkedTokenLookupResult.Absent
                            : LinkedTokenLookupResult.Error;
                    }

                    var info = (TokenLinkedTokenInfo)Marshal.PtrToStructure(
                        buffer,
                        typeof(TokenLinkedTokenInfo));
                    if (info.LinkedToken == IntPtr.Zero)
                    {
                        return LinkedTokenLookupResult.Absent;
                    }

                    bool high;
                    if (!TryIsTokenHighIntegrity(info.LinkedToken, out high))
                    {
                        CloseHandle(info.LinkedToken);
                        return LinkedTokenLookupResult.Error;
                    }

                    // 普通权限进程的 linked token 是提升后的管理员令牌；
                    // 那不是「受限令牌」，绝不能拿它冒充普通权限。
                    if (high)
                    {
                        CloseHandle(info.LinkedToken);
                        return LinkedTokenLookupResult.Absent;
                    }

                    // TokenLinkedToken 返回的句柄权限集合由系统决定；复制成主令牌
                    // 并请求 MAXIMUM_ALLOWED，确保 CreateProcessWithTokenW 和
                    // ImpersonateLoggedOnUser 需要的权限都可用。
                    IntPtr primaryToken;
                    if (!DuplicateTokenEx(
                            info.LinkedToken,
                            MaximumAllowed,
                            IntPtr.Zero,
                            SecurityImpersonation,
                            TokenPrimary,
                            out primaryToken))
                    {
                        var duplicateError = Marshal.GetLastWin32Error();
                        CloseHandle(info.LinkedToken);
                        // 无 SeTcbPrivilege 时 linked token 只有 Identification
                        // 级别，无法复制为主令牌；按“没有可用受限令牌”回退。
                        return duplicateError == ErrorBadImpersonationLevel
                            ? LinkedTokenLookupResult.Absent
                            : LinkedTokenLookupResult.Error;
                    }

                    CloseHandle(info.LinkedToken);
                    linkedToken = primaryToken;
                    return LinkedTokenLookupResult.Found;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseHandle(currentToken);
            }
        }

        public static void CloseToken(IntPtr token)
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }

        private static void TryEnablePrivilege(string name)
        {
            IntPtr token;
            if (!OpenProcessToken(
                    GetCurrentProcess(),
                    TokenAdjustPrivileges | TokenQuery,
                    out token))
            {
                return;
            }

            try
            {
                long luid;
                if (!LookupPrivilegeValue(null, name, out luid))
                {
                    return;
                }

                var privileges = new TokenPrivileges
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = PrivilegeEnabled
                };
                if (!AdjustTokenPrivileges(
                        token,
                        false,
                        ref privileges,
                        Marshal.SizeOf(typeof(TokenPrivileges)),
                        IntPtr.Zero,
                        IntPtr.Zero))
                {
                    // 特权未分配时保持原状，由 CreateProcessAsUser 返回具体错误。
                    Marshal.GetLastWin32Error();
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }

        public static bool TryLaunchWithToken(
            string target,
            string arguments,
            string workingDirectory,
            IntPtr token,
            out int processId,
            out string error)
        {
            return TryLaunchWithToken(
                target,
                arguments,
                workingDirectory,
                token,
                null,
                out processId,
                out error);
        }

        public static bool TryLaunchWithToken(
            string target,
            string arguments,
            string workingDirectory,
            IntPtr token,
            IDictionary<string, string> environmentOverrides,
            out int processId,
            out string error)
        {
            processId = 0;
            error = null;
            bool environmentCustom;
            IntPtr environment = CreateEnvironmentForToken(
                token,
                environmentOverrides,
                out environmentCustom);
            var environmentCreated = environment != IntPtr.Zero;

            var commandLine = new StringBuilder();
            commandLine.Append('"');
            commandLine.Append(target);
            commandLine.Append('"');
            if (!String.IsNullOrEmpty(arguments))
            {
                commandLine.Append(' ');
                commandLine.Append(arguments);
            }

            var startup = new StartupInfo
            {
                cb = Marshal.SizeOf(typeof(StartupInfo)),
                lpDesktop = "winsta0\\default"
            };
            ProcessInformation process;
            bool ok;
            if (commandLine.Length > 1024)
            {
                // CreateProcessWithTokenW 的文档上限是 1024 字符；
                // 长命令行改用 CreateProcessAsUserW，保留普通权限令牌边界。
                TryEnablePrivilege("SeAssignPrimaryTokenPrivilege");
                TryEnablePrivilege("SeIncreaseQuotaPrivilege");
                ok = CreateProcessAsUserW(
                    token,
                    null,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CreateUnicodeEnvironment,
                    environmentCreated ? environment : IntPtr.Zero,
                    String.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                    ref startup,
                    out process);
            }
            else
            {
                ok = CreateProcessWithTokenW(
                    token,
                    LogonWithProfile,
                    null,
                    commandLine,
                    CreateUnicodeEnvironment,
                    environmentCreated ? environment : IntPtr.Zero,
                    String.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                    ref startup,
                    out process);
            }
            if (!ok)
            {
                var code = Marshal.GetLastWin32Error();
                error = "CreateProcessWithTokenW 失败（Win32 " + code + "）："
                        + new Win32Exception(code).Message;
                FreeEnvironment(environment, environmentCustom);
                return false;
            }

            processId = process.dwProcessId;
            if (process.hThread != IntPtr.Zero)
            {
                CloseHandle(process.hThread);
            }

            if (process.hProcess != IntPtr.Zero)
            {
                CloseHandle(process.hProcess);
            }

            FreeEnvironment(environment, environmentCustom);
            return true;
        }

        private static IntPtr CreateEnvironmentForToken(
            IntPtr token,
            IDictionary<string, string> overrides,
            out bool customAllocated)
        {
            customAllocated = false;
            if (overrides == null || overrides.Count == 0)
            {
                IntPtr inherited;
                return CreateEnvironmentBlock(out inherited, token, false)
                    ? inherited
                    : IntPtr.Zero;
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            IntPtr baseEnvironment;
            if (CreateEnvironmentBlock(out baseEnvironment, token, false))
            {
                try
                {
                    var cursor = baseEnvironment;
                    while (true)
                    {
                        var entry = Marshal.PtrToStringUni(cursor);
                        if (String.IsNullOrEmpty(entry))
                        {
                            break;
                        }

                        var separator = entry.IndexOf('=', 1);
                        if (separator > 0)
                        {
                            values[entry.Substring(0, separator)] = entry.Substring(separator + 1);
                        }

                        cursor = IntPtr.Add(cursor, (entry.Length + 1) * 2);
                    }
                }
                finally
                {
                    DestroyEnvironmentBlock(baseEnvironment);
                }
            }
            else
            {
                foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
                {
                    values[pair.Key.ToString()] = pair.Value == null ? String.Empty : pair.Value.ToString();
                }
            }

            foreach (var pair in overrides)
            {
                values[pair.Key] = pair.Value;
            }

            var keys = new List<string>(values.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            var builder = new StringBuilder();
            foreach (var key in keys)
            {
                builder.Append(key).Append('=').Append(values[key]).Append('\0');
            }

            builder.Append('\0');
            var bytes = Encoding.Unicode.GetBytes(builder.ToString());
            var block = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, block, bytes.Length);
            customAllocated = true;
            return block;
        }

        private static void FreeEnvironment(IntPtr environment, bool customAllocated)
        {
            if (environment == IntPtr.Zero)
            {
                return;
            }

            if (customAllocated)
            {
                Marshal.FreeHGlobal(environment);
            }
            else
            {
                DestroyEnvironmentBlock(environment);
            }
        }

        private sealed class CapturedStream
        {
            private readonly object _sync = new object();
            private readonly MemoryStream _buffer = new MemoryStream();
            private bool _truncated;
            private volatile bool _done;

            public bool Done { get { return _done; } }
            public bool Truncated { get { lock (_sync) { return _truncated; } } }

            public void ReadAll(Stream stream)
            {
                var completed = false;
                try
                {
                    var chunk = new byte[8192];
                    while (true)
                    {
                        var read = stream.Read(chunk, 0, chunk.Length);
                        if (read <= 0)
                        {
                            completed = true;
                            break;
                        }

                        lock (_sync)
                        {
                            var remaining = MaxCapturedBytesPerStream - (int)_buffer.Length;
                            if (read > remaining)
                            {
                                _truncated = true;
                                if (remaining > 0)
                                {
                                    _buffer.Write(chunk, 0, remaining);
                                }
                            }
                            else
                            {
                                _buffer.Write(chunk, 0, read);
                            }
                        }
                    }
                }
                catch
                {
                    // 读取异常不等同于正常 EOF；保留 Done=false，让调用方
                    // 报告 streamsComplete=false，同时保留已捕获到的前缀。
                }
                finally
                {
                    try { stream.Dispose(); } catch { }
                    if (completed)
                    {
                        _done = true;
                    }
                }
            }

            public string Snapshot(out bool truncated)
            {
                byte[] data;
                lock (_sync)
                {
                    data = _buffer.ToArray();
                    truncated = _truncated;
                }

                string text = DecodeCapturedText(data);
                if (text.Length > MaxCapturedCharsPerStream)
                {
                    text = text.Substring(0, MaxCapturedCharsPerStream);
                    truncated = true;
                }

                return text;
            }
        }

        private static string DecodeCapturedText(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return String.Empty;
            }

            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(data, 2, data.Length - 2);
            }

            if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
            }

            var strictUtf8 = new UTF8Encoding(false, true);
            try
            {
                return strictUtf8.GetString(data);
            }
            catch (DecoderFallbackException)
            {
                // 截断边界可能切在多字节 UTF-8 字符中间；尝试只丢弃末尾最多
                // 3 个不完整字符字节，不要把整段有效 UTF-8 前缀回退成 ANSI 解码。
                var maxTrim = Math.Min(3, data.Length);
                for (var trim = 1; trim <= maxTrim; trim++)
                {
                    var cut = data.Length - trim;
                    if (!IsIncompleteUtf8Tail(data, cut))
                    {
                        continue;
                    }

                    try
                    {
                        return strictUtf8.GetString(data, 0, cut);
                    }
                    catch (DecoderFallbackException)
                    {
                        // 前缀本身不是有效 UTF-8，继续尝试并最终回退 ANSI。
                    }
                }

                return Encoding.Default.GetString(data);
            }
        }

        private static bool IsIncompleteUtf8Tail(byte[] data, int index)
        {
            var remaining = data.Length - index;
            if (remaining <= 0 || remaining > 3)
            {
                return false;
            }

            var lead = data[index];
            int expected;
            if (lead >= 0xF0 && lead <= 0xF4)
            {
                expected = 4;
            }
            else if (lead >= 0xE0 && lead <= 0xEF)
            {
                expected = 3;
            }
            else if (lead >= 0xC2 && lead <= 0xDF)
            {
                expected = 2;
            }
            else
            {
                return false;
            }

            if (remaining >= expected)
            {
                return false;
            }

            for (var i = index + 1; i < data.Length; i++)
            {
                if ((data[i] & 0xC0) != 0x80)
                {
                    return false;
                }
            }

            return true;
        }

        public static IntPtr CreateKillOnCloseJob()
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var info = new JobObjectExtendedLimitInformation();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            if (!SetInformationJobObject(
                    job,
                    JobObjectExtendedLimitInformationClass,
                    ref info,
                    (uint)Marshal.SizeOf(typeof(JobObjectExtendedLimitInformation))))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }

            return job;
        }

        public static bool AssignProcessToKillJob(IntPtr job, IntPtr process)
        {
            return job != IntPtr.Zero
                   && process != IntPtr.Zero
                   && AssignProcessToJobObject(job, process);
        }

        public static void TerminateKillJob(IntPtr job)
        {
            if (job != IntPtr.Zero)
            {
                TerminateJobObject(job, 1);
            }
        }

        public static void CloseKillJob(IntPtr job)
        {
            if (job != IntPtr.Zero)
            {
                CloseHandle(job);
            }
        }

        /// <summary>
        /// 在后台守候作业直到其中所有进程退出后关闭句柄。句柄由本方法接管。
        /// 代理退出时操作系统关闭全部句柄，未退出的子进程树会被一并结束。
        /// </summary>
        public static void MonitorKillJob(IntPtr job)
        {
            if (job == IntPtr.Zero)
            {
                return;
            }

            var thread = new Thread(delegate()
            {
                try
                {
                    var info = new JobObjectBasicAccountingInformation();
                    var size = (uint)Marshal.SizeOf(typeof(JobObjectBasicAccountingInformation));
                    while (true)
                    {
                        uint returned;
                        if (!QueryInformationJobObject(
                                job,
                                JobObjectBasicAccountingInformationClass,
                                out info,
                                size,
                                out returned))
                        {
                            break;
                        }

                        if (info.ActiveProcesses == 0)
                        {
                            break;
                        }

                        Thread.Sleep(250);
                    }
                }
                catch
                {
                }
                finally
                {
                    CloseHandle(job);
                }
            });
            thread.IsBackground = true;
            thread.Start();
        }

        public static Dictionary<string, object> LaunchWithTokenCapture(
            string target,
            string arguments,
            string workingDirectory,
            IntPtr token,
            IDictionary<string, string> environmentOverrides,
            int waitSeconds,
            out int processId,
            out string error)
        {
            processId = 0;
            error = null;
            bool environmentCustom;
            IntPtr environment = CreateEnvironmentForToken(
                token,
                environmentOverrides,
                out environmentCustom);
            var environmentCreated = environment != IntPtr.Zero;
            IntPtr outRead = IntPtr.Zero, outWrite = IntPtr.Zero;
            IntPtr errRead = IntPtr.Zero, errWrite = IntPtr.Zero;
            IntPtr stdinNul = IntPtr.Zero;
            IntPtr job = IntPtr.Zero;
            var jobAssigned = false;
            var security = new SecurityAttributes
            {
                Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                InheritHandle = true
            };
            ProcessInformation process = new ProcessInformation();
            var launched = false;
            try
            {
                if (!CreatePipe(out outRead, out outWrite, ref security, 0)
                    || !CreatePipe(out errRead, out errWrite, ref security, 0))
                {
                    error = "创建输出管道失败（Win32 " + Marshal.GetLastWin32Error() + "）。";
                    return null;
                }

                SetHandleInformation(outRead, HandleFlagInherit, 0);
                SetHandleInformation(errRead, HandleFlagInherit, 0);
                stdinNul = CreateFileW(
                    "NUL",
                    0x80000000,
                    0x00000001 | 0x00000002,
                    ref security,
                    3,
                    0,
                    IntPtr.Zero);
                if (stdinNul == new IntPtr(-1) || stdinNul == IntPtr.Zero)
                {
                    error = "打开标准输入占位句柄失败（Win32 " + Marshal.GetLastWin32Error() + "）。";
                    return null;
                }

                var commandLine = new StringBuilder();
                commandLine.Append('"');
                commandLine.Append(target);
                commandLine.Append('"');
                if (!String.IsNullOrEmpty(arguments))
                {
                    commandLine.Append(' ');
                    commandLine.Append(arguments);
                }

                var startup = new StartupInfo
                {
                    cb = Marshal.SizeOf(typeof(StartupInfo)),
                    lpDesktop = "winsta0\\default",
                    dwFlags = (int)StartfUseStdHandles,
                    hStdInput = stdinNul,
                    hStdOutput = outWrite,
                    hStdError = errWrite
                };
                TryEnablePrivilege("SeAssignPrimaryTokenPrivilege");
                TryEnablePrivilege("SeIncreaseQuotaPrivilege");
                // 先挂起创建，放进 Job 后再恢复，避免启动瞬间派生的子进程
                // 逃出作业。作业失败不影响启动本身，只是失去孤儿兜底。
                job = CreateKillOnCloseJob();
                var createFlags = CreateUnicodeEnvironment;
                if (job != IntPtr.Zero)
                {
                    createFlags |= CreateSuspended;
                }

                if (!CreateProcessAsUserW(
                        token,
                        null,
                        commandLine,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        true,
                        createFlags,
                        environmentCreated ? environment : IntPtr.Zero,
                        String.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                        ref startup,
                        out process))
                {
                    var code = Marshal.GetLastWin32Error();
                    if (job != IntPtr.Zero)
                    {
                        CloseHandle(job);
                        job = IntPtr.Zero;
                    }

                    error = "捕获输出启动失败（Win32 " + code + "）："
                            + new Win32Exception(code).Message;
                    return null;
                }

                launched = true;
                processId = process.dwProcessId;
                if (job != IntPtr.Zero)
                {
                    jobAssigned = AssignProcessToKillJob(job, process.hProcess);
                    if (jobAssigned)
                    {
                        // 句柄所有权转交给守候线程；代理退出时作业关闭，
                        // 其中尚未退出的命令/子进程会被结束。
                        MonitorKillJob(job);
                        job = IntPtr.Zero;
                    }
                    else
                    {
                        CloseHandle(job);
                        job = IntPtr.Zero;
                    }

                    if (ResumeThread(process.hThread) == 0xFFFFFFFF)
                    {
                        var resumeError = Marshal.GetLastWin32Error();
                        // 进程以 CREATE_SUSPENDED 创建；即使 Job 分配失败，
                        // 也必须终止它，避免留下永久挂起的孤儿进程。
                        TerminateProcess(process.hProcess, 1);
                        error = "恢复捕获进程失败（Win32 " + resumeError + "）。";
                        return null;
                    }
                }

                CloseHandle(outWrite);
                outWrite = IntPtr.Zero;
                CloseHandle(errWrite);
                errWrite = IntPtr.Zero;
                CloseHandle(stdinNul);
                stdinNul = IntPtr.Zero;

                var stdoutCapture = new CapturedStream();
                var stderrCapture = new CapturedStream();
                var stdoutStream = new FileStream(
                    new SafeFileHandle(outRead, ownsHandle: true),
                    FileAccess.Read);
                outRead = IntPtr.Zero;
                var stderrStream = new FileStream(
                    new SafeFileHandle(errRead, ownsHandle: true),
                    FileAccess.Read);
                errRead = IntPtr.Zero;
                var stdoutThread = new Thread(delegate() { stdoutCapture.ReadAll(stdoutStream); });
                stdoutThread.IsBackground = true;
                stdoutThread.Start();
                var stderrThread = new Thread(delegate() { stderrCapture.ReadAll(stderrStream); });
                stderrThread.IsBackground = true;
                stderrThread.Start();

                var waitResult = WaitForSingleObject(process.hProcess, (uint)(waitSeconds * 1000));
                var exited = waitResult == WaitObject0;
                var timedOut = waitResult == WaitTimeout;
                uint exitCode = 0;
                if (exited)
                {
                    GetExitCodeProcess(process.hProcess, out exitCode);
                    stdoutThread.Join(1000);
                    stderrThread.Join(1000);
                }

                // 先读取完成标志再生成快照：若 Done=true，说明全部数据已写入，
                // 快照不会漏掉最后一段；若 Done=false，则不会误报 streamsComplete=true。
                var stdoutDone = stdoutCapture.Done;
                var stderrDone = stderrCapture.Done;
                bool stdoutTruncated;
                bool stderrTruncated;
                var stdoutText = stdoutCapture.Snapshot(out stdoutTruncated);
                var stderrText = stderrCapture.Snapshot(out stderrTruncated);
                var result = new Dictionary<string, object>
                {
                    { "started", true },
                    { "processId", processId },
                    { "target", target },
                    { "elevated", false },
                    { "requestedElevated", false },
                    { "stdout", stdoutText },
                    { "stderr", stderrText },
                    { "outputTruncated", stdoutTruncated || stderrTruncated },
                    { "streamsComplete", exited && stdoutDone && stderrDone },
                    { "timedOut", timedOut },
                    { "waitSeconds", waitSeconds },
                    { "processTreeJob", jobAssigned }
                };
                if (exited)
                {
                    result["exitCode"] = unchecked((int)exitCode);
                }
                else
                {
                    result["exitCode"] = null;
                }

                return result;
            }
            finally
            {
                if (!launched && process.dwProcessId == 0 && error == null)
                {
                    error = "捕获输出启动失败。";
                }

                if (outRead != IntPtr.Zero) CloseHandle(outRead);
                if (outWrite != IntPtr.Zero) CloseHandle(outWrite);
                if (errRead != IntPtr.Zero) CloseHandle(errRead);
                if (errWrite != IntPtr.Zero) CloseHandle(errWrite);
                if (stdinNul != IntPtr.Zero) CloseHandle(stdinNul);
                if (job != IntPtr.Zero) CloseHandle(job);
                if (process.hThread != IntPtr.Zero) CloseHandle(process.hThread);
                if (process.hProcess != IntPtr.Zero) CloseHandle(process.hProcess);
                FreeEnvironment(environment, environmentCustom);
            }
        }

        public static bool TryKillWithToken(
            int processId,
            DateTime expectedCreationTimeUtc,
            IntPtr token,
            out bool terminated,
            out string error)
        {
            terminated = false;
            error = null;
            if (!ImpersonateLoggedOnUser(token))
            {
                error = "无法以普通用户令牌模拟：" + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            var success = false;
            IntPtr process = IntPtr.Zero;
            try
            {
                process = OpenProcess(
                    ProcessTerminate | ProcessQueryLimitedInformation | Synchronize,
                    false,
                    processId);
                if (process == IntPtr.Zero)
                {
                    var code = Marshal.GetLastWin32Error();
                    error = "无法以普通用户权限打开进程（Win32 " + code + "）："
                            + new Win32Exception(code).Message;
                }
                else if (!MatchesCreationTime(process, expectedCreationTimeUtc))
                {
                    error = "进程在打开句柄前已经退出并被复用，拒绝终止。";
                }
                else if (!TerminateProcess(process, 1))
                {
                    var code = Marshal.GetLastWin32Error();
                    error = "结束进程失败（Win32 " + code + "）："
                            + new Win32Exception(code).Message;
                }
                else
                {
                    terminated = WaitForSingleObject(process, 3000) == 0;
                    success = true;
                }
            }
            finally
            {
                if (process != IntPtr.Zero)
                {
                    CloseHandle(process);
                }

                if (!RevertToSelf())
                {
                    // 终止请求已经发出，但代理无法恢复自身身份；继续处理
                    // 后续请求会让它们以受限令牌身份执行。标记为不可用，
                    // 由控制管道拒绝后续操作。
                    IdentityCompromised = true;
                    success = false;
                    error = "结束进程后无法恢复代理身份：" +
                            new Win32Exception(Marshal.GetLastWin32Error()).Message;

                    // 代理已无法恢复自身身份，继续存活只会让宿主误判在线。
                    // 立即退出，由宿主重新拉起一个干净实例。
                    Environment.Exit(1);
                }
            }

            return success;
        }

        private static bool MatchesCreationTime(IntPtr process, DateTime expectedUtc)
        {
            long creationTime;
            long exitTime;
            long kernelTime;
            long userTime;
            if (!GetProcessTimes(
                    process,
                    out creationTime,
                    out exitTime,
                    out kernelTime,
                    out userTime))
            {
                return false;
            }

            try
            {
                var actual = DateTime.FromFileTimeUtc(creationTime);
                return Math.Abs((actual - expectedUtc).TotalSeconds) < 2;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        public static bool IsClientElevatedAndSameUser(
            IntPtr pipeHandle,
            SecurityIdentifier expectedUser,
            out string reason)
        {
            reason = null;
            if (pipeHandle == IntPtr.Zero || expectedUser == null)
            {
                reason = "管道句柄或期望用户 SID 为空。";
                return false;
            }

            uint clientProcessId;
            if (!GetNamedPipeClientProcessId(pipeHandle, out clientProcessId)
                || clientProcessId == 0)
            {
                reason = "无法读取管道客户端进程 ID：Win32 "
                         + Marshal.GetLastWin32Error();
                return false;
            }

            const uint processQueryLimitedInformation = 0x1000;
            var process = OpenProcess(
                processQueryLimitedInformation,
                false,
                (int)clientProcessId);
            if (process == IntPtr.Zero)
            {
                reason = "无法打开管道客户端进程：Win32 "
                         + Marshal.GetLastWin32Error();
                return false;
            }

            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(process, TokenQuery, out token))
                {
                    reason = "无法打开管道客户端进程令牌：Win32 "
                             + Marshal.GetLastWin32Error();
                    return false;
                }

                using (var identity = new WindowsIdentity(token))
                {
                    if (identity.User == null)
                    {
                        reason = "无法读取客户端用户身份。";
                        return false;
                    }

                    if (!identity.User.Equals(expectedUser))
                    {
                        reason = "客户端用户 SID=" + identity.User.Value
                                 + "，期望 " + expectedUser.Value + "。";
                        return false;
                    }

                    if (!IsTokenHighIntegrity(token))
                    {
                        reason = "客户端令牌不是高完整性。";
                        return false;
                    }

                    return true;
                }
            }
            finally
            {
                if (token != IntPtr.Zero)
                {
                    CloseHandle(token);
                }

                CloseHandle(process);
            }
        }

        private static bool IsTokenHighIntegrity(IntPtr token)
        {
            bool high;
            return TryIsTokenHighIntegrity(token, out high) && high;
        }

        private static bool TryIsTokenHighIntegrity(IntPtr token, out bool high)
        {
            high = false;
            int rid;
            if (!TryGetTokenIntegrityRid(token, out rid))
            {
                return false;
            }

            high = rid >= SecurityMandatoryHighRid;
            return true;
        }

        private static bool TryGetTokenIntegrityRid(IntPtr token, out int rid)
        {
            rid = 0;
            int length;
            GetTokenInformation(
                token,
                TokenIntegrityLevel,
                IntPtr.Zero,
                0,
                out length);
            if (length <= 0)
            {
                return false;
            }

            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(
                        token,
                        TokenIntegrityLevel,
                        buffer,
                        length,
                        out length))
                {
                    return false;
                }

                var label = (TokenMandatoryLabel)Marshal.PtrToStructure(
                    buffer,
                    typeof(TokenMandatoryLabel));
                if (label.Label.Sid == IntPtr.Zero)
                {
                    return false;
                }

                var countPointer = GetSidSubAuthorityCount(label.Label.Sid);
                if (countPointer == IntPtr.Zero)
                {
                    return false;
                }

                var count = Marshal.ReadByte(countPointer);
                if (count == 0)
                {
                    return false;
                }

                var ridPointer = GetSidSubAuthority(
                    label.Label.Sid,
                    (uint)(count - 1));
                if (ridPointer == IntPtr.Zero)
                {
                    return false;
                }

                rid = Marshal.ReadInt32(ridPointer);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// 读取当前代理进程的完整性级别 RID，用于判断能否向目标窗口投递输入。
        /// </summary>
        public static bool TryGetCurrentIntegrityRid(out int rid)
        {
            rid = 0;
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
            {
                return false;
            }

            try
            {
                return TryGetTokenIntegrityRid(token, out rid);
            }
            finally
            {
                CloseHandle(token);
            }
        }

        /// <summary>
        /// 读取目标进程的完整性级别 RID。跨权限或受保护进程会返回 false。
        /// </summary>
        public static bool TryGetProcessIntegrityRid(int processId, out int rid)
        {
            rid = 0;
            var process = OpenProcess(
                ProcessQueryLimitedInformation,
                false,
                processId);
            if (process == IntPtr.Zero)
            {
                return false;
            }

            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(process, TokenQuery, out token))
                {
                    return false;
                }

                return TryGetTokenIntegrityRid(token, out rid);
            }
            finally
            {
                if (token != IntPtr.Zero)
                {
                    CloseHandle(token);
                }

                CloseHandle(process);
            }
        }
    }
}

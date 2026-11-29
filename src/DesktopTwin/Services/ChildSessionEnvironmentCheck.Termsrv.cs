using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DesktopTwin.Services;

public static partial class ChildSessionEnvironmentCheck
{
    internal sealed record TermsrvFileState(
        bool Exists,
        bool Intact,
        bool Verified,
        IReadOnlyList<string> Backups);

    private static readonly object TermsrvGate = new();

    internal static event EventHandler? TermsrvVerificationCompleted;

    internal static readonly SemaphoreSlim SfcGate = new(1, 1);
    private static TermsrvFileState _termsrvState = new(false, false, false, Array.Empty<string>());
    private static DateTime _termsrvStateAt = DateTime.MinValue;

    private static int _termsrvGeneration;
    private static bool _termsrvVerifyRunning;
    private static CancellationTokenSource? _termsrvVerificationCancellation;

    private static readonly TimeSpan TermsrvVerifiedTtl = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan TermsrvUnverifiedTtl = TimeSpan.FromSeconds(30);

    internal static TermsrvFileState GetTermsrvState()
    {
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        lock (TermsrvGate)
        {
            var ttl = _termsrvState.Verified ? TermsrvVerifiedTtl : TermsrvUnverifiedTtl;
            var current = _termsrvState with { Backups = CollectTermsrvBackups(system32) };
            if (_termsrvVerifyRunning || DateTime.UtcNow - _termsrvStateAt >= ttl)
                return new TermsrvFileState(File.Exists(Path.Combine(system32, "termsrv.dll")), false, false, current.Backups);
            return current;
        }
    }

    internal static void RequestTermsrvVerification()
    {
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var termsrvPath = Path.Combine(system32, "termsrv.dll");

        lock (TermsrvGate)
        {
            var ttl = _termsrvState.Verified ? TermsrvVerifiedTtl : TermsrvUnverifiedTtl;
            var stale = DateTime.UtcNow - _termsrvStateAt >= ttl;

            if (stale && !_termsrvVerifyRunning)
            {
                _termsrvVerifyRunning = true;
                var backups = CollectTermsrvBackups(system32);
                var generation = _termsrvGeneration;

                var cancellation = new CancellationTokenSource();
                var token = cancellation.Token;
                _termsrvVerificationCancellation = cancellation;
                _ = Task.Run(() => VerifyTermsrvInBackgroundAsync(termsrvPath, backups, generation, cancellation, token));
            }
        }
    }

    private static async Task VerifyTermsrvInBackgroundAsync(string path, IReadOnlyList<string> backups,
        int generation, CancellationTokenSource cancellation, CancellationToken token)
    {
        try
        {
            TermsrvFileState result;
            try
            {
                result = await VerifyTermsrvAsync(path, backups,
                    () => IsTermsrvGenerationCurrent(generation), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                AppLog.Warn("校验 termsrv.dll 失败。", exception);
                result = new TermsrvFileState(File.Exists(path), false, false, backups);
            }

            lock (TermsrvGate)
            {
                if (generation != _termsrvGeneration) return;
                _termsrvState = result;
                _termsrvStateAt = DateTime.UtcNow;
                _termsrvVerifyRunning = false;
            }
            TermsrvVerificationCompleted?.Invoke(null, EventArgs.Empty);
        }
        finally
        {
            lock (TermsrvGate)
            {
                if (ReferenceEquals(_termsrvVerificationCancellation, cancellation))
                    _termsrvVerificationCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private static bool IsTermsrvGenerationCurrent(int generation)
    {
        lock (TermsrvGate) return generation == _termsrvGeneration;
    }

    private static void CancelPendingTermsrvVerification()
    {
        _termsrvVerificationCancellation?.Cancel();
        _termsrvVerificationCancellation = null;
    }

    internal static bool IsTermsrvVerifying
    {
        get
        {
            lock (TermsrvGate)
            {
                return _termsrvVerifyRunning;
            }
        }
    }

    internal static void InvalidateTermsrvCache()
    {
        lock (TermsrvGate)
        {
            _termsrvStateAt = DateTime.MinValue;

            _termsrvGeneration++;
            CancelPendingTermsrvVerification();
            _termsrvVerifyRunning = false;
        }
    }

    internal static TermsrvFileState VerifyTermsrvNow()
    {
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var termsrvPath = Path.Combine(system32, "termsrv.dll");
        var backups = CollectTermsrvBackups(system32);

        int generation;
        lock (TermsrvGate)
        {
            generation = ++_termsrvGeneration;
            CancelPendingTermsrvVerification();
        }

        var result = VerifyTermsrvAsync(termsrvPath, backups, () => true, CancellationToken.None).GetAwaiter().GetResult();

        lock (TermsrvGate)
        {
            if (generation != _termsrvGeneration)
            {
                return result;
            }

            _termsrvState = result;
            _termsrvStateAt = DateTime.UtcNow;
            _termsrvVerifyRunning = false;
        }

        return result;
    }

    private static async Task<TermsrvFileState> VerifyTermsrvAsync(string termsrvPath,
        IReadOnlyList<string> backups, Func<bool> isCurrent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(termsrvPath))
        {
            return new TermsrvFileState(false, false, false, backups);
        }

        if (!IsElevated())
        {
            return new TermsrvFileState(true, false, false, backups);
        }

        var exitCode = await RunSfcVerifyFileAsync(termsrvPath, isCurrent, cancellationToken).ConfigureAwait(false);
        return exitCode switch
        {
            0 => new TermsrvFileState(true, true, true, backups),
            1 => new TermsrvFileState(true, false, true, backups),
            _ => new TermsrvFileState(true, false, false, backups)
        };
    }

    internal static IReadOnlyList<string> CollectBackupsNow()
    {
        return CollectTermsrvBackups(Environment.GetFolderPath(Environment.SpecialFolder.System));
    }

    private static List<string> CollectTermsrvBackups(string system32)
    {
        var backups = new List<string>();
        foreach (var name in TermsrvBackupNames)
        {
            if (File.Exists(Path.Combine(system32, name)))
            {
                backups.Add(name);
            }
        }

        return backups;
    }

    private static Task<int> RunSfcVerifyFileAsync(string path, Func<bool> isCurrent, CancellationToken cancellationToken)
    {
        return SfcVerificationQueue.RunAsync(SfcGate, TimeSpan.FromMinutes(3.5), isCurrent, () =>
        {
            if (IsSfcProcessRunning())
            {
                AppLog.Info("已有 sfc 进程在运行，本次跳过校验。");
                return -1;
            }

            return RunSfcVerifyFileCore(path);
        }, cancellationToken);
    }

    internal static bool IsSfcProcessRunning()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("sfc");
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception)
        {
            AppLog.Warn("无法枚举 sfc 进程，按「没有在运行」处理。", exception);
            return false;
        }

        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static int RunSfcVerifyFileCore(string path)
    {
        try
        {
            var sfc = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "sfc.exe");

            if (!File.Exists(sfc))
            {
                return -1;
            }

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = sfc,
                Arguments = "/verifyfile=" + path,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (process is null)
            {
                return -1;
            }

            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is InvalidOperationException
                                                      or System.ComponentModel.Win32Exception)
                {
                }

                return -1;
            }

            return process.ExitCode;
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception
                                              or IOException)
        {
            AppLog.Warn("运行 sfc /verifyfile 失败。", exception);
            return -1;
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or PlatformNotSupportedException)
        {
            return false;
        }
    }
}

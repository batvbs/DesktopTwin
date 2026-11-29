using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;
using Microsoft.Win32;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

public static partial class EnvironmentFixer
{
    public sealed record Result(bool Success, string Message);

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

    private static Result FixTermServiceStopped()
    {
        if (!ServiceNativeMethods.TryStart("TermService", out var error))
        {
            return new Result(false, error);
        }

        return new Result(true, Locale.Get("Fix.ServiceStarted"));
    }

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

    private static Result FixRdpDisabled(CancellationToken cancellationToken)
    {
        var policyValue = ChildSessionEnvironmentCheck.ReadInt(
            RegistryHive.LocalMachine,
            ChildSessionEnvironmentCheck.TerminalServerPolicyRegistryPath,
            "fDenyTSConnections");
        if (policyValue is not null)
        {
            return new Result(false, Locale.Get("Fix.GroupPolicyOverrides"));
        }

        if (!TryWriteDword(
                ChildSessionEnvironmentCheck.TerminalServerRegistryPath,
                "fDenyTSConnections",
                0,
                out var writeError))
        {
            return new Result(false, writeError);
        }

        var after = ChildSessionEnvironmentCheck.ReadInt(
            RegistryHive.LocalMachine,
            ChildSessionEnvironmentCheck.TerminalServerRegistryPath,
            "fDenyTSConnections");
        if (after != 0)
        {
            return new Result(false, Locale.Get("Fix.RegistryReadBackNotZero"));
        }

        var restart = RestartTermService(cancellationToken);
        return restart.Success
            ? new Result(true, Locale.Get("Fix.RdpEnabledNeedRestart"))
            : new Result(false, Locale.Format("Fix.RdpRestoreFailed", restart.Message));
    }

    private static Result FixRdpWrapper(CancellationToken cancellationToken)
    {
        var current = ChildSessionEnvironmentCheck.ReadServiceDll();
        if (!ChildSessionEnvironmentCheck.IsServiceDllHijacked(current))
        {
            return new Result(true, Locale.Get("Fix.AlreadyNativeDll"));
        }

        var backupPath = WriteBackup(current);

        if (!TryWriteString(
                ChildSessionEnvironmentCheck.TermServiceParametersRegistryPath,
                "ServiceDll",
                ChildSessionEnvironmentCheck.GetNativeServiceDllPath(),
                RegistryValueKind.ExpandString,
                out var writeError))
        {
            return new Result(false, writeError);
        }

        var after = ChildSessionEnvironmentCheck.ReadServiceDll();
        if (ChildSessionEnvironmentCheck.IsServiceDllHijacked(after))
        {
            return new Result(false, Locale.Get("Fix.RegistryStillForeignDll"));
        }

        var persistence = FixToolPersistence();
        var restart = RestartTermService(cancellationToken);

        if (!restart.Success)
        {
            return new Result(false, Locale.Format("Fix.RestoreFailed", restart.Message));
        }

        var message = Locale.Get("Fix.RestoredNative");
        message += " " + persistence.Message;
        message += backupPath is null
            ? string.Empty
            : Locale.Format("Fix.BackupSaved", backupPath);
        message += Locale.Get("Fix.ConcurrentGone");

        return new Result(true, message);
    }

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

    private static bool HasActiveNonConsoleSession()
    {
        var console = ChildSessionNativeMethods.TryGetConsoleSessionId();

        foreach (var session in ChildSessionNativeMethods.EnumerateSessions())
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

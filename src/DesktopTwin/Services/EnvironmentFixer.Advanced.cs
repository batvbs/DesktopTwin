using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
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

}

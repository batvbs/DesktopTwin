using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security;
using System.Text;
using System;
using DesktopTwin.Interop;
using Microsoft.Win32;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

public static partial class ChildSessionEnvironmentCheck
{
    internal const string PasswordLessRegistryPath =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device";

    internal const string TerminalServerRegistryPath =
        @"SYSTEM\CurrentControlSet\Control\Terminal Server";

    internal const string TerminalServerPolicyRegistryPath =
        @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";

    internal const string TermServiceParametersRegistryPath =
        @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";

    internal const string CurrentVersionRegistryPath =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    internal const int PasswordLessHelloOnlyValue = 2;

    private static readonly string[] HomeEditionIds =
    [
        "Core",
        "CoreSingleLanguage",
        "CoreCountrySpecific",
        "CoreN",
        "Starter",
        "Home"
    ];

    public enum Severity
    {
        Warning,

        Notice,

        Inactive
    }

    public sealed record Issue(
        string Id,
        string Title,
        string Summary,
        string Detail,
        Severity IssueSeverity,
        bool IsBlocking,
        bool CanAutoFix);

    public static IReadOnlyList<Issue> Collect(bool includeCredentialHint = false) =>
        Collect(includeCredentialHint, out _, out _);

    private static List<Issue> Collect(bool includeCredentialHint,
        out IReadOnlyList<ToolPersistenceHit> persistence, out bool scanIncomplete)
    {
        var issues = new List<Issue>();

        CollectConnectionIssues(issues);
        persistence = GetToolPersistenceHits(out scanIncomplete);
        CollectToolPersistenceIssue(issues, persistence, scanIncomplete);
        CollectTermsrvIssue(issues);

        CollectCredentialIssue(issues, includeCredentialHint);

        return issues;
    }

    internal static IReadOnlyList<Issue> CollectForConnection()
    {
        var issues = new List<Issue>();
        CollectConnectionIssues(issues);
        return issues;
    }

    private static void CollectConnectionIssues(List<Issue> issues)
    {

        CollectEditionIssue(issues);
        CollectChildSessionApiIssue(issues);
        CollectTermServiceIssue(issues);
        CollectRdpHostIssue(issues);
        CollectPasswordLessIssue(issues);
        CollectRdpWrapperIssue(issues);

        CollectServiceDllTypeIssue(issues);
        CollectServiceKeyIssue(issues);
        CollectRdpSecurityIssue(issues);
    }

    private static void CollectCredentialIssue(List<Issue> issues, bool include)
    {
        if (!include || HasBlockingIssue(issues))
        {
            return;
        }

        issues.Add(new Issue(
            "credential-rejected",
            Locale.Get("Check.Credential.Title"),
            Locale.Get("Check.Credential.Summary"),
            Locale.Get("Check.Credential.Detail"),
            Severity.Notice,
            IsBlocking: false,
            CanAutoFix: true));
    }

    public static IReadOnlyList<Issue> CollectAll(bool includeCredentialHint = false)
    {
        var active = new Dictionary<string, Issue>(StringComparer.Ordinal);
        var issues = Collect(includeCredentialHint, out var persistence, out var scanIncomplete);
        foreach (var issue in issues)
        {
            active[issue.Id] = issue;
        }

        var all = new List<Issue>(8);

        void Add(
            string id,
            string titleKey,
            string summaryKey,
            string inactiveDetailKey,
            object? summaryValue,
            object? detailValue,
            bool CanAutoFix)
        {
            AddOrInactive(
                all, active, id, titleKey, summaryKey, inactiveDetailKey,
                summaryValue, detailValue, blocking: false);
        }

        Add(
            "home-edition",
            "Check.Home.Title",
            "Check.Home.Summary",
            "Check.Home.InactiveDetail",
            ReadString(RegistryHive.LocalMachine, CurrentVersionRegistryPath, "EditionID")
                ?? Locale.Get("Check.Unknown"),
            ReadString(RegistryHive.LocalMachine, CurrentVersionRegistryPath, "EditionID")
                ?? Locale.Get("Check.Unknown"),
            CanAutoFix: false);

        Add(
            "child-session-api-missing",
            "Check.OldSystem.Title",
            "Check.OldSystem.Summary",
            "Check.OldSystem.InactiveDetail",
            Environment.OSVersion.VersionString,
            Environment.OSVersion.VersionString,
            CanAutoFix: false);

        var (serviceState, serviceStartType) = QueryTermService();

        Add(
            "termservice-disabled",
            "Check.TermDisabled.Title",
            "Check.TermDisabled.Summary",
            "Check.TermDisabled.InactiveDetail",
            serviceStartType,
            serviceStartType,
            CanAutoFix: true);

        Add(
            "termservice-stopped",
            "Check.TermStopped.Title",
            "Check.TermStopped.Summary",
            "Check.TermStopped.InactiveDetail",
            serviceState,
            serviceState,
            CanAutoFix: true);

        Add(
            "rdp-disabled",
            "Check.RdpOff.Title",
            "Check.RdpOff.Summary",
            "Check.RdpOff.InactiveDetail",
            ReadInt(
                RegistryHive.LocalMachine,
                TerminalServerPolicyRegistryPath,
                "fDenyTSConnections")?.ToString(CultureInfo.InvariantCulture)
            ?? ReadInt(
                RegistryHive.LocalMachine,
                TerminalServerRegistryPath,
                "fDenyTSConnections")?.ToString(CultureInfo.InvariantCulture)
            ?? Locale.Get("Check.NotSet"),
            ReadInt(
                RegistryHive.LocalMachine,
                TerminalServerPolicyRegistryPath,
                "fDenyTSConnections")?.ToString(CultureInfo.InvariantCulture)
            ?? ReadInt(
                RegistryHive.LocalMachine,
                TerminalServerRegistryPath,
                "fDenyTSConnections")?.ToString(CultureInfo.InvariantCulture)
            ?? Locale.Get("Check.NotSet"),
            CanAutoFix: true);

        Add(
            "hello-only",
            "Check.HelloOnly.Title",
            "Check.HelloOnly.Summary",
            "Check.HelloOnly.InactiveDetail",
            ReadInt(
                RegistryHive.LocalMachine,
                PasswordLessRegistryPath,
                "DevicePasswordLessBuildVersion")?.ToString(CultureInfo.InvariantCulture)
            ?? Locale.Get("Check.NotSet"),
            ReadInt(
                RegistryHive.LocalMachine,
                PasswordLessRegistryPath,
                "DevicePasswordLessBuildVersion")?.ToString(CultureInfo.InvariantCulture)
            ?? Locale.Get("Check.NotSet"),
            CanAutoFix: true);

        Add(
            "rdp-wrapper",
            "Check.Wrapper.Title",
            "Check.Wrapper.Summary",
            "Check.Wrapper.InactiveDetail",
            Path.GetFileName(ReadServiceDll() ?? string.Empty),
            ReadServiceDll() ?? Locale.Get("Check.ReadFailed"),
            CanAutoFix: true);

        AppendAdvancedSpecs(all, active, persistence, scanIncomplete);

        Add(
            "credential-rejected",
            "Check.Credential.Title",
            "Check.Credential.Summary",
            "Check.Credential.InactiveDetail",
            null,
            null,
            CanAutoFix: true);

        return all;
    }

    public static bool HasBlockingIssue(IReadOnlyList<Issue> issues)
    {
        foreach (var issue in issues)
        {
            if (issue.IsBlocking)
            {
                return true;
            }
        }

        return false;
    }

    public static string BuildSummary(IReadOnlyList<Issue> issues)
    {
        if (issues.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var issue in issues)
        {
            if (builder.Length > 0)
            {
                builder.AppendLine().AppendLine();
            }

            builder.AppendLine(Locale.Format("Check.SummaryEntry", issue.Title));
            builder.Append(issue.Detail);
        }

        return builder.ToString();
    }

    public static string BuildDiagnosticSnapshot()
    {
        var builder = new StringBuilder();

        builder.AppendLine(Locale.Format(
            "Check.Snapshot.AppVersion",
            DescribeAppVersion(),
            System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription));

        builder.AppendLine(Locale.Format(
            "Check.Snapshot.Elevated",
            IsElevated() ? Locale.Get("Check.Yes") : Locale.Get("Check.No")));

        builder.AppendLine(Locale.Format("Check.Snapshot.OsVersion", Environment.OSVersion.VersionString, Environment.Is64BitProcess));
        builder.AppendLine(Locale.Format("Check.Snapshot.WindowsVersion", ReadString(RegistryHive.LocalMachine, CurrentVersionRegistryPath, "DisplayVersion") ?? Locale.Get("Check.Unknown")));
        builder.AppendLine(Locale.Format("Check.Snapshot.Build", ReadString(RegistryHive.LocalMachine, CurrentVersionRegistryPath, "CurrentBuild") ?? Locale.Get("Check.Unknown")));
        builder.AppendLine(Locale.Format("Check.Snapshot.Edition", ReadString(RegistryHive.LocalMachine, CurrentVersionRegistryPath, "EditionID") ?? Locale.Get("Check.Unknown")));
        builder.AppendLine(Locale.Format("Check.Snapshot.Product", ReadString(RegistryHive.LocalMachine, CurrentVersionRegistryPath, "ProductName") ?? Locale.Get("Check.Unknown")));
        builder.AppendLine(Locale.Format("Check.Snapshot.RdpPort", ChildSessionNativeMethods.GetConfiguredRdpPort()));
        builder.AppendLine(Locale.Format("Check.Snapshot.DenyTsConnections", ReadInt(RegistryHive.LocalMachine, TerminalServerRegistryPath, "fDenyTSConnections")?.ToString(CultureInfo.InvariantCulture) ?? Locale.Get("Check.NotSet")));
        builder.AppendLine(Locale.Format("Check.Snapshot.TermService", DescribeTermService()));
        builder.AppendLine(Locale.Format("Check.Snapshot.ServiceDll", ReadServiceDll() ?? Locale.Get("Check.ReadFailed")));

        try
        {
            builder.AppendLine(Locale.Format("Check.Snapshot.ChildSessions", ChildSessionNativeMethods.IsChildSessionsEnabled()));
            builder.AppendLine(Locale.Format("Check.Snapshot.CurrentSession", ChildSessionNativeMethods.TryGetChildSessionId()?.ToString(CultureInfo.InvariantCulture) ?? Locale.Get("Check.None")));
        }
        catch (Exception exception)
        {
            builder.AppendLine(Locale.Format("Check.Snapshot.ChildSessionFailed", exception.Message));
        }

        builder.AppendLine(Locale.Format(
            "Check.Snapshot.LastFailure",
            _lastConnectionFailureSummary ?? Locale.Get("Check.None")));
        builder.AppendLine(Locale.Format("Check.Snapshot.LogDirectory", AppLog.LogDirectory));

        var issues = Collect();
        builder.AppendLine();
        builder.AppendLine(Locale.Get("Check.Snapshot.Header"));
        builder.AppendLine(issues.Count == 0 ? Locale.Get("Check.NoIssues") : BuildSummary(issues));
        return builder.ToString();
    }

    private static string DescribeAppVersion()
    {
        var assembly = typeof(ChildSessionEnvironmentCheck).Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }

        return assembly.GetName().Version?.ToString(3) ?? Locale.Get("Check.Unknown");
    }

    private static string? _lastConnectionFailureSummary;

    internal static void RecordConnectionFailure(int errorCode, int? extendedErrorCode, string message)
    {
        var summary = message;
        var newline = summary.IndexOfAny(['\r', '\n']);
        if (newline > 0)
        {
            summary = summary[..newline];
        }

        if (summary.Length > 160)
        {
            summary = summary[..160] + "…";
        }

        _lastConnectionFailureSummary = Locale.Format(
            "Check.Snapshot.LastFailureValue",
            summary,
            errorCode,
            extendedErrorCode?.ToString(CultureInfo.InvariantCulture) ?? Locale.Get("Check.None"));
    }

    internal static void ClearConnectionFailure() => _lastConnectionFailureSummary = null;

    internal static string? ReadServiceDll() =>
        ReadString(RegistryHive.LocalMachine, TermServiceParametersRegistryPath, "ServiceDll");

    internal static string GetNativeServiceDllPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "termsrv.dll");

    internal static bool IsServiceDllHijacked(string? serviceDll)
    {
        if (string.IsNullOrWhiteSpace(serviceDll))
        {
            return false;
        }

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(serviceDll);
            return !string.Equals(
                Path.GetFullPath(expanded),
                Path.GetFullPath(GetNativeServiceDllPath()),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or NotSupportedException
                                              or PathTooLongException)
        {
            return true;
        }
    }

    private static void CollectEditionIssue(List<Issue> issues)
    {
        var editionId = ReadString(
            RegistryHive.LocalMachine,
            CurrentVersionRegistryPath,
            "EditionID");
        if (string.IsNullOrWhiteSpace(editionId))
        {
            return;
        }

        foreach (var homeEditionId in HomeEditionIds)
        {
            if (!string.Equals(editionId, homeEditionId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            issues.Add(new Issue(
                "home-edition",
                Locale.Get("Check.Home.Title"),
                Locale.Get("Check.Home.Summary"),
                Locale.Format("Check.Home.Detail", editionId),
                Severity.Notice,
                IsBlocking: false,
                CanAutoFix: false));
            return;
        }
    }

    private static void CollectChildSessionApiIssue(List<Issue> issues)
    {
        try
        {
            _ = ChildSessionNativeMethods.IsChildSessionsEnabled();
        }
        catch (EntryPointNotFoundException)
        {
            issues.Add(new Issue(
                "child-session-api-missing",
                Locale.Get("Check.OldSystem.Title"),
                Locale.Get("Check.OldSystem.Summary"),
                Locale.Get("Check.OldSystem.Detail"),
                Severity.Warning,
                IsBlocking: true,
                CanAutoFix: false));
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                              or InvalidOperationException)
        {
            AppLog.Warn("检查 Child Session API 时出现异常。", exception);
        }
    }

    private static void CollectTermServiceIssue(List<Issue> issues)
    {
        var (state, startType) = QueryTermService();

        if (startType is "Disabled" or "已禁用")
        {
            issues.Add(new Issue(
                "termservice-disabled",
                Locale.Get("Check.TermDisabled.Title"),
                Locale.Get("Check.TermDisabled.Summary"),
                Locale.Get("Check.TermDisabled.Detail"),
                Severity.Warning,
                IsBlocking: true,
                CanAutoFix: true));
            return;
        }

        if (state is "Stopped" or "已停止")
        {
            issues.Add(new Issue(
                "termservice-stopped",
                Locale.Get("Check.TermStopped.Title"),
                Locale.Get("Check.TermStopped.Summary"),
                Locale.Get("Check.TermStopped.Detail"),
                Severity.Warning,
                IsBlocking: true,
                CanAutoFix: true));
        }
    }

    private static void CollectRdpHostIssue(List<Issue> issues)
    {
        var policyValue = ReadInt(
            RegistryHive.LocalMachine,
            TerminalServerPolicyRegistryPath,
            "fDenyTSConnections");
        var localValue = policyValue is null
            ? ReadInt(RegistryHive.LocalMachine, TerminalServerRegistryPath, "fDenyTSConnections")
            : null;
        var denyTsConnections = policyValue ?? localValue;
        if (denyTsConnections != 1)
        {
            return;
        }

        var byPolicy = policyValue is not null;

        issues.Add(new Issue(
            "rdp-disabled",
            Locale.Get("Check.RdpOff.Title"),
            Locale.Get("Check.RdpOff.Summary"),
            byPolicy
                ? Locale.Get("Check.RdpOff.Detail.Policy")
                : Locale.Get("Check.RdpOff.Detail.Local"),
            Severity.Warning,
            IsBlocking: true,
            CanAutoFix: !byPolicy));
    }

    private static void CollectPasswordLessIssue(List<Issue> issues)
    {
        var passwordLessVersion = ReadInt(
            RegistryHive.LocalMachine,
            PasswordLessRegistryPath,
            "DevicePasswordLessBuildVersion");
        if (passwordLessVersion != PasswordLessHelloOnlyValue)
        {
            return;
        }

        issues.Add(new Issue(
            "hello-only",
            Locale.Get("Check.HelloOnly.Title"),
            Locale.Get("Check.HelloOnly.Summary"),
            Locale.Get("Check.HelloOnly.Detail"),
            Severity.Warning,
            IsBlocking: true,
            CanAutoFix: true));
    }

    private static void CollectRdpWrapperIssue(List<Issue> issues)
    {
        var serviceDll = ReadServiceDll();
        if (!IsServiceDllHijacked(serviceDll))
        {
            return;
        }

        issues.Add(new Issue(
            "rdp-wrapper",
            Locale.Get("Check.Wrapper.Title"),
            Locale.Format("Check.Wrapper.Summary", Path.GetFileName(serviceDll ?? string.Empty)),
            Locale.Format("Check.Wrapper.Detail", serviceDll),
            Severity.Warning,
            IsBlocking: true,
            CanAutoFix: true));
    }

    internal static (string State, string StartType) QueryTermService()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\TermService");
            var start = key?.GetValue("Start") as int?;
            var startType = start switch
            {
                2 => "Automatic",
                3 => "Manual",
                4 => "Disabled",
                _ => "Unknown"
            };

            var state = ServiceNativeMethods.TryQueryState("TermService", out var currentState)
                ? currentState switch
                {
                    1 => "Stopped",
                    2 => "StartPending",
                    3 => "StopPending",
                    4 => "Running",
                    _ => "Unknown"
                }
                : "Unknown";

            return (state, startType);
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            return ("Unknown", "Unknown");
        }
    }

    private static string DescribeTermService()
    {
        var (state, startType) = QueryTermService();
        return $"{state} / {startType}";
    }

    internal static int? ReadInt(RegistryHive hive, string path, string name)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path);
            return key?.GetValue(name) as int?;
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            return null;
        }
    }

    internal static string? ReadString(RegistryHive hive, string path, string name)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            return null;
        }
    }
}

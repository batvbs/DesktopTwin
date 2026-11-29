using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System;
using DesktopTwin.Interop;
using DesktopTwin.Localization;
using Microsoft.Win32;

namespace DesktopTwin.Services;

public static partial class ChildSessionEnvironmentCheck
{
    internal const string TermServiceKeyPath = @"SYSTEM\CurrentControlSet\Services\TermService";

    internal const string RdpTcpRegistryPath =
        @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";

    private static readonly string[] ToolKeywords =
    [
        "rdpwrap",
        "rdp wrapper",
        "rdp-wrapper",
        "rdp_wrapper",
        "rdpwrapper",
        "superrdp",
        "termwrap",
        "umwrap",
        "endpwrap",
        "rdpwinst",
        "rdpwupdater",
        "rdp_cnc",
        "rdp-cnc",
        "rdp-switch",
        "autoupdate.bat",
        "rdpwrap.ini"
    ];

    private static readonly string[] TermsrvBackupNames =
    [
        ".termsrv.dll",
        "termsrv.dll.bak",
        "termsrv.dll.orig",
        "termsrv.dll.rdpwrap",
        "termsrv.dll.uninstall_bak",
        "termsrv.dll.old"
    ];

    internal readonly record struct ServiceDllEntry(bool Exists, RegistryValueKind Kind, string? Value);

    internal sealed record ServiceKeyDeviation(string Field, string Current, string Expect);

    internal sealed record RdpSecurityDowngrade(string Name, int Current, int Expect);

    internal sealed record ToolPersistenceHit(
        string Kind,
        string Target,
        string Reason,
        string TaskPath = "",
        string RegistryRoot = "",
        string RegistryPath = "",
        string ValueName = "");

    internal static ServiceDllEntry GetServiceDllEntry()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(TermServiceParametersRegistryPath);
            if (key is null)
            {
                return new ServiceDllEntry(false, RegistryValueKind.Unknown, null);
            }

            var names = key.GetValueNames();
            foreach (var name in names)
            {
                if (!string.Equals(name, "ServiceDll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return new ServiceDllEntry(
                    true,
                    key.GetValueKind(name),
                    key.GetValue(name) as string);
            }

            return new ServiceDllEntry(false, RegistryValueKind.Unknown, null);
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            return new ServiceDllEntry(false, RegistryValueKind.Unknown, null);
        }
    }

    internal static IReadOnlyList<ServiceKeyDeviation> GetServiceKeyDeviations()
    {
        var deviations = new List<ServiceKeyDeviation>();

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var serviceKey = baseKey.OpenSubKey(TermServiceKeyPath);
            if (serviceKey is null)
            {
                return deviations;
            }

            var imagePath = serviceKey.GetValue("ImagePath") as string;
            if (!string.IsNullOrWhiteSpace(imagePath) && !LooksLikeSvchostNetworkService(imagePath))
            {
                deviations.Add(new ServiceKeyDeviation(
                    "ImagePath",
                    imagePath,
                    @"%SystemRoot%\System32\svchost.exe -k NetworkService"));
            }

            var objectName = serviceKey.GetValue("ObjectName") as string;
            if (!string.IsNullOrWhiteSpace(objectName)
                && objectName.IndexOf("NetworkService", StringComparison.OrdinalIgnoreCase) < 0)
            {
                deviations.Add(new ServiceKeyDeviation(
                    "ObjectName",
                    objectName,
                    @"NT AUTHORITY\NetworkService"));
            }

            if (serviceKey.GetValue("DependOnService") is string[] dependencies && dependencies.Length > 0)
            {
                if (!Contains(dependencies, "RPCSS"))
                {
                    deviations.Add(new ServiceKeyDeviation(
                        "DependOnService",
                        string.Join(",", dependencies),
                        "RPCSS"));
                }
                else if (HasServiceKey(baseKey, "StateRepository")
                         && !Contains(dependencies, "StateRepository"))
                {
                    deviations.Add(new ServiceKeyDeviation(
                        "DependOnService",
                        string.Join(",", dependencies),
                        "RPCSS,StateRepository"));
                }
            }
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            AppLog.Warn("读取 TermService 服务键失败。", exception);
        }

        return deviations;
    }

    internal static IReadOnlyList<RdpSecurityDowngrade> GetRdpSecurityDowngrades()
    {
        var result = new List<RdpSecurityDowngrade>();

        Add(RdpTcpRegistryPath, "UserAuthentication", 1);
        Add(RdpTcpRegistryPath, "SecurityLayer", 2);
        Add(RdpTcpRegistryPath, "MinEncryptionLevel", 2);
        return result;

        void Add(string path, string name, int expected)
        {
            var current = ReadInt(RegistryHive.LocalMachine, path, name);
            if (current is { } value && value < expected)
            {
                result.Add(new RdpSecurityDowngrade(name, value, expected));
            }
        }
    }

    internal static IReadOnlyList<ToolPersistenceHit> GetToolPersistenceHits()
    {
        return GetToolPersistenceHits(out _);
    }

    internal static IReadOnlyList<ToolPersistenceHit> GetToolPersistenceHits(out bool scanIncomplete)
    {
        int scanGeneration;
        lock (ObligationGate)
        {
            scanGeneration = _obligationGeneration;
        }

        var deep = ShouldDeepScanPersistence();
        var hits = new List<ToolPersistenceHit>(
            GetCachedTaskHits(deep, out var scannedNow, out var taskScanIncomplete));
        hits.AddRange(GetRunKeyHits(out var runIncomplete));

        lock (ScanGate)
        {
            _runScanIncomplete = runIncomplete;
        }

        ReleaseStickyDeepScanIfClean(
            hits,
            deep && scannedNow,
            taskScanIncomplete,
            runIncomplete,
            scanGeneration);

        scanIncomplete = taskScanIncomplete || runIncomplete;
        return hits;
    }

    internal static void MarkTamperingObserved()
    {
        lock (ObligationGate)
        {
            _obligationGeneration++;

            if (_persistenceDeepScanSticky)
            {
                return;
            }

            _persistenceDeepScanSticky = true;
            DeepScanObligationChanged?.Invoke(true);
        }
    }

    private static bool ShouldDeepScanPersistence()
    {
        var state = GetTermsrvState();

        if (!state.Exists || (state.Verified && !state.Intact))
        {
            lock (ObligationGate)
            {
                _obligationGeneration++;

                if (!_persistenceDeepScanSticky)
                {
                    _persistenceDeepScanSticky = true;
                    DeepScanObligationChanged?.Invoke(true);
                }
            }
        }

        return _persistenceDeepScanSticky;
    }

    private static void ReleaseStickyDeepScanIfClean(
        List<ToolPersistenceHit> hits,
        bool freshDeepScan,
        bool taskScanIncomplete,
        bool runScanIncomplete,
        int scanGeneration)
    {
        if (!_persistenceDeepScanSticky || hits.Count > 0 || !freshDeepScan)
        {
            return;
        }

        if (taskScanIncomplete || runScanIncomplete)
        {
            return;
        }

        var state = GetTermsrvState();
        if (!state.Exists || !state.Verified || !state.Intact)
        {
            return;
        }

        lock (ObligationGate)
        {
            if (scanGeneration != _obligationGeneration)
            {
                AppLog.Info("扫描结论已过期，本次不解除深扫义务。");
                return;
            }

            _persistenceDeepScanSticky = false;
            DeepScanObligationChanged?.Invoke(false);
        }
    }

    internal static void InvalidateScanCache()
    {
        lock (ScanGate)
        {
            _taskScanAt = DateTime.MinValue;
            _taskScanDeep = false;
            _taskScanIncomplete = false;
            _runScanIncomplete = false;
        }

        InvalidateTermsrvCache();
    }

    private static void CollectServiceDllTypeIssue(List<Issue> issues)
    {
        var entry = GetServiceDllEntry();

        if (entry.Exists && IsServiceDllHijacked(entry.Value))
        {
            return;
        }

        if (entry.Exists && entry.Kind == RegistryValueKind.ExpandString)
        {
            return;
        }

        issues.Add(new Issue(
            "termservice-dll-type",
            Locale.Get("Check.DllType.Title"),
            entry.Exists
                ? Locale.Format("Check.DllType.Summary.Kind", entry.Kind.ToString())
                : Locale.Get("Check.DllType.Summary.Missing"),
            entry.Exists
                ? Locale.Format("Check.DllType.Detail.Kind", entry.Value ?? string.Empty, entry.Kind.ToString())
                : Locale.Get("Check.DllType.Detail.Missing"),
            Severity.Warning,
            IsBlocking: true,
            CanAutoFix: true));
    }

    private static void CollectServiceKeyIssue(List<Issue> issues)
    {
        var deviations = GetServiceKeyDeviations();
        if (deviations.Count == 0)
        {
            return;
        }

        var builder = new StringBuilder();
        foreach (var deviation in deviations)
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(Locale.Format(
                "Check.ServiceKey.Detail.Item",
                deviation.Field,
                deviation.Current,
                deviation.Expect));
        }

        issues.Add(new Issue(
            "termservice-key-broken",
            Locale.Get("Check.ServiceKey.Title"),
            Locale.Format(
                "Check.ServiceKey.Summary",
                deviations.Count,
                string.Join(Locale.Get("Common.ListSeparator"), deviations.Select(d => d.Field).Distinct())),
            Locale.Format("Check.ServiceKey.Detail", builder.ToString()),
            Severity.Warning,
            IsBlocking: true,
            CanAutoFix: true));
    }

    private static void CollectToolPersistenceIssue(List<Issue> issues)
    {
        var hits = GetToolPersistenceHits(out var scanIncomplete);

        if (scanIncomplete)
        {
            issues.Add(new Issue(
                "rdp-tool-persistence-incomplete",
                Locale.Get("Check.Persistence.IncompleteTitle"),
                Locale.Get("Check.Persistence.IncompleteSummary"),
                Locale.Get("Check.Persistence.IncompleteDetail"),
                Severity.Notice,
                IsBlocking: false,
                CanAutoFix: false));
        }

        if (hits.Count == 0)
        {
            return;
        }

        var tasks = 0;
        var runs = 0;
        var builder = new StringBuilder();
        foreach (var hit in hits)
        {
            if (hit.Kind == "task")
            {
                tasks++;
            }
            else
            {
                runs++;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append("· ").Append(hit.Target).Append(" — ").Append(hit.Reason);
        }

        issues.Add(new Issue(
            "rdp-tool-persistence",
            Locale.Get("Check.Persistence.Title"),
            Locale.Format(
                IsTaskScanIncomplete()
                    ? "Check.Persistence.SummaryIncomplete"
                    : "Check.Persistence.Summary",
                tasks,
                runs),
            Locale.Format("Check.Persistence.Detail", builder.ToString()),
            Severity.Notice,
            IsBlocking: false,
            CanAutoFix: true));
    }

    private static void CollectRdpSecurityIssue(List<Issue> issues)
    {
        var downgrades = GetRdpSecurityDowngrades();
        if (downgrades.Count == 0)
        {
            return;
        }

        var builder = new StringBuilder();
        foreach (var downgrade in downgrades)
        {
            if (builder.Length > 0)
            {
                builder.Append('、');
            }

            builder.Append(downgrade.Name).Append('=').Append(downgrade.Current);
        }

        issues.Add(new Issue(
            "rdp-security-downgraded",
            Locale.Get("Check.RdpSecurity.Title"),
            Locale.Format("Check.RdpSecurity.Summary", builder.ToString()),
            Locale.Format(
                "Check.RdpSecurity.Detail",
                string.Join("\n", downgrades.Select(
                    d => Locale.Format("Check.RdpSecurity.Detail.Item", d.Name, d.Current, d.Expect)))),
            Severity.Notice,
            IsBlocking: false,
            CanAutoFix: true));
    }

    private static void CollectTermsrvIssue(List<Issue> issues)
    {
        var state = GetTermsrvState();

        if (state.Exists && (!state.Verified || state.Intact))
        {
            return;
        }

        MarkTamperingObserved();

        var backups = state.Backups.Count == 0
            ? Locale.Get("Check.Termsrv.NoBackup")
            : Locale.Format("Check.Termsrv.Backups", string.Join("、", state.Backups));

        issues.Add(new Issue(
            "termsrv-dll-tampered",
            Locale.Get("Check.Termsrv.Title"),
            state.Exists
                ? Locale.Get("Check.Termsrv.Summary.Dirty")
                : Locale.Get("Check.Termsrv.Summary.Missing"),
            Locale.Format(
                state.Exists ? "Check.Termsrv.Detail.Dirty" : "Check.Termsrv.Detail.Missing",
                backups),
            Severity.Warning,

            IsBlocking: false,
            CanAutoFix: true));
    }

    private static void AddOrInactive(
        List<Issue> all,
        Dictionary<string, Issue> active,
        string id,
        string titleKey,
        string summaryKey,
        string inactiveDetailKey,
        object? summaryValue,
        object? detailValue,
        bool blocking)
    {
        if (active.TryGetValue(id, out var found))
        {
            all.Add(found);
            return;
        }

        all.Add(new Issue(
            id,
            Locale.Get(titleKey),
            Locale.Format("Check.Inactive.Summary", Locale.Format(summaryKey, summaryValue)),
            Locale.Format(inactiveDetailKey, detailValue),
            Severity.Inactive,
            IsBlocking: false,

            CanAutoFix: false));
    }

    private static void AppendAdvancedSpecs(List<Issue> all, Dictionary<string, Issue> active)
    {
        var dllEntry = GetServiceDllEntry();
        AddOrInactive(
            all, active,
            "termservice-dll-type",
            "Check.DllType.Title",
            "Check.DllType.InactiveSummary",
            "Check.DllType.InactiveDetail",
            dllEntry.Exists ? dllEntry.Kind.ToString() : Locale.Get("Check.None"),
            dllEntry.Exists ? dllEntry.Kind.ToString() : Locale.Get("Check.None"),
            blocking: true);

        var deviations = GetServiceKeyDeviations();
        AddOrInactive(
            all, active,
            "termservice-key-broken",
            "Check.ServiceKey.Title",
            "Check.ServiceKey.InactiveSummary",
            "Check.ServiceKey.InactiveDetail",
            deviations.Count == 0 ? Locale.Get("Check.None") : deviations.Count.ToString(CultureInfo.InvariantCulture),
            deviations.Count == 0 ? Locale.Get("Check.None") : deviations.Count.ToString(CultureInfo.InvariantCulture),
            blocking: true);

        var persistence = GetToolPersistenceHits();

        var scanReadable = IsTaskScanReadable();
        var scanIncomplete = IsTaskScanIncomplete();
        var persistenceState = !scanReadable
            ? Locale.Get("Check.Persistence.Unreadable")
            : scanIncomplete
                ? Locale.Format("Check.Persistence.Incomplete", persistence.Count)
                : persistence.Count.ToString(CultureInfo.InvariantCulture);

        AddOrInactive(
            all, active,
            "rdp-tool-persistence",
            "Check.Persistence.Title",
            scanReadable && !scanIncomplete
                ? "Check.Persistence.InactiveSummary"
                : "Check.Persistence.StateSummary",
            "Check.Persistence.InactiveDetail",
            persistenceState,
            persistenceState,
            blocking: false);

        AddOrInactive(
            all, active,
            "rdp-tool-persistence-incomplete",
            "Check.Persistence.IncompleteTitle",
            "Check.Persistence.IncompleteInactive",
            "Check.Persistence.IncompleteDetail",
            scanIncomplete ? Locale.Get("Check.Persistence.IncompleteValue") : Locale.Get("Check.None"),
            scanIncomplete ? Locale.Get("Check.Persistence.IncompleteValue") : Locale.Get("Check.None"),
            blocking: false);

        var downgrades = GetRdpSecurityDowngrades();
        AddOrInactive(
            all, active,
            "rdp-security-downgraded",
            "Check.RdpSecurity.Title",
            "Check.RdpSecurity.InactiveSummary",
            "Check.RdpSecurity.InactiveDetail",
            downgrades.Count == 0 ? Locale.Get("Check.None") : downgrades.Count.ToString(CultureInfo.InvariantCulture),
            downgrades.Count == 0 ? Locale.Get("Check.None") : downgrades.Count.ToString(CultureInfo.InvariantCulture),
            blocking: false);

        var termsrv = GetTermsrvState();
        AddOrInactive(
            all, active,
            "termsrv-dll-tampered",
            "Check.Termsrv.Title",
            "Check.Termsrv.InactiveSummary",
            "Check.Termsrv.InactiveDetail",
            DescribeTermsrvState(termsrv),
            DescribeTermsrvState(termsrv),
            blocking: false);
    }


    private static string DescribeTermsrvState(TermsrvFileState state)
    {
        if (!state.Exists)
        {
            return Locale.Get("Check.Termsrv.State.Missing");
        }

        if (!state.Verified)
        {
            return Locale.Get("Check.Termsrv.State.Unknown");
        }

        return state.Intact
            ? Locale.Get("Check.Termsrv.State.Intact")
            : Locale.Get("Check.Termsrv.State.Dirty");
    }

    private static readonly object ScanGate = new();
    private static DateTime _taskScanAt = DateTime.MinValue;
    private static IReadOnlyList<ToolPersistenceHit> _taskScanCache = Array.Empty<ToolPersistenceHit>();

    private static bool _taskScanIncomplete;

    private static bool _runScanIncomplete;

    private static bool _taskScanDeep;

    private static bool _persistenceDeepScanSticky;

    internal static Action<bool>? DeepScanObligationChanged;

    private static readonly object ObligationGate = new();

    private static int _obligationGeneration;

    internal static void RestoreDeepScanObligation(bool pending)
    {
        _persistenceDeepScanSticky = pending;
    }

    internal static bool IsTaskScanIncomplete()
    {
        lock (ScanGate)
        {
            return _taskScanIncomplete || _runScanIncomplete;
        }
    }

    internal static bool IsTaskScanReadable()
    {
        try
        {
            var tasksRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "Tasks");

            using var entries = Directory.EnumerateFileSystemEntries(tasksRoot).GetEnumerator();
            _ = entries.MoveNext();
            return true;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or SecurityException)
        {
            return false;
        }
    }

    private static readonly TimeSpan TaskScanTtl = TimeSpan.FromSeconds(30);

    private static IReadOnlyList<ToolPersistenceHit> GetCachedTaskHits(
        bool deep,
        out bool scannedNow,
        out bool incomplete)
    {
        lock (ScanGate)
        {
            if (DateTime.UtcNow - _taskScanAt < TaskScanTtl && (!deep || _taskScanDeep))
            {
                scannedNow = false;
                incomplete = _taskScanIncomplete;
                return _taskScanCache;
            }

            _taskScanCache = ScanScheduledTasks(deep, out var scanned);
            _taskScanIncomplete = scanned;
            _taskScanAt = DateTime.UtcNow;
            _taskScanDeep = deep;
            scannedNow = true;

            incomplete = scanned;
            return _taskScanCache;
        }
    }

    private static List<ToolPersistenceHit> ScanScheduledTasks(
        bool includeMicrosoftSubtree,
        out bool incomplete)
    {
        var hits = new List<ToolPersistenceHit>();
        incomplete = false;

        var tasksRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "Tasks");

        if (!Directory.Exists(tasksRoot))
        {
            incomplete = true;
            return hits;
        }

        var pending = new Stack<string>();
        pending.Push(tasksRoot);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();

            string[] files;
            string[] subdirectories;
            try
            {
                files = Directory.GetFiles(directory);
                subdirectories = Directory.GetDirectories(directory);
            }
            catch (Exception exception) when (exception is IOException
                                                  or UnauthorizedAccessException
                                                  or SecurityException)
            {
                incomplete = true;
                AppLog.Warn($"跳过无法读取的任务目录 {directory}。", exception);
                continue;
            }

            foreach (var subdirectory in subdirectories)
            {
                pending.Push(subdirectory);
            }

            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(tasksRoot, file);
                var taskName = Path.GetFileName(file);
                var taskPath = @"\" + relative.Replace('/', '\\');

                if (ContainsKeyword(taskName))
                {
                    hits.Add(new ToolPersistenceHit(
                        "task",
                        taskPath,
                        Locale.Get("Check.Persistence.Reason.Name"),
                        TaskPath: taskPath));
                    continue;
                }

                if (!includeMicrosoftSubtree
                    && relative.StartsWith(
                        "Microsoft" + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var content = TryReadTextFile(file);
                if (content is null)
                {
                    incomplete = true;
                    continue;
                }

                if (!ContainsKeyword(content))
                {
                    continue;
                }

                hits.Add(new ToolPersistenceHit(
                    "task",
                    taskPath,
                    Locale.Get("Check.Persistence.Reason.Content"),
                    TaskPath: taskPath));
            }
        }

        return hits;
    }

    private static List<ToolPersistenceHit> GetRunKeyHits(out bool incomplete)
    {
        var hits = new List<ToolPersistenceHit>();
        incomplete = false;

        var locations = new List<(RegistryKey Root, string Path, string Label)>
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKLM"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "HKLM"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "HKLM"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", "HKLM"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKCU"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "HKCU"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", "HKLM"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", "HKCU")
        };

        try
        {
            foreach (var sid in Registry.Users.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var suffix in new[] { @"\Run", @"\RunOnce" })
                {
                    locations.Add((
                        Registry.Users,
                        sid + @"\SOFTWARE\Microsoft\Windows\CurrentVersion" + suffix,
                        "HKU\\" + sid));
                }
            }
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            incomplete = true;
            AppLog.Warn("枚举其它用户的自启项失败。", exception);
        }

        foreach (var (root, path, label) in locations)
        {
            try
            {
                using var key = root.OpenSubKey(path);
                if (key is null)
                {
                    continue;
                }

                foreach (var name in key.GetValueNames())
                {
                    if (key.GetValue(name) is not string data || string.IsNullOrWhiteSpace(data))
                    {
                        continue;
                    }

                    if (!ContainsKeyword(name) && !ContainsKeyword(data))
                    {
                        continue;
                    }

                    hits.Add(new ToolPersistenceHit(
                        "run",
                        $"{label}\\{path} → {name}",
                        data,
                        RegistryRoot: root == Registry.CurrentUser ? "HKCU"
                            : root == Registry.Users ? "HKU"
                            : "HKLM",
                        RegistryPath: path,
                        ValueName: name));
                }
            }
            catch (Exception exception) when (exception is SecurityException
                                                  or UnauthorizedAccessException
                                                  or IOException)
            {
                incomplete = true;
                AppLog.Warn($"读取自启项 {label}\\{path} 失败。", exception);
            }
        }

        return hits;
    }

    private static string? TryReadTextFile(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            if (bytes.Length > 1 && (bytes[0] == 0xFF && bytes[1] == 0xFE
                                     || bytes[0] == 0x3C && bytes[1] == 0x00))
            {
                return Encoding.Unicode.GetString(bytes);
            }

            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or SecurityException)
        {
            return null;
        }
    }

    private static bool ContainsKeyword(string text)
    {
        foreach (var keyword in ToolKeywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeSvchostNetworkService(string imagePath)
    {
        var expanded = Environment.ExpandEnvironmentVariables(imagePath);
        if (expanded.IndexOf("svchost.exe", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return expanded.Contains("-k", StringComparison.OrdinalIgnoreCase)
               && expanded.Contains("NetworkService", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(string[] values, string expected)
    {
        foreach (var value in values)
        {
            if (string.Equals(value, expected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasServiceKey(RegistryKey baseKey, string serviceName)
    {
        try
        {
            using var key = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName);
            return key is not null;
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            return false;
        }
    }
}

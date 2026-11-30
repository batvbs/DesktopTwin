using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;
using Microsoft.Win32;

namespace DesktopTwin.Services;

public static class ChildSessionProcessLauncher
{
    private const string TaskNamePrefix = "DesktopTwin-SessionLaunch-";

    private static readonly object LaunchGate = new();
    private static readonly HashSet<Task> ActiveLaunches = [];
    private static readonly HashSet<string> PendingTasks = [];
    private static readonly CancellationTokenSource ShutdownCancellation = new();
    private static bool _stopping;
    private static Task? _stopOperation;

    internal const string UserClassesPrefix = @"Software\Classes";

    internal const string TaskSchedulerClsid = "{0f87369f-a4e5-4cfc-bd3e-73e6154572dd}";

    private const int TaskActionExecute = 0;
    private const int TaskCreate = 2;
    private const int TaskLogonInteractiveToken = 3;

    private const int TaskRunLevelHighest = 1;

    private const int TaskRunLevelLimited = 0;

    private const int TaskRunUseSessionId = 0x4;

    public static Task LaunchAsync(
        uint childSessionId,
        string executablePath,
        string arguments,
        bool runAsAdministrator,
        CancellationToken cancellationToken = default)
    {
        var fullPath = ValidateExecutablePath(executablePath);
        var workingDirectory = Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory;
        return TrackLaunch(token => LaunchWithTemporaryTaskAsync(
            childSessionId, fullPath, arguments ?? string.Empty, workingDirectory,
            runAsAdministrator, TaskNamePrefix, ChildSessionNativeMethods.TryGetChildSessionId, token), cancellationToken);
    }

    internal static Task TrackLaunch(Func<CancellationToken, Task> launch, CancellationToken token)
    {
        lock (LaunchGate)
        {
            if (_stopping) return Task.FromCanceled(new CancellationToken(true));
            var linked = CancellationTokenSource.CreateLinkedTokenSource(token, ShutdownCancellation.Token);
            var task = Task.Run(async () =>
            {
                using (linked) await launch(linked.Token).ConfigureAwait(false);
            }, CancellationToken.None);
            ActiveLaunches.Add(task);
            _ = task.ContinueWith(completed =>
            {
                lock (LaunchGate) ActiveLaunches.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    internal static Task LaunchInputReceiverAsync(uint sessionId, string path, string arguments, CancellationToken token)
    {
        var fullPath = ValidateExecutablePath(path);
        return TrackLaunch(cancel => LaunchWithTemporaryTaskAsync(sessionId, fullPath, arguments,
            Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory, true, TaskNamePrefix,
            ChildSessionNativeMethods.TryGetChildSessionId, cancel, requireWindow: false), token);
    }

    internal static Task StopAsync() => StopAsync(TimeSpan.FromSeconds(10));

    internal static async Task StopAsync(TimeSpan timeout)
    {
        Task operation;
        lock (LaunchGate)
        {
            _stopping = true;
            if (_stopOperation is null || _stopOperation.IsFaulted || _stopOperation.IsCanceled)
                _stopOperation = Task.Run(StopCoreAsync);
            operation = _stopOperation;
        }

        try { await operation.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException error) when (!operation.IsCompleted)
        {
            throw new TimeoutException("启动任务清理尚未完成，请稍候再尝试退出。", error);
        }
    }

    private static async Task StopCoreAsync()
    {
        Task[] active;
        lock (LaunchGate) active = ActiveLaunches.ToArray();
        ShutdownCancellation.Cancel();
        try { await Task.WhenAll(active).ConfigureAwait(false); }
        catch (Exception error) { AppLog.Warn("退出时收尾启动操作。", error); }
        string[] pending;
        lock (LaunchGate) pending = PendingTasks.ToArray();
        foreach (var name in pending) DeleteTemporaryTask(name);
    }

    public static string ValidateExecutablePath(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("目标程序路径不能为空。", nameof(executablePath));
        }

        var fullPath = Path.GetFullPath(executablePath);

        if (!Path.IsPathFullyQualified(fullPath)
            || fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "只允许启动本地驱动器上的程序，不接受网络路径或设备路径。",
                nameof(executablePath));
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("要启动的程序不存在。", fullPath);
        }

        if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("当前只允许启动 .exe 程序。", nameof(executablePath));
        }

        return fullPath;
    }

    public static void SweepOrphanTasks()
    {
        object? schedulerObject = null;
        object? rootFolderObject = null;
        try
        {
            EnsureNoUserClassOverride();

            var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedulerType is null)
            {
                return;
            }

            schedulerObject = Activator.CreateInstance(schedulerType);
            if (schedulerObject is null)
            {
                return;
            }

            dynamic scheduler = schedulerObject;
            scheduler.Connect();
            rootFolderObject = scheduler.GetFolder("\\");
            dynamic rootFolder = rootFolderObject;

            foreach (var taskName in EnumerateTaskNames(rootFolder))
            {
                if (!IsOwnedTemporaryTask(taskName))
                {
                    continue;
                }
                lock (LaunchGate) { if (PendingTasks.Contains(taskName)) continue; }

                try
                {
                    rootFolder.DeleteTask(taskName, 0);
                    AppLog.Info($"已清理残留的临时计划任务 {taskName}");
                }
                catch (COMException exception)
                {
                    AppLog.Warn($"清理残留计划任务 {taskName} 失败。", exception);
                }
            }
        }
        catch (InvalidOperationException exception)
        {
            AppLog.Warn("跳过残留计划任务清扫：COM 注册未通过校验。", exception);
        }
        catch (Exception exception) when (exception is COMException
                                              or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
                                              or InvalidCastException)
        {
            AppLog.Warn("清扫残留计划任务失败，忽略。", exception);
        }
        finally
        {
            ReleaseComObject(rootFolderObject);
            ReleaseComObject(schedulerObject);
        }
    }

    internal static bool IsOwnedTemporaryTask(string name)
    {
        var prefix = name.StartsWith(TaskNamePrefix, StringComparison.Ordinal) ? TaskNamePrefix
            : name.StartsWith("DesktopTwin-SessionAgent-", StringComparison.Ordinal) ? "DesktopTwin-SessionAgent-" : null;
        return prefix is not null && Guid.TryParseExact(name[prefix.Length..], "N", out _);
    }

    private static string[] EnumerateTaskNames(dynamic rootFolder)
    {
        object? taskCollection = null;
        var names = new List<string>();

        try
        {
            taskCollection = rootFolder.GetTasks(1);
            dynamic tasks = taskCollection;
            var count = (int)tasks.Count;

            for (var index = 1; index <= count; index++)
            {
                object? taskObject = null;
                try
                {
                    taskObject = tasks.Item(index);
                    dynamic task = taskObject;
                    names.Add((string)task.Name);
                }
                finally
                {
                    ReleaseComObject(taskObject);
                }
            }

            return [.. names];
        }
        catch (Exception exception) when (exception is COMException
                                              or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
                                              or InvalidCastException)
        {
            return [.. names];
        }
        finally
        {
            ReleaseComObject(taskCollection);
        }
    }

    private static void EnsureTaskSchedulerIsTrusted()
    {
        EnsureNoUserClassOverride();
        EnsureMachineRegistrationIsSystemOwned();
    }

    internal static void EnsureNoUserClassOverride()
    {
        bool clsidOverride;
        bool progIdOverride;

        try
        {
            using var userClasses = Registry.CurrentUser.OpenSubKey(
                $@"{UserClassesPrefix}\CLSID\{TaskSchedulerClsid}");
            clsidOverride = userClasses is not null;

            using var userProgId = Registry.CurrentUser.OpenSubKey(
                $@"{UserClassesPrefix}\Schedule.Service");
            progIdOverride = userProgId is not null;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            AppLog.Warn("无法读取 HKCU 的 COM 注册，按「可能已被覆盖」处理。", exception);
            throw new InvalidOperationException(
                "无法读取当前用户的 COM 注册信息，无法确认任务计划程序未被劫持，已中止在分身中启动程序。",
                exception);
        }

        ThrowIfOverridePresent(clsidOverride, progIdOverride);
    }

    internal static void ThrowIfOverridePresent(bool clsidOverride, bool progIdOverride)
    {
        if (clsidOverride)
        {
            throw new InvalidOperationException(
                $@"任务计划程序的 COM 类存在用户级注册覆盖（HKCU\{UserClassesPrefix}\CLSID\{TaskSchedulerClsid}），"
                + "可能已被劫持。已中止在分身中启动程序。");
        }

        if (progIdOverride)
        {
            throw new InvalidOperationException(
                $@"任务计划程序的 ProgID 存在用户级注册覆盖（HKCU\{UserClassesPrefix}\Schedule.Service），"
                + "可能已被劫持。已中止在分身中启动程序。");
        }
    }

    private static void EnsureMachineRegistrationIsSystemOwned()
    {
        const string progIdPath = $@"{UserClassesPrefix}\Schedule.Service\CLSID";
        const string classesRoot = $@"{UserClassesPrefix}\CLSID";

        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                RegistryView.Registry64);

            using var progIdKey = localMachine.OpenSubKey(progIdPath);
            var clsid = progIdKey?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(clsid))
            {
                return;
            }

            if (!string.Equals(clsid, TaskSchedulerClsid, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "任务计划程序的 ProgID 指向了非预期的 COM 类（"
                    + clsid
                    + "），可能已被劫持。已中止在分身中启动程序。");
            }

            using var clsidKey = localMachine.OpenSubKey($@"{classesRoot}\{clsid}\InprocServer32");
            var serverPath = clsidKey?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(serverPath))
            {
                return;
            }

            var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var expanded = Environment.ExpandEnvironmentVariables(serverPath);

            bool isUnderSystem;
            try
            {
                isUnderSystem = Path.GetFullPath(expanded)
                    .StartsWith(
                        Path.GetFullPath(systemDirectory) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception exception) when (exception is ArgumentException
                                                  or NotSupportedException
                                                  or PathTooLongException)
            {
                AppLog.Warn($"任务计划程序的 COM 注册路径无法解析：{expanded}", exception);
                throw new InvalidOperationException(
                    "任务计划程序的 COM 注册指向了无法解析的路径（" + expanded + "），已中止在分身中启动程序。",
                    exception);
            }

            if (!isUnderSystem)
            {
                throw new InvalidOperationException(
                    "任务计划程序的 COM 注册指向了非系统目录（"
                    + expanded
                    + "），可能已被劫持。已中止在分身中启动程序。");
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            AppLog.Warn("无法读取 HKLM 的任务计划程序注册信息，跳过该层校验。", exception);
        }
    }

    internal static async Task LaunchWithTemporaryTaskAsync(uint childSessionId, string executablePath,
        string arguments, string workingDirectory, bool runAsAdministrator,
        string taskNamePrefix, Func<uint?> getSessionId, CancellationToken cancellationToken, bool requireWindow = true)
    {
        void ValidateSession()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (getSessionId() != childSessionId)
                throw new InvalidOperationException("目标分身会话已改变，放弃启动。");
        }
        ValidateSession();
        EnsureTaskSchedulerIsTrusted();
        var workerPath = SessionLaunchChannel.EnsureWorkerInstalled();
        using var channel = new SessionLaunchChannel(workerPath, childSessionId);
        var taskName = taskNamePrefix + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        var accountName = identity.Name;
        object? schedulerObject = null;
        object? rootFolderObject = null;
        object? taskDefinitionObject = null;
        object? actionObject = null;
        object? triggerObject = null;
        object? registeredTaskObject = null;
        object? runningTaskObject = null;
        var registrationAttempted = false;
        try
        {
            await SessionLaunchTransaction.ExecuteAsync(
                registerAndRun: () =>
                {
                    ValidateSession();
                    var schedulerType = Type.GetTypeFromProgID("Schedule.Service")
                        ?? throw new InvalidOperationException("当前 Windows 未提供任务计划程序 COM 服务。");
                    schedulerObject = Activator.CreateInstance(schedulerType)
                        ?? throw new InvalidOperationException("无法创建任务计划程序 COM 对象。");
                    dynamic scheduler = schedulerObject;
                    scheduler.Connect();
                    rootFolderObject = scheduler.GetFolder("\\");
                    dynamic rootFolder = rootFolderObject;
                    taskDefinitionObject = scheduler.NewTask(0);
                    dynamic definition = taskDefinitionObject;
                    definition.RegistrationInfo.Author = "DesktopTwin";
                    definition.RegistrationInfo.Description = $"临时启动代理进入分身会话 {childSessionId}";
                    definition.Settings.Enabled = true;
                    definition.Settings.Hidden = true;
                    definition.Settings.AllowDemandStart = true;
                    definition.Settings.DisallowStartIfOnBatteries = false;
                    definition.Settings.StopIfGoingOnBatteries = false;
                    definition.Settings.ExecutionTimeLimit = "PT0S";
                    triggerObject = ConfigureTaskExpiry(taskDefinitionObject, DateTime.UtcNow, TimeSpan.FromMinutes(2));
                    definition.Principal.UserId = accountName;
                    definition.Principal.LogonType = TaskLogonInteractiveToken;
                    definition.Principal.RunLevel = runAsAdministrator ? TaskRunLevelHighest : TaskRunLevelLimited;
                    actionObject = definition.Actions.Create(TaskActionExecute);
                    dynamic action = actionObject;
                    action.Path = workerPath;
                    action.Arguments = $"--launch-worker {channel.PipeName} {Environment.ProcessId}";
                    action.WorkingDirectory = Path.GetDirectoryName(workerPath);
                    ValidateSession();
                    registrationAttempted = true;
                    lock (LaunchGate) PendingTasks.Add(taskName);
                    registeredTaskObject = rootFolder.RegisterTaskDefinition(taskName, definition, TaskCreate,
                        accountName, null, TaskLogonInteractiveToken, null);
                    ValidateSession();
                    dynamic registeredTask = registeredTaskObject;
                    runningTaskObject = registeredTask.RunEx(null, TaskRunUseSessionId,
                        checked((int)childSessionId), null);
                    if (runningTaskObject is null) throw new InvalidOperationException("未取得启动代理的任务实例。");
                    return Task.CompletedTask;
                },
                connect: () => channel.ConnectAsync(cancellationToken),
                deleteAndVerify: () =>
                {
                    if (registrationAttempted) DeleteTemporaryTask(taskName);
                    return Task.CompletedTask;
                },
                launchAndConfirm: () =>
                {
                    ValidateSession();
                    return channel.LaunchAndConfirmAsync(executablePath, arguments, workingDirectory,
                        cancellationToken, requireWindow: requireWindow);
                }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseComObject(runningTaskObject);
            ReleaseComObject(registeredTaskObject);
            ReleaseComObject(triggerObject);
            ReleaseComObject(actionObject);
            ReleaseComObject(taskDefinitionObject);
            ReleaseComObject(rootFolderObject);
            ReleaseComObject(schedulerObject);
        }
    }

    internal static void DeleteTemporaryTask(string taskName)
    {
        EnsureTaskSchedulerIsTrusted();
        object? schedulerObject = null;
        object? folderObject = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("无法连接任务计划程序进行清理。");
            schedulerObject = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("无法创建清理任务的 COM 对象。");
            dynamic scheduler = schedulerObject;
            scheduler.Connect();
            folderObject = scheduler.GetFolder("\\");
            dynamic folder = folderObject;
            Exception? lastError = null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    try { folder.DeleteTask(taskName, 0); }
                    catch (Exception error) when (IsTaskNotFound(error)) { }
                    if (TaskExists(folderObject, taskName))
                        throw new InvalidOperationException("删除后任务仍然存在。");
                    lock (LaunchGate) PendingTasks.Remove(taskName);
                    AppLog.Info($"已删除并确认不存在的临时任务 {taskName}");
                    return;
                }
                catch (Exception error) when (error is COMException or InvalidOperationException or IOException
                    or UnauthorizedAccessException)
                {
                    lastError = error;
                    if (attempt < 3) Thread.Sleep(100 * (attempt + 1));
                }
            }
            throw new InvalidOperationException($"临时任务 {taskName} 清理失败，未授权目标启动。", lastError);
        }
        finally
        {
            ReleaseComObject(folderObject);
            ReleaseComObject(schedulerObject);
        }
    }

    internal static object ConfigureTaskExpiry(object definitionObject, DateTime now, TimeSpan lifetime)
    {
        dynamic definition = definitionObject;
        definition.Settings.DeleteExpiredTaskAfter = "PT0S";
        object triggerObject = definition.Triggers.Create(1);
        dynamic expiry = triggerObject;
        expiry.StartBoundary = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        expiry.EndBoundary = now.Add(lifetime).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        expiry.Enabled = false;
        return triggerObject;
    }

    private static bool TaskExists(object folderObject, string taskName)
    {
        object? task = null;
        try
        {
            dynamic folder = folderObject;
            task = folder.GetTask(taskName);
            if (task is null) throw new IOException("任务计划程序未返回可核对的任务结果。");
            return true;
        }
        catch (Exception error) when (IsTaskNotFound(error)) { return false; }
        finally { ReleaseComObject(task); }
    }

    private static bool IsTaskNotFound(Exception error) =>
        error.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003);

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }
}

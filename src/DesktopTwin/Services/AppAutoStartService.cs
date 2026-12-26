using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;

namespace DesktopTwin.Services;

/// <summary>
/// DesktopTwin 自身启动参数的轻量解析与会话守卫。
/// </summary>
internal static class AppStartupCommandLine
{
    public const string AutoStartArgument = "--autostart";

    public static bool IsAutoStart(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, AutoStartArgument, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 自动启动任务是否应在当前会话中继续执行。
    ///
    /// 子会话（分身）内的触发始终跳过；默认仅允许控制台会话。
    /// <paramref name="allowAnyInteractiveSession"/> 为 true 时允许 RDP 等其它交互式会话，
    /// 但不会放行 Session 0。子会话查询失败时失败关闭，避免把分身误当成主会话。
    /// </summary>
    public static bool ShouldRunAutoStart(
        uint currentSessionId,
        bool childSessionKnown,
        uint? childSessionId,
        uint? consoleSessionId,
        bool allowAnyInteractiveSession)
    {
        if (currentSessionId == 0)
        {
            return false;
        }

        if (!allowAnyInteractiveSession)
        {
            return consoleSessionId is { } console && console == currentSessionId;
        }

        if (!childSessionKnown)
        {
            return false;
        }

        return childSessionId != currentSessionId;
    }

    public static bool ShouldRunAutoStartNow(bool allowAnyInteractiveSession)
    {
        var currentSessionId = (uint)Process.GetCurrentProcess().SessionId;
        var childSessionKnown = ChildSessionNativeMethods.TryQueryChildSessionId(out var childSessionId);
        var consoleSessionId = ChildSessionNativeMethods.TryGetConsoleSessionId();
        return ShouldRunAutoStart(
            currentSessionId,
            childSessionKnown,
            childSessionId,
            consoleSessionId,
            allowAnyInteractiveSession);
    }
}

/// <summary>
/// 管理 DesktopTwin 自身的固定登录计划任务。
///
/// 任务只启动 DesktopTwin.exe --autostart，路径固定在当前程序文件；
/// 不读取调用方提供的路径或参数。该任务由 <see cref="StartupSnoozeService"/> 排除在
/// 分身启动项隔离之外，由进程内会话守卫负责跳过分身/非控制台触发。
/// </summary>
internal static class AppAutoStartService
{
    internal const string TaskName = "DesktopTwin-AppAutoStart";
    internal const string TaskDescription = "DesktopTwin 开机自启";
    internal const string TaskArguments = AppStartupCommandLine.AutoStartArgument;
    internal const int TaskLogonInteractiveToken = 3;
    internal const int TaskRunLevelHighest = 1;
    internal const int TaskInstancesIgnoreNew = 2;
    internal const int TaskActionExecute = 0;
    internal const int TaskCreateOrUpdate = 6;
    internal const int TaskTriggerLogon = 9;

    /// <summary>
    /// 串行化计划任务同步与界面开关修改：所有任务读写及对应设置提交都在同一入口内完成，
    /// 避免启动时的后台同步用旧状态覆盖用户刚完成的开关操作。
    /// </summary>
    private static readonly SemaphoreSlim StateGate = new(1, 1);

    /// <summary>任务在计划任务树中的相对路径（根目录任务带前导反斜杠）。</summary>
    internal static string ScheduledTaskRelativePath => @"\" + TaskName;

    internal static bool IsOwnScheduledTaskRelative(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
        {
            return false;
        }

        return string.Equals(
            relative.Trim(),
            ScheduledTaskRelativePath,
            StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasExpectedRegistrationInfo(string? author, string? description) =>
        string.Equals(author, ChildSessionProcessLauncher.TaskAuthor, StringComparison.Ordinal)
        && string.Equals(description, TaskDescription, StringComparison.Ordinal);

    internal static string BuildTaskArguments() => TaskArguments;

    /// <summary>
    /// 按当前已保存设置同步计划任务（普通启动时的后台校准）。
    /// 在串行入口内重新读取设置，确保不会覆盖用户随后所做的界面修改。
    /// </summary>
    public static Task<(bool Success, string Error)> ReconcileAsync(
        SettingsService settings,
        string? executablePath)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return RunSerializedAsync(() =>
        {
            if (!settings.Current.Startup.AutoStartWithWindows)
            {
                var deleted = TryDelete(out var deleteError);
                return (deleted, deleted ? string.Empty : deleteError);
            }

            return EnsureWithPath(executablePath);
        });
    }

    /// <summary>
    /// 界面开关入口：在同一个串行入口内修改任务并提交设置，成功后才更新设置值。
    /// </summary>
    public static async Task<(bool Success, string Error)> SetEnabledAsync(
        SettingsService settings,
        bool enabled,
        string? executablePath)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var result = await RunSerializedAsync(() =>
        {
            bool success;
            string error;
            if (enabled)
            {
                (success, error) = EnsureWithPath(executablePath);
            }
            else
            {
                success = TryDelete(out error);
                if (success)
                {
                    error = string.Empty;
                }
            }

            if (success)
            {
                settings.Current.Startup.AutoStartWithWindows = enabled;
                settings.SaveSoon();
            }

            return (success, error);
        }).ConfigureAwait(false);
        return result;
    }

    private static (bool Success, string Error) EnsureWithPath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return (false, "无法确定当前 DesktopTwin 可执行文件路径。");
        }

        var registered = TryEnsureRegistered(executablePath, out var registerError);
        return (registered, registered ? string.Empty : registerError);
    }

    private static async Task<(bool Success, string Error)> RunSerializedAsync(
        Func<(bool Success, string Error)> action)
    {
        await StateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(action).ConfigureAwait(false);
        }
        finally
        {
            StateGate.Release();
        }
    }

    /// <summary>
    /// 创建或刷新当前用户的开机自启计划任务。同名但来源不同的任务会被拒绝覆盖。
    /// </summary>
    public static bool TryEnsureRegistered(string executablePath, out string error)
    {
        error = string.Empty;
        object? schedulerObject = null;
        object? rootFolderObject = null;
        object? existingTaskObject = null;
        object? existingDefinitionObject = null;
        object? existingInfoObject = null;
        object? taskDefinitionObject = null;
        object? registrationInfoObject = null;
        object? settingsObject = null;
        object? principalObject = null;
        object? triggersObject = null;
        object? actionsObject = null;
        object? triggerObject = null;
        object? actionObject = null;
        object? registeredTaskObject = null;

        try
        {
            var fullPath = ChildSessionProcessLauncher.ValidateExecutablePath(executablePath);
            var workingDirectory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(workingDirectory))
            {
                throw new InvalidOperationException("DesktopTwin 可执行文件没有可用的工作目录。");
            }

            var accountName = ChildSessionProcessLauncher.GetCurrentUserAccountName();
            ChildSessionProcessLauncher.EnsureTaskSchedulerIsTrusted();

            var schedulerType = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("当前 Windows 未提供任务计划程序 COM 服务。");
            schedulerObject = Activator.CreateInstance(schedulerType)
                ?? throw new InvalidOperationException("无法创建任务计划程序 COM 对象。");
            dynamic scheduler = schedulerObject;
            scheduler.Connect();

            rootFolderObject = scheduler.GetFolder("\\");
            dynamic rootFolder = rootFolderObject;

            try
            {
                existingTaskObject = rootFolder.GetTask(TaskName);
            }
            catch (Exception exception) when (ChildSessionProcessLauncher.IsTaskNotFound(exception))
            {
                existingTaskObject = null;
            }

            if (existingTaskObject is not null)
            {
                dynamic existingTask = existingTaskObject;
                existingDefinitionObject = existingTask.Definition;
                dynamic existingDefinition = existingDefinitionObject;
                existingInfoObject = existingDefinition.RegistrationInfo;
                dynamic existingInfo = existingInfoObject;
                if (!HasExpectedRegistrationInfo(
                        existingInfo.Author as string,
                        existingInfo.Description as string))
                {
                    throw new InvalidOperationException(
                        $"计划任务 {TaskName} 已存在，但不是 DesktopTwin 创建的同名任务，拒绝覆盖。");
                }
            }

            taskDefinitionObject = scheduler.NewTask(0);
            dynamic taskDefinition = taskDefinitionObject;

            registrationInfoObject = taskDefinition.RegistrationInfo;
            dynamic registrationInfo = registrationInfoObject;
            registrationInfo.Author = ChildSessionProcessLauncher.TaskAuthor;
            registrationInfo.Description = TaskDescription;

            settingsObject = taskDefinition.Settings;
            dynamic settings = settingsObject;
            settings.Enabled = true;
            settings.Hidden = true;
            settings.AllowDemandStart = true;
            settings.DisallowStartIfOnBatteries = false;
            settings.StopIfGoingOnBatteries = false;
            settings.ExecutionTimeLimit = "PT0S";
            settings.MultipleInstances = TaskInstancesIgnoreNew;
            settings.RunOnlyIfIdle = false;

            principalObject = taskDefinition.Principal;
            dynamic principal = principalObject;
            principal.UserId = accountName;
            principal.LogonType = TaskLogonInteractiveToken;
            principal.RunLevel = TaskRunLevelHighest;

            triggersObject = taskDefinition.Triggers;
            dynamic triggers = triggersObject;
            triggerObject = triggers.Create(TaskTriggerLogon);
            dynamic trigger = triggerObject;
            trigger.UserId = accountName;
            trigger.Enabled = true;

            actionsObject = taskDefinition.Actions;
            dynamic actions = actionsObject;
            actionObject = actions.Create(TaskActionExecute);
            dynamic action = actionObject;
            action.Path = fullPath;
            action.Arguments = TaskArguments;
            action.WorkingDirectory = workingDirectory;

            registeredTaskObject = rootFolder.RegisterTaskDefinition(
                TaskName,
                taskDefinition,
                TaskCreateOrUpdate,
                accountName,
                null,
                TaskLogonInteractiveToken,
                null);
            if (registeredTaskObject is null)
            {
                throw new InvalidOperationException("任务计划程序没有返回已注册的开机自启任务。");
            }

            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            error = exception.GetBaseException().Message;
            AppLog.Warn("注册 DesktopTwin 开机自启任务失败：" + error, exception);
            return false;
        }
        finally
        {
            Release(registeredTaskObject);
            Release(actionObject);
            Release(triggerObject);
            Release(actionsObject);
            Release(triggersObject);
            Release(principalObject);
            Release(settingsObject);
            Release(registrationInfoObject);
            Release(taskDefinitionObject);
            Release(existingInfoObject);
            Release(existingDefinitionObject);
            Release(existingTaskObject);
            Release(rootFolderObject);
            Release(schedulerObject);
        }
    }

    /// <summary>
    /// 删除 DesktopTwin 自己的开机自启任务。任务不存在视为成功；
    /// 同名但来源不明的任务拒绝删除。
    /// </summary>
    public static bool TryDelete(out string error)
    {
        error = string.Empty;
        object? schedulerObject = null;
        object? rootFolderObject = null;
        object? taskObject = null;
        object? definitionObject = null;
        object? registrationInfoObject = null;

        try
        {
            ChildSessionProcessLauncher.EnsureTaskSchedulerIsTrusted();
            var schedulerType = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("当前 Windows 未提供任务计划程序 COM 服务。");
            schedulerObject = Activator.CreateInstance(schedulerType)
                ?? throw new InvalidOperationException("无法创建任务计划程序 COM 对象。");
            dynamic scheduler = schedulerObject;
            scheduler.Connect();

            rootFolderObject = scheduler.GetFolder("\\");
            dynamic rootFolder = rootFolderObject;

            try
            {
                taskObject = rootFolder.GetTask(TaskName);
            }
            catch (Exception exception) when (ChildSessionProcessLauncher.IsTaskNotFound(exception))
            {
                return true;
            }

            dynamic task = taskObject;
            definitionObject = task.Definition;
            dynamic definition = definitionObject;
            registrationInfoObject = definition.RegistrationInfo;
            dynamic registrationInfo = registrationInfoObject;
            if (!HasExpectedRegistrationInfo(
                    registrationInfo.Author as string,
                    registrationInfo.Description as string))
            {
                error = $"计划任务 {TaskName} 的来源不是 DesktopTwin，拒绝删除。";
                return false;
            }

            rootFolder.DeleteTask(TaskName, 0);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                              and not StackOverflowException)
        {
            error = exception.GetBaseException().Message;
            AppLog.Warn("删除 DesktopTwin 开机自启任务失败：" + error, exception);
            return false;
        }
        finally
        {
            Release(registrationInfoObject);
            Release(definitionObject);
            Release(taskObject);
            Release(rootFolderObject);
            Release(schedulerObject);
        }
    }

    private static void Release(object? value)
    {
        try
        {
            ChildSessionProcessLauncher.ReleaseComObject(value);
        }
        catch
        {
            // COM 释放只做清理，不能覆盖真正的任务注册结果。
        }
    }
}

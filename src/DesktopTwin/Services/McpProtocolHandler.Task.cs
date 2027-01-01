using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private readonly SemaphoreSlim _taskGate = new(1, 1);
    private readonly object _taskLock = new();
    private ActiveTask? _activeTask;

    private sealed class ActiveTask
    {
        public string TaskId { get; init; } = string.Empty;

        public string? RequestId { get; init; }

        public string RequestFingerprint { get; init; } = string.Empty;

        public DateTimeOffset CreatedAt { get; init; }

        public bool InputMethodLocked { get; init; }

        public JsonObject? InputMethodState { get; set; }

        public bool ViewerProtected { get; init; }

        public bool ViewerVerified { get; set; }

        public bool WatchMode { get; set; }

        public JsonArray? Warnings { get; init; }
    }

    private async Task<JsonObject> TaskToolAsync(
        JsonNode? id,
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (string.Equals(toolName, "desktop_task_begin", StringComparison.Ordinal))
        {
            return await TaskBeginAsync(id, arguments, cancellationToken).ConfigureAwait(false);
        }

        return await TaskEndAsync(id, arguments, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> TaskBeginAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var inputMethod = ReadString(arguments["inputMethod"])?.ToLowerInvariant() ?? "plainlayout";
        if (inputMethod is not ("plainlayout" or "preserve"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "inputMethod 必须是 plainLayout 或 preserve。"));
        }

        var protectViewer = arguments["protectViewer"] is null
                            || ReadBoolean(arguments["protectViewer"]);
        var requestId = ReadString(arguments["requestId"]);
        var taskMode = inputMethod == "plainlayout";
        var fingerprint = BuildActionFingerprint(toolName: "desktop_task_begin", arguments: arguments);

        await _taskGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ActiveTask? existing;
            lock (_taskLock)
            {
                existing = _activeTask;
            }

            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(requestId)
                    && string.Equals(existing.RequestId, requestId, StringComparison.Ordinal))
                {
                    if (!string.Equals(existing.RequestFingerprint, fingerprint, StringComparison.Ordinal))
                    {
                        return Result(id, ToolError(
                            "operation_conflict",
                            "requestId 已被不同的任务参数使用；请为新任务使用新的 requestId。"));
                    }

                    var reused = BuildTaskStatus(existing);
                    reused["reused"] = true;
                    return Result(id, BuildJsonResult(reused));
                }

                return Result(id, ToolError(
                    "task_busy",
                    "已有 MCP 任务正在运行；请先调用 desktop_task_end 结束当前任务。",
                    new JsonObject
                    {
                        ["activeTaskId"] = existing.TaskId
                    }));
            }

            var warnings = new JsonArray();
            JsonObject? inputMethodState = null;
            if (taskMode)
            {
                var pipeName = _pipeNameProvider();
                if (string.IsNullOrWhiteSpace(pipeName))
                {
                    return Result(id, ToolError(
                        "agent_unavailable",
                        "输入法保护需要分身代理在线；可传 inputMethod=preserve 或等待代理就绪。"));
                }

                var lockResult = await ExecuteAgentAsync(
                        pipeName!,
                        "desktop_input_method_lock",
                        new JsonObject(),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!lockResult.Ok)
                {
                    return Result(id, ToolError(
                        lockResult.ErrorCode ?? "input_method_unavailable",
                        "锁定纯英文键盘布局失败：" + DescribeAgentError("desktop_input_method_lock", lockResult)));
                }

                inputMethodState = JsonNode.Parse(lockResult.Result.GetRawText()) as JsonObject
                                   ?? new JsonObject();
                if (!ReadBoolean(inputMethodState["effective"]))
                {
                    await ExecuteAgentAsync(
                            pipeName!,
                            "desktop_input_method_restore",
                            new JsonObject(),
                            cancellationToken)
                        .ConfigureAwait(false);
                    return Result(id, ToolError(
                        "input_method_unconfirmed",
                        "无法确认子会话输入法已切换到美式英文键盘布局；任务未开始。"));
                }
            }

            var viewerVerified = false;
            var watchMode = false;
            if (protectViewer)
            {
                if (_hostController is null)
                {
                    if (taskMode)
                    {
                        await RestoreInputMethodBestEffortAsync();
                    }

                    return Result(id, ToolError(
                        "viewer_protection_unavailable",
                        "主进程观看模式控制不可用；可传 protectViewer=false 或先确认主进程控制已连接。"));
                }

                var viewer = await _hostController.ExecuteAsync(
                        "desktop_task_lock_viewer",
                        new JsonObject(),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!viewer.Ok)
                {
                    if (taskMode)
                    {
                        await RestoreInputMethodBestEffortAsync();
                    }

                    return Result(id, ToolError(
                        viewer.ErrorCode ?? "viewer_lock_failed",
                        "锁定仅查看模式失败：" + (viewer.ErrorMessage ?? "主进程未能施加观看模式。")));
                }

                viewerVerified = true;
                watchMode = ReadBoolean(viewer.Payload["watchMode"]);
            }

            var task = new ActiveTask
            {
                TaskId = "task-" + Guid.NewGuid().ToString("N")[..12],
                RequestId = requestId,
                RequestFingerprint = fingerprint,
                CreatedAt = DateTimeOffset.UtcNow,
                InputMethodLocked = taskMode,
                InputMethodState = inputMethodState,
                ViewerProtected = protectViewer,
                ViewerVerified = viewerVerified,
                WatchMode = watchMode,
                Warnings = warnings.Count > 0 ? warnings : null
            };
            lock (_taskLock)
            {
                _activeTask = task;
            }

            return Result(id, BuildJsonResult(BuildTaskStatus(task)));
        }
        finally
        {
            _taskGate.Release();
        }
    }

    private async Task<JsonObject> TaskEndAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var requestedTaskId = ReadString(arguments["taskId"]);
        await _taskGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ActiveTask? task;
            lock (_taskLock)
            {
                task = _activeTask;
            }

            if (task is null)
            {
                return Result(id, BuildJsonResult(new JsonObject
                {
                    ["state"] = "idle",
                    ["ended"] = true,
                    ["alreadyEnded"] = true
                }));
            }

            if (!string.IsNullOrWhiteSpace(requestedTaskId)
                && !string.Equals(requestedTaskId, task.TaskId, StringComparison.Ordinal))
            {
                return Result(id, ToolError(
                    "task_not_found",
                    $"找不到任务 {requestedTaskId}；当前活动任务为 {task.TaskId}。"));
            }

            var warnings = task.Warnings is not null
                ? (JsonArray)task.Warnings.DeepClone()
                : new JsonArray();
            JsonObject? restoredInputMethod = null;
            var restored = true;
            if (task.InputMethodLocked)
            {
                var pipeName = _pipeNameProvider();
                if (string.IsNullOrWhiteSpace(pipeName))
                {
                    restored = false;
                    warnings.Add("input_method_restore_unavailable: 分身代理不在线，无法恢复原输入法。");
                    restoredInputMethod = task.InputMethodState?.DeepClone() as JsonObject;
                    if (restoredInputMethod is not null)
                    {
                        restoredInputMethod["restored"] = false;
                    }
                }
                else
                {
                    var restore = await ExecuteAgentAsync(
                            pipeName!,
                            "desktop_input_method_restore",
                            new JsonObject(),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    if (restore.Ok)
                    {
                        restoredInputMethod = JsonNode.Parse(restore.Result.GetRawText()) as JsonObject
                                              ?? new JsonObject();
                        if (!ReadBoolean(restoredInputMethod["restored"]))
                        {
                            restored = false;
                            warnings.Add("input_method_restore_unconfirmed: 代理未能确认恢复原输入法。");
                        }
                    }
                    else
                    {
                        restored = false;
                        warnings.Add(
                            "input_method_restore_failed: "
                            + DescribeAgentError("desktop_input_method_restore", restore));
                    }
                }
            }

            var watchMode = task.WatchMode;
            if (task.ViewerProtected)
            {
                if (_hostController is null)
                {
                    restored = false;
                    warnings.Add("viewer_protection_unavailable: 主进程观看模式控制不可用。");
                }
                else
                {
                    var unlock = await _hostController.ExecuteAsync(
                            "desktop_task_unlock_viewer",
                            new JsonObject(),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    if (unlock.Ok)
                    {
                        watchMode = ReadBoolean(unlock.Payload["watchMode"]);
                    }
                    else
                    {
                        restored = false;
                        warnings.Add(
                            "viewer_unlock_failed: "
                            + (unlock.ErrorMessage ?? "主进程未能恢复观看模式。"));
                    }
                }
            }

            lock (_taskLock)
            {
                if (ReferenceEquals(_activeTask, task))
                {
                    _activeTask = null;
                }
            }

            var payload = new JsonObject
            {
                ["taskId"] = task.TaskId,
                ["state"] = "ended",
                ["ended"] = true,
                ["restored"] = restored,
                ["viewerProtected"] = false,
                ["watchMode"] = watchMode,
                ["elapsedMs"] = (long)(DateTimeOffset.UtcNow - task.CreatedAt).TotalMilliseconds
            };
            if (restoredInputMethod is not null)
            {
                payload["inputMethodGuard"] = restoredInputMethod;
            }

            if (warnings.Count > 0)
            {
                payload["warnings"] = warnings;
            }

            return Result(id, BuildJsonResult(payload));
        }
        finally
        {
            _taskGate.Release();
        }
    }

    private JsonObject BuildTaskStatus(ActiveTask task)
    {
        var payload = new JsonObject
        {
            ["taskId"] = task.TaskId,
            ["state"] = "active",
            ["createdAt"] = task.CreatedAt,
            ["elapsedMs"] = (long)(DateTimeOffset.UtcNow - task.CreatedAt).TotalMilliseconds,
            ["inputMethod"] = task.InputMethodLocked ? "plainLayout" : "preserve",
            ["viewerProtected"] = task.ViewerProtected,
            ["viewerVerified"] = task.ViewerVerified,
            ["watchMode"] = task.WatchMode
        };
        if (!string.IsNullOrWhiteSpace(task.RequestId))
        {
            payload["requestId"] = task.RequestId;
        }

        if (task.InputMethodLocked && task.InputMethodState is not null)
        {
            var guard = (JsonObject)task.InputMethodState.DeepClone();
            guard["requested"] = "plainLayout";
            payload["inputMethodGuard"] = guard;
        }

        if (task.Warnings is not null && task.Warnings.Count > 0)
        {
            payload["warnings"] = task.Warnings.DeepClone();
        }

        return payload;
    }

    internal JsonObject? BuildActiveTaskStatus()
    {
        lock (_taskLock)
        {
            return _activeTask is null ? null : BuildTaskStatus(_activeTask);
        }
    }

    internal bool HasActiveTask
    {
        get
        {
            lock (_taskLock)
            {
                return _activeTask is not null;
            }
        }
    }

    private async Task EndActiveTaskSilentlyAsync(CancellationToken cancellationToken)
    {
        if (!HasActiveTask)
        {
            return;
        }

        try
        {
            await TaskEndAsync(null, new JsonObject(), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 在会话操作前结束活动任务失败。", exception);
        }
    }

    internal async Task EndActiveTaskOnShutdownAsync()
    {
        if (!HasActiveTask)
        {
            return;
        }

        try
        {
            await TaskEndAsync(null, new JsonObject(), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 服务停止时恢复活动任务状态失败。", exception);
        }
    }

    private async Task RestoreInputMethodBestEffortAsync()
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return;
        }

        try
        {
            await ExecuteAgentAsync(
                    pipeName!,
                    "desktop_input_method_restore",
                    new JsonObject(),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 任务启动失败后恢复输入法失败。", exception);
        }
    }

    private async Task EnsureTaskInputMethodAsync(
        string pipeName,
        CancellationToken cancellationToken)
    {
        bool locked;
        lock (_taskLock)
        {
            locked = _activeTask?.InputMethodLocked == true;
        }

        if (!locked || string.IsNullOrWhiteSpace(pipeName))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(new JsonObject().ToJsonString());
            await _agentBridge.ExecuteAsync(
                    pipeName,
                    "desktop_input_method_ensure",
                    document.RootElement.Clone(),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 任务输入法重锁失败。", exception);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private const int MaxRetainedActionOperations = 32;
    private static readonly TimeSpan ActionOperationLifetime = TimeSpan.FromMinutes(10);

    private readonly object _actionOperationLock = new();
    private readonly Dictionary<string, ActionOperationReceipt> _actionOperations =
        new(StringComparer.Ordinal);

    private sealed class ActionOperationProgress
    {
        public JsonArray Steps { get; } = new();

        public int? CurrentIndex { get; set; }

        public string? CurrentAction { get; set; }

        public string? CurrentType { get; set; }

        public string CurrentDispatch { get; set; } = "unknown";

        public JsonArray BuildCancelledSteps()
        {
            var clone = (JsonArray)Steps.DeepClone();
            if (CurrentIndex is { } currentIndex
                && !clone.OfType<JsonObject>()
                    .Any(step => ReadInteger(step["index"]) == currentIndex))
            {
                var entry = new JsonObject
                {
                    ["index"] = currentIndex,
                    ["ok"] = false,
                    ["effect"] = "cancelled",
                    ["dispatch"] = CurrentDispatch,
                    ["error"] = "操作已取消。"
                };
                if (CurrentAction is not null)
                {
                    entry["action"] = CurrentAction;
                }

                if (CurrentType is not null)
                {
                    entry["type"] = CurrentType;
                }

                clone.Add(entry);
            }

            return clone;
        }
    }

    private sealed class ActionOperationReceipt
    {
        public string Id { get; init; } = string.Empty;

        public string ToolName { get; init; } = string.Empty;

        public string Fingerprint { get; init; } = string.Empty;

        public string State { get; set; } = "running";

        public DateTimeOffset CreatedAt { get; init; }

        public DateTimeOffset? CompletedAt { get; set; }

        public JsonObject? Result { get; set; }

        public TaskCompletionSource<JsonObject> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Cancellation { get; } = new();
    }

    private async Task<JsonObject> ExecuteActionWithReceiptAsync(
        JsonNode? id,
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken,
        ActRecordingContext? actRecording = null)
    {
        var operationId = ReadString(arguments["operationId"]);
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return Result(id, ToolError("invalid_arguments", "operationId 不能为空。"));
        }

        if (HasTerminalOperationId(operationId!))
        {
            return Result(id, ToolError(
                "operation_conflict",
                $"operationId={operationId} 已被后台终端操作使用；请为动作回执使用不同的 operationId。"));
        }

        var fingerprint = BuildActionFingerprint(toolName, arguments);
        ActionOperationReceipt receipt;
        var owner = false;
        lock (_actionOperationLock)
        {
            PurgeActionOperationsLocked();
            if (_actionOperations.TryGetValue(operationId, out var existing))
            {
                if (!string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return Result(id, ToolError(
                        "operation_conflict",
                        $"operationId={operationId} 已被不同的请求体使用；请为新请求使用新的 operationId。"));
                }

                receipt = existing;
            }
            else
            {
                receipt = new ActionOperationReceipt
                {
                    Id = operationId,
                    ToolName = toolName,
                    Fingerprint = fingerprint,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _actionOperations[operationId] = receipt;
                owner = true;
            }
        }

        if (!owner)
        {
            if (actRecording is not null)
            {
                // 缓存/在途重放不是一次新的执行，不应再次写入流程录制。
                actRecording.SuppressRecording = true;
            }

            var shared = await receipt.Completion.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            return Result(id?.DeepClone(), (JsonObject)shared.DeepClone());
        }

        var progress = new ActionOperationProgress();
        try
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                receipt.Cancellation.Token);
            var operationToken = linkedCancellation.Token;
            var response = toolName == "desktop_act"
                ? await ActAsync(id, arguments, operationToken, actRecording, progress)
                    .ConfigureAwait(false)
                : await ProcedureRunAsync(id, arguments, operationToken, progress)
                    .ConfigureAwait(false);
            var resultObject = response["result"] as JsonObject;
            if (resultObject is null)
            {
                var fallback = BuildToolErrorResult(
                    "operation_failed",
                    "动作没有返回可缓存的结果。",
                    new JsonObject { ["operationId"] = operationId });
                CompleteActionReceipt(receipt, fallback, "failed");
                return Result(id?.DeepClone(), fallback);
            }

            var failed = resultObject["isError"] is JsonValue errorValue
                         && errorValue.TryGetValue<bool>(out var isError)
                         && isError;
            var state = failed ? "failed" : "completed";
            AttachActionOperationState(resultObject, operationId, state);
            CompleteActionReceipt(receipt, resultObject, state);
            // response 已经持有 id，直接返回同一个响应；缓存保存结果副本。
            return response;
        }
        catch (OperationCanceledException)
        {
            // 保持取消语义：调用方连接断开/取消时仍向上传递取消，
            // 但回执记录为 cancelled，并保留已完成步骤与当前步骤的
            // 保守派发状态（unknown），供状态查询判断能否安全重试。
            var cancelledSteps = progress.BuildCancelledSteps();
            var details = new JsonObject
            {
                ["operationId"] = operationId,
                ["state"] = "cancelled",
                ["steps"] = cancelledSteps
            };
            if (toolName == "desktop_act")
            {
                details["dispatch"] = ComputeActDispatch(cancelledSteps);
            }
            else
            {
                var anyActivity = false;
                foreach (var node in cancelledSteps)
                {
                    if (node is not JsonObject step)
                    {
                        continue;
                    }

                    var direct = ReadString(step["dispatch"]);
                    if (direct is "sent" or "unknown")
                    {
                        anyActivity = true;
                    }

                    if (step["result"] is JsonObject stepResult
                        && ReadString(stepResult["dispatch"]) is "sent" or "unknown")
                    {
                        anyActivity = true;
                    }
                }

                details["dispatch"] = anyActivity ? "unknown" : "not_sent";
            }

            if (progress.CurrentIndex is { } currentIndex)
            {
                details["haltedAtStep"] = currentIndex;
                details["failedStep"] = currentIndex;
                details["notSentFromStep"] = progress.CurrentDispatch == "not_sent"
                    ? currentIndex
                    : currentIndex + 1;
            }

            var cancelled = BuildToolErrorResult(
                "cancelled",
                "操作已取消；已完成或已发送的步骤请以回执为准。",
                details);
            CompleteActionReceipt(receipt, cancelled, "cancelled");
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn($"MCP {toolName} 执行失败。", exception);
            var failedResult = BuildToolErrorResult(
                "operation_failed",
                exception.Message,
                new JsonObject { ["operationId"] = operationId });
            CompleteActionReceipt(receipt, failedResult, "failed");
            return Result(id?.DeepClone(), failedResult);
        }
    }

    private static JsonObject BuildToolErrorResult(
        string code,
        string message,
        JsonObject? details)
    {
        var retryable = code is "cancelled" or "operation_timeout" or "input_timeout" or "input_busy";
        var structured = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
            ["retryable"] = retryable,
            ["hint"] = "重新调用 desktop_observe 确认当前状态后，再决定是否使用新的 operationId 重试。"
        };
        if (details is not null)
        {
            foreach (var pair in details)
            {
                structured[pair.Key] = pair.Value?.DeepClone();
            }
        }

        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"{code}: {message}"
                }
            },
            ["structuredContent"] = structured,
            ["isError"] = true
        };
    }

    private static void AttachActionOperationState(
        JsonObject resultObject,
        string operationId,
        string state)
    {
        if (resultObject["structuredContent"] is not JsonObject payload)
        {
            payload = new JsonObject();
            resultObject["structuredContent"] = payload;
        }

        payload["operationId"] = operationId;
        payload["state"] = state;
        var isError = resultObject["isError"] is JsonValue errorValue
                      && errorValue.TryGetValue<bool>(out var failed)
                      && failed;
        if (!isError && resultObject["content"] is JsonArray content)
        {
            foreach (var item in content)
            {
                if (item is JsonObject textItem
                    && string.Equals(ReadString(textItem["type"]), "text", StringComparison.Ordinal))
                {
                    textItem["text"] = payload.ToJsonString(IndentedJson);
                    break;
                }
            }
        }
    }

    private void CompleteActionReceipt(
        ActionOperationReceipt receipt,
        JsonObject resultObject,
        string state)
    {
        lock (_actionOperationLock)
        {
            receipt.State = state;
            receipt.CompletedAt = DateTimeOffset.UtcNow;
            receipt.Result = (JsonObject)resultObject.DeepClone();
            receipt.Completion.TrySetResult((JsonObject)resultObject.DeepClone());
        }
    }

    private static string BuildActionFingerprint(string toolName, JsonObject arguments)
    {
        var builder = new StringBuilder();
        builder.Append(toolName).Append('\n');
        AppendCanonicalJson(builder, arguments);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void AppendCanonicalJson(StringBuilder builder, JsonNode? node)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case JsonObject obj:
                builder.Append('{');
                var first = true;
                foreach (var pair in obj.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    builder.Append(JsonSerializer.Serialize(pair.Key)).Append(':');
                    AppendCanonicalJson(builder, pair.Value);
                }

                builder.Append('}');
                break;
            case JsonArray array:
                builder.Append('[');
                for (var index = 0; index < array.Count; index++)
                {
                    if (index > 0)
                    {
                        builder.Append(',');
                    }

                    AppendCanonicalJson(builder, array[index]);
                }

                builder.Append(']');
                break;
            default:
                builder.Append(node.ToJsonString());
                break;
        }
    }

    private async Task<JsonObject> CancelActionOperationAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var operationId = ReadString(arguments["operationId"]);
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return Result(id, ToolError("invalid_arguments", "缺少参数 operationId。"));
        }

        var waitMs = (int)(ReadInteger(arguments["waitMs"]) ?? 2000);
        if (waitMs is < 0 or > 10000)
        {
            waitMs = 2000;
        }

        ActionOperationReceipt? receipt;
        lock (_actionOperationLock)
        {
            PurgeActionOperationsLocked();
            _actionOperations.TryGetValue(operationId!, out receipt);
        }

        if (receipt is null)
        {
            return Result(id, ToolError(
                "operation_not_found",
                $"找不到操作：{operationId}。"));
        }

        var wasRunning = string.Equals(receipt.State, "running", StringComparison.Ordinal);
        if (wasRunning)
        {
            try
            {
                receipt.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            if (waitMs > 0)
            {
                try
                {
                    await Task.WhenAny(
                            receipt.Completion.Task,
                            Task.Delay(waitMs, cancellationToken))
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 客户端等待被取消不影响已经发出的取消请求。
                }
            }
        }

        JsonObject payload;
        lock (_actionOperationLock)
        {
            // 在同一锁内读取 state/completedAt/result，避免取消响应出现
            // state="running" 与 cancelled=true 并存的竞态。
            payload = BuildActionOperationStatus(receipt);
        }

        payload["cancelRequested"] = wasRunning;
        payload["alreadyCompleted"] = !wasRunning;
        return Result(id, BuildJsonResult(payload));
    }

    private JsonObject? TryGetActionOperationStatus(string operationId)
    {
        lock (_actionOperationLock)
        {
            PurgeActionOperationsLocked();
            if (!_actionOperations.TryGetValue(operationId, out var receipt))
            {
                return null;
            }

            return BuildActionOperationStatus(receipt);
        }
    }

    private static JsonObject BuildActionOperationStatus(ActionOperationReceipt receipt)
    {
        var payload = new JsonObject
        {
            ["operationId"] = receipt.Id,
            ["kind"] = "action",
            ["tool"] = receipt.ToolName,
            ["state"] = receipt.State,
            ["createdAt"] = receipt.CreatedAt,
            ["elapsedMs"] = (long)((receipt.CompletedAt ?? DateTimeOffset.UtcNow)
                                   - receipt.CreatedAt).TotalMilliseconds
        };
        if (receipt.CompletedAt is { } completedAt)
        {
            payload["completedAt"] = completedAt;
        }

        if (receipt.Result?["structuredContent"] is JsonObject structured)
        {
            payload["result"] = structured.DeepClone();
            if (structured["errorCode"] is { } errorCode)
            {
                payload["errorCode"] = errorCode.DeepClone();
            }

            if (structured["failedStep"] is { } failedStep)
            {
                payload["failedStep"] = failedStep.DeepClone();
            }

            if (structured["haltedAtStep"] is { } haltedAtStep)
            {
                payload["haltedAtStep"] = haltedAtStep.DeepClone();
            }

            if (structured["notSentFromStep"] is { } notSentFromStep)
            {
                payload["notSentFromStep"] = notSentFromStep.DeepClone();
            }
        }

        payload["cancelled"] = string.Equals(receipt.State, "cancelled", StringComparison.Ordinal);
        return payload;
    }

    private JsonArray BuildActionOperationSummaries()
    {
        lock (_actionOperationLock)
        {
            PurgeActionOperationsLocked();
            var array = new JsonArray();
            foreach (var receipt in _actionOperations.Values
                         .OrderByDescending(item => item.CreatedAt))
            {
                array.Add(new JsonObject
                {
                    ["operationId"] = receipt.Id,
                    ["kind"] = "action",
                    ["tool"] = receipt.ToolName,
                    ["state"] = receipt.State,
                    ["elapsedMs"] = (long)((receipt.CompletedAt ?? DateTimeOffset.UtcNow)
                                           - receipt.CreatedAt).TotalMilliseconds
                });
            }

            return array;
        }
    }

    private void PurgeActionOperationsLocked()
    {
        var now = DateTimeOffset.UtcNow;
        var remove = new HashSet<string>();
        var completed = new List<string>();
        foreach (var pair in _actionOperations)
        {
            var receipt = pair.Value;
            if (string.Equals(receipt.State, "running", StringComparison.Ordinal))
            {
                continue;
            }

            if (now - (receipt.CompletedAt ?? receipt.CreatedAt) > ActionOperationLifetime)
            {
                remove.Add(pair.Key);
            }
            else
            {
                completed.Add(pair.Key);
            }
        }

        if (completed.Count > MaxRetainedActionOperations)
        {
            foreach (var id in completed
                         .OrderBy(id => _actionOperations[id].CompletedAt
                                        ?? _actionOperations[id].CreatedAt)
                         .Take(completed.Count - MaxRetainedActionOperations))
            {
                remove.Add(id);
            }
        }

        foreach (var id in remove)
        {
            _actionOperations.Remove(id);
        }
    }
}

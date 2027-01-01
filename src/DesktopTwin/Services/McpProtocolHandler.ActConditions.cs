using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private sealed class ActExpectEvaluation
    {
        public bool Ok { get; init; } = true;

        public bool AlreadySatisfied { get; init; }

        public string? ErrorCode { get; init; }

        public string? ErrorMessage { get; init; }

        public JsonObject? Details { get; init; }
    }

    private static string ComputeActDispatch(JsonArray steps)
    {
        var anySent = false;
        var anyUnknown = false;
        foreach (var node in steps)
        {
            if (node is not JsonObject step)
            {
                continue;
            }

            var dispatch = ReadString(step["dispatch"]);
            if (string.Equals(dispatch, "sent", StringComparison.Ordinal))
            {
                anySent = true;
            }
            else if (string.Equals(dispatch, "unknown", StringComparison.Ordinal))
            {
                anyUnknown = true;
            }
        }

        return anyUnknown ? "unknown" : anySent ? "sent" : "not_sent";
    }

    private static void AttachActDispatch(JsonObject payload, JsonArray steps)
    {
        payload["dispatch"] = ComputeActDispatch(steps);
    }

    private static JsonObject BuildActRefusedFailure(
        JsonArray stepResults,
        JsonObject stepEntry,
        int index,
        string errorCode,
        string message,
        JsonObject? details = null)
    {
        if (stepEntry["dispatch"] is null)
        {
            stepEntry["dispatch"] = "not_sent";
        }

        stepResults.Add(stepEntry);
        var payload = new JsonObject
        {
            ["steps"] = stepResults,
            ["failedStep"] = index,
            ["haltedAtStep"] = index,
            ["notSentFromStep"] = index,
            ["errorCode"] = errorCode,
            ["message"] = message
        };
        AttachActDispatch(payload, stepResults);
        if (details is not null)
        {
            foreach (var pair in details)
            {
                if (!payload.ContainsKey(pair.Key))
                {
                    payload[pair.Key] = pair.Value?.DeepClone();
                }
            }
        }

        return BuildCompositeResult(
            payload,
            null,
            null,
            0,
            0,
            isError: true,
            errorText: errorCode + ": " + message);
    }

    private async Task<ActExpectEvaluation> EvaluateActExpectAsync(
        string pipeName,
        JsonObject step,
        string action,
        JsonObject? stepArguments,
        long? targetWindowId,
        string stepDelivery,
        CancellationToken cancellationToken)
    {
        if (step["expect"] is null)
        {
            return new ActExpectEvaluation();
        }

        if (step["expect"] is not JsonObject expect)
        {
            return new ActExpectEvaluation
            {
                Ok = false,
                ErrorCode = "invalid_arguments",
                ErrorMessage = "expect 必须是对象。"
            };
        }

        foreach (var key in expect.Select(pair => pair.Key))
        {
            if (key is not ("focused" or "receiver" or "toggleState"))
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = $"expect 不支持字段 {key}；支持 focused、receiver、toggleState。"
                };
            }
        }

        var hasAny = false;
        if (expect["focused"] is not null)
        {
            if (expect["focused"] is not JsonObject focusedExpect)
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.focused 必须是对象。"
                };
            }

            var focusedKeys = focusedExpect.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
            var allowed = new HashSet<string>(StringComparer.Ordinal)
            {
                "automationId", "name", "nameContains", "controlType", "className", "editable"
            };
            var unknown = focusedKeys.FirstOrDefault(key => !allowed.Contains(key));
            if (unknown is not null)
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = $"expect.focused 不支持字段 {unknown}。"
                };
            }

            if (focusedKeys.Count == 0)
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.focused 至少需要一个条件。"
                };
            }

            foreach (var textKey in new[]
                     {
                         "automationId", "name", "nameContains", "controlType", "className"
                     })
            {
                if (focusedExpect[textKey] is not null
                    && ReadString(focusedExpect[textKey]) is null)
                {
                    return new ActExpectEvaluation
                    {
                        Ok = false,
                        ErrorCode = "invalid_arguments",
                        ErrorMessage = $"expect.focused.{textKey} 必须是字符串。"
                    };
                }
            }

            if (focusedExpect["editable"] is not null
                && !(focusedExpect["editable"] is JsonValue editableValue
                     && editableValue.TryGetValue<bool>(out _)))
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.focused.editable 必须是布尔值。"
                };
            }

            hasAny = true;
            var read = await TryReadActFocusAsync(pipeName, cancellationToken).ConfigureAwait(false);
            if (!FocusedMatchesExpectation(read.State, focusedExpect))
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "focus_changed",
                    ErrorMessage = "当前焦点元素不符合 expect.focused，未发送后续输入。",
                    Details = new JsonObject
                    {
                        ["expect"] = new JsonObject
                        {
                            ["focused"] = focusedExpect.DeepClone()
                        },
                        ["actual"] = new JsonObject
                        {
                            ["focused"] = BuildFocusActual(read.State)
                        }
                    }
                };
            }
        }

        if (expect["receiver"] is not null)
        {
            if (expect["receiver"] is not JsonObject receiverExpect)
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.receiver 必须是对象。"
                };
            }

            var receiverKeys = receiverExpect.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
            var allowed = new HashSet<string>(StringComparer.Ordinal)
            {
                "windowId", "processId", "titleContains", "className"
            };
            var unknown = receiverKeys.FirstOrDefault(key => !allowed.Contains(key));
            if (unknown is not null)
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = $"expect.receiver 不支持字段 {unknown}。"
                };
            }

            if (receiverKeys.Count == 0)
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.receiver 至少需要一个条件。"
                };
            }

            if (receiverExpect["windowId"] is not null)
            {
                var windowIdNode = receiverExpect["windowId"];
                var isTargetToken = windowIdNode is JsonValue tokenValue
                                    && tokenValue.TryGetValue<string>(out var token)
                                    && string.Equals(token, "target", StringComparison.OrdinalIgnoreCase);
                if (!isTargetToken && ReadInteger(windowIdNode) is null)
                {
                    return new ActExpectEvaluation
                    {
                        Ok = false,
                        ErrorCode = "invalid_arguments",
                        ErrorMessage = "expect.receiver.windowId 必须是整数或 \"target\"。"
                    };
                }
            }

            if (receiverExpect["processId"] is not null
                && ReadInteger(receiverExpect["processId"]) is null)
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.receiver.processId 必须是整数。"
                };
            }

            foreach (var textKey in new[] { "titleContains", "className" })
            {
                if (receiverExpect[textKey] is not null
                    && ReadString(receiverExpect[textKey]) is null)
                {
                    return new ActExpectEvaluation
                    {
                        Ok = false,
                        ErrorCode = "invalid_arguments",
                        ErrorMessage = $"expect.receiver.{textKey} 必须是字符串。"
                    };
                }
            }

            hasAny = true;
            var usesElementTarget = ReadInteger(step["elementId"]) is > 0
                                    && (action is "click" or "invoke" or "toggle" or "set_value"
                                        || (action == "type"
                                            && (string.Equals(stepDelivery, "background", StringComparison.Ordinal)
                                                || string.Equals(
                                                    ReadString(step["mode"]),
                                                    "uia",
                                                    StringComparison.OrdinalIgnoreCase))));
            long? elementWindowId = null;
            if (usesElementTarget)
            {
                var elementState = await ReadElementStateAsync(
                        pipeName,
                        ReadInteger(step["elementId"])!.Value,
                        cancellationToken)
                    .ConfigureAwait(false);
                elementWindowId = elementState is null
                    ? null
                    : ReadInteger(elementState["windowId"]);
                if (elementWindowId is null)
                {
                    return new ActExpectEvaluation
                    {
                        Ok = false,
                        ErrorCode = "focus_changed",
                        ErrorMessage = "无法确认 elementId 所属窗口，未发送后续输入。",
                        Details = new JsonObject
                        {
                            ["expect"] = new JsonObject
                            {
                                ["receiver"] = receiverExpect.DeepClone()
                            },
                            ["actual"] = new JsonObject
                            {
                                ["windowId"] = null,
                                ["elementId"] = ReadInteger(step["elementId"])
                            }
                        }
                    };
                }
            }

            long receiverWindowId;
            if (elementWindowId is { } elementTargetWindowId)
            {
                // 元素动作的真实接收窗口是元素所属窗口，而不是请求顶层 windowId。
                receiverWindowId = elementTargetWindowId;
            }
            else if (string.Equals(stepDelivery, "background", StringComparison.Ordinal))
            {
                receiverWindowId = ReadInteger(stepArguments?["windowId"])
                                   ?? ReadInteger(step["windowId"])
                                   ?? targetWindowId
                                   ?? 0;
            }
            else
            {
                var focus = await TryReadActFocusAsync(pipeName, cancellationToken).ConfigureAwait(false);
                receiverWindowId = focus.State?.ForegroundWindowId ?? 0;
            }

            JsonObject? receiverWindow = null;
            if (receiverWindowId > 0)
            {
                receiverWindow = await TryReadWindowAsync(
                        pipeName,
                        receiverWindowId,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (receiverWindowId <= 0
                || (receiverKeys.Count > 1 && receiverWindow is null)
                || !ReceiverMatchesExpectation(
                    receiverWindowId,
                    receiverWindow,
                    receiverExpect,
                    targetWindowId))
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "focus_changed",
                    ErrorMessage = "当前键盘/动作接收窗口不符合 expect.receiver，未发送后续输入。",
                    Details = new JsonObject
                    {
                        ["expect"] = new JsonObject
                        {
                            ["receiver"] = receiverExpect.DeepClone()
                        },
                        ["actual"] = new JsonObject
                        {
                            ["windowId"] = receiverWindowId > 0 ? receiverWindowId : null,
                            ["title"] = receiverWindow?["title"]?.DeepClone(),
                            ["className"] = receiverWindow?["className"]?.DeepClone(),
                            ["processId"] = receiverWindow?["processId"]?.DeepClone()
                        }
                    }
                };
            }
        }

        if (expect["toggleState"] is not null)
        {
            hasAny = true;
            var expected = ReadString(expect["toggleState"])?.ToLowerInvariant();
            if (expected is not ("on" or "off" or "indeterminate"))
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.toggleState 必须是 on、off 或 indeterminate。"
                };
            }

            if (action is not ("invoke" or "toggle"))
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.toggleState 只能用于 invoke 或 toggle 步骤。"
                };
            }

            var elementId = ReadInteger(step["elementId"]) ?? ReadInteger(stepArguments?["elementId"]);
            if (elementId is not > 0)
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "invalid_arguments",
                    ErrorMessage = "expect.toggleState 需要 elementId。"
                };
            }

            var state = await ReadElementStateAsync(pipeName, elementId.Value, cancellationToken)
                .ConfigureAwait(false);
            var actualRaw = ReadString(state?["toggleState"]);
            if (string.IsNullOrWhiteSpace(actualRaw))
            {
                return new ActExpectEvaluation
                {
                    Ok = false,
                    ErrorCode = "expect_failed",
                    ErrorMessage = "目标元素不支持 TogglePattern，无法检查 toggleState。",
                    Details = new JsonObject
                    {
                        ["elementId"] = elementId.Value,
                        ["expect"] = new JsonObject
                        {
                            ["toggleState"] = expected
                        }
                    }
                };
            }

            var actual = actualRaw.ToLowerInvariant();
            if (string.Equals(actual, expected, StringComparison.Ordinal))
            {
                return new ActExpectEvaluation();
            }

            if ((expected == "on" && actual == "off")
                || (expected == "off" && actual == "on"))
            {
                return new ActExpectEvaluation
                {
                    AlreadySatisfied = true,
                    Details = new JsonObject
                    {
                        ["elementId"] = elementId.Value,
                        ["expect"] = new JsonObject
                        {
                            ["toggleState"] = expected
                        },
                        ["actual"] = new JsonObject
                        {
                            ["toggleState"] = actual
                        }
                    }
                };
            }

            return new ActExpectEvaluation
            {
                Ok = false,
                ErrorCode = "expect_failed",
                ErrorMessage = $"目标元素的 toggleState={actual}，无法按预期 {expected} 处理。",
                Details = new JsonObject
                {
                    ["elementId"] = elementId.Value,
                    ["expect"] = new JsonObject
                    {
                        ["toggleState"] = expected
                    },
                    ["actual"] = new JsonObject
                    {
                        ["toggleState"] = actual
                    }
                }
            };
        }

        if (!hasAny)
        {
            return new ActExpectEvaluation
            {
                Ok = false,
                ErrorCode = "invalid_arguments",
                ErrorMessage = "expect 至少需要 focused、receiver 或 toggleState 之一。"
            };
        }

        return new ActExpectEvaluation();
    }

    private static bool FocusedMatchesExpectation(ActFocusState? state, JsonObject expect)
    {
        if (state?.ElementId is null)
        {
            return false;
        }

        if (expect["automationId"] is not null
            && !string.Equals(
                state.AutomationId ?? string.Empty,
                ReadString(expect["automationId"]) ?? string.Empty,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (expect["name"] is not null
            && !string.Equals(
                state.Name ?? string.Empty,
                ReadString(expect["name"]) ?? string.Empty,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (expect["nameContains"] is not null)
        {
            var needle = ReadString(expect["nameContains"]) ?? string.Empty;
            if ((state.Name ?? string.Empty).IndexOf(needle, StringComparison.Ordinal) < 0)
            {
                return false;
            }
        }

        if (expect["controlType"] is not null
            && !string.Equals(
                state.ControlType ?? string.Empty,
                ReadString(expect["controlType"]) ?? string.Empty,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (expect["className"] is not null
            && !string.Equals(
                state.ClassName ?? string.Empty,
                ReadString(expect["className"]) ?? string.Empty,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (expect["editable"] is not null)
        {
            // 代理无法确认可编辑性（未返回 editable）时不能通过可写断言。
            if (state.Editable is not { } actualEditable
                || ReadBoolean(expect["editable"]) != actualEditable)
            {
                return false;
            }
        }

        return true;
    }

    private static JsonObject BuildFocusActual(ActFocusState? state)
    {
        if (state?.ElementId is null)
        {
            return new JsonObject
            {
                ["found"] = false,
                ["windowId"] = state?.ForegroundWindowId ?? 0
            };
        }

        return new JsonObject
        {
            ["found"] = true,
            ["windowId"] = state.ForegroundWindowId,
            ["elementId"] = state.ElementId.Value,
            ["name"] = state.Name,
            ["automationId"] = state.AutomationId,
            ["className"] = state.ClassName,
            ["controlType"] = state.ControlType,
            ["editable"] = state.Editable.HasValue
                ? (JsonNode?)JsonValue.Create(state.Editable.Value)
                : null
        };
    }

    private async Task<JsonObject?> TryReadWindowAsync(
        string pipeName,
        long windowId,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_list",
                new JsonObject
                {
                    ["includeHidden"] = false,
                    ["includeUntitled"] = true
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok
            || JsonNode.Parse(result.Result.GetRawText()) is not JsonObject payload
            || payload["windows"] is not JsonArray windows)
        {
            return null;
        }

        foreach (var node in windows)
        {
            if (node is JsonObject window
                && ReadInteger(window["windowId"]) == windowId)
            {
                return (JsonObject)window.DeepClone();
            }
        }

        return null;
    }

    private static bool ReceiverMatchesExpectation(
        long receiverWindowId,
        JsonObject? receiverWindow,
        JsonObject expect,
        long? targetWindowId)
    {
        if (expect["windowId"] is not null)
        {
            if (expect["windowId"] is JsonValue tokenValue
                && tokenValue.TryGetValue<string>(out var token)
                && string.Equals(token, "target", StringComparison.OrdinalIgnoreCase))
            {
                if (targetWindowId is not > 0 || receiverWindowId != targetWindowId.Value)
                {
                    return false;
                }
            }
            else if (ReadInteger(expect["windowId"]) != receiverWindowId)
            {
                return false;
            }
        }

        if (expect["processId"] is not null)
        {
            if (receiverWindow is null
                || ReadInteger(expect["processId"]) != ReadInteger(receiverWindow["processId"]))
            {
                return false;
            }
        }

        if (expect["titleContains"] is not null)
        {
            var needle = ReadString(expect["titleContains"]) ?? string.Empty;
            if (receiverWindow is null
                || (ReadString(receiverWindow["title"]) ?? string.Empty)
                    .IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }
        }

        if (expect["className"] is not null)
        {
            var needle = ReadString(expect["className"]) ?? string.Empty;
            if (receiverWindow is null
                || (ReadString(receiverWindow["className"]) ?? string.Empty)
                    .IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class ActWindowConditionResult
    {
        public bool Matched { get; init; }

        public JsonObject? Window { get; init; }

        public bool Absent { get; init; }

        public long AbsentWindowId { get; init; }
    }

    private static string? ValidateWindowCondition(
        JsonObject condition,
        bool allowAbsent)
    {
        foreach (var key in condition.Select(pair => pair.Key))
        {
            if (key is not ("titleContains" or "className" or "processId"
                or "windowId" or "ownerWindowId" or "absent"))
            {
                return $"window 条件不支持字段 {key}。";
            }
        }

        var hasField = condition["titleContains"] is not null
                       || condition["className"] is not null
                       || condition["processId"] is not null
                       || condition["windowId"] is not null
                       || condition["ownerWindowId"] is not null;
        if (!hasField)
        {
            return "window 条件至少需要 windowId、titleContains、className、processId 或 ownerWindowId 之一。";
        }

        if (condition["absent"] is not null && !allowAbsent)
        {
            return "此处不支持 window.absent。";
        }

        if (condition["absent"] is not null
            && !(condition["absent"] is JsonValue absentValue
                 && absentValue.TryGetValue<bool>(out _)))
        {
            return "window.absent 必须是布尔值。";
        }

        foreach (var textKey in new[] { "titleContains", "className" })
        {
            if (condition[textKey] is not null
                && ReadString(condition[textKey]) is null)
            {
                return $"window.{textKey} 必须是字符串。";
            }
        }

        if (condition["processId"] is not null && ReadInteger(condition["processId"]) is null)
        {
            return "window.processId 必须是整数。";
        }

        if (condition["windowId"] is not null && ReadInteger(condition["windowId"]) is null)
        {
            return "window.windowId 必须是整数。";
        }

        if (condition["ownerWindowId"] is not null && ReadInteger(condition["ownerWindowId"]) is null)
        {
            return "window.ownerWindowId 必须是整数。";
        }

        return null;
    }

    private static bool MatchesWindowCondition(JsonObject window, JsonObject condition)
    {
        if (ReadInteger(condition["windowId"]) is { } windowId
            && ReadInteger(window["windowId"]) != windowId)
        {
            return false;
        }

        if (ReadInteger(condition["ownerWindowId"]) is { } ownerWindowId
            && ReadInteger(window["ownerWindowId"]) != ownerWindowId)
        {
            return false;
        }

        if (ReadInteger(condition["processId"]) is { } processId
            && ReadInteger(window["processId"]) != processId)
        {
            return false;
        }

        if (ReadString(condition["titleContains"]) is { Length: > 0 } title
            && (ReadString(window["title"]) ?? string.Empty)
                .IndexOf(title, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        if (ReadString(condition["className"]) is { Length: > 0 } className
            && (ReadString(window["className"]) ?? string.Empty)
                .IndexOf(className, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return true;
    }

    private async Task<ActWindowConditionResult> FindWindowConditionAsync(
        string pipeName,
        JsonObject condition,
        CancellationToken cancellationToken,
        HashSet<long>? excludeWindowIds = null)
    {
        var absent = ReadBoolean(condition["absent"]);
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_list",
                new JsonObject { ["includeHidden"] = false, ["includeUntitled"] = true },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            throw new InvalidOperationException(
                DescribeAgentError("desktop_window_list", result));
        }

        var payload = JsonNode.Parse(result.Result.GetRawText()) as JsonObject;
        var windows = payload?["windows"] as JsonArray;
        JsonObject? match = null;
        if (windows is not null)
        {
            foreach (var node in windows)
            {
                if (node is JsonObject window
                    && MatchesWindowCondition(window, condition))
                {
                    var windowId = ReadInteger(window["windowId"]);
                    if (excludeWindowIds is not null
                        && windowId is { } excludedId
                        && excludeWindowIds.Contains(excludedId))
                    {
                        continue;
                    }

                    match = (JsonObject)window.DeepClone();
                    break;
                }
            }
        }

        if (absent)
        {
            return new ActWindowConditionResult
            {
                Matched = match is null,
                Absent = true,
                AbsentWindowId = ReadInteger(condition["windowId"]) ?? 0
            };
        }

        return new ActWindowConditionResult
        {
            Matched = match is not null,
            Window = match
        };
    }

    private sealed class ActConditionWaitResult
    {
        public bool Matched { get; init; }

        public long ElapsedMs { get; init; }

        public JsonObject? Window { get; init; }

        public JsonObject? Element { get; init; }

        public bool WindowAbsent { get; init; }

        public long AbsentWindowId { get; init; }

        public string? ErrorCode { get; init; }

        public string? ErrorMessage { get; init; }
    }

    private async Task<ActConditionWaitResult> WaitForActConditionAsync(
        string pipeName,
        JsonObject? windowCondition,
        JsonObject? elementCondition,
        long? targetWindowId,
        int timeoutMs,
        int intervalMs,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitCts.CancelAfter(timeoutMs);
        var waitToken = waitCts.Token;
        string? lastError = null;
        try
        {
            while (true)
            {
                var windowOk = windowCondition is null;
                ActWindowConditionResult? windowResult = null;
                JsonObject? matchedElement = null;
                var elementOk = elementCondition is null;

                if (windowCondition is not null)
                {
                    try
                    {
                        windowResult = await FindWindowConditionAsync(
                                pipeName,
                                windowCondition,
                                waitToken)
                            .ConfigureAwait(false);
                        windowOk = windowResult.Matched;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        lastError = exception.Message;
                        windowOk = false;
                    }
                }

                if (elementCondition is not null)
                {
                    matchedElement = await TryFindActElementConditionAsync(
                            pipeName,
                            elementCondition,
                            targetWindowId,
                            waitToken)
                        .ConfigureAwait(false);
                    elementOk = matchedElement is not null;
                }

                if (windowOk && elementOk && stopwatch.ElapsedMilliseconds <= timeoutMs)
                {
                    return new ActConditionWaitResult
                    {
                        Matched = true,
                        ElapsedMs = stopwatch.ElapsedMilliseconds,
                        Window = windowResult?.Window,
                        Element = matchedElement,
                        WindowAbsent = windowResult?.Absent == true,
                        AbsentWindowId = windowResult?.AbsentWindowId ?? 0
                    };
                }

                if (stopwatch.ElapsedMilliseconds >= timeoutMs)
                {
                    break;
                }

                var remaining = Math.Max(1, timeoutMs - (int)stopwatch.ElapsedMilliseconds);
                await Task.Delay(Math.Min(intervalMs, remaining), waitToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 等待预算耗尽，按 wait_timeout 返回。
        }

        return new ActConditionWaitResult
        {
            Matched = false,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            ErrorCode = "wait_timeout",
            ErrorMessage = $"在 {timeoutMs} 毫秒内没有满足等待条件。"
                           + (string.IsNullOrWhiteSpace(lastError)
                               ? string.Empty
                               : " 最近一次错误：" + lastError)
        };
    }

    private async Task<JsonObject?> TryFindActElementConditionAsync(
        string pipeName,
        JsonObject condition,
        long? targetWindowId,
        CancellationToken cancellationToken)
    {
        var findArguments = new JsonObject
        {
            ["maxResults"] = 10
        };
        foreach (var key in new[]
                 {
                     "windowId", "name", "automationId", "className", "controlType", "ancestor",
                     "valueContains", "valueEquals"
                 })
        {
            CopyIfPresent(condition, findArguments, key);
        }

        if (findArguments["windowId"] is null && targetWindowId is > 0)
        {
            findArguments["windowId"] = targetWindowId.Value;
        }

        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_find",
                findArguments,
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        if (JsonNode.Parse(result.Result.GetRawText()) is not JsonObject payload
            || payload["elements"] is not JsonArray elements)
        {
            return null;
        }

        var valueContains = ReadString(condition["valueContains"]);
        var valueEquals = ReadString(condition["valueEquals"]);
        var needValue = valueContains is not null || valueEquals is not null;
        var readLength = 200000;
        if (valueEquals is not null)
        {
            // 多读一个字符，区分“恰好等于”与“前缀相同但更长”，
            // 避免被 200000 字符截断边界误判。
            readLength = Math.Min(1_000_000, Math.Max(200000, valueEquals.Length + 1));
        }

        foreach (var node in elements)
        {
            if (node is not JsonObject element)
            {
                continue;
            }

            if (!needValue)
            {
                return (JsonObject)element.DeepClone();
            }

            var elementId = ReadInteger(element["elementId"]);
            if (elementId is not > 0)
            {
                continue;
            }

            var text = await TryReadElementTextAsync(
                    pipeName,
                    elementId.Value,
                    readLength,
                    cancellationToken)
                .ConfigureAwait(false);
            if (text is not null
                && (valueEquals is null
                    || string.Equals(text, valueEquals, StringComparison.Ordinal))
                && (valueContains is null
                    || text.IndexOf(valueContains, StringComparison.Ordinal) >= 0))
            {
                return (JsonObject)element.DeepClone();
            }
        }

        return null;
    }

    private static string? ValidateElementWaitCondition(JsonObject condition)
    {
        foreach (var key in condition.Select(pair => pair.Key))
        {
            if (key is not ("windowId" or "name" or "automationId" or "className"
                or "controlType" or "ancestor" or "valueContains" or "valueEquals"))
            {
                return $"element 条件不支持字段 {key}。";
            }
        }

        if (condition["ancestor"] is not null && condition["ancestor"] is not JsonObject)
        {
            return "element.ancestor 必须是对象。";
        }

        foreach (var textKey in new[]
                 {
                     "name", "automationId", "className", "controlType",
                     "valueContains", "valueEquals"
                 })
        {
            if (condition[textKey] is not null
                && ReadString(condition[textKey]) is null)
            {
                return $"element.{textKey} 必须是字符串。";
            }
        }

        if (condition["windowId"] is not null && ReadInteger(condition["windowId"]) is null)
        {
            return "element.windowId 必须是整数。";
        }

        if (condition["ancestor"] is JsonObject ancestor)
        {
            foreach (var key in ancestor.Select(pair => pair.Key))
            {
                if (key is not ("name" or "automationId" or "className" or "controlType"))
                {
                    return $"element.ancestor 不支持字段 {key}。";
                }

                if (ancestor[key] is not null && ReadString(ancestor[key]) is null)
                {
                    return $"element.ancestor.{key} 必须是字符串。";
                }
            }
        }

        var hasCriteria = condition["name"] is not null
                          || condition["automationId"] is not null
                          || condition["className"] is not null
                          || condition["controlType"] is not null
                          || condition["ancestor"] is not null;
        if (!hasCriteria)
        {
            return "element 条件至少需要 name、automationId、className、controlType 或 ancestor 之一。";
        }

        return null;
    }

    private sealed class ActAfterConfig
    {
        public JsonObject Window { get; init; } = new();

        public bool RequireChange { get; init; }

        public int WaitMs { get; init; }

        public int IntervalMs { get; init; }
    }

    private static bool TryReadActAfter(
        JsonObject arguments,
        out ActAfterConfig? config,
        out string? error)
    {
        config = null;
        error = null;
        if (arguments["after"] is null)
        {
            return true;
        }

        if (arguments["after"] is not JsonObject after)
        {
            error = "after 必须是对象。";
            return false;
        }

        foreach (var key in after.Select(pair => pair.Key))
        {
            if (key is not ("window" or "requireChange" or "waitMs" or "intervalMs"))
            {
                error = $"after 不支持字段 {key}；支持 window、requireChange、waitMs、intervalMs。";
                return false;
            }
        }

        if (after["window"] is not JsonObject window)
        {
            error = "after 需要 window 条件对象。";
            return false;
        }

        var windowError = ValidateWindowCondition(window, allowAbsent: false);
        if (windowError is not null)
        {
            error = "after." + windowError;
            return false;
        }

        var waitMs = (int)(ReadInteger(after["waitMs"]) ?? 0);
        if (waitMs is < 0 or > 30000)
        {
            error = "after.waitMs 必须在 0–30000 之间。";
            return false;
        }

        var intervalMs = (int)(ReadInteger(after["intervalMs"]) ?? 150);
        if (intervalMs is < 50 or > 1000)
        {
            error = "after.intervalMs 必须在 50–1000 之间。";
            return false;
        }

        config = new ActAfterConfig
        {
            Window = window,
            RequireChange = ReadBoolean(after["requireChange"]),
            WaitMs = waitMs,
            IntervalMs = intervalMs
        };
        return true;
    }

    private async Task<(HashSet<long>? Baseline, string? Error)> ReadWindowBaselineAsync(
        string pipeName,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_window_list",
                new JsonObject { ["includeHidden"] = false, ["includeUntitled"] = true },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok
            || JsonNode.Parse(result.Result.GetRawText()) is not JsonObject payload
            || payload["windows"] is not JsonArray windows)
        {
            return (null, DescribeAgentError("desktop_window_list", result));
        }

        var baseline = new HashSet<long>();
        foreach (var node in windows)
        {
            if (node is JsonObject window && ReadInteger(window["windowId"]) is { } id)
            {
                baseline.Add(id);
            }
        }

        return (baseline, null);
    }

    private async Task<JsonObject> CheckActAfterAsync(
        string pipeName,
        ActAfterConfig after,
        HashSet<long>? baseline,
        JsonArray stepResults,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (after.WaitMs > 0)
        {
            waitCts.CancelAfter(after.WaitMs);
        }

        var waitToken = waitCts.Token;
        string? lastError = null;
        try
        {
            while (true)
            {
                JsonObject? candidate = null;
                try
                {
                    var found = await FindWindowConditionAsync(
                            pipeName,
                            after.Window,
                            waitToken,
                            after.RequireChange ? baseline : null)
                        .ConfigureAwait(false);
                    if (found.Window is not null)
                    {
                        var id = ReadInteger(found.Window["windowId"]) ?? 0;
                        if (!after.RequireChange || baseline is null || !baseline.Contains(id))
                        {
                            candidate = found.Window;
                        }
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    lastError = exception.Message;
                }

                if (candidate is not null)
                {
                    return BuildCompositeResult(
                        new JsonObject
                        {
                            ["steps"] = stepResults.DeepClone(),
                            ["after"] = new JsonObject
                            {
                                ["satisfied"] = true,
                                ["requireChange"] = after.RequireChange,
                                ["waitedMs"] = stopwatch.ElapsedMilliseconds,
                                ["window"] = candidate.DeepClone()
                            }
                        },
                        null,
                        null,
                        0,
                        0);
                }

                if (stopwatch.ElapsedMilliseconds >= after.WaitMs)
                {
                    break;
                }

                var remaining = Math.Max(1, after.WaitMs - (int)stopwatch.ElapsedMilliseconds);
                await Task.Delay(Math.Min(after.IntervalMs, remaining), waitToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // after 等待预算耗尽。
        }

        var message = after.RequireChange
            ? "after_failed: 在等待时间内没有出现新的匹配窗口（requireChange=true）。"
            : "after_failed: 在等待时间内没有出现匹配窗口。";
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            message += " 最近一次错误：" + lastError;
        }
        return BuildCompositeResult(
            new JsonObject
            {
                ["steps"] = stepResults.DeepClone(),
                ["dispatch"] = ComputeActDispatch(stepResults),
                ["errorCode"] = "after_failed",
                ["message"] = message,
                ["after"] = new JsonObject
                {
                    ["satisfied"] = false,
                    ["requireChange"] = after.RequireChange,
                    ["waitedMs"] = stopwatch.ElapsedMilliseconds
                }
            },
            null,
            null,
            0,
            0,
            isError: true,
            errorText: message);
    }
}

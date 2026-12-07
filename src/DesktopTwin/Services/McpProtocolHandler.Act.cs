using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private async Task<JsonObject> ActAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        if (arguments["steps"] is not JsonArray steps || steps.Count == 0)
        {
            return Result(id, ToolError("invalid_arguments", "steps 必须包含至少一个动作。"));
        }

        var targetWindowId = ReadInteger(arguments["windowId"]);
        var snapshotId = ReadString(arguments["snapshotId"]);
        if (!string.IsNullOrWhiteSpace(snapshotId))
        {
            if (!TryGetSnapshot(snapshotId!, out var snapshot) || snapshot is null)
            {
                return Result(id, ToolError(
                    "snapshot_expired",
                    "snapshotId 不在缓存中或已过期，请重新调用 desktop_observe。"));
            }

            if (!targetWindowId.HasValue)
            {
                targetWindowId = snapshot.WindowId;
            }
        }

        var delivery = ReadString(arguments["delivery"])?.ToLowerInvariant() ?? "auto";
        if (delivery is not ("auto" or "background" or "foreground"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "delivery 必须是 auto、background 或 foreground。"));
        }

        var hasBackgroundStep = steps
            .OfType<JsonObject>()
            .Any(step => string.Equals(
                ReadString(step["delivery"]),
                "background",
                StringComparison.OrdinalIgnoreCase));
        var focusFirst = arguments["focusFirst"] is null
                             ? !string.Equals(delivery, "background", StringComparison.Ordinal)
                               && !hasBackgroundStep
                             : ReadBoolean(arguments["focusFirst"]);
        var ensureVisible = arguments["ensureVisible"] is not null
                            && ReadBoolean(arguments["ensureVisible"]);
        var ensureForeground = arguments["ensureForeground"] is null
                               || ReadBoolean(arguments["ensureForeground"]);

        var verifyMode = ReadString(arguments["verify"])?.ToLowerInvariant() ?? "auto";
        if (verifyMode is not ("none" or "auto" or "strict"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "verify 必须是 none、auto 或 strict。"));
        }

        var settleMs = (int)(ReadInteger(arguments["settleMs"]) ?? 0);
        if (settleMs is < 0 or > 5000)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "settleMs 必须在 0–5000 之间。"));
        }

        var stepResults = new JsonArray();

        if (targetWindowId is > 0 && focusFirst)
        {
            var focusArguments = new JsonObject
            {
                ["windowId"] = targetWindowId.Value
            };
            if (ensureVisible)
            {
                focusArguments["ensureVisible"] = true;
            }

            var focus = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_focus_window",
                    focusArguments,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!focus.Ok)
            {
                return Result(id, BuildCompositeResult(
                    new JsonObject
                    {
                        ["steps"] = stepResults,
                        ["failedStep"] = "focus"
                    },
                    null,
                    null,
                    0,
                    0,
                    isError: true,
                    errorText: DescribeAgentError("desktop_focus_window", focus)));
            }
        }

        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not JsonObject step)
            {
                return Result(id, ToolError("invalid_arguments", $"第 {index} 个动作必须是对象。"));
            }

            var action = ReadString(step["action"]);
            if (string.IsNullOrWhiteSpace(action))
            {
                return Result(id, ToolError("invalid_arguments", $"第 {index} 个动作缺少 action。"));
            }

            if (string.Equals(action, "wait", StringComparison.Ordinal))
            {
                var milliseconds = (int)(ReadInteger(step["milliseconds"]) ?? 0);
                if (milliseconds is < 0 or > 10000)
                {
                    return Result(id, ToolError("invalid_arguments", "wait.milliseconds 必须在 0–10000 之间。"));
                }

                if (milliseconds > 0)
                {
                    await Task.Delay(milliseconds, cancellationToken).ConfigureAwait(false);
                }

                stepResults.Add(new JsonObject
                {
                    ["index"] = index,
                    ["action"] = action,
                    ["ok"] = true,
                    ["effect"] = "completed",
                    ["milliseconds"] = milliseconds
                });
                continue;
            }

            var (operation, stepArguments, error) = BuildActStep(action, step, targetWindowId);
            if (error is not null)
            {
                return Result(id, ToolError("invalid_arguments", $"第 {index} 个动作：{error}"));
            }

            var stepDelivery = ReadString(step["delivery"])?.ToLowerInvariant() ?? delivery;
            if (stepDelivery is not ("auto" or "background" or "foreground"))
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    $"第 {index} 个动作：delivery 必须是 auto、background 或 foreground。"));
            }

            if (string.Equals(stepDelivery, "background", StringComparison.Ordinal))
            {
                if (string.Equals(action, "type", StringComparison.Ordinal)
                    && step["elementId"] is null)
                {
                    return Result(id, ToolError(
                        "invalid_arguments",
                        $"第 {index} 个动作：background 文本输入需要 elementId。"));
                }

                if (action is "key" or "hotkey")
                {
                    return Result(id, ToolError(
                        "background_not_supported",
                        $"第 {index} 个动作：键和热键暂不支持 background，请使用 UIA 或前台输入。"));
                }

                if (string.Equals(action, "click", StringComparison.Ordinal)
                    && step["elementId"] is null
                    && targetWindowId is null
                    && step["windowId"] is null)
                {
                    return Result(id, ToolError(
                        "invalid_arguments",
                        $"第 {index} 个动作：background 点击需要 elementId 或 windowId。"));
                }
            }

            if (stepArguments is not null && stepDelivery != "auto")
            {
                stepArguments["delivery"] = stepDelivery;
            }

            var keyboardStep = IsKeyboardStep(action, step);
            ActFocusState? beforeFocus = null;
            string? verifyWarning = null;
            string? beforeText = null;

            if (keyboardStep
                && targetWindowId is > 0
                && !string.Equals(stepDelivery, "background", StringComparison.Ordinal))
            {
                var guard = await EnsureKeyboardTargetAsync(
                        pipeName,
                        targetWindowId.Value,
                        ensureForeground,
                        cancellationToken)
                    .ConfigureAwait(false);
                beforeFocus = guard.State;
                verifyWarning = guard.Warning;
                if (guard.Error is not null)
                {
                    stepResults.Add(new JsonObject
                    {
                        ["index"] = index,
                        ["action"] = action,
                        ["ok"] = false,
                        ["effect"] = "failed",
                        ["error"] = guard.Error
                    });
                    return Result(id, BuildCompositeResult(
                        new JsonObject
                        {
                            ["steps"] = stepResults,
                            ["failedStep"] = index,
                            ["errorCode"] = "focus_lost"
                        },
                        null,
                        null,
                        0,
                        0,
                        isError: true,
                        errorText: guard.Error));
                }
            }
            else if (!string.Equals(verifyMode, "none", StringComparison.Ordinal)
                     && !string.Equals(stepDelivery, "background", StringComparison.Ordinal)
                     && string.Equals(action, "click", StringComparison.Ordinal))
            {
                var read = await TryReadActFocusAsync(pipeName, cancellationToken)
                    .ConfigureAwait(false);
                beforeFocus = read.State;
                verifyWarning = read.Warning;
            }

            var typeElementId = string.Equals(action, "type", StringComparison.Ordinal)
                ? ReadInteger(step["elementId"])
                : null;
            if (verifyMode != "none" && typeElementId is { } targetElementId)
            {
                beforeText = await TryReadElementTextAsync(
                        pipeName,
                        targetElementId,
                        10000,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (verifyMode != "none"
                     && string.Equals(action, "type", StringComparison.Ordinal)
                     && beforeFocus?.ElementId is { } focusedElementId)
            {
                beforeText = await TryReadElementTextAsync(
                        pipeName,
                        focusedElementId,
                        10000,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var result = await ExecuteAgentAsync(
                    pipeName,
                    operation!,
                    stepArguments!,
                    cancellationToken)
                .ConfigureAwait(false);

            var entry = new JsonObject
            {
                ["index"] = index,
                ["action"] = action,
                ["operation"] = operation,
                ["delivery"] = stepDelivery,
                ["ok"] = result.Ok
            };
            if (result.Ok)
            {
                entry["result"] = JsonNode.Parse(result.Result.GetRawText());
                entry["effect"] = "dispatched";
                if (verifyWarning is not null)
                {
                    entry["verifyWarning"] = verifyWarning;
                }

                if (verifyMode != "none")
                {
                    if (settleMs > 0)
                    {
                        await SettleAsync(pipeName, settleMs, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (string.Equals(action, "set_value", StringComparison.Ordinal))
                    {
                        entry["effect"] = await VerifySetValueAsync(
                                pipeName,
                                step,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (string.Equals(action, "type", StringComparison.Ordinal)
                             && typeElementId is { } typeElement)
                    {
                        entry["effect"] = await VerifyTypeElementAsync(
                                pipeName,
                                typeElement,
                                ReadNullableString(step["text"]) ?? string.Empty,
                                beforeText,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (string.Equals(action, "click", StringComparison.Ordinal)
                             && !string.Equals(stepDelivery, "background", StringComparison.Ordinal))
                    {
                        entry["effect"] = await VerifyClickEffectAsync(
                                pipeName,
                                beforeFocus,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (keyboardStep)
                    {
                        entry["effect"] = await VerifyTypingEffectAsync(
                                pipeName,
                                beforeFocus,
                                beforeText,
                                string.Equals(action, "type", StringComparison.Ordinal)
                                    ? ReadNullableString(step["text"])
                                    : null,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                if (verifyMode == "strict"
                    && string.Equals(
                        ReadNullableString(entry["effect"]),
                        "unverified",
                        StringComparison.Ordinal))
                {
                    stepResults.Add(entry);
                    return Result(id, BuildCompositeResult(
                        new JsonObject
                        {
                            ["steps"] = stepResults,
                            ["failedStep"] = index,
                            ["errorCode"] = "step_unverified"
                        },
                        null,
                        null,
                        0,
                        0,
                        isError: true,
                        errorText: $"step_unverified: 第 {index} 个动作未能验证为生效。"));
                }

                stepResults.Add(entry);
                continue;
            }

            entry["error"] = DescribeAgentError(operation!, result);
            stepResults.Add(entry);
            return Result(id, BuildCompositeResult(
                new JsonObject
                {
                    ["steps"] = stepResults,
                    ["failedStep"] = index
                },
                null,
                null,
                0,
                0,
                isError: true,
                errorText: null));
        }

        var payload = new JsonObject { ["steps"] = stepResults };
        string? screenshotData = null;
        var screenshotWidth = 0;
        var screenshotHeight = 0;
        string? screenshotMimeType = null;

        if (arguments["screenshotAfter"] is not null && ReadBoolean(arguments["screenshotAfter"]))
        {
            var screenshotArguments = new JsonObject();
            foreach (var key in new[]
                     {
                         "left", "top", "width", "height", "format", "quality",
                         "maxWidth", "maxHeight", "maxBytes", "includeCursor", "transport", "scale"
                     })
            {
                CopyIfPresent(arguments, screenshotArguments, key);
            }

            var screenshot = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_screenshot",
                    screenshotArguments,
                    cancellationToken)
                .ConfigureAwait(false);
            if (screenshot.Ok)
            {
                var screenshotNode = JsonNode.Parse(screenshot.Result.GetRawText());
                if (screenshotNode is JsonObject screenshotObject)
                {
                    screenshotData = ReadNullableString(screenshotObject["data"]);
                    screenshotWidth = (int)(ReadInteger(screenshotObject["width"]) ?? 0);
                    screenshotHeight = (int)(ReadInteger(screenshotObject["height"]) ?? 0);
                    screenshotMimeType = ReadNullableString(screenshotObject["mimeType"]) ?? "image/png";
                    var shot = new JsonObject
                    {
                        ["width"] = screenshotWidth,
                        ["height"] = screenshotHeight,
                        ["mimeType"] = screenshotMimeType
                    };
                    foreach (var key in new[]
                             {
                                 "left", "top", "format", "quality", "screenWidth", "screenHeight",
                                 "scaleX", "scaleY", "downscaled", "cursor", "warning",
                                 "bytes", "maxBytes", "budgetMet", "budgetScaled"
                             })
                    {
                        if (screenshotObject[key] is { } value)
                        {
                            shot[key] = value.DeepClone();
                        }
                    }

                    payload["screenshot"] = shot;
                }
            }
            else
            {
                payload["warnings"] = new JsonArray
                {
                    DescribeAgentError("desktop_screenshot", screenshot)
                };
            }
        }

        return Result(id, BuildCompositeResult(
            payload,
            screenshotData,
            screenshotMimeType,
            screenshotWidth,
            screenshotHeight));
    }


    private async Task<string> VerifySetValueAsync(
        string pipeName,
        JsonObject step,
        CancellationToken cancellationToken)
    {
        if (ReadInteger(step["elementId"]) is not { } elementId
            || ReadNullableString(step["text"]) is not { } expected)
        {
            return "dispatched";
        }

        var verification = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_get_text",
                new JsonObject
                {
                    ["elementId"] = elementId,
                    ["maxLength"] = Math.Min(1_000_000, Math.Max(1, expected.Length + 1))
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!verification.Ok)
        {
            return "unverified";
        }

        var verificationNode = JsonNode.Parse(verification.Result.GetRawText());
        var actual = verificationNode is JsonObject verificationObject
            ? ReadNullableString(verificationObject["text"])
            : null;
        return string.Equals(actual, expected, StringComparison.Ordinal)
            ? "verified"
            : "unverified";
    }

    private static (string? Operation, JsonObject? Arguments, string? Error) BuildActStep(
        string action,
        JsonObject step,
        long? targetWindowId)
    {
        switch (action)
        {
            case "click":
            {
                if (ReadInteger(step["elementId"]) is { } elementId)
                {
                    return ("desktop_uia_invoke", new JsonObject
                    {
                        ["elementId"] = elementId,
                        ["action"] = "click"
                    }, null);
                }

                if (ReadInteger(step["x"]) is not { } x || ReadInteger(step["y"]) is not { } y)
                {
                    return (null, null, "click 需要 x、y 或 elementId。");
                }

                var arguments = new JsonObject { ["x"] = x, ["y"] = y };
                CopyIfPresent(step, arguments, "button");
                CopyIfPresent(step, arguments, "clicks");
                CopyIfPresent(step, arguments, "holdMs");
                return ("desktop_mouse_click", arguments, null);
            }

            case "type":
            {
                var text = ReadNullableString(step["text"]);
                if (text is null)
                {
                    return (null, null, "type 需要 text。");
                }

                var arguments = new JsonObject { ["text"] = text };
                CopyIfPresent(step, arguments, "mode");
                CopyIfPresent(step, arguments, "elementId");
                return ("desktop_keyboard_text", arguments, null);
            }

            case "key":
            {
                var key = ReadString(step["key"]);
                if (string.IsNullOrWhiteSpace(key))
                {
                    return (null, null, "key 需要 key。");
                }

                var arguments = new JsonObject { ["key"] = key };
                CopyIfPresent(step, arguments, "action");
                CopyIfPresent(step, arguments, "repeat");
                CopyIfPresent(step, arguments, "holdMs");
                return ("desktop_keyboard_key", arguments, null);
            }

            case "hotkey":
            {
                if (step["keys"] is not JsonArray keys || keys.Count == 0)
                {
                    return (null, null, "hotkey 需要非空 keys 数组。");
                }

                var arguments = new JsonObject
                {
                    ["keys"] = keys.DeepClone()
                };
                CopyIfPresent(step, arguments, "holdMs");
                return ("desktop_keyboard_hotkey", arguments, null);
            }

            case "scroll":
            {
                if (ReadInteger(step["x"]) is not { } x
                    || ReadInteger(step["y"]) is not { } y
                    || ReadInteger(step["delta"]) is not { } delta)
                {
                    return (null, null, "scroll 需要 x、y 和 delta。");
                }

                var arguments = new JsonObject { ["x"] = x, ["y"] = y, ["delta"] = delta };
                CopyIfPresent(step, arguments, "horizontal");
                return ("desktop_mouse_scroll", arguments, null);
            }

            case "drag":
            {
                if (ReadInteger(step["fromX"]) is not { } fromX
                    || ReadInteger(step["fromY"]) is not { } fromY
                    || ReadInteger(step["toX"]) is not { } toX
                    || ReadInteger(step["toY"]) is not { } toY)
                {
                    return (null, null, "drag 需要 fromX、fromY、toX 和 toY。");
                }

                var arguments = new JsonObject
                {
                    ["fromX"] = fromX,
                    ["fromY"] = fromY,
                    ["toX"] = toX,
                    ["toY"] = toY
                };
                CopyIfPresent(step, arguments, "button");
                CopyIfPresent(step, arguments, "durationMs");
                CopyIfPresent(step, arguments, "steps");
                CopyIfPresent(step, arguments, "holdMs");
                return ("desktop_mouse_drag", arguments, null);
            }

            case "mouse_button":
            {
                var buttonAction = ReadString(step["actionName"]) ?? ReadString(step["buttonAction"]);
                if (string.IsNullOrWhiteSpace(buttonAction))
                {
                    return (null, null, "mouse_button 需要 actionName=down|up。");
                }

                var arguments = new JsonObject { ["action"] = buttonAction };
                CopyIfPresent(step, arguments, "button");
                return ("desktop_mouse_button", arguments, null);
            }

            case "invoke":
            {
                if (ReadInteger(step["elementId"]) is not { } elementId)
                {
                    return (null, null, "invoke 需要 elementId。");
                }

                var arguments = new JsonObject { ["elementId"] = elementId };
                CopyIfPresent(step, arguments, "action");
                return ("desktop_uia_invoke", arguments, null);
            }

            case "set_value":
            {
                if (ReadInteger(step["elementId"]) is not { } elementId)
                {
                    return (null, null, "set_value 需要 elementId。");
                }

                var text = ReadNullableString(step["text"]);
                if (text is null)
                {
                    return (null, null, "set_value 需要 text。");
                }

                return ("desktop_uia_set_value", new JsonObject
                {
                    ["elementId"] = elementId,
                    ["text"] = text
                }, null);
            }

            case "focus":
            {
                var windowId = ReadInteger(step["windowId"]) ?? targetWindowId;
                if (windowId is not > 0)
                {
                    return (null, null, "focus 需要 windowId。");
                }

                var arguments = new JsonObject { ["windowId"] = windowId.Value };
                CopyIfPresent(step, arguments, "ensureVisible");
                return ("desktop_focus_window", arguments, null);
            }

            default:
                return (null, null, $"不支持的动作：{action}。");
        }
    }

}


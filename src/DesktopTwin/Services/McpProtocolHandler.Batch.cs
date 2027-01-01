using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private static readonly HashSet<string> BatchAllowedTools = new(StringComparer.Ordinal)
    {
        "desktop_observe",
        "desktop_screenshot",
        "desktop_wait_until",
        "desktop_window_list",
        "desktop_window_focus",
        "desktop_window_set",
        "desktop_process_list",
        "desktop_uia_find",
        "desktop_uia_get",
        "desktop_uia_invoke",
        "desktop_uia_set_value",
        "desktop_clipboard_read",
        "desktop_clipboard_write",
        "desktop_act",
        "desktop_mouse_move",
        "desktop_mouse_click",
        "desktop_mouse_drag",
        "desktop_mouse_scroll",
        "desktop_mouse_button",
        "desktop_keyboard_type",
        "desktop_keyboard_key",
        "desktop_keyboard_hotkey"
    };

    private async Task<JsonObject> BatchAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (arguments["steps"] is not JsonArray steps || steps.Count == 0)
        {
            return Result(id, ToolError("invalid_arguments", "steps 必须包含至少一个工具调用。"));
        }

        if (steps.Count > 20)
        {
            return Result(id, ToolError("invalid_arguments", "steps 最多包含 20 个工具调用。"));
        }

        var stopOnError = arguments["stopOnError"] is null || ReadBoolean(arguments["stopOnError"]);
        var results = new JsonArray();
        var extraImages = new JsonArray();
        var anyFailure = false;

        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not JsonObject step)
            {
                return Result(id, ToolError("invalid_arguments", $"第 {index} 个批量步骤必须是对象。"));
            }

            var tool = ReadString(step["tool"]);
            if (string.IsNullOrWhiteSpace(tool))
            {
                return Result(id, ToolError("invalid_arguments", $"第 {index} 个批量步骤缺少 tool。"));
            }

            if (!BatchAllowedTools.Contains(tool!))
            {
                var notAllowed = new JsonObject
                {
                    ["step"] = index,
                    ["tool"] = tool,
                    ["ok"] = false,
                    ["errorCode"] = "batch_tool_not_allowed",
                    ["error"] = $"desktop_batch 不允许调用 {tool}。"
                };
                results.Add(notAllowed);
                anyFailure = true;
                if (stopOnError)
                {
                    break;
                }

                continue;
            }

            JsonObject toolArguments;
            if (step["arguments"] is null)
            {
                toolArguments = new JsonObject();
            }
            else if (step["arguments"] is JsonObject provided)
            {
                toolArguments = (JsonObject)provided.DeepClone();
            }
            else
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    $"第 {index} 个批量步骤的 arguments 必须是对象。"));
            }

            var nestedRequest = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = index + 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = tool,
                    ["arguments"] = toolArguments
                }
            };
            JsonObject? nestedResponse;
            var nestedRecording = new ActRecordingContext();
            try
            {
                nestedResponse = await CallToolAsync(
                        null,
                        nestedRequest["params"]!.AsObject(),
                        cancellationToken,
                        nestedRecording)
                    .ConfigureAwait(false);
                await CompleteToolAsync(
                        tool!,
                        toolArguments,
                        nestedResponse,
                        cancellationToken,
                        nestedRecording)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 仅嵌套动作自身被取消（例如带 operationId 的动作被其他请求取消）时，
                // 记为失败步骤并保留已收集结果；外层取消才向上传播。
                var cancelledEntry = new JsonObject
                {
                    ["step"] = index,
                    ["tool"] = tool,
                    ["ok"] = false,
                    ["errorCode"] = "batch_step_cancelled",
                    ["error"] = "批量步骤已取消。"
                };
                results.Add(cancelledEntry);
                anyFailure = true;
                if (stopOnError)
                {
                    break;
                }

                continue;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                var exceptionEntry = new JsonObject
                {
                    ["step"] = index,
                    ["tool"] = tool,
                    ["ok"] = false,
                    ["errorCode"] = "batch_step_error",
                    ["error"] = exception.Message
                };
                results.Add(exceptionEntry);
                anyFailure = true;
                if (stopOnError)
                {
                    break;
                }

                continue;
            }

            var nestedResult = nestedResponse?["result"] as JsonObject;
            if (nestedResult is null)
            {
                var rpcError = nestedResponse?["error"];
                var rpcEntry = new JsonObject
                {
                    ["step"] = index,
                    ["tool"] = tool,
                    ["ok"] = false,
                    ["errorCode"] = "batch_step_error",
                    ["error"] = rpcError?.ToJsonString() ?? "批量步骤返回无效响应。"
                };
                results.Add(rpcEntry);
                anyFailure = true;
                if (stopOnError)
                {
                    break;
                }

                continue;
            }

            if (nestedResult["content"] is JsonArray content)
            {
                foreach (var item in content)
                {
                    if (item is JsonObject contentItem
                        && string.Equals(
                            ReadString(contentItem["type"]),
                            "image",
                            StringComparison.Ordinal))
                    {
                        extraImages.Add(contentItem.DeepClone());
                    }
                }
            }

            var nestedError = nestedResult["isError"] is JsonValue errorValue
                              && errorValue.TryGetValue<bool>(out var isError)
                              && isError;
            var payload = nestedResult["structuredContent"] is JsonObject structured
                ? (JsonObject)structured.DeepClone()
                : new JsonObject();
            var entry = new JsonObject
            {
                ["step"] = index,
                ["tool"] = tool,
                ["ok"] = !nestedError,
                ["result"] = payload
            };
            if (nestedError)
            {
                anyFailure = true;
                entry["errorCode"] =
                    payload["code"]?.DeepClone()
                    ?? payload["errorCode"]?.DeepClone();
                entry["error"] =
                    payload["message"]?.DeepClone()
                    ?? payload["error"]?.DeepClone()
                    ?? "批量步骤失败。";
            }

            results.Add(entry);
            if (nestedError && stopOnError)
            {
                break;
            }
        }

        var summary = new JsonObject
        {
            ["steps"] = results,
            ["ran"] = results.Count,
            ["of"] = steps.Count,
            ["stopOnError"] = stopOnError
        };
        var errorText = anyFailure ? "batch_failed: 一个或多个批量步骤失败。" : null;
        return Result(id, BuildCompositeResult(
            summary,
            null,
            null,
            0,
            0,
            isError: anyFailure,
            errorText: errorText,
            extraImages: extraImages.Count > 0 ? extraImages : null));
    }
}

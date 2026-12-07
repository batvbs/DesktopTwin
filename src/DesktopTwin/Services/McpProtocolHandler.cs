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

/// <summary>
/// 无状态 Streamable HTTP MCP 的 JSON-RPC 处理核心。
/// </summary>
internal sealed class McpProtocolHandler
{
    public const string LatestProtocolVersion = "2025-06-18";
    internal const int MaxBatchItems = 16;
    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26",
        LatestProtocolVersion
    };

    internal static bool IsSupportedProtocolVersion(string version) =>
        SupportedProtocolVersions.Contains(version);

    private readonly IMcpAgentBridge _agentBridge;
    private readonly Func<string?> _pipeNameProvider;
    private readonly IMcpHostController? _hostController;

    public McpProtocolHandler(
        IMcpAgentBridge agentBridge,
        Func<string?> pipeNameProvider,
        IMcpHostController? hostController = null)
    {
        _agentBridge = agentBridge;
        _pipeNameProvider = pipeNameProvider;
        _hostController = hostController;
    }

    public async Task<JsonNode?> HandleAsync(
        JsonNode? message,
        CancellationToken cancellationToken,
        string? protocolVersion = null)
    {
        if (message is JsonArray batch)
        {
            // MCP 2025-06-18 起每个 POST 只能有一条 JSON-RPC 消息；
            // 未带版本头的旧客户端继续按 2025-03-26 的批处理兼容。
            if (string.Equals(protocolVersion, LatestProtocolVersion, StringComparison.Ordinal))
            {
                return Error(null, -32600, "Batch requests are not supported by this protocol version.");
            }

            if (batch.Count == 0 || batch.Count > MaxBatchItems)
            {
                return Error(null, -32600, "Invalid Request");
            }

            var responses = new JsonArray();
            foreach (var item in batch)
            {
                if (item is not JsonObject request)
                {
                    responses.Add(Error(null, -32600, "Invalid Request"));
                    continue;
                }

                var response = await HandleObjectAsync(request, cancellationToken).ConfigureAwait(false);
                if (response is not null)
                {
                    responses.Add(response);
                }
            }

            return responses.Count == 0 ? null : responses;
        }

        return message is JsonObject requestObject
            ? await HandleObjectAsync(requestObject, cancellationToken).ConfigureAwait(false)
            : Error(null, -32600, "Invalid Request");
    }

    private async Task<JsonObject?> HandleObjectAsync(
        JsonObject request,
        CancellationToken cancellationToken)
    {
        var hasId = request.TryGetPropertyValue("id", out var idNode);
        JsonNode? id = null;
        if (hasId)
        {
            // JSON-RPC 的 id 只允许字符串或整数。显式 null、对象、数组等
            // 仍然算一次「带 id 的请求」，不能当通知静默吞掉，也不能先执行
            // 桌面操作再返回一个没有有效 id 的响应。
            if (idNode is not JsonValue idValue
                || (idValue.GetValueKind() is not JsonValueKind.String
                    && !IsInteger(idValue)))
            {
                return Error(null, -32600, "Invalid Request");
            }

            id = idValue.DeepClone();
        }

        if (!string.Equals(ReadString(request["jsonrpc"]), "2.0", StringComparison.Ordinal))
        {
            return Error(id, -32600, "Invalid Request");
        }

        var method = ReadString(request["method"]);
        if (string.IsNullOrWhiteSpace(method))
        {
            return Error(id, -32600, "Invalid Request");
        }

        // JSON-RPC 通知没有响应；MCP 的 notifications/initialized 就属于这一类。
        if (!hasId)
        {
            return null;
        }

        var parametersNode = request["params"];
        if (parametersNode is not null && parametersNode is not JsonObject)
        {
            return Error(id, -32602, "Invalid params");
        }

        var parameters = parametersNode as JsonObject ?? new JsonObject();
        return method switch
        {
            "initialize" => Result(id, BuildInitializeResult(parameters)),
            "ping" => Result(id, new JsonObject()),
            "tools/list" => Result(id, new JsonObject
            {
                ["tools"] = McpToolCatalog.ToJsonArray()
            }),
            "tools/call" => await CallToolAsync(id, parameters, cancellationToken).ConfigureAwait(false),
            "resources/list" => Result(id, new JsonObject { ["resources"] = new JsonArray() }),
            "prompts/list" => Result(id, new JsonObject { ["prompts"] = new JsonArray() }),
            _ => Error(id, -32601, "Method not found")
        };
    }

    private JsonObject BuildInitializeResult(JsonObject parameters)
    {
        var requested = ReadString(parameters["protocolVersion"]);
        var protocolVersion = requested is not null && SupportedProtocolVersions.Contains(requested)
            ? requested
            : LatestProtocolVersion;

        return new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "DesktopTwin",
                ["version"] = "1.0.0"
            },
            ["instructions"] =
                "Controls the isolated Windows child-session desktop hosted by DesktopTwin. "
                + "Start with desktop_observe to get session geometry, windows, UIA elements and a screenshot in one call. "
                + "Use desktop_act for one or more actions and desktop_wait instead of sleeping and polling. "
                + "Use the lower-level desktop_mouse_*, desktop_keyboard_*, desktop_uia_* and desktop_screenshot tools only when an explicit single action is needed. "
                + "Use desktop_session_* to start, log off, disconnect, reconnect, mute, resize or switch input mode. "
                + "Use desktop_terminal_exec for shell commands (elevated=true for administrator). "
                + "Mouse and keyboard tools inject inside the child session only. "
                + "Coordinates are child-desktop screen coordinates; mouse and keyboard input never target the host desktop."
        };
    }

    private async Task<JsonObject> CallToolAsync(
        JsonNode? id,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        var toolName = ReadString(parameters["name"]);
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return Error(id, -32602, "tools/call 缺少 name。");
        }

        if (!McpToolCatalog.Contains(toolName))
        {
            return Error(id, -32602, $"未知工具：{toolName}");
        }

        var argumentsNode = parameters["arguments"];
        if (argumentsNode is not null && argumentsNode is not JsonObject)
        {
            return Error(id, -32602, "tools/call 的 arguments 必须是 JSON 对象。");
        }

        var arguments = argumentsNode as JsonObject ?? new JsonObject();
        var tool = McpToolCatalog.Tools.First(item => item.Name == toolName);
        var argumentError = ValidateArguments(tool.InputSchema, arguments);
        if (argumentError is not null)
        {
            return Error(id, -32602, argumentError);
        }

        if (string.Equals(toolName, "desktop_observe", StringComparison.Ordinal))
        {
            return await ObserveAsync(id, arguments, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_act", StringComparison.Ordinal))
        {
            return await ActAsync(id, arguments, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_wait", StringComparison.Ordinal))
        {
            return await WaitAsync(id, arguments, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_status", StringComparison.Ordinal))
        {
            return await StatusAsync(id, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(toolName, "desktop_doctor", StringComparison.Ordinal))
        {
            return await DoctorAsync(id, cancellationToken).ConfigureAwait(false);
        }

        var transport = ReadString(arguments["transport"]);
        var rdpTransport = string.Equals(transport, "rdp", StringComparison.OrdinalIgnoreCase);
        var autoTransport = string.Equals(transport, "auto", StringComparison.OrdinalIgnoreCase);
        var screenshotTool = McpHostController.ScreenshotTools.Contains(toolName);
        var screenshotNative = screenshotTool
                               && string.Equals(
                                   ReadString(arguments["scale"]),
                                   "native",
                                   StringComparison.OrdinalIgnoreCase);
        var elevatableTool = McpHostController.ElevatableTools.Contains(toolName);
        var elevated = ReadBoolean(arguments["elevated"]);

        // 会话管理工具由主进程直接执行，不依赖分身端代理是否在线。
        // 截图只有 transport=rdp 时走 WGC；进程工具只有 elevated=true 时走主进程。
        if (_hostController is not null
            && _hostController.Handles(toolName)
            && (!screenshotTool || rdpTransport)
            && (!elevatableTool || elevated))
        {
            return await ExecuteHostToolAsync(id, toolName, arguments, cancellationToken)
                .ConfigureAwait(false);
        }

        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            // 分身代理不在线时，auto/rdp 截图仍可改走主进程的 RDP 捕获通道。
            if (screenshotTool
                && autoTransport
                && screenshotNative
                && _hostController is not null)
            {
                return await ExecuteHostToolAsync(id, toolName, arguments, cancellationToken)
                    .ConfigureAwait(false);
            }

            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        McpAgentResult agentResult;
        try
        {
            using var document = JsonDocument.Parse(arguments.ToJsonString());
            var argumentsElement = document.RootElement.Clone();
            agentResult = await _agentBridge.ExecuteAsync(
                pipeName,
                toolName,
                argumentsElement,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn($"MCP 工具 {toolName} 执行失败。", exception);
            return Result(id, ToolError("agent_error", exception.Message));
        }

        if (!agentResult.Ok)
        {
            // auto 模式：代理截图失败时尝试主进程 RDP 捕获，给调用方一次
            // 透明的回退机会。
            if (_hostController is not null
                && screenshotTool
                && autoTransport
                && screenshotNative)
            {
                var fallback = await _hostController
                    .ExecuteAsync(toolName, arguments, cancellationToken)
                    .ConfigureAwait(false);
                if (fallback.Ok)
                {
                    return Result(
                        id,
                        screenshotTool
                            ? BuildScreenshotResult(fallback.Payload)
                            : BuildJsonResult(fallback.Payload));
                }

                AppLog.Warn(
                    "MCP auto 模式回退 RDP 失败："
                    + (fallback.ErrorMessage ?? "未知原因"));
            }

            return Result(id, ToolError(
                agentResult.ErrorCode ?? "agent_error",
                agentResult.ErrorMessage ?? "分身代理执行失败。"));
        }

        if (agentResult.Result.ValueKind != JsonValueKind.Object)
        {
            return Result(id, ToolError("invalid_agent_response", "分身代理返回的结果不是 JSON 对象。"));
        }

        // 有些程序会让 GDI 截图返回纯黑；auto 模式再试一次 RDP 画面。
        if (screenshotTool
            && autoTransport
            && screenshotNative
            && _hostController is not null
            && IsLikelyBlankScreenshot(agentResult.Result))
        {
            var fallback = await _hostController
                .ExecuteAsync(toolName, arguments, cancellationToken)
                .ConfigureAwait(false);
            if (fallback.Ok)
            {
                return Result(id, BuildScreenshotResult(fallback.Payload));
            }

            AppLog.Warn(
                "MCP auto 截图回退 RDP 失败："
                + (fallback.ErrorMessage ?? "未知原因"));
        }

        return Result(
            id,
            screenshotTool
                ? BuildScreenshotResult(agentResult.Result)
                : BuildJsonResult(agentResult.Result));
    }

    private async Task<JsonObject> ObserveAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        var includeScreenshot = arguments["includeScreenshot"] is null
                                || ReadBoolean(arguments["includeScreenshot"]);
        var includeUia = arguments["includeUia"] is null
                         || ReadBoolean(arguments["includeUia"]);
        var includeWindows = arguments["includeWindows"] is null
                             || ReadBoolean(arguments["includeWindows"]);
        var warnings = new JsonArray();

        var info = await ExecuteAgentAsync(
                pipeName,
                "desktop_get_info",
                new JsonObject(),
                cancellationToken)
            .ConfigureAwait(false);
        if (!info.Ok)
        {
            return Result(id, ToolError(
                info.ErrorCode ?? "agent_error",
                info.ErrorMessage ?? "读取分身桌面信息失败。"));
        }

        var infoNode = JsonNode.Parse(info.Result.GetRawText());
        var payload = new JsonObject
        {
            ["snapshotId"] = Guid.NewGuid().ToString("N")[..12],
            ["session"] = infoNode
        };

        var targetWindowId = ReadInteger(arguments["windowId"]);
        var explicitWindowId = targetWindowId;
        if (!targetWindowId.HasValue
            && infoNode is JsonObject infoObject
            && ReadInteger(infoObject["foregroundWindowId"]) is { } foregroundWindowId
            && foregroundWindowId > 0)
        {
            targetWindowId = foregroundWindowId;
        }

        JsonObject? windowsPayload = null;
        if (includeWindows || explicitWindowId is > 0)
        {
            var windows = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_list_windows",
                    new JsonObject
                    {
                        ["includeHidden"] = false,
                        ["includeUntitled"] = false
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (windows.Ok)
            {
                windowsPayload = JsonNode.Parse(windows.Result.GetRawText()) as JsonObject;
                if (includeWindows)
                {
                    payload["windows"] = windowsPayload?.DeepClone();
                }
            }
            else
            {
                warnings.Add(DescribeAgentError("desktop_list_windows", windows));
            }
        }

        if (includeUia)
        {
            var uiaArguments = new JsonObject
            {
                ["maxDepth"] = (int)(ReadInteger(arguments["maxDepth"]) ?? 6),
                ["maxNodes"] = (int)(ReadInteger(arguments["maxNodes"]) ?? 300)
            };
            if (targetWindowId is > 0)
            {
                uiaArguments["windowId"] = targetWindowId.Value;
            }

            var uia = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_uia_tree",
                    uiaArguments,
                    cancellationToken)
                .ConfigureAwait(false);
            if (uia.Ok)
            {
                payload["uia"] = JsonNode.Parse(uia.Result.GetRawText());
            }
            else
            {
                warnings.Add(DescribeAgentError("desktop_uia_tree", uia));
            }
        }

        string? screenshotData = null;
        var screenshotWidth = 0;
        var screenshotHeight = 0;
        string? screenshotMimeType = null;
        if (includeScreenshot)
        {
            var screenshotArguments = new JsonObject();
            CopyIfPresent(arguments, screenshotArguments, "left");
            CopyIfPresent(arguments, screenshotArguments, "top");
            CopyIfPresent(arguments, screenshotArguments, "width");
            CopyIfPresent(arguments, screenshotArguments, "height");
            CopyIfPresent(arguments, screenshotArguments, "format");
            CopyIfPresent(arguments, screenshotArguments, "quality");
            CopyIfPresent(arguments, screenshotArguments, "maxWidth");
            CopyIfPresent(arguments, screenshotArguments, "maxHeight");
            CopyIfPresent(arguments, screenshotArguments, "includeCursor");

            JsonObject? windowSpace = null;
            if (explicitWindowId is > 0
                && !HasAnyRegion(arguments)
                && windowsPayload is not null
                && TryGetWindowClientBounds(
                    windowsPayload,
                    explicitWindowId.Value,
                    out var windowLeft,
                    out var windowTop,
                    out var windowWidth,
                    out var windowHeight)
                && windowWidth > 0
                && windowHeight > 0)
            {
                // 指定 windowId 且没有显式区域时，截图裁剪到窗口客户区，
                // 图像坐标与 windowId 输入使用的客户区坐标一致。
                var cropLeft = windowLeft;
                var cropTop = windowTop;
                var cropRight = windowLeft + windowWidth;
                var cropBottom = windowTop + windowHeight;
                var clipped = false;
                if (TryGetScreenBounds(
                    infoNode,
                    out var screenLeft,
                    out var screenTop,
                    out var screenWidth,
                    out var screenHeight))
                {
                    var clampedLeft = Math.Max(cropLeft, screenLeft);
                    var clampedTop = Math.Max(cropTop, screenTop);
                    var clampedRight = Math.Min(cropRight, screenLeft + screenWidth);
                    var clampedBottom = Math.Min(cropBottom, screenTop + screenHeight);
                    clipped = clampedLeft != cropLeft
                              || clampedTop != cropTop
                              || clampedRight != cropRight
                              || clampedBottom != cropBottom;
                    cropLeft = clampedLeft;
                    cropTop = clampedTop;
                    cropRight = clampedRight;
                    cropBottom = clampedBottom;
                }

                if (cropRight > cropLeft && cropBottom > cropTop)
                {
                    var cropWidth = cropRight - cropLeft;
                    var cropHeight = cropBottom - cropTop;
                    screenshotArguments["left"] = cropLeft;
                    screenshotArguments["top"] = cropTop;
                    screenshotArguments["width"] = cropWidth;
                    screenshotArguments["height"] = cropHeight;
                    windowSpace = new JsonObject
                    {
                        ["windowId"] = explicitWindowId.Value,
                        ["left"] = windowLeft,
                        ["top"] = windowTop,
                        ["width"] = windowWidth,
                        ["height"] = windowHeight,
                        ["imageLeft"] = cropLeft,
                        ["imageTop"] = cropTop,
                        ["imageWidth"] = cropWidth,
                        ["imageHeight"] = cropHeight,
                        ["client"] = true,
                        ["clipped"] = clipped
                    };
                }
                else
                {
                    warnings.Add(
                        "window_offscreen: 窗口客户区完全位于分身虚拟屏幕之外，未裁剪截图。");
                }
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

                    var metadata = new JsonObject
                    {
                        ["width"] = screenshotWidth,
                        ["height"] = screenshotHeight,
                        ["mimeType"] = screenshotMimeType
                    };
                    foreach (var key in new[]
                             {
                                 "left", "top", "format", "quality", "screenWidth", "screenHeight",
                                 "scaleX", "scaleY", "downscaled", "cursor", "warning"
                             })
                    {
                        if (screenshotObject[key] is { } value)
                        {
                            metadata[key] = value.DeepClone();
                        }
                    }

                    payload["screenshot"] = metadata;

                    var imageLeft = ReadInteger(metadata["left"]) ?? 0;
                    var imageTop = ReadInteger(metadata["top"]) ?? 0;
                    var coordinateSpace = new JsonObject
                    {
                        ["image"] = new JsonObject
                        {
                            ["left"] = imageLeft,
                            ["top"] = imageTop,
                            ["width"] = screenshotWidth,
                            ["height"] = screenshotHeight
                        },
                        ["imageToScreenX"] = ReadDouble(metadata["scaleX"]) ?? 1.0,
                        ["imageToScreenY"] = ReadDouble(metadata["scaleY"]) ?? 1.0
                    };
                    if (infoNode is JsonObject sessionObject
                        && sessionObject["virtualScreen"] is JsonObject virtualScreen)
                    {
                        coordinateSpace["screen"] = virtualScreen.DeepClone();
                    }

                    if (windowSpace is not null)
                    {
                        coordinateSpace["window"] = windowSpace;
                    }

                    payload["coordinateSpace"] = coordinateSpace;
                }
            }
            else
            {
                warnings.Add(DescribeAgentError("desktop_screenshot", screenshot));
            }
        }

        if (warnings.Count > 0)
        {
            payload["warnings"] = warnings;
        }

        return Result(id, BuildCompositeResult(
            payload,
            screenshotData,
            screenshotMimeType,
            screenshotWidth,
            screenshotHeight));
    }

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
        var focusFirst = arguments["focusFirst"] is null
                         || ReadBoolean(arguments["focusFirst"]);
        var stepResults = new JsonArray();

        if (targetWindowId is > 0 && focusFirst)
        {
            var focus = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_focus_window",
                    new JsonObject { ["windowId"] = targetWindowId.Value },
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
                ["ok"] = result.Ok
            };
            if (result.Ok)
            {
                entry["result"] = JsonNode.Parse(result.Result.GetRawText());
                entry["effect"] = "dispatched";
                if (string.Equals(action, "set_value", StringComparison.Ordinal))
                {
                    entry["effect"] = await VerifySetValueAsync(
                            pipeName,
                            step,
                            cancellationToken)
                        .ConfigureAwait(false);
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
                         "maxWidth", "maxHeight", "includeCursor", "transport", "scale"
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
                                 "scaleX", "scaleY", "downscaled", "cursor", "warning"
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

    private async Task<JsonObject> StatusAsync(
        JsonNode? id,
        CancellationToken cancellationToken)
    {
        var payload = await BuildHealthPayloadAsync(cancellationToken).ConfigureAwait(false);
        return Result(id, BuildJsonResult(payload));
    }

    private async Task<JsonObject> DoctorAsync(
        JsonNode? id,
        CancellationToken cancellationToken)
    {
        var payload = await BuildHealthPayloadAsync(cancellationToken).ConfigureAwait(false);
        payload["version"] = typeof(McpProtocolHandler).Assembly.GetName().Version?.ToString()
                             ?? "unknown";
        payload["logDirectory"] = AppLog.LogDirectory;
        return Result(id, BuildJsonResult(payload));
    }

    private async Task<JsonObject> BuildHealthPayloadAsync(CancellationToken cancellationToken)
    {
        var payload = new JsonObject();
        var warnings = new JsonArray();

        if (_hostController is not null
            && _hostController.Handles("desktop_session_status"))
        {
            var session = await _hostController
                .ExecuteAsync("desktop_session_status", new JsonObject(), cancellationToken)
                .ConfigureAwait(false);
            if (session.Ok)
            {
                payload["session"] = session.Payload.DeepClone();
            }
            else
            {
                warnings.Add($"desktop_session_status: {session.ErrorCode}: {session.ErrorMessage}");
            }
        }

        var pipeName = _pipeNameProvider();
        payload["agentAvailable"] = !string.IsNullOrWhiteSpace(pipeName);
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            warnings.Add("agent: 分身控制通道尚未启动。");
        }
        else
        {
            try
            {
                var info = await ExecuteAgentAsync(
                        pipeName,
                        "desktop_get_info",
                        new JsonObject(),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (info.Ok)
                {
                    payload["agent"] = JsonNode.Parse(info.Result.GetRawText());
                }
                else
                {
                    payload["agentAvailable"] = false;
                    warnings.Add(DescribeAgentError("desktop_get_info", info));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                payload["agentAvailable"] = false;
                warnings.Add("desktop_get_info: " + exception.Message);
            }
        }

        if (warnings.Count > 0)
        {
            payload["warnings"] = warnings;
        }

        return payload;
    }

    private async Task<JsonObject> WaitAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        var windowCondition = arguments["window"] as JsonObject;
        var elementCondition = arguments["element"] as JsonObject;
        var processId = ReadInteger(arguments["processId"]);
        if (windowCondition is null && elementCondition is null && !processId.HasValue)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "window、element、processId 至少提供一个。"));
        }

        var windowTitle = windowCondition is null ? null : ReadString(windowCondition["titleContains"]);
        var windowClass = windowCondition is null ? null : ReadString(windowCondition["className"]);
        var windowProcessId = windowCondition is null
            ? null
            : ReadInteger(windowCondition["processId"]);
        if (windowCondition is not null
            && string.IsNullOrWhiteSpace(windowTitle)
            && string.IsNullOrWhiteSpace(windowClass)
            && !windowProcessId.HasValue)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "window 需要 titleContains、className 或 processId。"));
        }

        var elementArguments = new JsonObject();
        if (elementCondition is not null)
        {
            foreach (var key in new[]
                     {
                         "windowId", "name", "automationId", "className", "controlType"
                     })
            {
                CopyIfPresent(elementCondition, elementArguments, key);
            }

            var hasElementCondition = elementCondition["name"] is not null
                                      || elementCondition["automationId"] is not null
                                      || elementCondition["className"] is not null
                                      || elementCondition["controlType"] is not null;
            if (!hasElementCondition)
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    "element 需要 name、automationId、className 或 controlType。"));
            }

            elementArguments["maxResults"] = 1;
        }

        var timeoutMs = (int)(ReadInteger(arguments["timeoutMs"]) ?? 10000);
        var intervalMs = (int)(ReadInteger(arguments["intervalMs"]) ?? 250);
        var stopwatch = Stopwatch.StartNew();
        string? lastError = null;

        while (true)
        {
            JsonObject? matchedWindow = null;
            JsonObject? matchedElement = null;
            JsonObject? matchedProcess = null;

            if (windowCondition is not null)
            {
                var windowsResult = await ExecuteAgentAsync(
                        pipeName,
                        "desktop_list_windows",
                        new JsonObject { ["includeHidden"] = false },
                        cancellationToken)
                    .ConfigureAwait(false);
                if (windowsResult.Ok)
                {
                    var windowsNode = JsonNode.Parse(windowsResult.Result.GetRawText());
                    var windows = windowsNode is JsonObject windowsObject
                        ? windowsObject["windows"] as JsonArray
                        : windowsNode as JsonArray;
                    if (windows is not null)
                    {
                        foreach (var windowNode in windows)
                        {
                            if (windowNode is JsonObject window
                                && MatchesWindow(
                                    window,
                                    windowTitle,
                                    windowClass,
                                    windowProcessId))
                            {
                                matchedWindow = (JsonObject)window.DeepClone();
                                break;
                            }
                        }
                    }
                }
                else
                {
                    lastError = DescribeAgentError("desktop_list_windows", windowsResult);
                }
            }

            if (elementCondition is not null)
            {
                var findResult = await ExecuteAgentAsync(
                        pipeName,
                        "desktop_uia_find",
                        (JsonObject)elementArguments.DeepClone(),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (findResult.Ok)
                {
                    var findNode = JsonNode.Parse(findResult.Result.GetRawText());
                    if (findNode is JsonObject findObject
                        && findObject["elements"] is JsonArray elements
                        && elements.Count > 0
                        && elements[0] is JsonObject element)
                    {
                        matchedElement = (JsonObject)element.DeepClone();
                    }
                }
                else
                {
                    lastError = DescribeAgentError("desktop_uia_find", findResult);
                }
            }

            if (processId.HasValue)
            {
                var processesResult = await ExecuteAgentAsync(
                        pipeName,
                        "desktop_list_processes",
                        new JsonObject(),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (processesResult.Ok)
                {
                    var processesNode = JsonNode.Parse(processesResult.Result.GetRawText());
                    if (processesNode is JsonObject processesObject
                        && processesObject["processes"] is JsonArray processes)
                    {
                        foreach (var processNode in processes)
                        {
                            if (processNode is JsonObject process
                                && ReadInteger(process["processId"]) == processId)
                            {
                                matchedProcess = (JsonObject)process.DeepClone();
                                break;
                            }
                        }
                    }
                }
                else
                {
                    lastError = DescribeAgentError("desktop_list_processes", processesResult);
                }
            }

            var windowOk = windowCondition is null || matchedWindow is not null;
            var elementOk = elementCondition is null || matchedElement is not null;
            var processOk = !processId.HasValue || matchedProcess is not null;
            if (windowOk && elementOk && processOk)
            {
                var payload = new JsonObject
                {
                    ["elapsedMs"] = stopwatch.ElapsedMilliseconds
                };
                var matched = new JsonArray();
                if (matchedWindow is not null)
                {
                    payload["window"] = matchedWindow;
                    matched.Add("window");
                }

                if (matchedElement is not null)
                {
                    payload["element"] = matchedElement;
                    matched.Add("element");
                }

                if (matchedProcess is not null)
                {
                    payload["process"] = matchedProcess;
                    matched.Add("process");
                }

                payload["matched"] = matched;
                return Result(id, BuildJsonResult(payload));
            }

            if (stopwatch.ElapsedMilliseconds >= timeoutMs)
            {
                break;
            }

            var remaining = Math.Max(1, timeoutMs - (int)stopwatch.ElapsedMilliseconds);
            await Task.Delay(Math.Min(intervalMs, remaining), cancellationToken)
                .ConfigureAwait(false);
        }

        var message = $"在 {timeoutMs} 毫秒内没有满足等待条件。";
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            message += " 最近一次错误：" + lastError;
        }

        return Result(id, ToolError("wait_timeout", message));
    }

    private async Task<McpAgentResult> ExecuteAgentAsync(
        string pipeName,
        string operation,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(arguments.ToJsonString());
        return await _agentBridge.ExecuteAsync(
                pipeName,
                operation,
                document.RootElement.Clone(),
                cancellationToken)
            .ConfigureAwait(false);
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
                return ("desktop_keyboard_key", arguments, null);
            }

            case "hotkey":
            {
                if (step["keys"] is not JsonArray keys || keys.Count == 0)
                {
                    return (null, null, "hotkey 需要非空 keys 数组。");
                }

                return ("desktop_keyboard_hotkey", new JsonObject
                {
                    ["keys"] = keys.DeepClone()
                }, null);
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
                return ("desktop_mouse_drag", arguments, null);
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

                return ("desktop_focus_window", new JsonObject { ["windowId"] = windowId.Value }, null);
            }

            default:
                return (null, null, $"不支持的动作：{action}。");
        }
    }

    private static bool MatchesWindow(
        JsonObject window,
        string? titleContains,
        string? className,
        long? processId)
    {
        if (processId.HasValue
            && (!ReadInteger(window["processId"]).HasValue
                || ReadInteger(window["processId"]) != processId))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(titleContains)
            && (ReadString(window["title"]) is not { } title
                || title.IndexOf(titleContains, StringComparison.OrdinalIgnoreCase) < 0))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(className)
            && (ReadString(window["className"]) is not { } windowClass
                || windowClass.IndexOf(className, StringComparison.OrdinalIgnoreCase) < 0))
        {
            return false;
        }

        return true;
    }

    private static string DescribeAgentError(string operation, McpAgentResult result)
    {
        return $"{operation}: {result.ErrorCode ?? "agent_error"}: "
               + (result.ErrorMessage ?? "分身代理执行失败。");
    }

    private static void CopyIfPresent(JsonObject source, JsonObject destination, string key)
    {
        if (source[key] is { } value)
        {
            destination[key] = value.DeepClone();
        }
    }

    private static string? ReadNullableString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static double? ReadDouble(JsonNode? node)
    {
        if (node is not JsonValue jsonValue
            || jsonValue.GetValueKind() != JsonValueKind.Number)
        {
            return null;
        }

        return jsonValue.TryGetValue<double>(out var value) ? value : null;
    }

    private static bool HasAnyRegion(JsonObject arguments) =>
        arguments["left"] is not null
        || arguments["top"] is not null
        || arguments["width"] is not null
        || arguments["height"] is not null;

    private static bool TryGetWindowClientBounds(
        JsonObject windowsPayload,
        long windowId,
        out int left,
        out int top,
        out int width,
        out int height)
    {
        left = 0;
        top = 0;
        width = 0;
        height = 0;
        var windows = windowsPayload["windows"] as JsonArray;
        if (windows is null)
        {
            return false;
        }

        foreach (var node in windows)
        {
            if (node is not JsonObject window
                || ReadInteger(window["windowId"]) != windowId)
            {
                continue;
            }

            var bounds = window["clientBounds"] as JsonObject
                         ?? window["bounds"] as JsonObject;
            if (bounds is null)
            {
                return false;
            }

            left = (int)(ReadInteger(bounds["left"]) ?? 0);
            top = (int)(ReadInteger(bounds["top"]) ?? 0);
            width = (int)(ReadInteger(bounds["width"]) ?? 0);
            height = (int)(ReadInteger(bounds["height"]) ?? 0);
            return width > 0 && height > 0;
        }

        return false;
    }

    private static bool TryGetScreenBounds(
        JsonNode? infoNode,
        out int left,
        out int top,
        out int width,
        out int height)
    {
        left = 0;
        top = 0;
        width = 0;
        height = 0;
        if (infoNode is not JsonObject info
            || info["virtualScreen"] is not JsonObject screen)
        {
            return false;
        }

        left = (int)(ReadInteger(screen["left"]) ?? 0);
        top = (int)(ReadInteger(screen["top"]) ?? 0);
        width = (int)(ReadInteger(screen["width"]) ?? 0);
        height = (int)(ReadInteger(screen["height"]) ?? 0);
        return width > 0 && height > 0;
    }

    private static JsonObject BuildCompositeResult(
        JsonObject payload,
        string? imageData,
        string? imageMimeType,
        int imageWidth,
        int imageHeight,
        bool isError = false,
        string? errorText = null)
    {
        var content = new JsonArray();
        if (!string.IsNullOrWhiteSpace(imageData))
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = imageData,
                ["mimeType"] = string.IsNullOrWhiteSpace(imageMimeType)
                    ? "image/png"
                    : imageMimeType
            });
        }

        content.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = payload.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true
            }) + (string.IsNullOrWhiteSpace(errorText) ? string.Empty : Environment.NewLine + errorText)
        });

        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = isError
        };
    }

    private async Task<JsonObject> ExecuteHostToolAsync(
        JsonNode? id,
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var hostResult = await _hostController!
            .ExecuteAsync(toolName, arguments, cancellationToken)
            .ConfigureAwait(false);
        if (!hostResult.Ok)
        {
            return Result(id, ToolError(
                hostResult.ErrorCode ?? "session_error",
                hostResult.ErrorMessage ?? "会话操作失败。"));
        }

        return Result(
            id,
            toolName == "desktop_screenshot"
                ? BuildScreenshotResult(hostResult.Payload)
                : BuildJsonResult(hostResult.Payload));
    }

    private static string? ValidateArguments(JsonObject schema, JsonObject arguments)
    {
        var allowsAdditional = !(schema["additionalProperties"] is JsonValue additional
            && additional.TryGetValue<bool>(out var allowed)
            && !allowed);
        var properties = schema["properties"] as JsonObject;
        if (properties is null)
        {
            return arguments.Count == 0 || allowsAdditional ? null : "工具不接受参数。";
        }

        if (schema["required"] is JsonArray required)
        {
            foreach (var requiredNode in required)
            {
                var name = ReadString(requiredNode);
                if (String.IsNullOrEmpty(name) || !arguments.ContainsKey(name))
                {
                    return $"缺少必填参数：{name}。";
                }
            }
        }

        foreach (var key in arguments.Select(pair => pair.Key).ToList())
        {
            if (!properties.TryGetPropertyValue(key, out var propertyNode))
            {
                if (allowsAdditional)
                {
                    continue;
                }

                return $"未知参数：{key}。";
            }

            if (propertyNode is not JsonObject propertySchema)
            {
                return $"参数 {key} 的 schema 无效。";
            }

            var argumentValue = arguments[key];
            var error = ValidateValue(argumentValue, propertySchema, key);
            if (error is not null)
            {
                return error;
            }

            // 数值合法的 12.0 在这里规范化成 12，代理只处理真正的整数。
            if (ReadString(propertySchema["type"]) == "integer"
                && ReadInteger(argumentValue) is { } integer)
            {
                arguments[key] = JsonValue.Create(integer);
            }
        }

        return null;
    }

    private static string? ValidateValue(JsonNode? value, JsonObject schema, string path)
    {
        var expectedType = ReadString(schema["type"]);
        if (String.IsNullOrEmpty(expectedType))
        {
            return null;
        }

        if (value is null || !MatchesType(value, expectedType))
        {
            return $"参数 {path} 必须是 {expectedType}。";
        }

        if (schema["enum"] is JsonArray allowedValues
            && !allowedValues.Any(item => JsonNode.DeepEquals(item, value)))
        {
            return $"参数 {path} 的值不在允许范围内。";
        }

        if (expectedType is "integer" or "number")
        {
            var numericValue = ReadInteger(value);
            if (ReadInteger(schema["minimum"]) is { } minimum
                && numericValue is { } belowCandidate
                && belowCandidate < minimum)
            {
                return $"参数 {path} 不能小于 {minimum}。";
            }

            if (ReadInteger(schema["maximum"]) is { } maximum
                && numericValue is { } aboveCandidate
                && aboveCandidate > maximum)
            {
                return $"参数 {path} 不能大于 {maximum}。";
            }
        }

        if (expectedType == "string"
            && value is JsonValue stringValue
            && stringValue.TryGetValue<string>(out var text))
        {
            // JSON Schema 的长度单位是 Unicode 字符（code point），不是
            // UTF-16 code unit；补充平面字符不能被算成两个。
            var length = text.EnumerateRunes().Count();
            if (ReadInteger(schema["minLength"]) is { } minimumLength
                && length < minimumLength)
            {
                return $"参数 {path} 的长度不能小于 {minimumLength}。";
            }

            if (ReadInteger(schema["maxLength"]) is { } maximumLength
                && length > maximumLength)
            {
                return $"参数 {path} 的长度不能超过 {maximumLength}。";
            }
        }

        if (value is JsonArray array)
        {
            if (ReadInteger(schema["minItems"]) is { } minimumItems
                && array.Count < minimumItems)
            {
                return $"参数 {path} 至少需要 {minimumItems} 项。";
            }

            if (ReadInteger(schema["maxItems"]) is { } maximumItems
                && array.Count > maximumItems)
            {
                return $"参数 {path} 最多只能包含 {maximumItems} 项。";
            }

            if (schema["items"] is JsonObject itemSchema)
            {
                for (var index = 0; index < array.Count; index++)
                {
                    var error = ValidateValue(array[index], itemSchema, $"{path}[{index}]");
                    if (error is not null)
                    {
                        return error;
                    }
                }
            }
        }

        return null;
    }

    private static bool MatchesType(JsonNode value, string expectedType)
    {
        return expectedType switch
        {
            "object" => value is JsonObject,
            "array" => value is JsonArray,
            "string" => value is JsonValue && value.GetValueKind() == JsonValueKind.String,
            "boolean" => value is JsonValue && value.GetValueKind() == JsonValueKind.True
                || value is JsonValue && value.GetValueKind() == JsonValueKind.False,
            "integer" => IsInteger(value),
            "number" => value.GetValueKind() == JsonValueKind.Number,
            _ => false
        };
    }

    private static bool IsInteger(JsonNode value) => ReadInteger(value) is not null;

    private static long? ReadInteger(JsonNode? node)
    {
        if (node is not JsonValue jsonValue
            || jsonValue.GetValueKind() != JsonValueKind.Number)
        {
            return null;
        }

        if (jsonValue.TryGetValue<long>(out var direct))
        {
            return direct;
        }

        // 按原始 JSON 数字文本精确判断整数性：转成 double/decimal 都可能
        // 把超出精度的尾数舍入掉。这里只做字符串级别的有效数字/指数判断。
        var raw = jsonValue.TryGetValue<JsonElement>(out var element)
                  && element.ValueKind == JsonValueKind.Number
            ? element.GetRawText()
            : jsonValue.ToJsonString();
        return TryParseJsonInteger(raw, out var parsed) ? parsed : null;
    }

    private static bool TryParseJsonInteger(string raw, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(raw) || raw.Length > 128)
        {
            return false;
        }

        var text = raw;
        var negative = false;
        if (text[0] == '-')
        {
            negative = true;
            text = text[1..];
        }

        if (text.Length == 0)
        {
            return false;
        }

        var exponent = 0;
        var exponentIndex = text.IndexOfAny(['e', 'E']);
        if (exponentIndex >= 0)
        {
            if (!int.TryParse(
                    text[(exponentIndex + 1)..],
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out exponent)
                || exponent is < -1000 or > 1000)
            {
                return false;
            }

            text = text[..exponentIndex];
        }

        var dotIndex = text.IndexOf('.');
        string integerPart;
        string fractionPart;
        if (dotIndex >= 0)
        {
            integerPart = text[..dotIndex];
            fractionPart = text[(dotIndex + 1)..];
        }
        else
        {
            integerPart = text;
            fractionPart = string.Empty;
        }

        if (integerPart.Length == 0 && fractionPart.Length == 0)
        {
            return false;
        }

        foreach (var character in integerPart)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        foreach (var character in fractionPart)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        var digits = (integerPart + fractionPart).TrimStart('0');
        if (digits.Length == 0)
        {
            // 所有有效数字都是 0；无论指数多大，值都是 0。
            return true;
        }

        var scale = exponent - fractionPart.Length;
        if (scale >= 0)
        {
            // long 最多 19 位十进制数字；再补零必然越界。
            if (scale > 19 || digits.Length + scale > 19)
            {
                return false;
            }

            digits += new string('0', scale);
        }
        else
        {
            var remove = -scale;
            if (remove >= digits.Length)
            {
                return false;
            }

            for (var index = digits.Length - remove; index < digits.Length; index++)
            {
                if (digits[index] != '0')
                {
                    return false;
                }
            }

            digits = digits[..(digits.Length - remove)];
        }

        if (digits.Length > 19)
        {
            return false;
        }

        return long.TryParse(
            (negative ? "-" : string.Empty) + digits,
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out value);
    }

    private static JsonObject BuildScreenshotResult(JsonObject result)
    {
        using var document = JsonDocument.Parse(result.ToJsonString());
        return BuildScreenshotResult(document.RootElement.Clone());
    }

    /// <summary>
    /// 判断代理截图是否几乎全黑。auto 模式据此回退到 RDP 画面；
    /// 只采样 16×16 个点，避免对大图逐像素解码。
    /// </summary>
    private static bool IsLikelyBlankScreenshot(JsonElement result)
    {
        if (!result.TryGetProperty("data", out var dataElement)
            || dataElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(dataElement.GetString() ?? string.Empty);
            using var stream = new MemoryStream(bytes);
            using var bitmap = new System.Drawing.Bitmap(stream);
            var stepX = Math.Max(1, bitmap.Width / 16);
            var stepY = Math.Max(1, bitmap.Height / 16);
            for (var y = 0; y < bitmap.Height; y += stepY)
            {
                for (var x = 0; x < bitmap.Width; x += stepX)
                {
                    var color = bitmap.GetPixel(x, y);
                    if (color.R > 8 || color.G > 8 || color.B > 8)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or IOException
                                              or FormatException)
        {
            return false;
        }
    }

    private static JsonObject BuildScreenshotResult(JsonElement result)
    {
        var data = result.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.String
            ? dataElement.GetString()
            : null;
        var mimeType = result.TryGetProperty("mimeType", out var mimeElement) && mimeElement.ValueKind == JsonValueKind.String
            ? mimeElement.GetString()
            : "image/png";
        var width = result.TryGetProperty("width", out var widthElement) && widthElement.TryGetInt32(out var parsedWidth)
            ? parsedWidth
            : 0;
        var height = result.TryGetProperty("height", out var heightElement) && heightElement.TryGetInt32(out var parsedHeight)
            ? parsedHeight
            : 0;
        var warning = result.TryGetProperty("warning", out var warningElement)
                      && warningElement.ValueKind == JsonValueKind.String
            ? warningElement.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(data))
        {
            return ToolError("invalid_screenshot", "截图结果缺少 PNG 数据。");
        }

        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = data,
                    ["mimeType"] = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType
                },
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"Child desktop screenshot captured ({width} x {height})."
                               + (string.IsNullOrWhiteSpace(warning) ? string.Empty : " " + warning)
                }
            },
            ["isError"] = false
        };
    }

    private static JsonObject BuildJsonResult(JsonObject result) =>
        BuildJsonResultText(result.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true
        }));

    private static JsonObject BuildJsonResult(JsonElement result) =>
        BuildJsonResultText(JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            WriteIndented = true
        }));

    private static JsonObject BuildJsonResultText(string text)
    {
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["isError"] = false
        };
    }

    private static JsonObject ToolError(string code, string message)
    {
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
            ["isError"] = true
        };
    }

    private static string? ReadString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static bool ReadBoolean(JsonNode? node) =>
        node is JsonValue value
        && value.TryGetValue<bool>(out var result)
        && result;

    private static JsonObject Result(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    internal static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };
}

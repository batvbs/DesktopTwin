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

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true
    };

    internal const int RequiredAgentApiVersion = 2;

    private readonly object _snapshotLock = new();
    private readonly Dictionary<string, SnapshotState> _snapshots = new(StringComparer.Ordinal);
    private readonly Queue<string> _snapshotOrder = new();
    private const int MaxSnapshots = 16;
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(5);

    private readonly object _metricsLock = new();
    private readonly Queue<JsonObject> _recentCalls = new();
    private JsonObject? _lastScreenshot;
    private JsonObject? _lastUia;

    private sealed class SnapshotState
    {
        public SnapshotState(long? windowId, JsonObject? uia)
        {
            WindowId = windowId;
            Uia = uia;
            CreatedAt = DateTimeOffset.UtcNow;
        }

        public long? WindowId { get; }

        public JsonObject? Uia { get; }

        public DateTimeOffset CreatedAt { get; }
    }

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
            "tools/call" => await InvokeToolAsync(id, parameters, cancellationToken).ConfigureAwait(false),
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

    private async Task<JsonObject> InvokeToolAsync(
        JsonNode? id,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        var toolName = ReadString(parameters["name"]) ?? "unknown";
        var started = Stopwatch.GetTimestamp();
        var response = await CallToolAsync(id, parameters, cancellationToken)
            .ConfigureAwait(false);
        RecordToolCall(
            toolName,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            response);

        if (!string.Equals(toolName, "desktop_launch_process", StringComparison.Ordinal)
            || parameters["arguments"] is not JsonObject launchArguments
            || launchArguments["waitForWindow"] is not JsonObject windowCondition
            || IsToolError(response))
        {
            return response;
        }

        var timeoutMs = (int)(ReadInteger(launchArguments["waitTimeoutMs"]) ?? 10000);
        if (timeoutMs is < 100 or > 120000)
        {
            timeoutMs = 10000;
        }

        var wait = await WaitForLaunchedWindowAsync(
                windowCondition,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);
        var payload = TryReadToolPayload(response);
        if (payload is null)
        {
            return response;
        }

        if (wait.Window is not null)
        {
            payload["window"] = wait.Window.DeepClone();
            payload["waitElapsedMs"] = wait.ElapsedMs;
            return RebuildToolResponse(response, payload, isError: false, errorText: null);
        }

        payload["waitTimedOut"] = true;
        if (wait.Error is not null)
        {
            payload["waitError"] = wait.Error;
        }

        return RebuildToolResponse(
            response,
            payload,
            isError: true,
            errorText: "window_not_found: 程序已启动，但等待窗口超时。"
                       + (wait.Error is null ? string.Empty : " " + wait.Error));
    }

    private async Task<(JsonObject? Window, long ElapsedMs, string? Error)>
        WaitForLaunchedWindowAsync(
            JsonObject condition,
            int timeoutMs,
            CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return (null, 0, "agent_unavailable: 分身控制通道尚未启动。");
        }

        var titleContains = ReadString(condition["titleContains"]);
        var className = ReadString(condition["className"]);
        var processId = ReadInteger(condition["processId"]);
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            var windowsResult = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_list_windows",
                    new JsonObject { ["includeHidden"] = false },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!windowsResult.Ok)
            {
                return (null, stopwatch.ElapsedMilliseconds,
                    DescribeAgentError("desktop_list_windows", windowsResult));
            }

            var windowsNode = JsonNode.Parse(windowsResult.Result.GetRawText());
            if (windowsNode is JsonObject windowsObject
                && windowsObject["windows"] is JsonArray windows)
            {
                foreach (var windowNode in windows)
                {
                    if (windowNode is JsonObject window
                        && MatchesWindow(window, titleContains, className, processId))
                    {
                        return ((JsonObject)window.DeepClone(),
                            stopwatch.ElapsedMilliseconds,
                            null);
                    }
                }
            }

            if (stopwatch.ElapsedMilliseconds >= timeoutMs)
            {
                return (null, stopwatch.ElapsedMilliseconds, null);
            }

            var remaining = Math.Max(
                1,
                timeoutMs - (int)stopwatch.ElapsedMilliseconds);
            await Task.Delay(Math.Min(250, remaining), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static bool IsToolError(JsonObject response) =>
        response["result"] is JsonObject result
        && result["isError"] is JsonValue value
        && value.TryGetValue<bool>(out var isError)
        && isError;

    private static JsonObject? TryReadToolPayload(JsonObject response)
    {
        if (response["result"] is not JsonObject result
            || result["content"] is not JsonArray content)
        {
            return null;
        }

        foreach (var item in content)
        {
            if (item is not JsonObject contentItem
                || !string.Equals(ReadString(contentItem["type"]), "text", StringComparison.Ordinal)
                || ReadNullableString(contentItem["text"]) is not { } text)
            {
                continue;
            }

            try
            {
                return JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }

    private static JsonObject RebuildToolResponse(
        JsonObject response,
        JsonObject payload,
        bool isError,
        string? errorText)
    {
        if (response["result"] is not JsonObject result)
        {
            return response;
        }

        if (result["content"] is JsonArray content)
        {
            foreach (var item in content)
            {
                if (item is JsonObject contentItem
                    && string.Equals(
                        ReadString(contentItem["type"]),
                        "text",
                        StringComparison.Ordinal))
                {
                    contentItem["text"] = payload.ToJsonString(IndentedJson)
                                          + (string.IsNullOrWhiteSpace(errorText)
                                              ? string.Empty
                                              : Environment.NewLine + errorText);
                    break;
                }
            }
        }

        result["isError"] = isError;
        result["structuredContent"] = payload.DeepClone();
        return response;
    }

    private void RecordToolCall(string toolName, long elapsedMs, JsonObject response)
    {
        var entry = new JsonObject
        {
            ["tool"] = toolName,
            ["elapsedMs"] = elapsedMs,
            ["ok"] = !IsToolError(response)
        };
        lock (_metricsLock)
        {
            _recentCalls.Enqueue(entry);
            while (_recentCalls.Count > 20)
            {
                _recentCalls.Dequeue();
            }
        }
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

        if (string.Equals(toolName, "desktop_screenshot", StringComparison.Ordinal)
            && ReadInteger(arguments["windowId"]) is > 0
            && !HasAnyRegion(arguments))
        {
            var windowError = await ApplyScreenshotWindowRegionAsync(
                    arguments,
                    cancellationToken)
                .ConfigureAwait(false);
            if (windowError is not null)
            {
                return Result(id, windowError);
            }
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
        var includeFocus = arguments["includeFocus"] is null
                           || ReadBoolean(arguments["includeFocus"]);
        var diffFromSnapshotId = ReadString(arguments["diffFromSnapshotId"]);
        var diffOnly = arguments["diffOnly"] is null
                       || ReadBoolean(arguments["diffOnly"]);
        var warnings = new JsonArray();

        JsonNode? infoNode;
        JsonObject? focusedElement = null;
        var stateResult = await ExecuteAgentAsync(
                pipeName,
                includeFocus ? "desktop_get_focus_state" : "desktop_get_info",
                new JsonObject(),
                cancellationToken)
            .ConfigureAwait(false);
        if (stateResult.Ok)
        {
            var stateNode = JsonNode.Parse(stateResult.Result.GetRawText());
            if (includeFocus && stateNode is JsonObject stateObject)
            {
                infoNode = stateObject["info"]?.DeepClone();
                if (stateObject["focus"] is JsonObject focusObject
                    && focusObject["found"] is JsonValue foundValue
                    && foundValue.TryGetValue<bool>(out var found)
                    && found
                    && focusObject["element"] is JsonObject element)
                {
                    focusedElement = (JsonObject)element.DeepClone();
                }
            }
            else
            {
                infoNode = stateNode;
            }
        }
        else if (includeFocus)
        {
            warnings.Add(DescribeAgentError("desktop_get_focus_state", stateResult));
            var fallback = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_get_info",
                    new JsonObject(),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!fallback.Ok)
            {
                return Result(id, ToolError(
                    fallback.ErrorCode ?? "agent_error",
                    fallback.ErrorMessage ?? "读取分身桌面信息失败。"));
            }

            infoNode = JsonNode.Parse(fallback.Result.GetRawText());
        }
        else
        {
            return Result(id, ToolError(
                stateResult.ErrorCode ?? "agent_error",
                stateResult.ErrorMessage ?? "读取分身桌面信息失败。"));
        }

        if (infoNode is null)
        {
            warnings.Add(
                "desktop_get_focus_state 返回缺少 info，已回退到 desktop_get_info。");
            var fallbackInfo = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_get_info",
                    new JsonObject(),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!fallbackInfo.Ok)
            {
                return Result(id, ToolError(
                    fallbackInfo.ErrorCode ?? "agent_error",
                    fallbackInfo.ErrorMessage ?? "读取分身桌面信息失败。"));
            }

            infoNode = JsonNode.Parse(fallbackInfo.Result.GetRawText());
            if (infoNode is null)
            {
                return Result(id, ToolError(
                    "invalid_agent_response",
                    "分身代理返回的桌面信息不是 JSON 对象。"));
            }
        }

        var snapshotId = Guid.NewGuid().ToString("N")[..12];
        var payload = new JsonObject
        {
            ["snapshotId"] = snapshotId,
            ["snapshotTtlMs"] = (long)SnapshotLifetime.TotalMilliseconds,
            ["session"] = infoNode
        };
        long? foregroundWindowId = null;
        if (infoNode is JsonObject sessionObject
            && ReadInteger(sessionObject["foregroundWindowId"]) is { } foregroundId)
        {
            foregroundWindowId = foregroundId;
            payload["foregroundWindowId"] = foregroundId;
        }

        if (includeFocus)
        {
            payload["focusedElement"] = focusedElement;
        }

        var targetWindowId = ReadInteger(arguments["windowId"]);
        var explicitWindowId = targetWindowId;
        if (!targetWindowId.HasValue && foregroundWindowId is > 0)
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

        JsonObject? currentUia = null;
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

            var uiaStarted = Stopwatch.GetTimestamp();
            var uia = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_uia_tree",
                    uiaArguments,
                    cancellationToken)
                .ConfigureAwait(false);
            var uiaElapsedMs =
                (long)Stopwatch.GetElapsedTime(uiaStarted).TotalMilliseconds;
            if (uia.Ok)
            {
                currentUia = JsonNode.Parse(uia.Result.GetRawText()) as JsonObject;
                if (currentUia is not null)
                {
                    payload["uia"] = currentUia.DeepClone();
                    RecordUia(currentUia, uiaElapsedMs);
                }
            }
            else
            {
                warnings.Add(DescribeAgentError("desktop_uia_tree", uia));
            }
        }

        if (currentUia is not null && !string.IsNullOrWhiteSpace(diffFromSnapshotId))
        {
            if (TryGetSnapshot(diffFromSnapshotId!, out var baseSnapshot)
                && baseSnapshot is not null
                && baseSnapshot.Uia is not null)
            {
                payload["uiaDiff"] = BuildUiaDiff(baseSnapshot.Uia, currentUia);
                if (diffOnly)
                {
                    payload["uia"] = new JsonObject
                    {
                        ["count"] = currentUia["count"]?.DeepClone() ?? 0,
                        ["truncated"] = currentUia["truncated"]?.DeepClone() ?? false,
                        ["diff"] = true,
                        ["baseSnapshotId"] = diffFromSnapshotId
                    };
                }
            }
            else
            {
                warnings.Add(
                    "snapshot_expired: diffFromSnapshotId 不在缓存中或已过期，已返回完整 UIA。");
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
            CopyIfPresent(arguments, screenshotArguments, "maxBytes");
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

            var screenshotStarted = Stopwatch.GetTimestamp();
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
                                 "scaleX", "scaleY", "downscaled", "cursor", "warning",
                                 "bytes", "maxBytes", "budgetMet", "budgetScaled"
                             })
                    {
                        if (screenshotObject[key] is { } value)
                        {
                            metadata[key] = value.DeepClone();
                        }
                    }

                    payload["screenshot"] = metadata;
                    RecordScreenshot(
                        metadata,
                        screenshotData,
                        (long)Stopwatch.GetElapsedTime(screenshotStarted).TotalMilliseconds);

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
                    if (infoNode is JsonObject screenInfo
                        && screenInfo["virtualScreen"] is JsonObject virtualScreen)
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

        RememberSnapshot(snapshotId, explicitWindowId, currentUia);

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

    private async Task<JsonObject?> ApplyScreenshotWindowRegionAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return ToolError("agent_unavailable", "分身控制通道尚未启动。");
        }

        var windowId = ReadInteger(arguments["windowId"]);
        if (windowId is not > 0)
        {
            return null;
        }

        var windowsResult = await ExecuteAgentAsync(
                pipeName,
                "desktop_list_windows",
                new JsonObject
                {
                    ["includeHidden"] = false,
                    ["includeUntitled"] = false
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!windowsResult.Ok)
        {
            return ToolError(
                windowsResult.ErrorCode ?? "agent_error",
                windowsResult.ErrorMessage ?? "读取分身窗口列表失败。");
        }

        var windowsPayload = JsonNode.Parse(windowsResult.Result.GetRawText()) as JsonObject;
        if (windowsPayload is null
            || !TryGetWindowClientBounds(
                windowsPayload,
                windowId.Value,
                out var left,
                out var top,
                out var width,
                out var height))
        {
            return ToolError("invalid_window", $"找不到窗口 {windowId.Value} 的客户区。");
        }

        var infoResult = await ExecuteAgentAsync(
                pipeName,
                "desktop_get_info",
                new JsonObject(),
                cancellationToken)
            .ConfigureAwait(false);
        var infoNode = infoResult.Ok
            ? JsonNode.Parse(infoResult.Result.GetRawText())
            : null;
        if (TryGetScreenBounds(infoNode, out var screenLeft, out var screenTop,
                out var screenWidth, out var screenHeight))
        {
            var right = Math.Min(left + width, screenLeft + screenWidth);
            var bottom = Math.Min(top + height, screenTop + screenHeight);
            left = Math.Max(left, screenLeft);
            top = Math.Max(top, screenTop);
            width = right - left;
            height = bottom - top;
        }

        if (width <= 0 || height <= 0)
        {
            return ToolError(
                "window_offscreen",
                "窗口客户区完全位于分身虚拟屏幕之外。"
                + "可先调用 desktop_focus_window(ensureVisible=true) 把它移回可见区域。");
        }

        arguments["left"] = left;
        arguments["top"] = top;
        arguments["width"] = width;
        arguments["height"] = height;
        return null;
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

        var focusFirst = arguments["focusFirst"] is null
                         || ReadBoolean(arguments["focusFirst"]);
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

            var keyboardStep = IsKeyboardStep(action, step);
            ActFocusState? beforeFocus = null;
            string? verifyWarning = null;
            string? beforeText = null;

            if (keyboardStep && targetWindowId is > 0)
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
                     && string.Equals(action, "click", StringComparison.Ordinal))
            {
                var read = await TryReadActFocusAsync(pipeName, cancellationToken)
                    .ConfigureAwait(false);
                beforeFocus = read.State;
                verifyWarning = read.Warning;
            }

            if (verifyMode != "none"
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

                    if (string.Equals(action, "set_value", StringComparison.Ordinal)
                        || (string.Equals(action, "type", StringComparison.Ordinal)
                            && step["elementId"] is not null))
                    {
                        entry["effect"] = await VerifySetValueAsync(
                                pipeName,
                                step,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (string.Equals(action, "click", StringComparison.Ordinal))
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
                                string.Equals(action, "type", StringComparison.Ordinal),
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
        if (payload["agent"] is JsonObject agent
            && agent["apiVersion"] is { } apiVersion)
        {
            payload["agentApiVersion"] = apiVersion.DeepClone();
        }

        var metrics = new JsonObject();
        var recentCalls = new JsonArray();
        lock (_metricsLock)
        {
            if (_lastScreenshot is not null)
            {
                metrics["lastScreenshot"] = _lastScreenshot.DeepClone();
            }

            if (_lastUia is not null)
            {
                metrics["lastUia"] = _lastUia.DeepClone();
            }

            foreach (var call in _recentCalls)
            {
                recentCalls.Add(call.DeepClone());
            }
        }

        metrics["recentCalls"] = recentCalls;
        payload["metrics"] = metrics;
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
                    var agentInfo = JsonNode.Parse(info.Result.GetRawText()) as JsonObject;
                    payload["agent"] = agentInfo;
                    payload["requiredAgentApiVersion"] = RequiredAgentApiVersion;
                    var apiVersion = agentInfo is null
                        ? null
                        : ReadInteger(agentInfo["apiVersion"]);
                    var compatible = apiVersion is { } version
                                     && version >= RequiredAgentApiVersion;
                    payload["agentCompatible"] = compatible;
                    if (!compatible)
                    {
                        warnings.Add(
                            $"agent_version_mismatch: 代理 API {apiVersion?.ToString() ?? "unknown"}，"
                            + $"需要 {RequiredAgentApiVersion}；请重启分身代理或重新连接会话。");
                    }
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
        var processCondition = arguments["process"] as JsonObject;
        var processId = ReadInteger(arguments["processId"]);
        var processAbsent = false;
        if (processCondition is not null)
        {
            processId = ReadInteger(processCondition["processId"]);
            processAbsent = processCondition["absent"] is not null
                            && ReadBoolean(processCondition["absent"]);
            if (!processId.HasValue)
            {
                return Result(id, ToolError(
                    "invalid_arguments",
                    "process 需要 processId。"));
            }
        }

        if (windowCondition is null && elementCondition is null && !processId.HasValue)
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "window、element、process 或 processId 至少提供一个。"));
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

        var valueContains = elementCondition is null
            ? null
            : ReadString(elementCondition["valueContains"]);
        var valueEquals = elementCondition is null
            ? null
            : ReadString(elementCondition["valueEquals"]);

        var timeoutMs = (int)(ReadInteger(arguments["timeoutMs"]) ?? 10000);
        var intervalMs = (int)(ReadInteger(arguments["intervalMs"]) ?? 250);
        var stopwatch = Stopwatch.StartNew();
        string? lastError = null;

        while (true)
        {
            JsonObject? matchedWindow = null;
            JsonObject? matchedElement = null;
            JsonObject? matchedProcess = null;
            var processMatched = true;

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

                    if (matchedElement is not null
                        && (valueContains is not null || valueEquals is not null))
                    {
                        var elementId = ReadInteger(matchedElement["elementId"]);
                        var text = elementId is > 0
                            ? await TryReadElementTextAsync(
                                    pipeName,
                                    elementId.Value,
                                    10000,
                                    cancellationToken)
                                .ConfigureAwait(false)
                            : null;
                        var valueOk = text is not null
                                      && (valueEquals is null
                                          || string.Equals(
                                              text,
                                              valueEquals,
                                              StringComparison.Ordinal))
                                      && (valueContains is null
                                          || text.IndexOf(
                                              valueContains,
                                              StringComparison.Ordinal) >= 0);
                        if (!valueOk)
                        {
                            matchedElement = null;
                        }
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

                processMatched = processAbsent
                    ? matchedProcess is null
                    : matchedProcess is not null;
            }

            var windowOk = windowCondition is null || matchedWindow is not null;
            var elementOk = elementCondition is null || matchedElement is not null;
            var processOk = !processId.HasValue || processMatched;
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

                if (processId.HasValue)
                {
                    if (processAbsent)
                    {
                        payload["processId"] = processId.Value;
                        payload["processAbsent"] = true;
                        matched.Add("process_absent");
                    }
                    else if (matchedProcess is not null)
                    {
                        payload["process"] = matchedProcess;
                        matched.Add("process");
                    }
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

    private sealed class ActFocusState
    {
        public long ForegroundWindowId { get; init; }

        public long? ElementId { get; init; }

        public string? Name { get; init; }

        public string? Value { get; init; }
    }

    private sealed class ActFocusRead
    {
        public ActFocusState? State { get; init; }

        public string? Warning { get; init; }
    }

    private sealed class FocusGuardResult
    {
        public ActFocusState? State { get; init; }

        public string? Error { get; init; }

        public string? Warning { get; init; }
    }

    private static bool IsKeyboardStep(string action, JsonObject step) =>
        action is "key" or "hotkey"
        || (string.Equals(action, "type", StringComparison.Ordinal)
            && step["elementId"] is null);

    private async Task<ActFocusRead> TryReadActFocusAsync(
        string pipeName,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_get_focus_state",
                new JsonObject(),
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return new ActFocusRead
            {
                Warning = DescribeAgentError("desktop_get_focus_state", result)
            };
        }

        var node = JsonNode.Parse(result.Result.GetRawText()) as JsonObject;
        var info = node?["info"] as JsonObject;
        var focus = node?["focus"] as JsonObject;
        JsonObject? element = null;
        if (focus?["found"] is JsonValue foundValue
            && foundValue.TryGetValue<bool>(out var found)
            && found
            && focus["element"] is JsonObject focusedElement)
        {
            element = focusedElement;
        }

        return new ActFocusRead
        {
            State = new ActFocusState
            {
                ForegroundWindowId = info is null
                    ? 0
                    : ReadInteger(info["foregroundWindowId"]) ?? 0,
                ElementId = element is null
                    ? null
                    : ReadInteger(element["elementId"]),
                Name = element is null
                    ? null
                    : ReadNullableString(element["name"]),
                Value = element is null
                    ? null
                    : ReadNullableString(element["value"])
            }
        };
    }

    private async Task<FocusGuardResult> EnsureKeyboardTargetAsync(
        string pipeName,
        long windowId,
        bool ensureForeground,
        CancellationToken cancellationToken)
    {
        var read = await TryReadActFocusAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (read.State is null)
        {
            // 读不到焦点时至少再激活一次目标窗口，避免把输入送到旧前台窗口。
            await ExecuteAgentAsync(
                    pipeName,
                    "desktop_focus_window",
                    new JsonObject { ["windowId"] = windowId },
                    cancellationToken)
                .ConfigureAwait(false);
            return new FocusGuardResult
            {
                Warning = read.Warning ?? "无法读取焦点状态，已重新激活目标窗口。"
            };
        }

        if (read.State.ForegroundWindowId == windowId)
        {
            return new FocusGuardResult { State = read.State };
        }

        if (!ensureForeground)
        {
            return new FocusGuardResult
            {
                State = read.State,
                Error = $"focus_lost: 目标窗口 {windowId} 不是前台窗口，且 ensureForeground=false。"
            };
        }

        var focus = await ExecuteAgentAsync(
                pipeName,
                "desktop_focus_window",
                new JsonObject { ["windowId"] = windowId },
                cancellationToken)
            .ConfigureAwait(false);
        if (!focus.Ok)
        {
            return new FocusGuardResult
            {
                State = read.State,
                Error = DescribeAgentError("desktop_focus_window", focus)
            };
        }

        var verify = await TryReadActFocusAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (verify.State is null || verify.State.ForegroundWindowId != windowId)
        {
            return new FocusGuardResult
            {
                State = verify.State ?? read.State,
                Error = $"focus_lost: 已尝试激活窗口 {windowId}，但它仍不是前台窗口。"
            };
        }

        return new FocusGuardResult { State = verify.State };
    }

    private async Task<string> VerifyClickEffectAsync(
        string pipeName,
        ActFocusState? before,
        CancellationToken cancellationToken)
    {
        if (before is null)
        {
            return "dispatched";
        }

        var after = await TryReadActFocusAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (after.State is null)
        {
            return "unverified";
        }

        if (after.State.ForegroundWindowId != before.ForegroundWindowId
            || after.State.ElementId != before.ElementId)
        {
            return "verified";
        }

        return "dispatched";
    }

    private async Task<string> VerifyTypingEffectAsync(
        string pipeName,
        ActFocusState? before,
        string? beforeText,
        bool textInput,
        CancellationToken cancellationToken)
    {
        if (before is null)
        {
            return "dispatched";
        }

        if (beforeText is not null && before.ElementId is { } elementId)
        {
            var afterText = await TryReadElementTextAsync(
                    pipeName,
                    elementId,
                    10000,
                    cancellationToken)
                .ConfigureAwait(false);
            if (afterText is null)
            {
                return "unverified";
            }

            return string.Equals(beforeText, afterText, StringComparison.Ordinal)
                ? "unverified"
                : "verified";
        }

        var after = await TryReadActFocusAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (after.State is null)
        {
            return "unverified";
        }

        if (before.Value is not null && after.State.Value is not null)
        {
            return string.Equals(before.Value, after.State.Value, StringComparison.Ordinal)
                ? "unverified"
                : "verified";
        }

        var focusChanged = after.State.ForegroundWindowId != before.ForegroundWindowId
                           || after.State.ElementId != before.ElementId
                           || !string.Equals(
                               before.Name,
                               after.State.Name,
                               StringComparison.Ordinal);
        if (focusChanged)
        {
            return textInput ? "unverified" : "verified";
        }

        return "dispatched";
    }

    private async Task SettleAsync(
        string pipeName,
        int settleMs,
        CancellationToken cancellationToken)
    {
        if (settleMs <= 0)
        {
            return;
        }

        var deadline = Environment.TickCount64 + settleMs;
        string? lastSignature = null;
        var stableSamples = 0;
        while (Environment.TickCount64 < deadline)
        {
            var read = await TryReadActFocusAsync(pipeName, cancellationToken)
                .ConfigureAwait(false);
            var signature = read.State is null
                ? "none"
                : $"{read.State.ForegroundWindowId}|{read.State.ElementId}|{read.State.Name}|{read.State.Value}";
            if (string.Equals(signature, lastSignature, StringComparison.Ordinal))
            {
                stableSamples++;
                if (stableSamples >= 1)
                {
                    return;
                }
            }
            else
            {
                stableSamples = 0;
                lastSignature = signature;
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                break;
            }

            await Task.Delay((int)Math.Min(100, remaining), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<string?> TryReadElementTextAsync(
        string pipeName,
        long elementId,
        int maxLength,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteAgentAsync(
                pipeName,
                "desktop_uia_get_text",
                new JsonObject
                {
                    ["elementId"] = elementId,
                    ["maxLength"] = maxLength
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        return JsonNode.Parse(result.Result.GetRawText()) is JsonObject payload
            ? ReadNullableString(payload["text"])
            : null;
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

    private void RememberSnapshot(string id, long? windowId, JsonObject? uia)
    {
        lock (_snapshotLock)
        {
            _snapshots[id] = new SnapshotState(windowId, uia);
            _snapshotOrder.Enqueue(id);
            PurgeExpiredSnapshotsLocked();
            while (_snapshots.Count > MaxSnapshots && _snapshotOrder.Count > 0)
            {
                _snapshots.Remove(_snapshotOrder.Dequeue());
            }
        }
    }

    private bool TryGetSnapshot(string id, out SnapshotState? state)
    {
        lock (_snapshotLock)
        {
            PurgeExpiredSnapshotsLocked();
            if (_snapshots.TryGetValue(id, out state))
            {
                return true;
            }

            state = null;
            return false;
        }
    }

    private void PurgeExpiredSnapshotsLocked()
    {
        var now = DateTimeOffset.UtcNow;
        while (_snapshotOrder.Count > 0)
        {
            var oldestId = _snapshotOrder.Peek();
            if (_snapshots.TryGetValue(oldestId, out var snapshot)
                && now - snapshot.CreatedAt <= SnapshotLifetime)
            {
                return;
            }

            _snapshotOrder.Dequeue();
            _snapshots.Remove(oldestId);
        }
    }

    private static JsonObject BuildUiaDiff(JsonObject previous, JsonObject current)
    {
        var previousElements = CollectUiaElements(previous);
        var currentElements = CollectUiaElements(current);
        var added = new JsonArray();
        var changed = new JsonArray();
        foreach (var pair in currentElements)
        {
            if (!previousElements.TryGetValue(pair.Key, out var oldElement))
            {
                added.Add(pair.Value.DeepClone());
            }
            else if (!JsonNode.DeepEquals(oldElement, pair.Value))
            {
                changed.Add(pair.Value.DeepClone());
            }
        }

        var removed = new JsonArray();
        foreach (var pair in previousElements)
        {
            if (!currentElements.ContainsKey(pair.Key))
            {
                removed.Add(pair.Key);
            }
        }

        return new JsonObject
        {
            ["baseCount"] = previousElements.Count,
            ["count"] = currentElements.Count,
            ["added"] = added,
            ["changed"] = changed,
            ["removed"] = removed
        };
    }

    private static Dictionary<long, JsonObject> CollectUiaElements(JsonObject uia)
    {
        var elements = new Dictionary<long, JsonObject>();
        if (uia["nodes"] is JsonArray nodes)
        {
            foreach (var node in nodes)
            {
                if (node is JsonObject element
                    && ReadInteger(element["elementId"]) is { } elementId)
                {
                    elements[elementId] = element;
                }
            }
        }

        return elements;
    }

    private void RecordUia(JsonObject uia, long elapsedMs)
    {
        var entry = new JsonObject
        {
            ["count"] = uia["count"]?.DeepClone() ?? 0,
            ["truncated"] = uia["truncated"]?.DeepClone() ?? false,
            ["elapsedMs"] = elapsedMs
        };
        lock (_metricsLock)
        {
            _lastUia = entry;
        }
    }

    private void RecordScreenshot(JsonObject metadata, string? data, long elapsedMs)
    {
        var bytes = 0L;
        if (!string.IsNullOrEmpty(data))
        {
            var padding = data.EndsWith("==", StringComparison.Ordinal)
                ? 2
                : data.EndsWith("=", StringComparison.Ordinal) ? 1 : 0;
            bytes = (long)data.Length * 3 / 4 - padding;
        }

        var entry = new JsonObject
        {
            ["source"] = "observe",
            ["width"] = metadata["width"]?.DeepClone() ?? 0,
            ["height"] = metadata["height"]?.DeepClone() ?? 0,
            ["mimeType"] = metadata["mimeType"]?.DeepClone() ?? string.Empty,
            ["bytes"] = bytes,
            ["elapsedMs"] = elapsedMs
        };
        if (metadata["format"] is { } format)
        {
            entry["format"] = format.DeepClone();
        }

        lock (_metricsLock)
        {
            _lastScreenshot = entry;
        }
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
            ["text"] = payload.ToJsonString(IndentedJson)
                       + (string.IsNullOrWhiteSpace(errorText) ? string.Empty : Environment.NewLine + errorText)
        });

        var response = new JsonObject
        {
            ["content"] = content,
            ["structuredContent"] = payload.DeepClone(),
            ["isError"] = isError
        };
        if (isError && !string.IsNullOrWhiteSpace(errorText))
        {
            response["structuredContent"]!["error"] = errorText;
        }

        return response;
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
        BuildJsonResultText(result.ToJsonString(IndentedJson), result);

    private static JsonObject BuildJsonResult(JsonElement result)
    {
        var node = JsonNode.Parse(result.GetRawText());
        return BuildJsonResultText(
            JsonSerializer.Serialize(result, IndentedJson),
            node);
    }

    private static JsonObject BuildJsonResultText(string text, JsonNode? structured = null)
    {
        var response = new JsonObject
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
        if (structured is not null)
        {
            response["structuredContent"] = structured.DeepClone();
        }

        return response;
    }

    private static JsonObject ToolError(string code, string message)
    {
        var retryable = code is "agent_unavailable"
            or "agent_timeout"
            or "uia_timeout"
            or "uia_busy"
            or "window_not_found"
            or "wait_timeout"
            or "snapshot_expired"
            or "focus_lost"
            or "invalid_coordinates"
            or "element_not_found"
            or "screenshot_failed";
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
            ["structuredContent"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
                ["retryable"] = retryable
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

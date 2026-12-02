using System;
using System.Collections.Generic;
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
                + "Start with desktop_get_info and desktop_screenshot. Use desktop_list_windows before focusing or closing a window. "
                + "Use desktop_session_* to start, log off, disconnect, reconnect, mute, resize or switch input mode. "
                + "Use desktop_uia_* for accessibility automation and desktop_terminal_exec for shell commands (elevated=true for administrator). "
                + "Mouse and keyboard tools accept transport=agent|rdp|auto; transport=rdp goes through the RDP client and works on elevated windows. "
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

        var transport = ReadString(arguments["transport"]);
        var rdpTransport = string.Equals(transport, "rdp", StringComparison.OrdinalIgnoreCase);
        var autoTransport = string.Equals(transport, "auto", StringComparison.OrdinalIgnoreCase);
        var transportTool = McpHostController.RdpInputTools.Contains(toolName);
        var screenshotTool = McpHostController.ScreenshotTools.Contains(toolName);
        var elevatableTool = McpHostController.ElevatableTools.Contains(toolName);
        var elevated = ReadBoolean(arguments["elevated"]);

        // 会话管理工具由主进程直接执行，不依赖分身端代理是否在线。
        // 输入工具只有显式 transport=rdp 时才走主进程的 RDP 注入；
        // 截图只有 transport=rdp 时走 WGC；进程工具只有 elevated=true 时走主进程。
        if (_hostController is not null
            && _hostController.Handles(toolName)
            && (!transportTool || rdpTransport)
            && (!screenshotTool || rdpTransport)
            && (!elevatableTool || elevated))
        {
            return await ExecuteHostToolAsync(id, toolName, arguments, cancellationToken)
                .ConfigureAwait(false);
        }

        var pipeName = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            // 分身代理不在线时，auto/rdp 仍可改走主进程的 RDP 输入通道。
            if (transportTool
                && (autoTransport || rdpTransport)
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
            // auto 模式：代理路径失败时尝试 RDP 注入/捕获。高权限窗口的 UIPI
            // 失败通常表现为代理返回错误，这里给调用方一次透明的回退机会。
            if (_hostController is not null
                && ((transportTool && autoTransport)
                    || (screenshotTool && autoTransport)))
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

            // 结束进程时代理可能因完整性级别不足而拒绝；普通模式也允许
            // 主进程用管理员令牌兜底一次。
            if (toolName == "desktop_kill_process"
                && !elevated
                && _hostController is not null)
            {
                var fallback = await _hostController
                    .ExecuteAsync(toolName, arguments, cancellationToken)
                    .ConfigureAwait(false);
                if (fallback.Ok)
                {
                    return Result(id, BuildJsonResult(fallback.Payload));
                }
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

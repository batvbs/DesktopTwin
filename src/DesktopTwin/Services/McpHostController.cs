using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace DesktopTwin.Services;

/// <summary>
/// MCP 工具在主进程一侧的执行结果。会话类工具不经过分身代理，直接操作
/// <see cref="ChildSessionService"/>，因此复用同一套成功/错误结构。
/// </summary>
internal sealed class McpHostResult
{
    private McpHostResult(bool ok, JsonObject? payload, string? errorCode, string? errorMessage)
    {
        Ok = ok;
        Payload = payload ?? new JsonObject();
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
    }

    public bool Ok { get; }

    public JsonObject Payload { get; }

    public string? ErrorCode { get; }

    public string? ErrorMessage { get; }

    public static McpHostResult Success(JsonObject payload) =>
        new(true, payload, null, null);

    public static McpHostResult Failure(string code, string message) =>
        new(false, null, code, message);
}

/// <summary>
/// 由主进程直接实现的 MCP 工具。与走命名管道的分身代理工具分开，
/// 这样会话管理、RDP 输入回退和终端在分身未连接时也能给出明确错误。
/// </summary>
internal interface IMcpHostController
{
    bool Handles(string toolName);

    Task<McpHostResult> ExecuteAsync(
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken);
}

/// <summary>
/// 会话管理工具的实现：启动、注销、断开、重连、静音、分辨率、观看/控制模式。
///
/// 所有触碰 WPF/RDP 控件的方法都切回 UI 线程执行；MCP 的 HTTP 线程只负责等待，
/// 不会在这里同步阻塞 UI。启动与注销复用 <see cref="MainWindowViewModel"/> 的
/// 完整流程（启动项恢复、代理同步、UU 收尾），避免和界面按钮的行为分叉。
/// </summary>
internal sealed class McpHostController : IMcpHostController
{
    private static readonly HashSet<string> SessionTools = new(StringComparer.Ordinal)
    {
        "desktop_session_status",
        "desktop_session_start",
        "desktop_session_logoff",
        "desktop_session_disconnect",
        "desktop_session_reconnect",
        "desktop_session_set_muted",
        "desktop_session_set_resolution",
        "desktop_session_set_input_mode",
        "desktop_terminal_exec"
    };

    /// <summary>
    /// 支持 <c>transport=rdp</c> 的输入工具。默认仍走分身代理；
    /// 只有调用方显式选择 RDP 时才由主进程注入。
    /// </summary>
    public static readonly HashSet<string> RdpInputTools = new(StringComparer.Ordinal)
    {
        "desktop_mouse_move",
        "desktop_mouse_click",
        "desktop_mouse_drag",
        "desktop_mouse_scroll",
        "desktop_keyboard_text",
        "desktop_keyboard_key",
        "desktop_keyboard_hotkey"
    };

    /// <summary>支持 <c>transport=rdp</c> 的截图工具。</summary>
    public static readonly HashSet<string> ScreenshotTools = new(StringComparer.Ordinal)
    {
        "desktop_screenshot"
    };

    /// <summary>支持 <c>elevated=true</c> 的进程工具。</summary>
    public static readonly HashSet<string> ElevatableTools = new(StringComparer.Ordinal)
    {
        "desktop_launch_process",
        "desktop_kill_process"
    };

    private readonly ChildSessionService _session;
    private readonly Func<CancellationToken, Task<bool>> _startSession;
    private readonly Func<CancellationToken, Task> _logoffSession;
    private readonly Dispatcher? _dispatcher;

    public McpHostController(
        ChildSessionService session,
        Func<CancellationToken, Task<bool>> startSession,
        Func<CancellationToken, Task> logoffSession,
        Dispatcher? dispatcher)
    {
        _session = session;
        _startSession = startSession;
        _logoffSession = logoffSession;
        _dispatcher = dispatcher;
    }

    public bool Handles(string toolName) =>
        SessionTools.Contains(toolName)
        || RdpInputTools.Contains(toolName)
        || ScreenshotTools.Contains(toolName)
        || ElevatableTools.Contains(toolName);

    public async Task<McpHostResult> ExecuteAsync(
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            return toolName switch
            {
                "desktop_session_status" => await StatusAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_start" => await StartAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_logoff" => await LogoffAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_disconnect" => await DisconnectAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_reconnect" => await ReconnectAsync(cancellationToken).ConfigureAwait(false),
                "desktop_session_set_muted" => await SetMutedAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_session_set_resolution" => await SetResolutionAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_session_set_input_mode" => await SetInputModeAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_terminal_exec" => await TerminalExecAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_screenshot" => await RdpScreenshotAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_launch_process" => await ElevatedLaunchAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_kill_process" => await ElevatedKillAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_mouse_move" => await RdpMouseMoveAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_mouse_click" => await RdpMouseClickAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_mouse_drag" => await RdpMouseDragAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_mouse_scroll" => await RdpMouseScrollAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_keyboard_text" => await RdpKeyboardTextAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_keyboard_key" => await RdpKeyboardKeyAsync(arguments, cancellationToken).ConfigureAwait(false),
                "desktop_keyboard_hotkey" => await RdpKeyboardHotkeyAsync(arguments, cancellationToken).ConfigureAwait(false),
                _ => McpHostResult.Failure("unknown_operation", "未知的主进程工具：" + toolName)
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn($"MCP 会话工具 {toolName} 执行失败。", exception);
            return McpHostResult.Failure("session_error", exception.Message);
        }
    }

    private async Task<McpHostResult> StatusAsync(CancellationToken cancellationToken)
    {
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> StartAsync(CancellationToken cancellationToken)
    {
        var connected = await _startSession(cancellationToken).ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        if (!connected)
        {
            return McpHostResult.Failure(
                "start_failed",
                "启动分身失败或已取消。可通过日志查看原因，或调用 desktop_session_status 检查当前状态。");
        }

        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> LogoffAsync(CancellationToken cancellationToken)
    {
        await _logoffSession(cancellationToken).ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> DisconnectAsync(CancellationToken cancellationToken)
    {
        await OnUiAsync(() => _session.DisconnectDesktopForSwitch(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> ReconnectAsync(CancellationToken cancellationToken)
    {
        var sessionExists = await OnUiAsync(
            () =>
            {
                _session.RefreshState();
                return _session.ChildSessionId is not null;
            },
            cancellationToken).ConfigureAwait(false);

        if (!sessionExists)
        {
            return McpHostResult.Failure(
                "no_session",
                "当前没有可重连的分身会话。请先调用 desktop_session_start 启动。");
        }

        var connected = await _session
            .EnsureDesktopConnectedAsync(cancellationToken, showWindow: false, existingSessionOnly: true)
            .ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        if (!connected)
        {
            return McpHostResult.Failure(
                "reconnect_failed",
                "重连分身超时或失败。会话可能已被注销，可调用 desktop_session_status 检查。");
        }

        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> SetMutedAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadBool(arguments, "muted", out var muted))
        {
            return McpHostResult.Failure("invalid_arguments", "参数 muted 必须是布尔值。");
        }

        var reconnecting = await OnUiAsync(
            () => _session.SetAudioMuted(muted),
            cancellationToken).ConfigureAwait(false);
        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        status["applying"] = reconnecting;
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> SetResolutionAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadInt(arguments, "width", out var width)
            || !TryReadInt(arguments, "height", out var height))
        {
            return McpHostResult.Failure(
                "invalid_arguments",
                "参数 width 与 height 必须是整数。");
        }

        try
        {
            await OnUiAsync(
                () =>
                {
                    _session.SetDesktopSize(width, height);
                    return true;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            return McpHostResult.Failure("invalid_resolution", exception.Message);
        }

        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        status["applying"] = true;
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> SetInputModeAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var mode = ReadString(arguments, "mode");
        bool watch;
        if (string.Equals(mode, "watch", StringComparison.OrdinalIgnoreCase))
        {
            watch = true;
        }
        else if (string.Equals(mode, "control", StringComparison.OrdinalIgnoreCase))
        {
            watch = false;
        }
        else
        {
            return McpHostResult.Failure(
                "invalid_arguments",
                "参数 mode 必须是 watch 或 control。");
        }

        await OnUiAsync(
            () =>
            {
                _session.SetWatchModeEnabled(watch);
                return true;
            },
            cancellationToken).ConfigureAwait(false);

        var status = await OnUiAsync(BuildStatus, cancellationToken).ConfigureAwait(false);
        return McpHostResult.Success(status);
    }

    private async Task<McpHostResult> RdpScreenshotAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var left = ReadOptionalInt(arguments, "left");
        var top = ReadOptionalInt(arguments, "top");
        var width = ReadOptionalInt(arguments, "width");
        var height = ReadOptionalInt(arguments, "height");
        var scale = ReadString(arguments, "scale") ?? "viewport";
        bool native;
        if (string.Equals(scale, "native", StringComparison.OrdinalIgnoreCase))
        {
            native = true;
        }
        else if (string.Equals(scale, "viewport", StringComparison.OrdinalIgnoreCase))
        {
            native = false;
        }
        else
        {
            return McpHostResult.Failure(
                "invalid_arguments",
                "参数 scale 必须是 viewport 或 native。");
        }

        var result = await _session
            .CaptureRdpScreenshotAsync(left, top, width, height, native, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success || result.PngBytes is null)
        {
            return McpHostResult.Failure(
                "screenshot_failed",
                result.Error ?? "RDP 画面捕获失败。");
        }

        return McpHostResult.Success(new JsonObject
        {
            ["data"] = Convert.ToBase64String(result.PngBytes),
            ["mimeType"] = "image/png",
            ["width"] = result.Width,
            ["height"] = result.Height,
            ["transport"] = "rdp",
            ["scale"] = native ? "native" : "viewport",
            ["temporarilyShown"] = result.TemporarilyShown,
            ["nativeApplied"] = result.NativeApplied,
            ["usedCachedFrame"] = result.UsedCachedFrame,
            ["warning"] = result.TemporarilyShown
                ? string.IsNullOrWhiteSpace(result.Warning)
                    ? "窗口已临时显示后恢复。"
                    : result.Warning + " 窗口已临时显示后恢复。"
                : result.Warning
        });
    }

    private async Task<McpHostResult> ElevatedLaunchAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var target = ReadString(arguments, "target");
        if (string.IsNullOrWhiteSpace(target))
        {
            return McpHostResult.Failure("invalid_arguments", "缺少参数 target。");
        }

        var launchArguments = ReadString(arguments, "arguments") ?? string.Empty;
        var workingDirectory = ReadString(arguments, "workingDirectory");
        var childSessionId = await OnUiAsync(
            () =>
            {
                _session.RefreshState();
                return _session.ChildSessionId;
            },
            cancellationToken).ConfigureAwait(false);
        if (childSessionId is null)
        {
            return McpHostResult.Failure(
                "no_session",
                "当前没有已登录的分身会话。请先调用 desktop_session_start。");
        }

        try
        {
            await ChildSessionProcessLauncher
                .LaunchAsync(
                    childSessionId.Value,
                    target,
                    launchArguments,
                    runAsAdministrator: true,
                    workingDirectory)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 提权启动程序失败。", exception);
            return McpHostResult.Failure("launch_failed", exception.Message);
        }

        return McpHostResult.Success(new JsonObject
        {
            ["started"] = true,
            ["elevated"] = true,
            ["target"] = target,
            ["workingDirectory"] = workingDirectory
        });
    }

    private async Task<McpHostResult> ElevatedKillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadInt(arguments, "processId", out var processId) || processId <= 0)
        {
            return McpHostResult.Failure("invalid_arguments", "参数 processId 必须是正整数。");
        }

        var childSessionId = await OnUiAsync(
            () =>
            {
                _session.RefreshState();
                return _session.ChildSessionId;
            },
            cancellationToken).ConfigureAwait(false);
        if (childSessionId is null)
        {
            return McpHostResult.Failure(
                "no_session",
                "当前没有已登录的分身会话，无法确认目标进程属于分身。");
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            if (process.SessionId != childSessionId.Value)
            {
                return McpHostResult.Failure(
                    "invalid_process",
                    "目标进程不属于当前分身会话。");
            }

            if (process.Id == Environment.ProcessId
                || string.Equals(
                    process.ProcessName,
                    "DesktopTwin.Agent",
                    StringComparison.OrdinalIgnoreCase))
            {
                return McpHostResult.Failure(
                    "protected_process",
                    "拒绝结束 DesktopTwin 自身或分身控制代理。");
            }

            process.Kill(entireProcessTree: false);
            using var exitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            exitTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 已发出结束请求；进程可能正在退出。
            }

            return McpHostResult.Success(new JsonObject
            {
                ["processId"] = processId,
                ["terminated"] = true,
                ["elevated"] = true,
                ["via"] = "host"
            });
        }
        catch (ArgumentException)
        {
            return McpHostResult.Success(new JsonObject
            {
                ["processId"] = processId,
                ["terminated"] = true,
                ["elevated"] = true,
                ["via"] = "host",
                ["note"] = "进程已经退出。"
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 主进程结束进程失败。", exception);
            return McpHostResult.Failure("kill_failed", exception.Message);
        }
    }

    private static int? ReadOptionalInt(JsonObject arguments, string name) =>
        TryReadInt(arguments, name, out var value) ? value : null;

    private async Task<McpHostResult> TerminalExecAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var command = ReadString(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            return McpHostResult.Failure("invalid_arguments", "缺少参数 command。");
        }

        var workingDirectory = ReadString(arguments, "workingDirectory");
        var timeoutMs = TryReadInt(arguments, "timeoutMs", out var parsedTimeout)
            ? parsedTimeout
            : 30_000;
        var elevated = TryReadBool(arguments, "elevated", out var parsedElevated) && parsedElevated;

        try
        {
            var result = await ChildSessionTerminalRunner.ExecuteAsync(
                command,
                workingDirectory,
                timeoutMs,
                elevated,
                cancellationToken).ConfigureAwait(false);
            return McpHostResult.Success(new JsonObject
            {
                ["exitCode"] = result.ExitCode,
                ["timedOut"] = result.TimedOut,
                ["truncated"] = result.Truncated,
                ["elevated"] = elevated,
                ["output"] = result.Output
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("MCP 终端命令执行失败。", exception);
            return McpHostResult.Failure("terminal_failed", exception.Message);
        }
    }

    private async Task<McpHostResult> RdpMouseMoveAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadInt(arguments, "x", out var x) || !TryReadInt(arguments, "y", out var y))
        {
            return McpHostResult.Failure("invalid_arguments", "参数 x 与 y 必须是整数。");
        }

        var outcome = await _session.SendRdpMouseMoveAsync(x, y, cancellationToken).ConfigureAwait(false);
        return FromRdpOutcome(outcome, new JsonObject { ["x"] = x, ["y"] = y });
    }

    private async Task<McpHostResult> RdpMouseClickAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadInt(arguments, "x", out var x) || !TryReadInt(arguments, "y", out var y))
        {
            return McpHostResult.Failure("invalid_arguments", "参数 x 与 y 必须是整数。");
        }

        var button = ReadString(arguments, "button") ?? "left";
        var clicks = TryReadInt(arguments, "clicks", out var parsedClicks) ? parsedClicks : 1;
        var outcome = await _session
            .SendRdpMouseClickAsync(x, y, button, clicks, cancellationToken)
            .ConfigureAwait(false);
        return FromRdpOutcome(outcome, new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["button"] = button,
            ["clicks"] = clicks
        });
    }

    private async Task<McpHostResult> RdpMouseDragAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadInt(arguments, "fromX", out var fromX)
            || !TryReadInt(arguments, "fromY", out var fromY)
            || !TryReadInt(arguments, "toX", out var toX)
            || !TryReadInt(arguments, "toY", out var toY))
        {
            return McpHostResult.Failure(
                "invalid_arguments",
                "参数 fromX、fromY、toX、toY 必须是整数。");
        }

        var button = ReadString(arguments, "button") ?? "left";
        var duration = TryReadInt(arguments, "durationMs", out var parsedDuration)
            ? parsedDuration
            : 400;
        var outcome = await _session
            .SendRdpMouseDragAsync(fromX, fromY, toX, toY, button, duration, cancellationToken)
            .ConfigureAwait(false);
        return FromRdpOutcome(outcome, new JsonObject
        {
            ["fromX"] = fromX,
            ["fromY"] = fromY,
            ["toX"] = toX,
            ["toY"] = toY,
            ["button"] = button,
            ["durationMs"] = duration
        });
    }

    private async Task<McpHostResult> RdpMouseScrollAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!TryReadInt(arguments, "x", out var x)
            || !TryReadInt(arguments, "y", out var y)
            || !TryReadInt(arguments, "delta", out var delta))
        {
            return McpHostResult.Failure(
                "invalid_arguments",
                "参数 x、y、delta 必须是整数。");
        }

        var horizontal = TryReadBool(arguments, "horizontal", out var parsed) && parsed;
        var outcome = await _session
            .SendRdpMouseScrollAsync(x, y, delta, horizontal, cancellationToken)
            .ConfigureAwait(false);
        return FromRdpOutcome(outcome, new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["delta"] = delta,
            ["horizontal"] = horizontal
        });
    }

    private async Task<McpHostResult> RdpKeyboardTextAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var text = ReadString(arguments, "text");
        if (text is null)
        {
            return McpHostResult.Failure("invalid_arguments", "缺少参数 text。");
        }

        var outcome = await _session.SendRdpKeyboardTextAsync(text, cancellationToken).ConfigureAwait(false);
        return FromRdpOutcome(outcome, new JsonObject { ["characters"] = text.Length });
    }

    private async Task<McpHostResult> RdpKeyboardKeyAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var key = ReadString(arguments, "key");
        if (string.IsNullOrWhiteSpace(key))
        {
            return McpHostResult.Failure("invalid_arguments", "缺少参数 key。");
        }

        var action = ReadString(arguments, "action") ?? "press";
        var repeat = TryReadInt(arguments, "repeat", out var parsed) ? parsed : 1;
        var outcome = await _session
            .SendRdpKeyboardKeyAsync(key, action, repeat, cancellationToken)
            .ConfigureAwait(false);
        return FromRdpOutcome(outcome, new JsonObject
        {
            ["key"] = key,
            ["action"] = action,
            ["repeat"] = repeat
        });
    }

    private async Task<McpHostResult> RdpKeyboardHotkeyAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (arguments["keys"] is not JsonArray array)
        {
            return McpHostResult.Failure("invalid_arguments", "参数 keys 必须是字符串数组。");
        }

        var keys = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var key))
            {
                return McpHostResult.Failure("invalid_arguments", "参数 keys 必须是字符串数组。");
            }

            keys.Add(key);
        }

        var outcome = await _session
            .SendRdpKeyboardHotkeyAsync(keys, cancellationToken)
            .ConfigureAwait(false);
        return FromRdpOutcome(outcome, new JsonObject { ["keys"] = array.DeepClone() });
    }

    private static McpHostResult FromRdpOutcome(RdpInputOutcome outcome, JsonObject payload)
    {
        if (!outcome.Success)
        {
            return McpHostResult.Failure(
                "rdp_input_failed",
                outcome.Error ?? "RDP 输入注入失败。");
        }

        payload["ok"] = true;
        payload["transport"] = "rdp";
        return McpHostResult.Success(payload);
    }

    private JsonObject BuildStatus()
    {
        var sessionId = _session.ChildSessionId;
        var size = _session.DesktopSize;
        return new JsonObject
        {
            ["connected"] = _session.ConnectedState == 1,
            ["connectedState"] = _session.ConnectedState,
            ["sessionId"] = sessionId is { } id ? JsonValue.Create(id) : null,
            ["sessionExists"] = sessionId is not null,
            ["desktopVisible"] = _session.IsDesktopVisible,
            ["watchMode"] = _session.WatchModeEnabled,
            ["muted"] = _session.AudioMuted,
            ["width"] = size.Width,
            ["height"] = size.Height
        };
    }

    private async Task<T> OnUiAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            cancellationToken.ThrowIfCancellationRequested();
            return action();
        }

        return await _dispatcher
            .InvokeAsync(action, DispatcherPriority.Normal, cancellationToken)
            .Task
            .ConfigureAwait(false);
    }

    private static string? ReadString(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static bool TryReadBool(JsonObject arguments, string name, out bool value)
    {
        value = false;
        return arguments[name] is JsonValue node
               && node.TryGetValue(out value)
               && node.GetValueKind() is System.Text.Json.JsonValueKind.True
                   or System.Text.Json.JsonValueKind.False;
    }

    private static bool TryReadInt(JsonObject arguments, string name, out int value)
    {
        value = 0;
        if (arguments[name] is not JsonValue node
            || node.GetValueKind() != System.Text.Json.JsonValueKind.Number)
        {
            return false;
        }

        // 参数校验阶段会把整数统一规范成 long 的 JsonValue；这里不能直接
        // TryGetValue<int>，否则合法的 12 会被误判成非整数。
        if (node.TryGetValue<long>(out var parsed))
        {
            if (parsed < int.MinValue || parsed > int.MaxValue)
            {
                return false;
            }

            value = (int)parsed;
            return true;
        }

        return node.TryGetValue(out value);
    }
}

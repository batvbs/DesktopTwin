using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private int _paused;

    internal bool IsPaused => Volatile.Read(ref _paused) != 0;

    private static readonly HashSet<string> PausedAllowedTools = new(StringComparer.Ordinal)
    {
        "desktop_observe",
        "desktop_screenshot",
        "desktop_wait_until",
        "desktop_status",
        "desktop_doctor",
        "desktop_window_list",
        "desktop_process_list",
        "desktop_uia_find",
        "desktop_uia_get",
        "desktop_clipboard_read",
        "desktop_procedure_list",
        "desktop_procedure_get",
        "desktop_automation_control",
        "desktop_operation_cancel",
        "desktop_session_start",
        "desktop_session_logoff",
        "desktop_session_disconnect",
        "desktop_session_reconnect",
        "desktop_session_set_muted",
        "desktop_session_set_resolution",
        "desktop_session_set_input_mode"
    };

    private async Task<JsonObject> ControlToolAsync(
        JsonNode? id,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var action = ReadString(arguments["action"])?.ToLowerInvariant();
        if (action is not ("pause" or "resume" or "release_inputs"))
        {
            return Result(id, ToolError(
                "invalid_arguments",
                "action 必须是 pause、resume 或 release_inputs。"));
        }

        if (string.Equals(action, "resume", StringComparison.Ordinal))
        {
            var wasPaused = Interlocked.Exchange(ref _paused, 0) != 0;
            return Result(id, BuildJsonResult(new JsonObject
            {
                ["paused"] = false,
                ["resumed"] = wasPaused
            }));
        }

        if (string.Equals(action, "pause", StringComparison.Ordinal))
        {
            var alreadyPaused = Interlocked.Exchange(ref _paused, 1) != 0;
            var payload = new JsonObject
            {
                ["paused"] = true,
                ["alreadyPaused"] = alreadyPaused
            };
            var pipeName = _pipeNameProvider();
            if (string.IsNullOrWhiteSpace(pipeName))
            {
                payload["released"] = new JsonObject
                {
                    ["keys"] = new JsonArray(),
                    ["buttons"] = new JsonArray(),
                    ["count"] = 0
                };
                payload["warnings"] = new JsonArray
                {
                    "agent_unavailable: 分身控制通道尚未启动，无法确认已释放按住的输入。"
                };
                return Result(id, BuildJsonResult(payload));
            }

            var release = await ExecuteAgentAsync(
                    pipeName!,
                    "desktop_release_inputs",
                    new JsonObject(),
                    cancellationToken)
                .ConfigureAwait(false);
            if (release.Ok)
            {
                payload["released"] = JsonNode.Parse(release.Result.GetRawText());
            }
            else
            {
                payload["warnings"] = new JsonArray
                {
                    "input_release_failed: " + DescribeAgentError("desktop_release_inputs", release)
                };
            }

            return Result(id, BuildJsonResult(payload));
        }

        var pipe = _pipeNameProvider();
        if (string.IsNullOrWhiteSpace(pipe))
        {
            return Result(id, ToolError("agent_unavailable", "分身控制通道尚未启动。"));
        }

        var result = await ExecuteAgentAsync(
                pipe!,
                "desktop_release_inputs",
                new JsonObject(),
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return Result(id, ToolError(
                result.ErrorCode ?? "input_release_failed",
                DescribeAgentError("desktop_release_inputs", result)));
        }

        return Result(id, BuildJsonResult(result.Result));
    }
}

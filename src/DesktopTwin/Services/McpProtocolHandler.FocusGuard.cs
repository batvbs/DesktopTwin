using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private static bool ShouldGuardBackgroundFocus(string toolName, JsonObject arguments)
    {
        if (string.Equals(toolName, "desktop_uia_set_value", StringComparison.Ordinal))
        {
            return true;
        }

        if (toolName is "desktop_mouse_click" or "desktop_keyboard_type" or "desktop_uia_invoke")
        {
            return string.Equals(
                ReadString(arguments["delivery"]),
                "background",
                StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private async Task<long?> TryReadForegroundWindowAsync(
        string pipeName,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_get_info",
                    new JsonObject(),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!info.Ok
                || JsonNode.Parse(info.Result.GetRawText()) is not JsonObject payload)
            {
                return null;
            }

            var id = ReadInteger(payload["foregroundWindowId"]);
            return id is > 0 ? id : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<bool> TryRestoreForegroundAsync(
        string pipeName,
        long windowId,
        CancellationToken cancellationToken)
    {
        try
        {
            var focus = await ExecuteAgentAsync(
                    pipeName,
                    "desktop_window_focus",
                    new JsonObject { ["windowId"] = windowId },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!focus.Ok)
            {
                return false;
            }

            var after = await TryReadForegroundWindowAsync(pipeName, cancellationToken)
                .ConfigureAwait(false);
            return after == windowId;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task ApplyFocusViolationAsync(
        string pipeName,
        long foregroundBefore,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        if (foregroundBefore <= 0)
        {
            return;
        }

        var foregroundAfter = await TryReadForegroundWindowAsync(pipeName, cancellationToken)
            .ConfigureAwait(false);
        if (foregroundAfter is not > 0 || foregroundAfter.Value == foregroundBefore)
        {
            return;
        }

        payload["focusViolation"] = true;
        payload["foregroundBefore"] = foregroundBefore;
        payload["foregroundAfter"] = foregroundAfter.Value;
        var restored = await TryRestoreForegroundAsync(pipeName, foregroundBefore, cancellationToken)
            .ConfigureAwait(false);
        payload["focusRestored"] = restored;
    }
}

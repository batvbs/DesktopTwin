using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace DesktopTwin.Services;

/// <summary>
/// 暴露给 MCP 客户端的工具清单。
/// </summary>
internal static class McpToolCatalog
{
    private static readonly IReadOnlyList<McpToolDefinition> _tools = Build();

    public static IReadOnlyList<McpToolDefinition> Tools => _tools;

    public static bool Contains(string name) =>
        _tools.Any(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));

    public static JsonArray ToJsonArray()
    {
        var array = new JsonArray();
        foreach (var tool in _tools)
        {
            array.Add(tool.ToJson());
        }

        return array;
    }

    private static IReadOnlyList<McpToolDefinition> Build()
    {
        return new List<McpToolDefinition>
        {
            Tool(
                "desktop_session_status",
                "Get the hosting state of the child desktop: whether it is connected, the Windows session id, whether the session exists, desktop visibility, watch/control mode, audio mute and resolution.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_start",
                "Start and connect the child desktop, reusing the same flow as the Start button (startup-item recovery, agent sync, first-run notice). Returns the resulting session status.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_logoff",
                "Disconnect RDP and log off the child Windows session. Programs running in the child session are terminated. Returns the resulting session status.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_disconnect",
                "Disconnect the RDP view but keep the child Windows session alive so its programs keep running. Use desktop_session_reconnect to attach again.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_reconnect",
                "Reconnect RDP to an existing child Windows session without creating a new one. Fails when the session no longer exists; use desktop_session_start in that case.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_session_set_muted",
                "Mute or unmute audio of the child desktop. The change applies by reconnecting RDP; the returned applying flag tells whether a reconnect was started.",
                """
                {"type":"object","properties":{"muted":{"type":"boolean"}},"required":["muted"],"additionalProperties":false}
                """),
            Tool(
                "desktop_session_set_resolution",
                "Change the child desktop resolution. The change applies by reconnecting RDP; the returned applying flag tells whether a reconnect was started.",
                """
                {"type":"object","properties":{"width":{"type":"integer","minimum":200,"maximum":8192},"height":{"type":"integer","minimum":200,"maximum":8192}},"required":["width","height"],"additionalProperties":false}
                """),
            Tool(
                "desktop_session_set_input_mode",
                "Switch the child desktop between watch mode (host mouse and keyboard do not enter the child session) and control mode.",
                """
                {"type":"object","properties":{"mode":{"type":"string","enum":["watch","control"]}},"required":["mode"],"additionalProperties":false}
                """),
            Tool(
                "desktop_terminal_exec",
                "Run a command in the child Windows session and return its combined output and exit code. elevated=true runs it with the highest available token through a temporary scheduled task, so it works even when the child session agent is not elevated.",
                """
                {"type":"object","properties":{"command":{"type":"string","minLength":1,"maxLength":100000},"workingDirectory":{"type":"string"},"timeoutMs":{"type":"integer","minimum":100,"maximum":120000,"default":30000},"elevated":{"type":"boolean","default":false}},"required":["command"],"additionalProperties":false}
                """),
            Tool(
                "desktop_get_info",
                "Get the child desktop geometry, virtual screen bounds, cursor position, DPI and current session id.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_screenshot",
                "Capture the child desktop as PNG. Optional coordinates capture a region. Coordinates are child-desktop screen coordinates. transport=rdp captures the RDP client window through Windows.Graphics.Capture, which can bypass in-session screen-capture blocking; scale=native temporarily resizes the window to the child resolution for a 1:1 image.",
                """
                {"type":"object","properties":{"left":{"type":"integer"},"top":{"type":"integer"},"width":{"type":"integer","minimum":1},"height":{"type":"integer","minimum":1},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"},"scale":{"type":"string","enum":["viewport","native"],"default":"viewport"}},"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_move",
                "Move the mouse pointer on the child desktop. x and y are absolute child-desktop screen coordinates. transport=rdp injects through the RDP client and works on elevated windows; transport=auto tries the agent first and falls back to RDP.",
                """
                {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"}},"required":["x","y"],"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_click",
                "Move to x,y and click a mouse button on the child desktop. clicks may be 1-3. transport=rdp injects through the RDP client and works on elevated windows.",
                """
                {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"},"button":{"type":"string","enum":["left","right","middle"],"default":"left"},"clicks":{"type":"integer","minimum":1,"maximum":3,"default":1},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"}},"required":["x","y"],"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_drag",
                "Drag from one child-desktop coordinate to another with a mouse button held down. transport=rdp injects through the RDP client and works on elevated windows.",
                """
                {"type":"object","properties":{"fromX":{"type":"integer"},"fromY":{"type":"integer"},"toX":{"type":"integer"},"toY":{"type":"integer"},"button":{"type":"string","enum":["left","right","middle"],"default":"left"},"durationMs":{"type":"integer","minimum":0,"maximum":10000,"default":400},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"}},"required":["fromX","fromY","toX","toY"],"additionalProperties":false}
                """),
            Tool(
                "desktop_mouse_scroll",
                "Scroll at x,y on the child desktop. Positive delta scrolls up; horizontal scrolling uses the horizontal flag. transport=rdp injects through the RDP client and works on elevated windows.",
                """
                {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"},"delta":{"type":"integer"},"horizontal":{"type":"boolean","default":false},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"}},"required":["x","y","delta"],"additionalProperties":false}
                """),
            Tool(
                "desktop_keyboard_text",
                "Type text into the focused child-desktop window. transport=agent supports full Unicode; transport=rdp sends scan codes through the RDP client (ASCII only) and works on elevated windows.",
                """
                {"type":"object","properties":{"text":{"type":"string","maxLength":100000},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"}},"required":["text"],"additionalProperties":false}
                """),
            Tool(
                "desktop_keyboard_key",
                "Press, release or hold a keyboard key in the child desktop. Common key names such as Enter, Tab, Escape, F5, Left and letters are accepted. transport=rdp sends scan codes through the RDP client and works on elevated windows.",
                """
                {"type":"object","properties":{"key":{"type":"string"},"action":{"type":"string","enum":["press","down","up"],"default":"press"},"repeat":{"type":"integer","minimum":1,"maximum":100,"default":1},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"}},"required":["key"],"additionalProperties":false}
                """),
            Tool(
                "desktop_keyboard_hotkey",
                "Press a key combination in the child desktop, for example [\"ctrl\",\"shift\",\"esc\"] or [\"alt\",\"f4\"]. The last key is the primary key. transport=rdp sends scan codes through the RDP client and works on elevated windows.",
                """
                {"type":"object","properties":{"keys":{"type":"array","minItems":1,"maxItems":8,"items":{"type":"string"}},"transport":{"type":"string","enum":["agent","rdp","auto"],"default":"agent"}},"required":["keys"],"additionalProperties":false}
                """),
            Tool(
                "desktop_list_windows",
                "List top-level windows on the child desktop with windowId, process id, title, class name and bounds.",
                """
                {"type":"object","properties":{"includeHidden":{"type":"boolean","default":false},"includeUntitled":{"type":"boolean","default":false}},"additionalProperties":false}
                """),
            Tool(
                "desktop_focus_window",
                "Restore and focus a child-desktop window returned by desktop_list_windows.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer"}},"required":["windowId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_close_window",
                "Ask a child-desktop window to close by posting WM_CLOSE. The application may prompt to save data.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer"}},"required":["windowId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_list_processes",
                "List processes running in the child Windows session. Set includePath to include executable paths when accessible.",
                """
                {"type":"object","properties":{"includePath":{"type":"boolean","default":false}},"additionalProperties":false}
                """),
            Tool(
                "desktop_launch_process",
                "Launch an executable inside the child session. target must be an absolute executable path; documents and shell URIs are not opened. elevated=true launches it with the highest available token through a temporary scheduled task.",
                """
                {"type":"object","properties":{"target":{"type":"string","minLength":1},"arguments":{"type":"string"},"workingDirectory":{"type":"string"},"elevated":{"type":"boolean","default":false}},"required":["target"],"additionalProperties":false}
                """),
            Tool(
                "desktop_kill_process",
                "Terminate a process by process id. Only processes in the child session may be terminated. elevated=true terminates it with the host administrator token; elevated=false falls back to that token when the agent is denied.",
                """
                {"type":"object","properties":{"processId":{"type":"integer","minimum":1},"elevated":{"type":"boolean","default":false}},"required":["processId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_tree",
                "Read the UI Automation tree of a child-desktop window. windowId defaults to the foreground child window. Returns elementId values usable by the other desktop_uia_* tools.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer","minimum":1},"maxDepth":{"type":"integer","minimum":1,"maximum":12,"default":6},"maxNodes":{"type":"integer","minimum":1,"maximum":2000,"default":300}},"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_find",
                "Find UI Automation elements in a child-desktop window by name, automationId, className and/or controlType. Returns elementId values usable by the other desktop_uia_* tools.",
                """
                {"type":"object","properties":{"windowId":{"type":"integer","minimum":1},"name":{"type":"string"},"automationId":{"type":"string"},"className":{"type":"string"},"controlType":{"type":"string"},"maxResults":{"type":"integer","minimum":1,"maximum":100,"default":20}},"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_get",
                "Read properties, bounds and supported UI Automation patterns of a cached element.",
                """
                {"type":"object","properties":{"elementId":{"type":"integer","minimum":1}},"required":["elementId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_invoke",
                "Invoke, select, toggle, expand, collapse or focus a cached UI Automation element. action=click tries semantic patterns first and falls back to a mouse click at the element center.",
                """
                {"type":"object","properties":{"elementId":{"type":"integer","minimum":1},"action":{"type":"string","enum":["invoke","select","toggle","expand","collapse","focus","click"],"default":"invoke"}},"required":["elementId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_set_value",
                "Write text into a cached element that supports UI Automation ValuePattern.",
                """
                {"type":"object","properties":{"elementId":{"type":"integer","minimum":1},"text":{"type":"string","maxLength":100000}},"required":["elementId","text"],"additionalProperties":false}
                """),
            Tool(
                "desktop_uia_get_text",
                "Read text from a cached element using TextPattern, ValuePattern or its name. maxLength bounds the returned string.",
                """
                {"type":"object","properties":{"elementId":{"type":"integer","minimum":1},"maxLength":{"type":"integer","minimum":1,"maximum":1000000,"default":10000}},"required":["elementId"],"additionalProperties":false}
                """),
            Tool(
                "desktop_clipboard_read",
                "Read Unicode text from the child session clipboard.",
                """
                {"type":"object","properties":{},"additionalProperties":false}
                """),
            Tool(
                "desktop_clipboard_write",
                "Replace the child session clipboard with Unicode text.",
                """
                {"type":"object","properties":{"text":{"type":"string","maxLength":1000000}},"required":["text"],"additionalProperties":false}
                """)
        };
    }

    private static McpToolDefinition Tool(string name, string description, string schema)
    {
        var node = JsonNode.Parse(schema) as JsonObject
            ?? throw new InvalidOperationException($"Invalid MCP tool schema: {name}");
        return new McpToolDefinition(name, description, node);
    }
}

internal sealed class McpToolDefinition
{
    public McpToolDefinition(string name, string description, JsonObject inputSchema)
    {
        Name = name;
        Description = description;
        InputSchema = inputSchema;
    }

    public string Name { get; }

    public string Description { get; }

    public JsonObject InputSchema { get; }

    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["description"] = Description,
        ["inputSchema"] = InputSchema.DeepClone()
    };
}

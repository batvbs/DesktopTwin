using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace DesktopTwin.Services;

/// <summary>
/// 保存到磁盘的操作流程。步骤使用语义动作和窗口/元素锚点，
/// 回放时会重新解析当前窗口和 UIA 元素，而不是复用旧 elementId。
/// </summary>
internal sealed class McpProcedure
{
    public int Version { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public McpProcedureOptions Options { get; set; } = new();

    public List<McpProcedureStep> Steps { get; set; } = new();

    public List<string> Warnings { get; set; } = new();
}

internal sealed class McpProcedureOptions
{
    /// <summary>full 或 redact。</summary>
    public string CaptureText { get; set; } = "full";

    /// <summary>仅在开启时查询 isPassword 并把文本替换为 {{password}}。</summary>
    public bool RedactPasswords { get; set; }
}

internal sealed class McpProcedureStep
{
    /// <summary>launch、wait、focus 或 act。</summary>
    public string Type { get; set; } = string.Empty;

    public McpWindowAnchor? Window { get; set; }

    public McpElementAnchor? Element { get; set; }

    public JsonObject Arguments { get; set; } = new();

    /// <summary>
    /// 录制 desktop_act 时的顶层 after 检查；回放 act 步骤时作为 after 传入。
    /// </summary>
    public JsonObject? After { get; set; }

    /// <summary>
    /// 同一次 desktop_act 调用录制出的连续 act 步骤共享的分组 ID；
    /// 回放时按原调用边界合并为一次 desktop_act，保留模态交接和 after 基线语义。
    /// </summary>
    public string? Group { get; set; }

    /// <summary>
    /// 录制 expect.receiver 时为接收窗口保存的锚点；回放时重新解析窗口。
    /// </summary>
    public McpWindowAnchor? ExpectReceiverWindow { get; set; }

    /// <summary>
    /// expect.receiver 记录了 processId 时，回放按重新解析的窗口进程绑定。
    /// </summary>
    public bool ExpectReceiverBindProcessId { get; set; }
}

internal sealed class McpWindowAnchor
{
    public string? Title { get; set; }

    public string? ClassName { get; set; }

    public string? ProcessName { get; set; }

    public int? ProcessId { get; set; }
}

internal sealed class McpElementAnchor
{
    public string? AutomationId { get; set; }

    public string? Name { get; set; }

    public string? ClassName { get; set; }

    public string? ControlType { get; set; }

    public bool IsPassword { get; set; }
}

internal sealed class McpProcedureSummary
{
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public int StepCount { get; set; }

    public int WarningCount { get; set; }
}

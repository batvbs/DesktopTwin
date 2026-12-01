namespace DesktopTwin.Services;

/// <summary>
/// 一次 RDP 输入注入的结果。失败时 Error 给出面向 MCP 调用方的可读原因。
/// </summary>
internal readonly record struct RdpInputOutcome(bool Success, string? Error)
{
    public static RdpInputOutcome Ok => new(true, null);

    public static RdpInputOutcome Fail(string error) => new(false, error);
}

namespace DesktopTwin.Services;

/// <summary>
/// 一次 RDP 画面截图的结果。
/// </summary>
internal sealed record RdpScreenshotOutcome(
    bool Success,
    byte[]? PngBytes,
    int Width,
    int Height,
    bool TemporarilyShown,
    bool NativeApplied,
    bool UsedCachedFrame,
    string? Warning,
    string? Error);

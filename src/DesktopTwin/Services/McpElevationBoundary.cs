using System;
using System.Runtime.InteropServices;

namespace DesktopTwin.Services;

/// <summary>MCP 提权操作在当前账户下是否存在真正的降权边界。</summary>
internal enum McpElevationBoundary
{
    /// <summary>存在普通权限令牌，提权必须经过授权。</summary>
    LimitedTokenAvailable,

    /// <summary>内置 Administrator 或 UAC 关闭，只有管理员令牌。</summary>
    NoLimitedToken,

    /// <summary>无法确认，按保守策略要求授权。</summary>
    Unknown
}

/// <summary>
/// 判断当前进程所在账户是否有 linked limited token。
///
/// 主程序清单要求管理员权限，因此不能用“当前进程是否提升”判断 UAC；
/// 这里读取 TokenElevationType：Full 表示存在受限令牌，Default 表示
/// 内置管理员或 UAC 关闭，Limited/读取失败则按未知处理。
/// </summary>
internal static class McpElevationBoundaryDetector
{
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationType = 18;
    private const int TokenElevationTypeDefault = 1;
    private const int TokenElevationTypeFull = 2;

    internal static McpElevationBoundary Evaluate()
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
            {
                return McpElevationBoundary.Unknown;
            }

            var buffer = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                if (!GetTokenInformation(
                        token,
                        TokenElevationType,
                        buffer,
                        sizeof(int),
                        out _))
                {
                    return McpElevationBoundary.Unknown;
                }

                return Marshal.ReadInt32(buffer) switch
                {
                    TokenElevationTypeFull => McpElevationBoundary.LimitedTokenAvailable,
                    TokenElevationTypeDefault => McpElevationBoundary.NoLimitedToken,
                    _ => McpElevationBoundary.Unknown
                };
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return McpElevationBoundary.Unknown;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                _ = CloseHandle(token);
            }
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}

/// <summary>需要用户显式授权的 MCP 操作快照。</summary>
internal sealed record McpElevationRequest(
    string ToolName,
    string Details);

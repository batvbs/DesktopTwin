using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DesktopTwin.Interop;

/// <summary>
/// 读取和移动系统光标。游戏鼠标捕获需要把光标限制在画面中心并持续读回位置。
/// </summary>
internal static class CursorInput
{
    internal static void MoveTo(int x, int y)
    {
        if (!SetCursorPos(x, y)) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static (int X, int Y) Cursor()
    {
        if (!GetCursorPos(out var point)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (point.X, point.Y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        internal int X;
        internal int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
}

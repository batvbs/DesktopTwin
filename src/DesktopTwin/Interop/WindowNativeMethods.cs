using System;
using System.Runtime.InteropServices;

namespace DesktopTwin.Interop;

internal static class WindowNativeMethods
{
    internal const uint SwpNoSize = 0x0001;

    internal const uint SwpNoZOrder = 0x0004;

    internal const uint SwpNoActivate = 0x0010;

    internal const uint SwpNoOwnerZOrder = 0x0200;

    internal static bool TryGetWindowRect(IntPtr window, out NativeRect rect)
    {
        if (window == IntPtr.Zero)
        {
            rect = default;
            return false;
        }

        return GetWindowRect(window, out rect);
    }

    internal static void MoveWindow(IntPtr window, int left, int top)
    {
        _ = SetWindowPos(
            window,
            IntPtr.Zero,
            left,
            top,
            0,
            0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
    }

    internal static void SetWindowBounds(IntPtr window, int left, int top, int width, int height) =>
        _ = SetWindowPos(window, IntPtr.Zero, left, top, width, height,
            SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);

    internal static bool SetForegroundWindow(IntPtr window) => SetForegroundWindowCore(window);

    internal static bool TryGetMonitorRect(IntPtr window, out NativeRect rect)
    {
        rect = default;

        if (window == IntPtr.Zero)
        {
            return false;
        }

        var monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        rect = info.Monitor;
        return true;
    }

    internal static bool TryGetCursorPosition(out int x, out int y)
    {
        if (GetCursorPos(out var point))
        {
            x = point.X;
            y = point.Y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    private const uint MonitorDefaultToNearest = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        internal int X;
        internal int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int Size;
        internal NativeRect Monitor;
        internal NativeRect WorkArea;
        internal uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindowCore(IntPtr window);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRect
    {
        public int Left;

        public int Top;

        public int Right;

        public int Bottom;
    }
}

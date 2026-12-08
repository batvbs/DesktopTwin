using System;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopTwin.Interop;

/// <summary>
/// 窗口相关的 Win32 调用。只保留本项目实际用到的少量 API，不引入额外的 P/Invoke 包装库。
/// </summary>
internal static class WindowNativeMethods
{
    /// <summary>
    /// 设置窗口位置时不改变尺寸。
    /// </summary>
    internal const uint SwpNoSize = 0x0001;

    /// <summary>
    /// 设置窗口位置时不改变水平/垂直坐标。
    /// </summary>
    internal const uint SwpNoMove = 0x0002;

    /// <summary>
    /// <c>ShowWindow</c> 的 SW_RESTORE：把最小化的窗口还原并显示。
    /// </summary>
    internal const int SwRestore = 9;

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotopmost = new(-2);

    /// <summary>
    /// 设置窗口位置时不改变 Z 序。
    /// </summary>
    internal const uint SwpNoZOrder = 0x0004;

    /// <summary>
    /// 设置窗口位置时不激活窗口。
    /// </summary>
    internal const uint SwpNoActivate = 0x0010;

    /// <summary>
    /// 调用线程与窗口线程不同时，把请求投递过去而不是等待窗口线程处理，
    /// 避免持锁的后台线程和 UI 线程互相等待。
    /// </summary>
    internal const uint SwpAsyncWindowPos = 0x4000;

    /// <summary>窗口位置变化后重新计算非客户区。</summary>
    internal const uint SwpFrameChanged = 0x0020;

    /// <summary>GWL_STYLE。</summary>
    internal const int GwlStyle = -16;

    internal const int WsCaption = 0x00C00000;
    internal const int WsThickFrame = 0x00040000;
    internal const int WsBorder = 0x00800000;

    /// <summary>DWMWA_BORDER_COLOR。</summary>
    internal const int DwmwaBorderColor = 34;

    /// <summary>DWMWA_COLOR_NONE：不绘制 DWM 边框。</summary>
    internal const uint DwmColorNone = 0xFFFFFFFE;

    /// <summary>DWMWA_COLOR_DEFAULT：恢复 DWM 默认边框。</summary>
    internal const uint DwmColorDefault = 0xFFFFFFFF;

    /// <summary>读取窗口原生样式。</summary>
    internal static int GetWindowStyle(IntPtr window) => GetWindowLong32(window, GwlStyle);

    /// <summary>写入窗口原生样式。</summary>
    internal static void SetWindowStyle(IntPtr window, int style) =>
        _ = SetWindowLong32(window, GwlStyle, style);

    /// <summary>样式修改后刷新非客户区。</summary>
    internal static bool ApplyWindowFrame(IntPtr window) =>
        SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);

    /// <summary>把当前系统光标强制设为标准箭头。</summary>
    internal static void SetArrowCursor()
    {
        var cursor = LoadCursor(IntPtr.Zero, 32512); // IDC_ARROW
        if (cursor != IntPtr.Zero)
        {
            _ = SetCursor(cursor);
        }
    }

    /// <summary>把当前系统光标强制设为系统禁止样式（IDC_NO）。</summary>
    internal static void SetNoCursor()
    {
        var cursor = LoadCursor(IntPtr.Zero, 32648); // IDC_NO
        if (cursor != IntPtr.Zero)
        {
            _ = SetCursor(cursor);
        }
    }

    /// <summary>
    /// 主鼠标键当前是否处于按下状态。
    /// 考虑系统「交换主要和次要鼠标按钮」设置：交换后主键是物理右键。
    /// </summary>
    internal static bool IsPrimaryMouseButtonDown()
    {
        const int smSwapButton = 23;
        var virtualKey = GetSystemMetrics(smSwapButton) == 0 ? 0x01 : 0x02;
        return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }

    /// <summary>取屏幕物理坐标处的窗口句柄。</summary>
    internal static IntPtr WindowFromPoint(int x, int y)
    {
        var point = new NativePoint { X = x, Y = y };
        return WindowFromPointNative(point);
    }

    /// <summary>判断窗口是否就是指定父窗口或它的子窗口。</summary>
    internal static bool IsWindowOrChild(IntPtr parent, IntPtr window) =>
        window != IntPtr.Zero
        && (window == parent || IsChild(parent, window));

    /// <summary>
    /// 让窗口对鼠标完全穿透。用于只做视觉反馈的提示 Popup，避免挡住下面的工具栏。
    /// </summary>
    internal static void SetWindowClickThrough(IntPtr window)
    {
        if (window == IntPtr.Zero)
        {
            return;
        }

        const int gwlExStyle = -20;
        const int wsExTransparent = 0x20;
        var style = GetWindowLong32(window, gwlExStyle);
        _ = SetWindowLong32(window, gwlExStyle, style | wsExTransparent);
    }

    /// <summary>设置 DWM 窗口边框颜色；旧系统不支持时返回 false。</summary>
    internal static bool SetDwmBorderColor(IntPtr window, uint color) =>
        DwmSetWindowAttribute(window, DwmwaBorderColor, ref color, sizeof(uint)) == 0;

    /// <summary>
    /// 设置窗口位置时不改变所有者窗口的 Z 序。
    /// </summary>
    internal const uint SwpNoOwnerZOrder = 0x0200;

    /// <summary>
    /// 取窗口在屏幕坐标系下的矩形（含边框）。
    /// </summary>
    internal static bool TryGetWindowRect(IntPtr window, out NativeRect rect)
    {
        if (window == IntPtr.Zero)
        {
            rect = default;
            return false;
        }

        return GetWindowRect(window, out rect);
    }

    /// <summary>
    /// 移动窗口到指定屏幕坐标，不改变尺寸与 Z 序。
    /// </summary>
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

    /// <summary>
    /// 把窗口移入/移出置顶带（WS_EX_TOPMOST）。
    ///
    /// 用 Win32 直接改而不是走 WPF 的 <c>Topmost</c> 依赖属性：
    /// 凭据框是模态的，UI 线程会卡在它的消息循环里，WPF 的 Dispatcher 派发不了
    /// 属性赋值；SetWindowPos 不经过 Dispatcher，任何时候都能立刻生效。
    /// </summary>
    internal static bool SetWindowTopmost(IntPtr window, bool topmost, bool async = false)
    {
        var flags = SwpNoMove | SwpNoSize | SwpNoActivate;
        if (async)
        {
            flags |= SwpAsyncWindowPos;
        }

        return SetWindowPos(
            window,
            topmost ? HwndTopmost : HwndNotopmost,
            0,
            0,
            0,
            0,
            flags);
    }

    /// <summary>
    /// 请求把窗口设为前台窗口。
    /// </summary>
    internal static bool SetForegroundWindow(IntPtr window) => SetForegroundWindowCore(window);

    /// <summary>
    /// 按 <paramref name="command"/> 显示窗口（例如 <see cref="SwRestore"/>）。
    /// </summary>
    internal static bool ShowWindow(IntPtr window, int command) => ShowWindowCore(window, command);

    /// <summary>
    /// 把窗口提到所在 Z 序带的顶部（不会越过置顶窗口）。
    /// </summary>
    internal static bool BringWindowToTop(IntPtr window) => BringWindowToTopCore(window);

    /// <summary>
    /// 窗口句柄是否仍然有效。
    /// </summary>
    internal static bool IsWindow(IntPtr window) => window != IntPtr.Zero && IsWindowCore(window);

    /// <summary>
    /// 按窗口类名查找顶层窗口，找不到返回 <see cref="IntPtr.Zero"/>。
    /// </summary>
    /// <param name="className">窗口类名。</param>
    /// <param name="titleContains">可选的标题关键字，用于区分同类的不同窗口。</param>
    internal static IntPtr FindWindowByClassName(string className, string? titleContains = null, int? processId = null)
    {
        if (string.IsNullOrEmpty(className))
        {
            return IntPtr.Zero;
        }

        var found = IntPtr.Zero;
        _ = EnumWindows(
            (window, _) =>
            {
                if (!IsWindowVisible(window))
                {
                    return true;
                }

                var buffer = new StringBuilder(256);
                _ = GetClassName(window, buffer, buffer.Capacity);
                if (!string.Equals(buffer.ToString(), className, StringComparison.Ordinal))
                {
                    return true;
                }

                // 只认指定进程的窗口：`#32770` 这类通用类名同时属于别的程序
                // （mstsc、OneDrive、VPN 客户端……），不过滤会把本程序的凭据填到别人框里。
                if (processId is not null)
                {
                    GetWindowThreadProcessId(window, out var windowProcessId);
                    if (windowProcessId != processId.Value)
                    {
                        return true;
                    }
                }

                if (titleContains is not null)
                {
                    var title = new StringBuilder(256);
                    _ = GetWindowText(window, title, title.Capacity);
                    if (!title.ToString().Contains(titleContains, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                found = window;
                return false;
            },
            IntPtr.Zero);

        return found;
    }

    /// <summary>
    /// 取窗口所在显示器的完整矩形（含任务栏区域），单位是物理像素。
    ///
    /// 全屏要用显示器全区域而不是工作区：工作区已经扣掉了任务栏，
    /// 用它做全屏会留一条任务栏的位置，看起来就不是全屏。
    /// </summary>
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

    /// <summary>
    /// 取鼠标在屏幕坐标系下的位置（物理像素）。
    /// </summary>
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maximumLength);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int maximumLength);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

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

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursor(IntPtr instance, int cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern IntPtr WindowFromPointNative(NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr window, int index, int value);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr window,
        int attribute,
        ref uint value,
        int size);

    // 注意 EntryPoint：C# 方法名带了 Core 后缀避免与上面的包装方法重名，
    // 但原生入口没有这个后缀，必须显式指回 user32.dll 里的真实名字。
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindowCore(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowCore(IntPtr window, int command);

    [DllImport("user32.dll", EntryPoint = "BringWindowToTop")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTopCore(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "IsWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowCore(IntPtr window);

    /// <summary>
    /// 屏幕坐标矩形。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRect
    {
        /// <summary>左边界。</summary>
        public int Left;

        /// <summary>上边界。</summary>
        public int Top;

        /// <summary>右边界。</summary>
        public int Right;

        /// <summary>下边界。</summary>
        public int Bottom;
    }
}

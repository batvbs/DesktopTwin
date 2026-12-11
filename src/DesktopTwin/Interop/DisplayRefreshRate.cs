using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopTwin.Interop;

internal static class DisplayRefreshRate
{
    internal static int? Primary => Read(Screen.PrimaryScreen?.DeviceName);

    internal static int? ForWindow(nint window) =>
        window != 0 ? Read(Screen.FromHandle(window).DeviceName) : null;

    private static int? Read(string? device)
    {
        if (string.IsNullOrEmpty(device))
            return null;

        var mode = new DisplayMode { Size = 220 };
        return EnumDisplaySettings(device, -1, ref mode) && mode.Frequency > 1
            ? mode.Frequency : null;
    }

    // DEVMODEW 大小与以下字段的偏移在 x86/x64 一致。
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(184)] public int Frequency;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNumber, ref DisplayMode mode);
}

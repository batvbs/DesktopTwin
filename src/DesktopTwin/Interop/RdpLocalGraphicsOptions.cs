using System;
using System.Runtime.InteropServices;
using DesktopTwin.Services;

namespace DesktopTwin.Interop;

internal static class RdpLocalGraphicsOptions
{
    internal readonly record struct Acceptance(bool FrameBuffer, bool HardwareDecoding);

    internal static Acceptance Apply(Action<string, bool> write, bool enabled = true)
    {
        bool TryWrite(string property)
        {
            try
            {
                write(property, enabled);
                return true;
            }
            catch (Exception exception) when (exception is COMException or MissingMemberException
                                                  or InvalidCastException or ArgumentException)
            {
                AppLog.Warn($"RDP 可选图形属性 {property} 不被接受，继续连接。", exception);
                return false;
            }
        }

        return new Acceptance(TryWrite("EnableFrameBufferRedirection"), TryWrite("EnableHardwareMode"));
    }
}

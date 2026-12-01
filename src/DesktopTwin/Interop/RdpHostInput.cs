using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DrawingSize = System.Drawing.Size;

namespace DesktopTwin.Interop;

/// <summary>
/// 一次 RDP 鼠标事件。坐标仍是分身桌面坐标，由这里映射到 RDP 输入窗口。
/// </summary>
internal readonly record struct RdpMouseEvent(RdpMouseMessage Message, int X, int Y, int WheelDelta = 0);

/// <summary>
/// 通过宿主会话的 SendInput 把输入送进 RDP 控件。
///
/// RDP 控件不是普通窗口：PostMessage 的 WM_MOUSE*/WM_KEY* 不会被转换成
/// RDP 协议事件，SendKeys 又要求控件处于活动状态。真正可靠的方式是把
/// 输入注入宿主的输入队列，让 RDP 客户端的输入窗口/钩子按真实用户输入处理，
/// 再由 RDP 协议送进子会话。这样仍然绕过了子会话的 UIPI，可以操作
/// 以管理员身份运行的窗口。
/// </summary>
internal static class RdpHostInput
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseWheel = 0x0800;
    private const uint MouseHWheel = 0x1000;
    private const uint MouseAbsolute = 0x8000;
    private const uint MouseVirtualDesk = 0x4000;

    private const uint KeyExtended = 0x0001;
    private const uint KeyUp = 0x0002;
    private const uint KeyScanCode = 0x0008;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private static readonly int InputSize = Marshal.SizeOf(typeof(NativeInput));

    public static bool TrySendMouse(
        DrawingSize desktopSize,
        IntPtr rdpHostWindow,
        IReadOnlyList<RdpMouseEvent> events)
    {
        if (events.Count == 0)
        {
            return true;
        }

        var inputs = new NativeInput[events.Count];
        for (var index = 0; index < events.Count; index++)
        {
            var item = events[index];
            if (!TryMapPoint(
                    desktopSize,
                    rdpHostWindow,
                    item.X,
                    item.Y,
                    out var normalizedX,
                    out var normalizedY))
            {
                return false;
            }

            var flags = MouseAbsolute | MouseVirtualDesk;
            var mouseData = 0;
            switch (item.Message)
            {
                case RdpMouseMessage.Move:
                    flags |= MouseMove;
                    break;
                case RdpMouseMessage.LeftDown:
                    flags |= MouseMove | MouseLeftDown;
                    break;
                case RdpMouseMessage.LeftUp:
                    flags |= MouseMove | MouseLeftUp;
                    break;
                case RdpMouseMessage.RightDown:
                    flags |= MouseMove | MouseRightDown;
                    break;
                case RdpMouseMessage.RightUp:
                    flags |= MouseMove | MouseRightUp;
                    break;
                case RdpMouseMessage.MiddleDown:
                    flags |= MouseMove | MouseMiddleDown;
                    break;
                case RdpMouseMessage.MiddleUp:
                    flags |= MouseMove | MouseMiddleUp;
                    break;
                case RdpMouseMessage.VerticalWheel:
                    flags |= MouseWheel;
                    mouseData = item.WheelDelta;
                    break;
                case RdpMouseMessage.HorizontalWheel:
                    flags |= MouseHWheel;
                    mouseData = item.WheelDelta;
                    break;
                default:
                    return false;
            }

            inputs[index] = new NativeInput
            {
                Type = InputMouse,
                Union = new NativeInputUnion
                {
                    Mouse = new NativeMouseInput
                    {
                        Dx = normalizedX,
                        Dy = normalizedY,
                        MouseData = unchecked((uint)mouseData),
                        Flags = flags
                    }
                }
            };
        }

        return SendInputs(inputs);
    }

    public static bool TrySendKeys(IReadOnlyList<RdpKeyStroke> strokes)
    {
        if (strokes.Count == 0)
        {
            return true;
        }

        var inputs = new NativeInput[strokes.Count];
        for (var index = 0; index < strokes.Count; index++)
        {
            var stroke = strokes[index];
            var flags = KeyScanCode;
            if (stroke.Extended)
            {
                flags |= KeyExtended;
            }

            if (stroke.IsKeyUp)
            {
                flags |= KeyUp;
            }

            inputs[index] = new NativeInput
            {
                Type = InputKeyboard,
                Union = new NativeInputUnion
                {
                    Keyboard = new NativeKeyboardInput
                    {
                        ScanCode = checked((ushort)stroke.ScanCode),
                        Flags = flags
                    }
                }
            };
        }

        return SendInputs(inputs);
    }

    private static bool TryMapPoint(
        DrawingSize desktopSize,
        IntPtr rdpHostWindow,
        int x,
        int y,
        out int normalizedX,
        out int normalizedY)
    {
        normalizedX = 0;
        normalizedY = 0;
        if (!ChildSessionNativeMethods.TryGetRdpInputWindowClientRect(
                rdpHostWindow,
                out var left,
                out var top,
                out var width,
                out var height)
            || !RdpInputCoordinates.TryMap(
                x,
                y,
                desktopSize.Width,
                desktopSize.Height,
                width,
                height,
                out var clientX,
                out var clientY))
        {
            return false;
        }

        var virtualLeft = GetSystemMetrics(SmXVirtualScreen);
        var virtualTop = GetSystemMetrics(SmYVirtualScreen);
        var virtualWidth = GetSystemMetrics(SmCxVirtualScreen);
        var virtualHeight = GetSystemMetrics(SmCyVirtualScreen);
        if (virtualWidth <= 1 || virtualHeight <= 1)
        {
            return false;
        }

        var screenX = left + clientX;
        var screenY = top + clientY;
        normalizedX = (int)(((long)(screenX - virtualLeft) * 65535) / (virtualWidth - 1));
        normalizedY = (int)(((long)(screenY - virtualTop) * 65535) / (virtualHeight - 1));
        normalizedX = Math.Clamp(normalizedX, 0, 65535);
        normalizedY = Math.Clamp(normalizedY, 0, 65535);
        return true;
    }

    private static bool SendInputs(NativeInput[] inputs)
    {
        var sent = SendInputNative((uint)inputs.Length, inputs, InputSize);
        return sent == inputs.Length;
    }

    [DllImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
    private static extern uint SendInputNative(
        uint inputCount,
        NativeInput[] inputs,
        int inputSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        internal uint Type;
        internal NativeInputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)]
        internal NativeMouseInput Mouse;

        [FieldOffset(0)]
        internal NativeKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        internal int Dx;
        internal int Dy;
        internal uint MouseData;
        internal uint Flags;
        internal uint Time;
        internal IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        internal ushort VirtualKey;
        internal ushort ScanCode;
        internal uint Flags;
        internal uint Time;
        internal IntPtr ExtraInfo;
    }
}

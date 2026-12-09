using System;
using System.Drawing;
using System.Windows.Forms;
using DesktopTwin.Input;
using DesktopTwin.Services;

namespace DesktopTwin.Interop;

internal sealed class RelativeMouseCapture(Func<InputPacket, bool> send, Action<int, int, bool> observe, Action? releasePointer = null) : NativeWindow, IMessageFilter, IDisposable
{
    private readonly Action _releasePointer = releasePointer ?? (static () => { });
    private readonly RawMouseDeltas _deltas = new();
    private RawMouseNative.Device? _previousRegistration;
    private WindowNativeMethods.NativeRect _clip;
    private bool _ownsClip;
    private nint _inputWindow;
    private nint _surface;
    private bool _filterAttached;
    private bool _restorePending;
    private nint _registrationWindow;
    private uint _legacyButtons;
    private bool _observedPending;
    private nint _observedHwnd;
    private int _observedMsg;
    private nint _observedWParam;
    private nint _observedLParam;
    internal bool HasLegacyButtons => _legacyButtons != 0;
    internal void ClearLegacyButtons() => _legacyButtons = 0;
    internal bool Active { get; private set; }

    internal bool Observe(nint inputWindow, nint surface)
    {
        var replaced = _inputWindow != inputWindow;
        if (replaced)
        {
            if (Active) _releasePointer();
            Detach();
        }
        else if (!Active && Handle != 0)
        {
            // 在下一次同步时解绑，避免在正在分发的原生消息里改动窗口过程。
            ReleaseHandle();
            _observedPending = false;
        }

        _inputWindow = inputWindow;
        _surface = surface;
        if (!_filterAttached)
        {
            Application.AddMessageFilter(this);
            _filterAttached = true;
        }
        return replaced;
    }
    internal void Start(nint inputWindow, WindowNativeMethods.NativeRect bounds)
    {
        if (_inputWindow != inputWindow || inputWindow == 0)
            throw new InvalidOperationException("Observe the RDP surface before capturing it.");
        if (Active) return;
        // 上一次恢复可能失败，或已由其他组件接管注册；先解决旧状态，
        // 再保存当前注册作为本次捕获的恢复目标。
        if (_restorePending)
        {
            Stop();
            if (_restorePending)
            {
                throw new InvalidOperationException("Previous raw input registration could not be restored.");
            }
        }
        // 上一次恢复失败时保留原始注册信息，不能被这次的接管覆盖。
        if (!_restorePending) _previousRegistration = RawMouseNative.RegisteredMouse();
        try
        {
            // 只有真正处理相对鼠标时才接管原生窗口过程。
            if (Handle == 0)
                AssignHandle(inputWindow);
            RawMouseNative.Register(new RawMouseNative.Device { Page = 1, Usage = 2, Window = inputWindow });
            // Register 成功后才记录目标窗口并标记活动；失败时保留旧的
            // _registrationWindow，让 Stop/Detach 仍能回滚原注册。
            _registrationWindow = inputWindow;
            Active = true;
            _deltas.Reset();
            ConstrainCenter(bounds);
        }
        catch
        {
            if (Active) Stop();
            throw;
        }
    }
    internal void ConstrainCenter(WindowNativeMethods.NativeRect bounds)
    {
        var x = bounds.Left + (bounds.Right - bounds.Left) / 2;
        var y = bounds.Top + (bounds.Bottom - bounds.Top) / 2;
        var center = new WindowNativeMethods.NativeRect
        {
            Left = x, Top = y, Right = x + 1, Bottom = y + 1
        };

        if (OwnsCurrentClip(center))
            return;

        ReleaseConfinement();
        CursorInput.MoveTo(x, y);
        if (!SetClip(center)) throw new System.ComponentModel.Win32Exception();
    }

    // 普通 RDP 鼠标维持绝对坐标。只限制可活动区域，不把光标移动到中心。
    internal bool TryConstrainViewport(WindowNativeMethods.NativeRect bounds)
    {
        if (OwnsCurrentClip(bounds) || SetClip(bounds))
            return true;

        ReleaseConfinement();
        return false;
    }

    private bool OwnsCurrentClip(WindowNativeMethods.NativeRect bounds) =>
        _ownsClip && SameClip(_clip, bounds) && RawMouseNative.GetClipCursor(out var current)
        && SameClip(current, _clip);

    private bool SetClip(WindowNativeMethods.NativeRect bounds)
    {
        if (!RawMouseNative.ClipCursor(ref bounds))
            return false;

        _clip = bounds;
        _ownsClip = true;
        return true;
    }

    private static bool SameClip(WindowNativeMethods.NativeRect first, WindowNativeMethods.NativeRect second) =>
        first.Left == second.Left && first.Top == second.Top
        && first.Right == second.Right && first.Bottom == second.Bottom;
    private void ReleaseConfinement()
    {
        if (!_ownsClip) return;
        if (!RawMouseNative.GetClipCursor(out var current))
        {
            // 读不到当前裁剪区就无法确认状态，保留所有权等下次重试。
            return;
        }
        if (!SameClip(current, _clip))
        {
            // 已被别的程序替换，不再归我们所有。
            _ownsClip = false;
            return;
        }
        // 释放失败时保留所有权，Stop/Detach 会再次尝试。
        if (RawMouseNative.ReleaseClip(0)) _ownsClip = false;
    }
    internal void Stop()
    {
        ReleaseConfinement();
        if (Active)
        {
            _restorePending = true;
            Active = false;
            _deltas.Reset();
        }
        if (!_restorePending) return;
        try
        {
            var registered = RawMouseNative.RegisteredMouse();
            if (registered?.Window == _registrationWindow)
            {
                RawMouseNative.Register(_previousRegistration ?? new RawMouseNative.Device { Page = 1, Usage = 2, Flags = 1 });
                _restorePending = false;
                _registrationWindow = 0;
            }
            else
            {
                // 别的窗口已经接管注册，恢复目标不存在了。
                _restorePending = false;
                _registrationWindow = 0;
            }
        }
        catch (Exception error)
        {
            // 保留 _restorePending，Stop/Detach 后续还能重试。
            AppLog.Warn("恢复原有鼠标注册失败。", error);
        }
    }
    internal void Detach()
    {
        Stop();
        if (_filterAttached) Application.RemoveMessageFilter(this);
        _filterAttached = false;
        _inputWindow = 0;
        _surface = 0;
        _observedPending = false;
        ClearLegacyButtons();
        if (Handle != 0) ReleaseHandle();
    }
    public bool PreFilterMessage(ref Message message)
    {
        if (_surface == 0 || (message.HWnd != _surface && !RawMouseNative.IsChild(_surface, message.HWnd))) return false;
        var alt = RawMouseNative.GetKeyState(0x12) < 0;
        if (Active && alt && ButtonNumber(message) != 0)
        {
            // 第一个因 Alt 交给原生 RDP 的鼠标按键事件之前结束相对捕获，
            // 并通知接收端释放仍按住的指针，避免按下/抬起走两条输入路径。
            _releasePointer();
            Stop();
        }

        ObserveMessage(message, alt);
        var consumed = Active && !alt && TryHandleRelativeMouse(message);
        // 未消费的消息还会走到 WndProc；记下它，避免同一条消息被观察两次。
        // 已消费的消息不会进入 WndProc，不能留作待匹配项。
        _observedPending = !consumed && Handle == message.HWnd;
        if (_observedPending)
        {
            _observedHwnd = message.HWnd;
            _observedMsg = message.Msg;
            _observedWParam = message.WParam;
            _observedLParam = message.LParam;
        }
        return consumed;
    }

    private bool ConsumePendingObservation(Message message)
    {
        if (!_observedPending
            || message.HWnd != _observedHwnd
            || message.Msg != _observedMsg
            || message.WParam != _observedWParam
            || message.LParam != _observedLParam)
        {
            _observedPending = false;
            return false;
        }

        _observedPending = false;
        return true;
    }
    private void ObserveMessage(Message message, bool alt)
    {
        if (!Active)
        {
            if (message.Msg == 0x200)
                _legacyButtons = ((uint)message.WParam & 3) | (((uint)message.WParam & 0x70) >> 2);
            var button = ButtonNumber(message);
            if (button != 0)
                TrackNativeButton(1u << (button - 1), IsButtonUp(message.Msg));
        }
        if (message.Msg is 0x100 or 0x101 or 0x104 or 0x105 || CaptureReleaseGesture.IsCaptureClick(message.Msg))
            observe(message.Msg, (int)message.WParam, alt);
    }
    protected override void WndProc(ref Message message)
    {
        var alt = RawMouseNative.GetKeyState(0x12) < 0;
        if (Active && alt && ButtonNumber(message) != 0)
        {
            // 同步 SendMessage 不会经过 PreFilterMessage；这里也必须先结束
            // 相对捕获，避免按下走原生、抬起走相对输入。
            _releasePointer();
            Stop();
        }

        // 经过消息过滤器的消息已在 PreFilterMessage 观察过；只有没经过
        // 过滤器的消息（例如同步 SendMessage）才在这里补观察。
        var passedFilter = ConsumePendingObservation(message);
        if (!passedFilter) ObserveMessage(message, alt);
        if (!Active) { base.WndProc(ref message); return; }
        if (alt)
        {
            ReleaseConfinement();
            // Alt 期间原生 RDP 接管，WM_INPUT 不再进入下面的相对位移计算。
            // 必须同步丢弃旧基准，否则松开 Alt 后第一条绝对定位输入会把
            // Alt 前后的坐标差当成一次相对移动发给远端。
            _deltas.Reset();
        }
        if (message.Msg == 0xFF && !alt)
        {
            if (RawMouseNative.Read(message.LParam, out var packet))
            {
                var area = (packet.Mouse.Flags & 2) != 0 ? SystemInformation.VirtualScreen : Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
                var delta = _deltas.Read(packet.Header.Device, packet.Mouse.Flags,
                    packet.Mouse.X, packet.Mouse.Y, area.Width, area.Height);
                if (delta != (0, 0)) SendOrStop(new InputPacket(InputOperation.Move, delta.X, delta.Y));
            }
            message.Result = RawMouseNative.DefWindowProc(message.HWnd, (uint)message.Msg, message.WParam, message.LParam);
            return;
        }
        if (!passedFilter && !alt && TryHandleRelativeMouse(message))
        {
            message.Result = message.Msg is 0x20B or 0x20C or 0x20D ? new IntPtr(1) : IntPtr.Zero;
            return;
        }
        base.WndProc(ref message);
    }
    internal bool TryHandleRelativeMouse(Message message)
    {
        if (message.Msg == 0x200) return true;
        if (message.Msg is 0x20A or 0x20E)
        {
            return SendOrStop(new InputPacket(InputOperation.Wheel, message.Msg == 0x20A ? 0 : 1,
                (short)((long)message.WParam >> 16)));
        }

        var button = ButtonNumber(message);
        if (button == 0) return false;
        var bit = 1u << (button - 1);
        var up = IsButtonUp(message.Msg);
        // 开始拖动后才隐藏光标时，原生 RDP 仍负责这次按键的抬起。
        if ((_legacyButtons & bit) == 0 && SendOrStop(new InputPacket(InputOperation.Button, button, up ? 0 : 1)))
            return true;

        TrackNativeButton(bit, up);
        return false;
    }

    private bool SendOrStop(InputPacket packet)
    {
        if (send(packet)) return true;
        _releasePointer();
        Stop();
        return false;
    }

    private void TrackNativeButton(uint bit, bool up)
    {
        if (up) _legacyButtons &= ~bit;
        else _legacyButtons |= bit;
    }
    private static bool IsButtonUp(int message) => message is 0x202 or 0x205 or 0x208 or 0x20C;
    private static int ButtonNumber(Message message) => message.Msg switch
        {
            >= 0x201 and <= 0x203 => 1, >= 0x204 and <= 0x206 => 2, >= 0x207 and <= 0x209 => 3,
            >= 0x20B and <= 0x20D => 3 + (int)(((long)message.WParam >> 16) & 0xFFFF), _ => 0
        };
    public void Dispose() => Detach();
}

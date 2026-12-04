using System;
using System.Drawing;
using System.Windows.Forms;
using DesktopTwin.Input;
using DesktopTwin.Services;

namespace DesktopTwin.Interop;

internal sealed class RelativeMouseCapture(Func<InputPacket, bool> send, Action<int, int, bool> observe) : NativeWindow, IMessageFilter, IDisposable
{
    private readonly RawMouseDeltas _deltas = new();
    private RawMouseNative.Device? _previousRegistration;
    private WindowNativeMethods.NativeRect _clip;
    private bool _ownsClip;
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
    internal long RawMoves { get; private set; }
    internal long ObservedClicks { get; private set; }
    internal long ObservedKeys { get; private set; }

    internal void Observe(nint inputWindow, nint surface)
    {
        if (Handle != inputWindow)
        {
            Detach();
            AssignHandle(inputWindow);
        }
        _surface = surface;
        if (_filterAttached) return;
        Application.AddMessageFilter(this);
        _filterAttached = true;
    }
    internal void Start(nint inputWindow, WindowNativeMethods.NativeRect bounds)
    {
        if (Handle != inputWindow) throw new InvalidOperationException("Observe the RDP surface before capturing it.");
        if (Active) return;
        // 上一次恢复失败时保留原始注册信息，不能被这次的接管覆盖。
        if (!_restorePending) _previousRegistration = RawMouseNative.RegisteredMouse();
        _registrationWindow = inputWindow;
        Active = true;
        try
        {
            RawMouseNative.Register(new RawMouseNative.Device { Page = 1, Usage = 2, Window = inputWindow });
            _deltas.Reset();
            Constrain(bounds);
        }
        catch { Stop(); throw; }
    }
    internal void Constrain(WindowNativeMethods.NativeRect bounds)
    {
        var x = bounds.Left + (bounds.Right - bounds.Left) / 2;
        var y = bounds.Top + (bounds.Bottom - bounds.Top) / 2;
        // 目标点没变也要确认裁剪区仍是我们设的；别的程序可能已经改掉它。
        if (_ownsClip && _clip.Left == x && _clip.Top == y
            && RawMouseNative.GetClipCursor(out var current)
            && current.Left == _clip.Left && current.Top == _clip.Top
            && current.Right == _clip.Right && current.Bottom == _clip.Bottom)
        {
            return;
        }
        ReleaseConfinement();
        _clip = new WindowNativeMethods.NativeRect { Left = x, Top = y, Right = x + 1, Bottom = y + 1 };
        DiagnosticInput.MoveTo(x, y);
        if (!RawMouseNative.ClipCursor(ref _clip)) throw new System.ComponentModel.Win32Exception();
        _ownsClip = true;
    }
    private void ReleaseConfinement()
    {
        if (!_ownsClip) return;
        if (!RawMouseNative.GetClipCursor(out var current))
        {
            // 读不到当前裁剪区就无法确认状态，保留所有权等下次重试。
            return;
        }
        if (current.Left != _clip.Left || current.Top != _clip.Top
            || current.Right != _clip.Right || current.Bottom != _clip.Bottom)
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
        _surface = 0;
        _observedPending = false;
        ClearLegacyButtons();
        if (Handle != 0) ReleaseHandle();
    }
    public bool PreFilterMessage(ref Message message)
    {
        if (_surface == 0 || (message.HWnd != _surface && !RawMouseNative.IsChild(_surface, message.HWnd))) return false;
        var alt = RawMouseNative.GetAsyncKeyState(0x12) < 0;
        ObserveMessage(message, alt);
        var consumed = Active && !alt && FilterMouse(message);
        // 未消费的消息还会走到 WndProc；记下它，避免同一条消息被观察两次。
        // 已消费的消息不会进入 WndProc，不能留作待匹配项。
        _observedPending = !consumed;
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
            {
                var bit = 1u << (button - 1);
                if (IsButtonUp(message.Msg)) _legacyButtons &= ~bit;
                else _legacyButtons |= bit;
            }
        }
        if (message.Msg is 0x201 or 0x203) ObservedClicks++;
        if (message.Msg is 0x100 or 0x101 or 0x104 or 0x105) ObservedKeys++;
        if (message.Msg is 0x100 or 0x101 or 0x104 or 0x105 or 0x201 or 0x203)
            observe(message.Msg, (int)message.WParam, alt);
    }
    protected override void WndProc(ref Message message)
    {
        var alt = RawMouseNative.GetAsyncKeyState(0x12) < 0;
        // 经过消息过滤器的消息已在 PreFilterMessage 观察过；只有没经过
        // 过滤器的消息（例如同步 SendMessage）才在这里补观察。
        if (!ConsumePendingObservation(message)) ObserveMessage(message, alt);
        if (!Active) { base.WndProc(ref message); return; }
        if (alt) ReleaseConfinement();
        if (message.Msg == 0xFF && !alt)
        {
            if (RawMouseNative.Read(message.LParam, out var packet))
            {
                var area = (packet.Mouse.Flags & 2) != 0 ? SystemInformation.VirtualScreen : Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
                var delta = _deltas.Read(packet.Header.Device, packet.Mouse.Flags,
                    packet.Mouse.X, packet.Mouse.Y, area.Width, area.Height);
                if (delta != (0, 0)) { RawMoves++; send(new InputPacket(InputOperation.Move, delta.X, delta.Y)); }
            }
            message.Result = RawMouseNative.DefWindowProc(message.HWnd, (uint)message.Msg, message.WParam, message.LParam);
            return;
        }
        if (!alt && FilterMouse(message)) { message.Result = 0; return; }
        base.WndProc(ref message);
    }
    private bool FilterMouse(Message message)
    {
        if (message.Msg == 0x200) return true;
        if (message.Msg is 0x20A or 0x20E)
        {
            send(new InputPacket(InputOperation.Wheel, message.Msg == 0x20A ? 0 : 1, (short)((long)message.WParam >> 16)));
            return true;
        }
        var button = ButtonNumber(message);
        if (button == 0) return false;
        send(new InputPacket(InputOperation.Button, button, IsButtonUp(message.Msg) ? 0 : 1));
        return true;
    }
    private static bool IsButtonUp(int message) => message is 0x202 or 0x205 or 0x208 or 0x20C;
    private static int ButtonNumber(Message message) => message.Msg switch
        {
            >= 0x201 and <= 0x203 => 1, >= 0x204 and <= 0x206 => 2, >= 0x207 and <= 0x209 => 3,
            >= 0x20B and <= 0x20D => 3 + (int)(((long)message.WParam >> 16) & 0xFFFF), _ => 0
        };
    public void Dispose() => Detach();
}

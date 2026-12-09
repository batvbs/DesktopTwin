using System.Collections.Generic;

namespace DesktopTwin.Input;

internal sealed class CaptureReleaseGesture
{
    private readonly HashSet<int> _altKeys = [];
    private readonly HashSet<int> _controlKeys = [];
    private bool _physicalAlt;
    private bool _physicalControl;
    internal bool Released { get; private set; }

    private bool AltHeld => _physicalAlt || _altKeys.Count != 0;
    private bool ControlHeld => _physicalControl || _controlKeys.Count != 0;

    internal void ObserveModifiers(bool alt, bool control)
    {
        _physicalAlt = alt;
        _physicalControl = control;
        if (!alt) _altKeys.Clear();
        if (!control) _controlKeys.Clear();
        if (alt && control) Released = true;
    }

    internal void ObserveMessage(int message, int key, bool physicalAlt)
    {
        if (message is 0x100 or 0x104 or 0x101 or 0x105)
        {
            var down = message is 0x100 or 0x104;
            if (key is 0x12 or 0xA4 or 0xA5)
            {
                if (down) _altKeys.Add(key);
                else _altKeys.Remove(key);
                _physicalAlt = _altKeys.Count != 0;
            }

            if (key is 0x11 or 0xA2 or 0xA3)
            {
                if (down) _controlKeys.Add(key);
                else _controlKeys.Remove(key);
                _physicalControl = _controlKeys.Count != 0;
            }

            if (AltHeld && ControlHeld) Released = true;
        }
        if (IsCaptureClick(message) && !AltHeld && !physicalAlt) Released = false;
    }

    internal static bool IsCaptureClick(int message) =>
        message is 0x201 or 0x203 or 0x204 or 0x206 or 0x207 or 0x209 or 0x20B or 0x20D;

    internal void ClearModifiers()
    {
        _physicalAlt = false;
        _physicalControl = false;
        _altKeys.Clear();
        _controlKeys.Clear();
    }
}

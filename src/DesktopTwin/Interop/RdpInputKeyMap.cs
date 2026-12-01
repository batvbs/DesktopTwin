using System;
using System.Collections.Generic;
using System.Text;

namespace DesktopTwin.Interop;

/// <summary>
/// 一个准备交给 RDP ActiveX <c>SendKeys</c> 的扫描码事件。
/// </summary>
internal readonly record struct RdpKeyStroke(int ScanCode, bool Extended, bool IsKeyUp);

/// <summary>
/// RDP 输入窗口可接收的鼠标消息种类。
/// </summary>
internal enum RdpMouseMessage
{
    Move,
    LeftDown,
    LeftUp,
    RightDown,
    RightUp,
    MiddleDown,
    MiddleUp,
    VerticalWheel,
    HorizontalWheel
}

/// <summary>
/// 鼠标按钮到 RDP 消息/键状态的映射。
/// </summary>
internal static class RdpMouseButtons
{
    public static bool TryResolve(
        string button,
        out RdpMouseMessage down,
        out RdpMouseMessage up,
        out int keyState)
    {
        down = RdpMouseMessage.LeftDown;
        up = RdpMouseMessage.LeftUp;
        keyState = RdpActiveXHost.MouseKeyLeft;
        if (string.IsNullOrWhiteSpace(button)
            || string.Equals(button, "left", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(button, "right", StringComparison.OrdinalIgnoreCase))
        {
            down = RdpMouseMessage.RightDown;
            up = RdpMouseMessage.RightUp;
            keyState = RdpActiveXHost.MouseKeyRight;
            return true;
        }

        if (string.Equals(button, "middle", StringComparison.OrdinalIgnoreCase))
        {
            down = RdpMouseMessage.MiddleDown;
            up = RdpMouseMessage.MiddleUp;
            keyState = RdpActiveXHost.MouseKeyMiddle;
            return true;
        }

        return false;
    }
}

/// <summary>
/// 分身桌面坐标到 RDP 输入窗口客户区坐标的映射。
/// </summary>
internal static class RdpInputCoordinates
{
    /// <summary>
    /// 按 RDP 控件实际客户区尺寸缩放坐标。分身桌面可能被智能缩放，
    /// 1:1 时两个尺寸相同，映射退化为直接使用原坐标。
    /// </summary>
    public static bool TryMap(
        int x,
        int y,
        int desktopWidth,
        int desktopHeight,
        int clientWidth,
        int clientHeight,
        out int clientX,
        out int clientY)
    {
        clientX = 0;
        clientY = 0;
        if (desktopWidth <= 0
            || desktopHeight <= 0
            || clientWidth <= 0
            || clientHeight <= 0
            || x < 0
            || y < 0
            || x >= desktopWidth
            || y >= desktopHeight)
        {
            return false;
        }

        var mappedX = (long)x * clientWidth / desktopWidth;
        var mappedY = (long)y * clientHeight / desktopHeight;
        clientX = (int)Math.Clamp(mappedX, 0, clientWidth - 1);
        clientY = (int)Math.Clamp(mappedY, 0, clientHeight - 1);
        return true;
    }
}

/// <summary>
/// 键名/文本到 RDP 扫描码的映射。
///
/// RDP 的 <c>SendKeys</c> 只接受扫描码，不接受 Unicode 字符。因此键盘文本
/// 走 RDP 通道时只支持当前键盘布局下的 ASCII 字符；中文等字符必须回到分身端
/// 代理的 <c>SendInput</c>（UNICODE 注入）。
/// </summary>
internal static class RdpInputKeyMap
{
    private const int ScanEscape = 0x01;
    private const int ScanEnter = 0x1C;
    private const int ScanTab = 0x0F;
    private const int ScanSpace = 0x39;
    private const int ScanBackspace = 0x0E;
    private const int ScanLeftShift = 0x2A;
    private const int ScanLeftCtrl = 0x1D;
    private const int ScanLeftAlt = 0x38;
    private const int ScanLeftWin = 0x5B;

    // 这些表必须在 NamedKeys/TextCharacters 之前初始化：后两者的构建函数会读取它们。
    private static readonly int[] LetterScanCodes =
    [
        0x1E, 0x30, 0x2E, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24,
        0x25, 0x26, 0x32, 0x31, 0x18, 0x19, 0x10, 0x13, 0x1F, 0x14,
        0x16, 0x2F, 0x11, 0x2D, 0x15, 0x2C
    ];

    private static readonly int[] NumpadScanCodes =
    [
        0x52, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49
    ];

    private static readonly Dictionary<string, (int ScanCode, bool Extended)> NamedKeys =
        BuildNamedKeys();

    private static readonly Dictionary<char, (int ScanCode, bool Shift)> TextCharacters =
        BuildTextCharacters();

    public static bool TryGetNamedKey(string name, out int scanCode, out bool extended)
    {
        scanCode = 0;
        extended = false;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return NamedKeys.TryGetValue(Normalize(name), out var key)
               && Set(key, out scanCode, out extended);
    }

    /// <summary>
    /// 把 <c>desktop_keyboard_key</c> 的参数转换成扫描码事件。
    /// </summary>
    public static bool TryBuildKeyStrokes(
        string key,
        string action,
        int repeat,
        out List<RdpKeyStroke> strokes,
        out string? error)
    {
        strokes = new List<RdpKeyStroke>();
        error = null;
        if (!TryGetNamedKey(key, out var scanCode, out var extended))
        {
            error = $"RDP 通道不认识键名 {key}。";
            return false;
        }

        var repeatCount = Math.Clamp(repeat, 1, 100);
        var keyUp = string.Equals(action, "up", StringComparison.OrdinalIgnoreCase);
        var keyDown = string.Equals(action, "down", StringComparison.OrdinalIgnoreCase);
        if (!keyUp && !keyDown && !string.Equals(action, "press", StringComparison.OrdinalIgnoreCase))
        {
            error = "action 必须是 press、down 或 up。";
            return false;
        }

        for (var index = 0; index < repeatCount; index++)
        {
            if (!keyUp)
            {
                strokes.Add(new RdpKeyStroke(scanCode, extended, IsKeyUp: false));
            }

            if (!keyDown)
            {
                strokes.Add(new RdpKeyStroke(scanCode, extended, IsKeyUp: true));
            }
        }

        return true;
    }

    /// <summary>
    /// 把 <c>desktop_keyboard_hotkey</c> 的按键列表转换成按下/抬起序列。
    /// 列表最后一项是主键。
    /// </summary>
    public static bool TryBuildHotkeyStrokes(
        IReadOnlyList<string> keys,
        out List<RdpKeyStroke> strokes,
        out string? error)
    {
        strokes = new List<RdpKeyStroke>();
        error = null;
        if (keys.Count == 0)
        {
            error = "keys 不能为空。";
            return false;
        }

        var resolved = new List<(int ScanCode, bool Extended)>(keys.Count);
        foreach (var key in keys)
        {
            if (!TryGetNamedKey(key, out var scanCode, out var extended))
            {
                error = $"RDP 通道不认识键名 {key}。";
                return false;
            }

            resolved.Add((scanCode, extended));
        }

        foreach (var key in resolved)
        {
            strokes.Add(new RdpKeyStroke(key.ScanCode, key.Extended, IsKeyUp: false));
        }

        for (var index = resolved.Count - 1; index >= 0; index--)
        {
            var key = resolved[index];
            strokes.Add(new RdpKeyStroke(key.ScanCode, key.Extended, IsKeyUp: true));
        }

        return true;
    }

    /// <summary>
    /// 把文本转换成扫描码事件。仅支持 ASCII；遇到其它字符时整段失败，
    /// 避免只输入一半就把错误藏起来。
    /// </summary>
    public static bool TryBuildTextStrokes(
        string text,
        out List<RdpKeyStroke> strokes,
        out string? error)
    {
        strokes = new List<RdpKeyStroke>(text.Length * 2);
        error = null;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        foreach (var character in text)
        {
            if (character == '\r')
            {
                continue;
            }

            if (character == '\n')
            {
                strokes.Add(new RdpKeyStroke(ScanEnter, Extended: false, IsKeyUp: false));
                strokes.Add(new RdpKeyStroke(ScanEnter, Extended: false, IsKeyUp: true));
                continue;
            }

            if (character == '\t')
            {
                strokes.Add(new RdpKeyStroke(ScanTab, Extended: false, IsKeyUp: false));
                strokes.Add(new RdpKeyStroke(ScanTab, Extended: false, IsKeyUp: true));
                continue;
            }

            if (!TextCharacters.TryGetValue(character, out var mapped))
            {
                error =
                    $"RDP 键盘通道不能输入字符 U+{(int)character:X4}（{Printable(character)}）；"
                    + "请改用 transport=agent。";
                strokes.Clear();
                return false;
            }

            if (mapped.Shift)
            {
                strokes.Add(new RdpKeyStroke(ScanLeftShift, Extended: false, IsKeyUp: false));
            }

            strokes.Add(new RdpKeyStroke(mapped.ScanCode, Extended: false, IsKeyUp: false));
            strokes.Add(new RdpKeyStroke(mapped.ScanCode, Extended: false, IsKeyUp: true));

            if (mapped.Shift)
            {
                strokes.Add(new RdpKeyStroke(ScanLeftShift, Extended: false, IsKeyUp: true));
            }
        }

        return true;
    }

    private static string Printable(char character) =>
        char.IsControl(character) ? "控制字符" : character.ToString();

    private static string Normalize(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var character in name.Trim())
        {
            if (character is '_' or '-' or ' ')
            {
                continue;
            }

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }

    private static bool Set(
        (int ScanCode, bool Extended) key,
        out int scanCode,
        out bool extended)
    {
        scanCode = key.ScanCode;
        extended = key.Extended;
        return true;
    }

    private static Dictionary<string, (int ScanCode, bool Extended)> BuildNamedKeys()
    {
        var keys = new Dictionary<string, (int, bool)>(StringComparer.Ordinal)
        {
            { "enter", (ScanEnter, false) },
            { "return", (ScanEnter, false) },
            { "escape", (ScanEscape, false) },
            { "esc", (ScanEscape, false) },
            { "tab", (ScanTab, false) },
            { "space", (ScanSpace, false) },
            { "backspace", (ScanBackspace, false) },
            { "bksp", (ScanBackspace, false) },
            { "shift", (ScanLeftShift, false) },
            { "lshift", (ScanLeftShift, false) },
            { "rshift", (0x36, false) },
            { "ctrl", (ScanLeftCtrl, false) },
            { "control", (ScanLeftCtrl, false) },
            { "lctrl", (ScanLeftCtrl, false) },
            { "rctrl", (ScanLeftCtrl, true) },
            { "alt", (ScanLeftAlt, false) },
            { "lalt", (ScanLeftAlt, false) },
            { "ralt", (ScanLeftAlt, true) },
            { "win", (ScanLeftWin, true) },
            { "lwin", (ScanLeftWin, true) },
            { "rwin", (0x5C, true) },
            { "apps", (0x5D, true) },
            { "capslock", (0x3A, false) },
            { "numlock", (0x45, false) },
            { "scrolllock", (0x46, false) },
            { "insert", (0x52, true) },
            { "delete", (0x53, true) },
            { "del", (0x53, true) },
            { "home", (0x47, true) },
            { "end", (0x4F, true) },
            { "pageup", (0x49, true) },
            { "pagedown", (0x51, true) },
            { "left", (0x4B, true) },
            { "up", (0x48, true) },
            { "right", (0x4D, true) },
            { "down", (0x50, true) },
            { "printscreen", (0x37, true) },
            { "pause", (0x45, false) },
            { "semicolon", (0x27, false) },
            { "equal", (0x0D, false) },
            { "comma", (0x33, false) },
            { "minus", (0x0C, false) },
            { "period", (0x34, false) },
            { "slash", (0x35, false) },
            { "backtick", (0x29, false) },
            { "leftbracket", (0x1A, false) },
            { "backslash", (0x2B, false) },
            { "rightbracket", (0x1B, false) },
            { "quote", (0x28, false) },
            { "multiply", (0x37, false) },
            { "add", (0x4E, false) },
            { "subtract", (0x4A, false) },
            { "decimal", (0x53, false) },
            { "divide", (0x35, true) }
        };

        for (var index = 0; index < 26; index++)
        {
            keys[((char)('a' + index)).ToString()] = (LetterScanCodes[index], false);
        }

        for (var index = 1; index <= 9; index++)
        {
            keys[index.ToString()] = (0x01 + index, false);
        }

        keys["0"] = (0x0B, false);

        for (var index = 1; index <= 24; index++)
        {
            keys["f" + index] = index switch
            {
                <= 10 => (0x3A + index, false),
                11 => (0x57, false),
                12 => (0x58, false),
                _ => (0x6F + index, false)
            };
        }

        for (var index = 0; index <= 9; index++)
        {
            keys["numpad" + index] = (NumpadScanCodes[index], false);
        }

        return keys;
    }

    private static Dictionary<char, (int ScanCode, bool Shift)> BuildTextCharacters()
    {
        var map = new Dictionary<char, (int, bool)>();
        for (var index = 0; index < 26; index++)
        {
            var letter = (char)('a' + index);
            map[letter] = (LetterScanCodes[index], false);
            map[char.ToUpperInvariant(letter)] = (LetterScanCodes[index], true);
        }

        for (var index = 0; index <= 9; index++)
        {
            var digit = (char)('0' + index);
            map[digit] = (index == 0 ? 0x0B : 0x01 + index, false);
        }

        map[' '] = (ScanSpace, false);
        map['\t'] = (ScanTab, false);

        // 美式键盘的未移位符号。
        map['`'] = (0x29, false);
        map['-'] = (0x0C, false);
        map['='] = (0x0D, false);
        map['['] = (0x1A, false);
        map[']'] = (0x1B, false);
        map['\\'] = (0x2B, false);
        map[';'] = (0x27, false);
        map['\''] = (0x28, false);
        map[','] = (0x33, false);
        map['.'] = (0x34, false);
        map['/'] = (0x35, false);

        // 需要 Shift 的符号。
        map['~'] = (0x29, true);
        map['!'] = (0x02, true);
        map['@'] = (0x03, true);
        map['#'] = (0x04, true);
        map['$'] = (0x05, true);
        map['%'] = (0x06, true);
        map['^'] = (0x07, true);
        map['&'] = (0x08, true);
        map['*'] = (0x09, true);
        map['('] = (0x0A, true);
        map[')'] = (0x0B, true);
        map['_'] = (0x0C, true);
        map['+'] = (0x0D, true);
        map['{'] = (0x1A, true);
        map['}'] = (0x1B, true);
        map['|'] = (0x2B, true);
        map[':'] = (0x27, true);
        map['"'] = (0x28, true);
        map['<'] = (0x33, true);
        map['>'] = (0x34, true);
        map['?'] = (0x35, true);
        map['\n'] = (ScanEnter, false);

        return map;
    }
}

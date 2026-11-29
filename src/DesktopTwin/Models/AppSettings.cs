using System;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopTwin.Models;

/// <summary>
/// 应用全部可持久化设置。整体写入 <c>%AppData%\DesktopTwin\settings.json</c>。
/// </summary>
public sealed record AppSettings
{
    /// <summary>
    /// 当前设置文件的结构版本。新增需要迁移的默认值变更时递增。
    /// </summary>
    public const int CurrentVersion = 2;

    /// <summary>
    /// 设置文件写入时的结构版本。旧文件里没有这一项，反序列化后为 0。
    /// </summary>
    public int SettingsVersion { get; init; }

    /// <summary>
    /// 桌面分身会话相关设置。
    /// </summary>
    public SessionSettings Session { get; init; } = new();

    /// <summary>
    /// 在分身中启动程序相关设置。
    /// </summary>
    public LaunchSettings Launch { get; init; } = new();

    /// <summary>
    /// 窗口外观相关设置。
    /// </summary>
    public WindowSettings Window { get; init; } = new();

    [JsonPropertyName("Automation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? LegacyAutomation { get; init; }

    /// <summary>
    /// 用户是否已确认过「本程序会修改系统级 Child Sessions 开关」的首次运行提示。
    /// 未确认前不会真正启动分身，避免用户在不了解后果的情况下改动系统设置。
    /// </summary>
    public bool ChildSessionNoticeAccepted { get; init; }

    /// <summary>
    /// 还有一次「深扫」义务没完成。
    ///
    /// 语义：termsrv.dll 曾被判定篡改（或干脆不存在），文件后来已还原，
    /// 但还没跑过一次干净的完整深扫。存在设置里是为了跨重启保持——
    /// 否则程序恰好在深扫前退出，下次启动就退回浅扫，系统子树里的残留任务
    /// 从此再也看不见。
    /// </summary>
    public bool PersistenceDeepScanPending { get; init; }
}

/// <summary>
/// 桌面分身会话设置。
/// </summary>
public sealed record SessionSettings
{
    /// <summary>
    /// 分身桌面宽度的下限。再小的话 Windows 桌面和登录界面会显示不全。
    /// </summary>
    public const int MinDesktopWidth = 640;

    /// <summary>
    /// 分身桌面宽度的上限。8K 已经远超 RDP 的实用范围，再大只会拖慢编码。
    /// </summary>
    public const int MaxDesktopWidth = 7680;

    /// <summary>
    /// 分身桌面高度的下限。
    /// </summary>
    public const int MinDesktopHeight = 480;

    /// <summary>
    /// 分身桌面高度的上限。
    /// </summary>
    public const int MaxDesktopHeight = 4320;

    /// <summary>
    /// 判断一组尺寸是否在允许范围内。
    /// </summary>
    public static bool IsValidDesktopSize(int width, int height) =>
        width >= MinDesktopWidth && width <= MaxDesktopWidth
        && height >= MinDesktopHeight && height <= MaxDesktopHeight;

    /// <summary>
    /// 分身桌面的逻辑分辨率宽度，默认 1920。
    /// </summary>
    public int DesktopWidth { get; init; } = 1920;

    /// <summary>
    /// 分身桌面的逻辑分辨率高度，默认 1080。
    /// </summary>
    public int DesktopHeight { get; init; } = 1080;

    /// <summary>
    /// 固定分辨率时是否等比缩放完整画面。关闭时按 1:1 像素显示。
    /// </summary>
    public bool SmartSizing { get; init; } = true;

    /// <summary>默认按窗口可用区域调整远端桌面分辨率，避免将高分辨率桌面缩成缩略图。</summary>
    public bool AutomaticDesktopSize { get; init; } = true;

    /// <summary>
    /// Alt+Tab、Windows 键等系统组合键是否发送到分身。切换需重连 RDP。
    /// </summary>
    public bool SendSystemShortcutsToRemote { get; init; } = true;

    /// <summary>
    /// 是否关闭分身声音。切换需重连 RDP。
    /// </summary>
    public bool AudioMuted { get; init; }

    /// <summary>
    /// 实验性会话内游戏鼠标，默认关闭。开关直接启停接收端，不重连 RDP。
    /// </summary>
    public bool RelativeMouseMode { get; init; }

    /// <summary>
    /// 观看模式：仅显示画面，本机键鼠不会进入分身。
    /// </summary>
    public bool WatchMode { get; init; }

    /// <summary>
    /// 窗口是否置顶。
    /// </summary>
    public bool Topmost { get; init; }
}

/// <summary>
/// 在分身会话中启动目标程序的设置。
/// </summary>
public sealed record LaunchSettings
{
    /// <summary>最近使用列表的持久化上限。</summary>
    public const int MaxRecentTargets = 8;

    /// <summary>
    /// 连接成功后自动启动的程序路径。
    /// </summary>
    public string? TargetPath { get; init; }

    /// <summary>
    /// 启动目标程序时使用的命令行参数。
    /// </summary>
    public string TargetArguments { get; init; } = string.Empty;

    /// <summary>
    /// 连接成功后是否自动启动目标程序。
    /// </summary>
    public bool AutoLaunchOnConnect { get; init; } = true;

    /// <summary>
    /// 是否以管理员权限启动目标程序。
    ///
    /// 默认关闭：以普通权限运行能减少与反作弊、账号安全机制的冲突。
    /// 只有当目标程序自身要求提权（例如需要写入受保护目录）时才需要打开。
    /// </summary>
    public bool RunAsAdministrator { get; init; }

    /// <summary>
    /// 「连接成功后自动启动 + 以管理员权限启动」的一次性授权凭据（DPAPI 加密的 Base64）。
    ///
    /// 自动 + 提权等于「只要改一下 settings.json 就能在本机管理员上下文里执行任意程序」，
    /// 所以默认不自动执行。但这两个开关同时勾选本身就是用户的明确意图——
    /// 于是改成「用户在界面上确认一次，程序记住这次授权」：授权与目标路径、参数绑定，
    /// 之后改了目标程序就要重新确认，不会变成一张可以随 settings.json 一起改的白条。
    /// </summary>
    public string? ElevatedAutoLaunchConsent { get; init; }

    /// <summary>
    /// 最近使用过的目标程序路径，最新的排在最前。
    /// </summary>
    public ImmutableList<string> RecentTargets { get; init; } = [];
}

/// <summary>
/// 窗口外观设置。
/// </summary>
public sealed record WindowSettings
{
    /// <summary>
    /// 普通窗口模式下的窗口位置（物理像素）。
    /// </summary>
    public WindowPosition? NormalPosition { get; init; }

    /// <summary>
    /// 小窗模式下的窗口位置（物理像素）。
    /// </summary>
    public WindowPosition? SmallPosition { get; init; }

    /// <summary>
    /// 上次退出时是否处于小窗模式。
    /// </summary>
    public bool SmallWindowMode { get; init; }

    /// <summary>
    /// 全屏模式下顶部的悬浮按钮栏是否固定显示。
    ///
    /// 默认 false：只在鼠标移到屏幕顶端、以及刚进入全屏时显示 10 秒。
    /// 用户点过图钉后记下来，之后每次进全屏都保持固定。
    /// </summary>
    public bool FullscreenBarPinned { get; init; }
}

/// <summary>
/// 窗口左上角坐标。
/// </summary>
public sealed record WindowPosition
{
    /// <summary>
    /// 创建空位置。
    /// </summary>
    public WindowPosition()
    {
    }

    /// <summary>
    /// 创建指定坐标的位置。
    /// </summary>
    public WindowPosition(int left, int top)
    {
        Left = left;
        Top = top;
    }

    /// <summary>
    /// 水平坐标。
    /// </summary>
    public int Left { get; init; }

    /// <summary>
    /// 垂直坐标。
    /// </summary>
    public int Top { get; init; }

    /// <summary>
    /// 判断两个位置是否相同。
    /// </summary>
    public bool Matches(WindowPosition? other)
    {
        return other is not null && other.Left == Left && other.Top == Top;
    }
}

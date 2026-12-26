using System;

namespace DesktopTwin.Models;

public sealed class ChildSessionConnectionFailedEventArgs(
    string message,
    int errorCode,
    int? extendedErrorCode = null) : EventArgs
{
    public string Message { get; } = message;

    public int ErrorCode { get; } = errorCode;

    public int? ExtendedErrorCode { get; } = extendedErrorCode;

    /// <summary>
    /// 这次失败出在凭据上（密码被拒、账户被锁/禁用/过期等），不是网络或协议问题。
    /// </summary>
    public bool IsLogonFailure { get; init; }

    /// <summary>
    /// 这次失败可以通过重建 RDP 控件恢复（典型是控件里残留了清不掉的密码）。
    /// </summary>
    public bool RecoverableByRecreatingHost { get; init; }

    /// <summary>
    /// ActiveX 弹出了交互式登录界面在等用户输入；连接本身是通的，不应立即按失败处理。
    /// </summary>
    public bool IsInteractiveLogon { get; init; }

    /// <summary>
    /// 本次失败来自后台/静默连接，不应自动弹出诊断窗口打扰用户。
    /// </summary>
    public bool SuppressDiagnostics { get; init; }
}

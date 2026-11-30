namespace DesktopTwin.Services;

/// <summary>
/// 判断 RDP 错误码是否表示「凭据被拒」。
///
/// 这类失败重试没有意义：每次重试都拿同一个密码再撞一次，只会把账户往锁定策略上推
/// （常见锁定阈值就 3～5 次），所以调用方要据此跳过重试，直接交给用户改密码。
///
/// 两套码值必须分开判断，不能混用——同一个小整数在两条上报路径上含义完全不同：
/// <c>OnLogonError</c> 的 0 是「密码错误」，<c>OnDisconnected</c> 的 0 是「无信息」。
/// </summary>
internal static class ChildSessionLogonFailure
{
    /// <summary>
    /// <c>IMsTscAxEvents::OnLogonError</c> 的 <c>lError</c> 是否表示凭据被拒。
    /// </summary>
    internal static bool IsRejectedLogonCode(int errorCode)
    {
        return errorCode switch
        {
            -1 => true, // 访问被拒绝：凭据或权限不足
            0 => true,  // LOGON_FAILED_BAD_PASSWORD
            1 => true,  // LOGON_FAILED_UPDATE_PASSWORD：密码过期/必须修改
            _ => IsAccountLevelFailure(errorCode)
        };
    }

    /// <summary>
    /// <c>OnLogonError</c> 的 2 表示 ActiveX 弹出了交互式登录界面在等用户输入；
    /// 连接本身是通的，不应按连接失败/超时处理。
    /// </summary>
    internal static bool IsInteractiveLogonCode(int errorCode) => errorCode == 2;

    /// <summary>
    /// <c>IMsTscAxEvents::OnDisconnected</c> 的 <c>discReason</c> 是否表示凭据被拒。
    /// </summary>
    internal static bool IsRejectedDisconnectCode(int reason)
    {
        return reason switch
        {
            2055 => true, // SSL_ERR_LOGON_FAILURE
            2567 => true, // SSL_ERR_NO_SUCH_USER
            2823 => true, // SSL_ERR_ACCOUNT_DISABLED
            3079 => true, // SSL_ERR_ACCOUNT_RESTRICTION
            3335 => true, // SSL_ERR_ACCOUNT_LOCKED_OUT
            3591 => true, // SSL_ERR_ACCOUNT_EXPIRED
            3847 => true, // SSL_ERR_PASSWORD_EXPIRED
            4615 => true, // SSL_ERR_PASSWORD_MUST_CHANGE
            5895 => true, // SSL_ERR_POLICY_NTLM_ONLY
            8455 => true, // SSL_ERR_FRESH_CRED_REQUIRED_BY_SERVER
            _ => IsAccountLevelFailure(reason)
        };
    }

    /// <summary>
    /// <c>ExtendedDisconnectReason</c> 是否表示凭据问题。它与 <c>discReason</c> 是两套枚举。
    /// </summary>
    internal static bool IsRejectedExtendedReason(int code)
    {
        return code switch
        {
            10 => true,  // 服务器要求新凭据
            768 => true, // NLA 阶段拒绝登录
            _ => IsAccountLevelFailure(code)
        };
    }

    private static bool IsAccountLevelFailure(int code)
    {
        return code is unchecked((int)0xC000006A) // STATUS_WRONG_PASSWORD
            or unchecked((int)0xC000006D)         // STATUS_LOGON_FAILURE
            or unchecked((int)0xC000006E)         // STATUS_ACCOUNT_RESTRICTION
            or unchecked((int)0xC0000072)         // STATUS_ACCOUNT_DISABLED
            or unchecked((int)0xC0000224)         // STATUS_PASSWORD_MUST_CHANGE
            or unchecked((int)0xC0000234)         // STATUS_ACCOUNT_LOCKED_OUT
            or unchecked((int)0xC0000071)         // STATUS_PASSWORD_EXPIRED
            or unchecked((int)0xC0000193);        // STATUS_ACCOUNT_EXPIRED
    }
}

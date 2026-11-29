using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using DesktopTwin.Credentials;
using DesktopTwin.Models;
using Microsoft.Win32;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

internal sealed class AutoLoginService
{
    /// <summary>
    /// Windows 自动登录的配置位置。只读取状态，不读取、不写入密码。
    /// </summary>
    private const string WinlogonRegistryPath =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";

    /// <summary>
    /// 微软账户在本机的身份信息。子键名就是账户邮箱，用于 UPN 形式的登录。
    /// </summary>
    private const string MicrosoftAccountPropertiesPath =
        @"Software\Microsoft\IdentityCRL\UserExtendedProperties";

    private const int Logon32LogonInteractive = 2;
    private const int Logon32ProviderDefault = 0;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUserW(
        string userName,
        string? domain,
        string password,
        int logonType,
        int logonProvider,
        out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private enum NetJoinStatus
    {
        Unknown = 0,
        Unjoined = 1,
        Workgroup = 2,
        Domain = 3
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(
        string? server,
        out IntPtr nameBuffer,
        out NetJoinStatus status);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    private readonly SettingsService _settings;
    private readonly AccountCredentialStore _credentials;

    /// <summary>
    /// 创建自动登录服务。
    /// </summary>
    /// <param name="settings">设置来源。</param>
    public AutoLoginService(SettingsService settings)
    {
        _settings = settings;
        _credentials = new AccountCredentialStore(() => settings.Current.Automation, () => Environment.UserName,
            DpapiProtector.Protect, DpapiProtector.Unprotect,
            change => settings.Update(s => s with { Automation = change(s.Automation) }));
    }

    /// <summary>
    /// 用户是否打开了自动登录开关。
    /// </summary>
    public bool IsEnabled => _settings.Current.Automation.AutoLoginEnabled;

    /// <summary>
    /// 是否已经存了「当前账户」的密码（且能解开）。
    ///
    /// 多账户：本机可能用不同账户登录桌面分身，每个账户的密码单独存一份，
    /// 这里只回答「当前这次连接要用的那个账户，有没有存过密码」。
    /// </summary>
    public bool HasStoredPassword => !string.IsNullOrEmpty(_credentials.ReadPassword());

    /// <summary>
    /// 自动登录使用的用户名。留空时取当前 Windows 账户。
    /// </summary>
    public string UserName => _credentials.UserName;

    /// <summary>
    /// 当前账户在密码表里的键。用户名不区分大小写。
    /// </summary>
    public string AccountKey => _credentials.AccountKey;

    /// <summary>
    /// 自动登录使用的域。本地账户就是机器名。
    /// </summary>
    public static string Domain => Environment.UserDomainName;

    /// <summary>
    /// 已经存过密码的账户列表（用于设置界面展示，不含任何密码信息）。
    /// </summary>
    public IReadOnlyList<string> StoredAccountNames => _credentials.StoredAccountNames;

    /// <summary>
    /// 指定账户是否存过密码。
    /// </summary>
    /// <param name="userName">账户名（不区分大小写）。</param>
    public bool HasStoredPasswordFor(string userName) => _credentials.HasStoredPasswordFor(userName);

    /// <summary>保存当前账户的加密密码；保护失败不修改现有记录。</summary>
    public bool SavePassword(string plainText)
    {
        return _credentials.SavePassword(plainText);
    }

    /// <summary>清除当前账户密码，保留其它账户和在途读者的快照。</summary>
    public void ClearPassword()
    {
        _credentials.ClearPassword();
    }

    /// <summary>
    /// 密码校验结论。
    /// </summary>
    public enum PasswordCheckResult
    {
        /// <summary>密码当前有效。</summary>
        Valid,

        /// <summary>用户名或密码错误。</summary>
        InvalidPassword,

        /// <summary>账户被禁用。</summary>
        AccountDisabled,

        /// <summary>密码已过期。</summary>
        PasswordExpired,

        /// <summary>账户限制（空密码、登录时段、工作站限制）。</summary>
        AccountRestricted,

        /// <summary>账户已被锁定（连续失败次数过多）。</summary>
        AccountLocked,

        /// <summary>必须先修改密码才能登录。</summary>
        PasswordMustChange,

        /// <summary>无法判定（权限不足或未知错误）。</summary>
        Unknown
    }

    /// <summary>
    /// 校验一组凭据当前是否有效。
    ///
    /// 用 <c>LogonUser</c> 做一次**交互式**登录验证（LOGON32_LOGON_INTERACTIVE）：
    /// 不产生界面、不创建进程、不加载用户配置文件。
    ///
    /// 为什么不用网络登录（NETWORK）：那只比对 LSA 里的本地验证器。微软账户在云端改密后，
    /// 本机缓存仍是旧密码，网络登录会对新密码返回 1326——看起来像密码错了。
    /// 交互式登录会先比对缓存、不匹配则**联网校验并回写缓存**，实测改密后走这条路
    /// 既能得到真实结论，顺手把缓存也修好了。
    /// </summary>
    /// <param name="password">待校验的密码。</param>
    /// <param name="errorCode">Win32 错误码，成功时为 0。</param>
    public PasswordCheckResult VerifyPassword(string password, out int errorCode)
    {
        var (userName, domain) = ResolveLogonIdentity();
        return VerifyPassword(userName, domain, password, out errorCode);
    }

    /// <summary>
    /// 用指定的用户名/域校验凭据。
    /// </summary>
    /// <param name="userName">用户名。</param>
    /// <param name="domain">域；本地账户留空即可，微软账户用 MicrosoftAccount。</param>
    /// <param name="password">密码。</param>
    /// <param name="errorCode">Win32 错误码，成功时为 0。</param>
    public static PasswordCheckResult VerifyPassword(
        string userName,
        string? domain,
        string password,
        out int errorCode)
    {
        errorCode = 0;

        if (LogonUserW(
                userName,
                domain,
                password,
                Logon32LogonInteractive,
                Logon32ProviderDefault,
                out var token))
        {
            if (token != IntPtr.Zero)
            {
                _ = CloseHandle(token);
            }

            return PasswordCheckResult.Valid;
        }

        errorCode = Marshal.GetLastPInvokeError();
        return errorCode switch
        {
            1326 => PasswordCheckResult.InvalidPassword,
            1909 => PasswordCheckResult.AccountLocked,
            1907 => PasswordCheckResult.PasswordMustChange,
            1331 => PasswordCheckResult.AccountDisabled,
            1330 => PasswordCheckResult.PasswordExpired,
            1327 or 1385 => PasswordCheckResult.AccountRestricted,
            _ => PasswordCheckResult.Unknown
        };
    }

    /// <summary>
    /// 取当前登录身份的 UPN（微软账户就是邮箱）。
    ///
    /// 本地账户/域账户读不到含 @ 的 UPN（返回机器名\用户名或直接失败），
    /// 只有微软账户才会返回邮箱形式的 UPN。
    /// </summary>
    private static bool TryGetCurrentUserPrincipal(out string upn)
    {
        upn = string.Empty;

        var buffer = new System.Text.StringBuilder(512);
        var size = buffer.Capacity;
        if (!GetUserNameEx(NameUserPrincipal, buffer, ref size) || size <= 0)
        {
            return false;
        }

        var value = buffer.ToString(0, Math.Min(size, buffer.Length));
        if (!value.Contains('@'))
        {
            return false;
        }

        upn = value;
        return true;
    }

    /// <summary><c>GetUserNameEx</c> 的格式代码：用户主体名（UPN，微软账户即邮箱）。</summary>
    private const int NameUserPrincipal = 8;

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1838", Justification = "Bounded Unicode buffer matches the existing Win32 marshalling contract.")]
    private static extern bool GetUserNameEx(
        int nameFormat,
        System.Text.StringBuilder userName,
        ref int userNameSize);

    /// <summary>
    /// 这个名称是不是本机账户存储里登记过的微软账户。
    ///
    /// 用来区分「微软账户邮箱」和「AD 域 UPN」：前者要配 MicrosoftAccount 域，
    /// 后者按 Windows 的规定必须传 null 域。
    /// </summary>
    /// <summary>
    /// 这台机器是否加入了 Entra（Azure AD）。
    ///
    /// 加入 Entra 的机器在 NetGetJoinInformation 里仍然报「工作组」，只看域加入状态
    /// 会把工作账户的 UPN 当成微软账户，套上 MicrosoftAccount 域之后自动登录必然失败。
    /// 系统把加入信息放在 CloudDomainJoin 下，键存在即为已加入。
    /// </summary>
    private static bool IsEntraJoined()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo");

            return key is not null && key.GetSubKeyNames().Length > 0;
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            // 查不到按「已加入」处理：宁可让用户显式写 MicrosoftAccount\邮箱，
            // 也不要把工作账户套成微软账户。
            AppLog.Warn("查询 Entra 加入状态失败，按已加入处理。", exception);
            return true;
        }
    }

    /// <summary>
    /// 这台机器是否加入了 AD 域。没入域时不存在域账户，UPN 只能是微软账户。
    ///
    /// 用 NetGetJoinInformation 而不是「主 DNS 后缀是否非空」：工作组机器也可以设置
    /// 主 DNS 后缀，那种机器会被误判成已入域，微软账户就再也匹配不上了。
    /// </summary>
    private static bool IsDomainJoined()
    {
        var buffer = IntPtr.Zero;
        try
        {
            if (NetGetJoinInformation(null, out buffer, out var status) != 0)
            {
                // 查不到就按「已入域」处理：宁可让用户显式写 MicrosoftAccount\邮箱，
                // 也不要把 AD 账户硬套成微软账户。
                AppLog.Warn("查询域加入状态失败，按已入域处理。");
                return true;
            }

            return status == NetJoinStatus.Domain;
        }
        catch (Exception exception) when (exception is DllNotFoundException
                                              or EntryPointNotFoundException
                                              or MarshalDirectiveException)
        {
            AppLog.Warn("查询域加入状态失败，按已入域处理。", exception);
            return true;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                try
                {
                    // Cleanup is best effort; its status must not replace the join-query result.
                    _ = NetApiBufferFree(buffer);
                }
                catch (DllNotFoundException)
                {
                }
            }
        }
    }

    private static bool IsKnownMicrosoftAccount(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(MicrosoftAccountPropertiesPath);
            if (key is null)
            {
                return false;
            }

            foreach (var candidate in key.GetSubKeyNames())
            {
                if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            AppLog.Warn("读取微软账户列表失败。", exception);
        }

        return false;
    }

    /// <summary>
    /// 决定 <c>LogonUser</c> 用哪个用户名/域：微软账户用 UPN + MicrosoftAccount，本地账户用机器名。
    /// </summary>
    private (string UserName, string? Domain) ResolveLogonIdentity()
    {
        var raw = _settings.Current.Automation.AutoLoginUserName;

        if (!string.IsNullOrWhiteSpace(raw))
        {
            var configured = raw.Trim();

            // 先拆「域\用户」再判 @：MicrosoftAccount\alice@example.com 是合法写法，
            // 先看 @ 会把整串当成 UPN 配 null 域，LogonUser 必然失败。
            var separator = configured.IndexOf('\\');
            if (separator > 0 && separator < configured.Length - 1)
            {
                return (configured[(separator + 1)..], configured[..separator]);
            }

            // 只剩 UPN：它就是要用的账户，不必去注册表里猜。
            if (configured.Contains('@'))
            {
                // 「带 @」不等于微软账户：AD 域 UPN（alice@example.org）按 Windows 的规定
                // 必须传 null 域，硬套 MicrosoftAccount 会在校验密码时直接失败。
                if (IsKnownMicrosoftAccount(configured))
                {
                    return (configured, "MicrosoftAccount");
                }

                // 当前用户的 hive 里没有它，也不代表就不是微软账户——别的 Windows 用户
                // 的账户不会出现在这个进程的 CurrentUser 下。这里补一条环境判据：
                // 既没加入 AD 域、也没加入 Entra 的机器上不存在「工作账户」，
                // UPN 只可能是微软账户；两类加入都算「有组织账户」，
                // 一律保持 null 域交给系统解析，否则工作账户会被套上 MicrosoftAccount 而失败。
                // 要在这类机器上用微软账户，写 MicrosoftAccount\邮箱 即可（上面已处理）。
                return IsDomainJoined() || IsEntraJoined()
                    ? (configured, null)
                    : (configured, "MicrosoftAccount");
            }

            // 显式写了裸账户名：
            // 与当前登录用户同名时，用当前用户的域——域成员机器上裸写账户名通常就是它自己，
            // 传机器名会让域账户校验失败。其余情况仍按本机账户解析。
            if (string.Equals(configured, Environment.UserName, StringComparison.OrdinalIgnoreCase))
            {
                return (configured, Environment.UserDomainName);
            }

            return (configured, Environment.MachineName);
        }

        // 未配置时才跟随当前登录身份：微软账户需要换成邮箱，本地账户用当前域/机器名。
        //
        // 判据是当前登录身份本身（GetUserNameEx(NameUserPrincipal) 的 UPN），不是注册表：
        // 本地账户登录时，注册表 UserExtendedProperties 里仍可能残留「某应用/某次微软账户
        // 登录」留下的邮箱，把它当微软账户会用邮箱去验证，本地账户的密码校验必然失败。
        //
        // 但「UPN 含 @」也不等于微软账户：域账户/Entra 工作账户的 UPN 同样是邮箱形式，
        // 它们按 Windows 的规定必须传 null 域，套上 MicrosoftAccount 会让校验失败。
        // 所以只有「既没加入 AD 域、也没加入 Entra」的机器上，含 @ 的 UPN 才按微软账户处理。
        if (TryGetCurrentUserPrincipal(out var upn)
            && upn.Contains('@')
            && !IsDomainJoined()
            && !IsEntraJoined())
        {
            return (upn, "MicrosoftAccount");
        }

        // 域成员机器上 UserDomainName 是域、本地账户时是机器名，
        // 直接用它才能和系统里的登录身份对上（写死机器名会让域账户验证失败）。
        return (Environment.UserName, Environment.UserDomainName);
    }

    internal (string UserName, string Domain, string Password)? GetCredential() =>
        TryGetCredential(out var credential) ? (credential.UserName, credential.Domain, credential.Password) : null;

    /// <summary>取出一组 RDP 凭据；开关关闭或没存密码时返回 false。</summary>
    public bool TryGetCredential(out RdpCredential credential)
    {
        credential = default;
        if (!IsEnabled)
        {
            return false;
        }

        var password = _credentials.ReadPassword();
        if (string.IsNullOrEmpty(password))
        {
            return false;
        }

        // 用与校验完全相同的身份：之前凭据走 Domain 属性（Environment.UserDomainName），
        // 校验走的却是机器名或 MicrosoftAccount，域成员机器上会验过却连不上。
        var (userName, domain) = ResolveLogonIdentity();
        credential = new RdpCredential(userName, domain ?? string.Empty, password);
        return true;
    }

    /// <summary>
    /// 读 Windows 自己的自动登录是否开启（<c>AutoAdminLogon</c>）。
    ///
    /// 只读状态，不读密码：那个值在注册表里是可还原的，程序没有任何理由去碰它。
    /// </summary>
    /// <param name="userName">已配置的默认登录账户；读不到时为空串。</param>
    public static bool IsSystemAutoLoginEnabled(out string userName)
    {
        userName = string.Empty;

        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                RegistryView.Registry64);
            using var winlogon = localMachine.OpenSubKey(WinlogonRegistryPath);
            if (winlogon is null)
            {
                return false;
            }

            userName = winlogon.GetValue("DefaultUserName") as string ?? string.Empty;
            return winlogon.GetValue("AutoAdminLogon") is string value && value == "1";
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            AppLog.Warn("读取系统自动登录状态失败。", exception);
            return false;
        }
    }

    /// <summary>
    /// 打开 Windows 的「用户账户」对话框（<c>netplwiz</c>），让用户自己配置系统级自动登录。
    ///
    /// 为什么不由程序代劳：这一步等于让本机开机即进桌面，属于整机安全策略，
    /// 必须由用户在系统原生的界面里自己确认，程序只负责把人送到门口。
    /// </summary>
    /// <param name="error">失败原因。</param>
    /// <returns>成功拉起进程返回 true。</returns>
    public static bool TryOpenSystemAutoLoginSettings(out string error)
    {
        error = string.Empty;

        // 用绝对路径：UseShellExecute 下虽然不做 PATH 搜索，
        // 但显式写全路径能避免被同名文件误导，和本程序其他启动点保持一致。
        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var netplwizPath = Path.Combine(systemDirectory, "netplwiz.exe");
        if (!File.Exists(netplwizPath))
        {
            error = Locale.Get("AutoLogin.System.NotFound");
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = netplwizPath,
                UseShellExecute = true
            });

            if (process is null)
            {
                error = Locale.Get("AutoLogin.System.NotStarted");
                return false;
            }

            AppLog.Info("已打开系统自动登录设置（netplwiz）。");
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception
                                              or InvalidOperationException
                                              or FileNotFoundException)
        {
            AppLog.Warn("打开 netplwiz 失败。", exception);
            error = Locale.Format("AutoLogin.System.OpenError", exception.GetBaseException().Message);
            return false;
        }
    }


}

/// <summary>
/// 用于 RDP 静默登录的凭据。
/// </summary>
/// <param name="UserName">用户名。</param>
/// <param name="Domain">域，本地账户为机器名。</param>
/// <param name="Password">明文密码，仅存在于内存中。</param>
internal readonly record struct RdpCredential(string UserName, string Domain, string Password);

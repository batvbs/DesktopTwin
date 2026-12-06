using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using DesktopTwin.Interop;
using DesktopTwin.Models;
using Microsoft.Win32;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

/// <summary>
/// 分身自动登录。
///
/// 两条路，先用简单的那条：
/// 1. 连接前把用户名/密码直接交给 RDP 客户端（<c>IMsRdpClientNonScriptable::put_ClearTextPassword</c>），
///    正常情况下面向本机的凭据交换是静默的，根本不会弹窗；
/// 2. 有些环境（策略、Windows Hello、账户类型）仍会弹「Windows 安全中心」的凭据框，
///    而且有时连用户名一起要。这时用 UI Automation 把用户名和密码填进去并点确定。
///
/// 第 2 条是兜底，不是主路径——它依赖对方的 UI 结构，属于「能填就填，填不了就让人自己输」，
/// 所以有严格的重试上限，绝不无限重试。
/// </summary>
internal sealed class AutoLoginService : IDisposable
{
    /// <summary>
    /// 「Windows 安全中心」凭据框的窗口类名。这个类名是实测得到的，
    /// 换系统版本可能变；变了只会导致兜底失效，不影响第 1 条路径。
    /// </summary>
    private const string CredentialDialogClassName = "Credential Dialog Xaml Host";

    /// <summary>
    /// 经典 Win32 凭据对话框的类名。
    /// </summary>
    private const string LegacyDialogClassName = "#32770";

    /// <summary>
    /// 经典对话框靠标题区分，中英文各取一个关键字。
    /// </summary>
    private static readonly string[] LegacyDialogTitleKeywords = ["安全", "Security", "凭据", "Credential"];

    /// <summary>
    /// Windows 自动登录的配置位置。只读取状态，不读取、不写入密码。
    /// </summary>
    private const string WinlogonRegistryPath =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";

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

    /// <summary>
    /// 一次连接最多自动填几次。凭据框反复出现通常意味着密码本身就是错的，
    /// 继续填只会把账户往锁定策略上推。
    /// </summary>
    private const int MaxFillAttempts = 1;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan WatchDuration = TimeSpan.FromSeconds(60);

    private readonly SettingsService _settings;
    private WatchSource? _watchCancellation;
    private IntPtr _lastFilledDialog;
    private bool _disposed;
    private readonly object _watchGate = new();
    private volatile bool _watchForce;
    private bool _watchEnded;
    private long _watchDeadlineTicks;
    private int _fillAttempts;
    private int _watchGeneration;

    /// <summary>
    /// 创建自动登录服务。
    /// </summary>
    /// <param name="settings">设置来源。</param>
    public AutoLoginService(SettingsService settings)
    {
        _settings = settings;
    }

    /// <summary>
    /// 用户是否打开了自动登录开关。
    /// </summary>
    public bool IsEnabled => _settings.Current.Automation.AutoLoginEnabled;

    /// <summary>
    /// 是否允许用 UI Automation 自动填写系统凭据框。默认关闭。
    /// </summary>
    public bool IsAutoFillCredentialDialogEnabled =>
        _settings.Current.Automation.AutoFillCredentialDialogEnabled;

    /// <summary>
    /// 是否已经存了「当前账户」的密码（且能解开）。
    ///
    /// 多账户：本机可能用不同账户登录桌面分身，每个账户的密码单独存一份，
    /// 这里只回答「当前这次连接要用的那个账户，有没有存过密码」。
    /// </summary>
    public bool HasStoredPassword => !string.IsNullOrEmpty(ReadPassword());

    /// <summary>
    /// 自动登录使用的用户名。留空时取当前 Windows 账户。
    /// </summary>
    public string UserName
    {
        get
        {
            var configured = _settings.Current.Automation.AutoLoginUserName;
            return string.IsNullOrWhiteSpace(configured) ? Environment.UserName : configured.Trim();
        }
    }

    private const string CredentialTargetPrefix = "DesktopTwin:ChildSession:AutoLogin:";

    /// <summary>
    /// 已经存过密码的账户列表（用于设置界面展示，不含任何密码信息）。
    /// </summary>
    public IReadOnlyList<string> StoredAccountNames
    {
        get
        {
            var names = new List<string>();
            foreach (var target in CredentialManagerHelper.EnumerateTargets(CredentialTargetPrefix + "*"))
            {
                if (target.Length <= CredentialTargetPrefix.Length)
                {
                    continue;
                }

                var name = target[CredentialTargetPrefix.Length..];
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }
    }

    /// <summary>
    /// 指定账户是否存过密码。
    /// </summary>
    /// <param name="userName">账户名（不区分大小写）。</param>
    public bool HasStoredPasswordFor(string userName)
    {
        return CredentialManagerHelper.ReadCredential(GetCredentialTargetName(userName)) is not null;
    }

    /// <summary>
    /// 保存密码到 Windows 凭据管理器。只影响当前账户，不动其它账户的记录。
    /// </summary>
    /// <returns>写入失败时返回 false。</returns>
    public bool SavePassword(string plainText)
    {
        ThrowIfDisposed();
        if (string.IsNullOrEmpty(plainText))
        {
            return false;
        }

        return CredentialManagerHelper.SaveCredential(
            GetCredentialTargetName(UserName),
            UserName,
            plainText,
            "DesktopTwin 桌面分身自动登录");
    }

    /// <summary>
    /// 清除「当前账户」已保存的密码；其它账户的记录保留。
    /// </summary>
    /// <returns>密码已删除或本来就不存在时返回 true；删除失败返回 false。</returns>
    public bool ClearPassword()
    {
        ThrowIfDisposed();
        var deleted = CredentialManagerHelper.DeleteCredential(
            GetCredentialTargetName(UserName));

        // 删除 API 失败时不一定抛异常；把结果交给调用方，避免界面显示已清除但下次仍静默登录。
        if (!deleted)
        {
            AppLog.Warn("自动登录：清除已保存的密码失败，凭据管理器里仍有该账户的记录。");
        }

        return deleted;
    }

    private static string GetCredentialTargetName(string userName)
    {
        var key = string.IsNullOrWhiteSpace(userName)
            ? Environment.UserName
            : userName.Trim();
        return CredentialTargetPrefix + key.ToLowerInvariant();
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
    public PasswordCheckResult VerifyPassword(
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
                    NetApiBufferFree(buffer);
                }
                catch (DllNotFoundException)
                {
                }
            }
        }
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

            // 解析规则不依赖「是否与当前用户同名」；所有裸名称共用当前 Windows 域。
            // UPN 按 LogonUserW 文档必须配 NULL 域；显式的 域\用户 始终优先。
            var identity = LogonIdentity.ParseConfigured(
                configured,
                Environment.UserDomainName,
                upnDomain: null);
            return (identity.UserName, identity.Domain);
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
            // LogonUserW 文档规定：用户名用 UPN 格式时，domain 必须为 NULL。
            return (upn, null);
        }

        // 域成员机器上 UserDomainName 是域、本地账户时是机器名，
        // 直接用它才能和系统里的登录身份对上（写死机器名会让域账户验证失败）。
        return (Environment.UserName, Environment.UserDomainName);
    }

    /// <summary>
    /// 取出一组可用于 RDP 静默登录的凭据。开关关闭或没存密码时返回 false。
    /// </summary>
    public bool TryGetCredential(out RdpCredential credential)
    {
        credential = default;
        if (!IsEnabled)
        {
            return false;
        }

        var password = ReadPassword();
        if (string.IsNullOrEmpty(password))
        {
            return false;
        }

        // RDP 登录和密码校验是两条路：校验微软账户用 UPN + NULL 域，
        // 但 RDP 静默登录要用本地身份（本地用户名 + 机器名/域），否则会验过却连不上。
        var configured = _settings.Current.Automation.AutoLoginUserName;
        var (userName, domain) = string.IsNullOrWhiteSpace(configured)
            ? (Environment.UserName, Environment.UserDomainName)
            : ResolveLogonIdentity();
        credential = new RdpCredential(userName, domain ?? string.Empty, password);
        return true;
    }

    /// <summary>
    /// 读 Windows 自己的自动登录是否开启（<c>AutoAdminLogon</c>）。
    ///
    /// 只读状态，不读密码：那个值在注册表里是可还原的，程序没有任何理由去碰它。
    /// </summary>
    /// <param name="userName">已配置的默认登录账户；读不到时为空串。</param>
    public bool IsSystemAutoLoginEnabled(out string userName)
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
    public bool TryOpenSystemAutoLoginSettings(out string error)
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

    /// <summary>
    /// 一次监听持有的取消源。取消和释放分开：停止线程只调用
    /// <see cref="Cancel"/>，实际 <see cref="Dispose"/> 由工作线程在结束时
    /// 执行一次，避免 Cancel 尚未返回时源就被另一个线程释放。
    /// </summary>
    private sealed class WatchSource
    {
        private readonly object _gate = new();
        private bool _cancelCalled;
        private bool _disposed;
        private readonly CancellationTokenSource _cancellation = new();

        internal CancellationToken Token => _cancellation.Token;

        internal void Cancel()
        {
            lock (_gate)
            {
                if (_cancelCalled || _disposed)
                {
                    return;
                }

                _cancelCalled = true;
                try
                {
                    _cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        internal void Dispose()
        {
            // 与 Cancel 串行：必须等所有取消回调结束后再释放源。
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _cancellation.Dispose();
            }
        }
    }

    /// <summary>
    /// 开始监听凭据弹窗。每次连接尝试调用一次。
    /// </summary>
    /// <param name="force">
    /// 忽略「自动登录已启用」这个前提。用于「保存并验证」——那时开关可能还没打开，
    /// 但同样需要自动填充。
    /// </param>
    public void StartWatching(bool force = false)
    {
        if (_disposed || !HasStoredPassword)
        {
            return;
        }

        if (!force && (!IsEnabled || !IsAutoFillCredentialDialogEnabled))
        {
            return;
        }

        CancellationToken token;
        WatchSource source;
        int generation;
        lock (_watchGate)
        {
            // 已经在监听就直接返回：状态轮询每 500ms 调一次，重启会不断把重试次数清零。
            // 但“保存并验证”的强制监听要能把已经运行的普通监听升级为强制。
            if (_watchCancellation is not null)
            {
                _watchForce |= force;
                if (force)
                {
                    // 保存后立即验证：从此刻重新计时，但填充次数仍保留。
                    _watchDeadlineTicks = (DateTime.UtcNow + WatchDuration).Ticks;
                }

                return;
            }

            // 本轮监听已经自行结束（超过时限或已填过一次）：状态轮询不能把它
            // 无限续期，否则交互式登录可以一直拖住连接超时。只有新连接
            // （StopWatching 会清除结束标记）或明确验证才重新开始。
            if (_watchEnded && !force)
            {
                return;
            }

            if (force)
            {
                // 只有明确的新一轮密码验证才重置本次连接的填充预算。
                _fillAttempts = 0;
                _lastFilledDialog = IntPtr.Zero;
            }

            // 同一轮连接只保留一个监听时限：用户中途关掉再打开自动填充时
            // 继续使用剩余时间，而不是重新获得完整的 60 秒。
            if (force || _watchDeadlineTicks == 0)
            {
                _watchDeadlineTicks = (DateTime.UtcNow + WatchDuration).Ticks;
            }

            _watchEnded = false;
            _watchForce = force;

            source = new WatchSource();
            token = source.Token;
            generation = ++_watchGeneration;
            _watchCancellation = source;
        }

        _ = Task.Run(() => WatchAsync(token, source, generation));
    }

    /// <summary>
    /// 停止监听。连接结束或失败时调用。
    /// </summary>
    public void StopWatching()
    {
        WatchSource? source;
        lock (_watchGate)
        {
            source = _watchCancellation;
            _watchCancellation = null;
            _watchForce = false;
            _watchEnded = false;
            _watchDeadlineTicks = 0;
            _watchGeneration++;
            _fillAttempts = 0;
            _lastFilledDialog = IntPtr.Zero;
        }

        // 只取消，不释放：释放由工作线程的 finally 执行一次，
        // 避免 Cancel 尚未返回时另一个线程调用 Dispose。
        source?.Cancel();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopWatching();
    }

    private async Task WatchAsync(
        CancellationToken token,
        WatchSource source,
        int generation)
    {
        var settingsStopped = false;
        try
        {
        AppLog.Info("自动登录：开始监听 Windows 凭据弹窗。");

        while (!token.IsCancellationRequested
               && Volatile.Read(ref _fillAttempts) < MaxFillAttempts
               && DateTime.UtcNow.Ticks < Volatile.Read(ref _watchDeadlineTicks))
        {
            if (!_watchForce && (!IsEnabled || !IsAutoFillCredentialDialogEnabled))
            {
                // 设置关闭不是本轮监听的“结束”：用户重新打开后仍可在
                // 剩余时限内继续，不能重开一个新的 60 秒窗口。
                settingsStopped = true;
                AppLog.Info("自动登录：自动填充凭证框已关闭，暂停监听。");
                return;
            }

            try
            {
                await Task.Delay(PollInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            int attempts;
            lock (_watchGate)
            {
                // 代次、时限和设置复查在锁内完成；真正的 UI Automation
                // 调用放到锁外，避免提供程序卡住时把 StopWatching /
                // StartWatching 一起堵死。
                if (_watchGeneration != generation)
                {
                    return;
                }

                // 轮询可能在时限边界上恢复：真正填写前再确认一次期限，
                // 避免 60 秒窗口结束后仍提交一次凭据。
                if (DateTime.UtcNow.Ticks >= Volatile.Read(ref _watchDeadlineTicks))
                {
                    return;
                }

                if (!_watchForce && (!IsEnabled || !IsAutoFillCredentialDialogEnabled))
                {
                    settingsStopped = true;
                    AppLog.Info("自动登录：自动填充凭据设置已关闭，暂停本次填写。");
                    return;
                }
            }

            // 每次写入/确认前 TryFillCredentialDialog 会重新核对代次、
            // 时限和开关；StopWatching 无需等待它结束。
            if (!TryFillCredentialDialog(generation))
            {
                continue;
            }

            lock (_watchGate)
            {
                if (_watchGeneration != generation)
                {
                    return;
                }

                attempts = ++_fillAttempts;
            }

            AppLog.Info($"自动登录：已填写凭据弹窗（第 {attempts} 次，上限 {MaxFillAttempts}）。");

            if (attempts >= MaxFillAttempts)
            {
                AppLog.Warn("自动登录：已达到本次连接的重试上限，停止自动填写。");
            }
        }
        }
        finally
        {
            lock (_watchGate)
            {
                // 只有仍属于当前代次的监听才能清理共享状态；被 StopWatching
                // 或新监听取代的旧任务不能清掉后者的引用。
                if (_watchGeneration == generation
                    && ReferenceEquals(_watchCancellation, source))
                {
                    _watchCancellation = null;
                    _watchForce = false;
                    // 设置关闭只暂停；超时或填满预算才真正结束本轮，避免
                    // 状态轮询把它无限续期，同时允许重新打开设置后继续。
                    _watchEnded = !settingsStopped;
                }
            }

            source.Dispose();
        }
    }

    /// <summary>
    /// 找到凭据弹窗就填一次。没有弹窗或填不进去返回 false。
    /// </summary>
    private bool TryFillCredentialDialog(int generation)
    {
        // 定位对话框和枚举字段可能耗时；真正写入前再确认这一次填写仍属于
        // 当前监听、没有超过本轮时限，且用户没有在途中关闭自动填充。
        // 时限对强制监听同样生效；强制只放宽设置开关。
        bool FillAllowed() =>
            Volatile.Read(ref _watchGeneration) == generation
            && DateTime.UtcNow.Ticks < Volatile.Read(ref _watchDeadlineTicks)
            && (_watchForce || (IsEnabled && IsAutoFillCredentialDialogEnabled));

        var handle = FindCredentialDialog();
        if (handle == IntPtr.Zero || handle == _lastFilledDialog)
        {
            return false;
        }

        var password = ReadPassword();
        if (string.IsNullOrEmpty(password))
        {
            return false;
        }

        try
        {
            var dialog = AutomationElement.FromHandle(handle);
            if (dialog is null)
            {
                return false;
            }

            var edits = dialog.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));

            AutomationElement? passwordField = null;
            AutomationElement? userNameField = null;

            foreach (AutomationElement edit in edits)
            {
                try
                {
                    if (!edit.Current.IsEnabled)
                    {
                        continue;
                    }

                    if (edit.Current.IsPassword)
                    {
                        passwordField ??= edit;
                    }
                    else
                    {
                        userNameField ??= edit;
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // 界面在遍历过程中重建了，这一轮直接放弃，下次轮询再来。
                    return false;
                }
            }

            if (passwordField is null)
            {
                return false;
            }

            // 用解析出来的登录身份填：微软账户要在凭据框里写邮箱，本地账户写用户名。
            var (resolvedUserName, resolvedDomain) = ResolveLogonIdentity();

            // 显式配了「域\用户」时，框里也要带域：同名不同域是两个账户，
            // 只填后半段可能登到别人头上。微软账户例外——框里要的是邮箱。
            var dialogUserName = resolvedUserName;
            if (!string.IsNullOrEmpty(resolvedDomain)
                && !string.Equals(resolvedDomain, "MicrosoftAccount", StringComparison.OrdinalIgnoreCase))
            {
                dialogUserName = resolvedDomain + "\\" + resolvedUserName;
            }

            // 用户名只在字段为空时填，用户自己输过的不覆盖。
            //
            // 填错也不要紧：自动登录只有一次机会（MaxFillAttempts = 1），
            // 这次没成就交给用户手动输入，不会反复试。
            if (!FillAllowed())
            {
                return false;
            }

            if (userNameField is not null)
            {
                TrySetValue(
                    userNameField,
                    dialogUserName,
                    onlyWhenEmpty: true,
                    allowed: FillAllowed);
            }

            if (!FillAllowed())
            {
                return false;
            }

            if (!TrySetValue(
                    passwordField,
                    password,
                    onlyWhenEmpty: false,
                    allowed: FillAllowed))
            {
                return false;
            }

            if (!FillAllowed())
            {
                return false;
            }

            if (!TryInvokeConfirm(dialog, FillAllowed))
            {
                AppLog.Warn("自动登录：已填入密码，但没找到可点击的确认按钮。");
                return false;
            }

            // 停止监听后不要再把旧对话框记到新监听的去重槽里。
            // 设置和时限是在提交前检查的；成功提交后即使用户马上关掉自动
            // 填充或时限到期，也必须记录这次尝试，避免同一轮里再填一次。
            // 代次检查与写入在同一把锁内，防止旧监听覆盖新监听的去重槽。
            lock (_watchGate)
            {
                if (Volatile.Read(ref _watchGeneration) != generation)
                {
                    return false;
                }

                _lastFilledDialog = handle;
            }

            return true;
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or NotSupportedException
                                              or System.Runtime.InteropServices.COMException)
        {
            AppLog.Warn("自动登录：填写凭据弹窗失败。", exception);
            return false;
        }
    }

    /// <summary>
    /// 找当前存在的凭据弹窗。
    ///
    /// 现代系统上是 XAML 版（<c>Credential Dialog Xaml Host</c>），
    /// 但 <c>CredUIPromptForWindowsCredentials</c> 在部分配置下走的是经典 Win32 对话框
    /// （<c>#32770</c>）。两种都要认，否则「保存并验证」在某些机器上会填不进去。
    /// </summary>
    internal static IntPtr FindCredentialDialog()
    {
        // 现代凭据框（XAML 版）在 Windows 10/11 上由 CredentialUIBroker.exe 宿主，
        // 不是本进程创建的 —— 按本进程过滤会把真正的 RDP 凭据框排除掉，自动填充
        // 和全屏拉前台都会失效。这个类名本身也只被 CredUI 使用，保留原样。
        var handle = WindowNativeMethods.FindWindowByClassName(CredentialDialogClassName);
        if (handle != IntPtr.Zero)
        {
            return handle;
        }

        // 经典 Win32 凭据框走的是 #32770 —— 这是所有对话框的通用类名（UAC、别的
        // RDP 客户端、各种登录框），必须限定本进程，否则会把密码填进别人的框里。
        // 经典样式的凭据框是本进程内的 RDP ActiveX 弹的，过滤不会误伤。
        var ownProcessId = Environment.ProcessId;
        foreach (var keyword in LegacyDialogTitleKeywords)
        {
            handle = WindowNativeMethods.FindWindowByClassName(
                LegacyDialogClassName,
                keyword,
                processId: ownProcessId);
            if (handle != IntPtr.Zero)
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    private static bool TrySetValue(
        AutomationElement element,
        string value,
        bool onlyWhenEmpty,
        Func<bool>? allowed = null)
    {
        try
        {
            if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                || pattern is not ValuePattern valuePattern)
            {
                return false;
            }

            if (valuePattern.Current.IsReadOnly)
            {
                return false;
            }

            if (onlyWhenEmpty && !string.IsNullOrWhiteSpace(valuePattern.Current.Value))
            {
                return true;
            }

            // 取得并检查完 ValuePattern 后、真正写入前再确认一次，
            // 避免在枚举字段期间超时或用户关闭自动填充。
            if (allowed is not null && !allowed())
            {
                return false;
            }

            valuePattern.SetValue(value);
            return true;
        }
        catch (Exception exception) when (exception is ElementNotAvailableException
                                              or InvalidOperationException
                                              or ElementNotEnabledException)
        {
            return false;
        }
    }

    /// <summary>
    /// 点凭据框里的确认按钮。
    ///
    /// 按钮文案随系统语言变化，不能取「第一个可用按钮」兜底：遇到不认识的语言、
    /// 框里又有「取消」时，取第一个等于替用户点了取消，而调用方还会把它记成
    /// 「已经填过」，这一轮就再也不会重试。
    /// </summary>
    private static bool TryInvokeConfirm(AutomationElement dialog, Func<bool>? allowed = null)
    {
        var buttons = dialog.FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));

        // 按钮文案随系统语言变化，同时按 AutomationId 和常见名称匹配，命中一个即可。
        // 除中英文外补上繁体、韩、俄、西四语的确认字样：这些语言下原来一个都匹配不上，
        // 而 RDP 凭据框固定有「确认 / 取消」两个按钮，用「只剩一个按钮」兜底也救不回来，
        // 结果是密码填了却没提交，看起来像自动登录没生效。
        string[] preferredNames =
        [
            "确定", "確定", "확인", "ОК",
            "OK", "Aceptar",
            "继续", "Continue",
            "登录", "Sign in",
            "提交", "Submit"
        ];

        // 取消除外的字样：确认按钮被禁用时，取消会是「唯一可用的按钮」，
        // 单按钮兜底就会把它点下去——调用方还会记成「已经填过」，这一轮不再重试。
        string[] cancelNames = ["取消", "取消(&C)", "Cancel", "キャンセル", "취소", "Отмена", "Cancelar"];

        AutomationElement? matched = null;
        var otherEnabled = new List<AutomationElement>();

        foreach (AutomationElement button in buttons)
        {
            try
            {
                if (!button.Current.IsEnabled)
                {
                    continue;
                }

                var automationId = button.Current.AutomationId;
                if (string.Equals(automationId, "OkButton", StringComparison.OrdinalIgnoreCase))
                {
                    matched = button;
                    break;
                }

                var name = button.Current.Name;
                if (Array.Exists(preferredNames, candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)))
                {
                    matched = button;
                    break;
                }

                if (Array.Exists(cancelNames, candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)))
                {
                    // 取消类按钮永远不参与兜底。
                    continue;
                }

                otherEnabled.Add(button);
            }
            catch (ElementNotAvailableException)
            {
                return false;
            }
        }

        // 名称没匹配上时，只有「整个对话框就这一个可用按钮」才敢点：
        // 系统语言不认识、又同时有「取消」时，取第一个等于替用户点了取消，
        // 而调用方还会把它记成「已经填过」，这一轮就再也不会重试。
        var target = matched ?? (otherEnabled.Count == 1 ? otherEnabled[0] : null);
        if (target is null)
        {
            return false;
        }

        try
        {
            if (!target.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)
                || pattern is not InvokePattern invokePattern)
            {
                return false;
            }

            // 找到并检查确认按钮后、真正提交前再确认一次设置与时限。
            if (allowed is not null && !allowed())
            {
                return false;
            }

            invokePattern.Invoke();
            return true;
        }
        catch (Exception exception) when (exception is ElementNotAvailableException
                                              or InvalidOperationException
                                              or ElementNotEnabledException)
        {
            return false;
        }
    }

    private string? ReadPassword() =>
        CredentialManagerHelper.ReadCredential(GetCredentialTargetName(UserName))?.Password;

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(AutoLoginService));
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

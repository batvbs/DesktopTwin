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
    private const string WinlogonRegistryPath =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";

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

    public AutoLoginService(SettingsService settings)
    {
        _settings = settings;
        _credentials = new AccountCredentialStore(() => settings.Current.Automation, () => Environment.UserName,
            DpapiProtector.Protect, DpapiProtector.Unprotect,
            change => settings.Update(s => s with { Automation = change(s.Automation) }));
    }

    public bool IsEnabled => _settings.Current.Automation.AutoLoginEnabled;

    public bool HasStoredPassword => !string.IsNullOrEmpty(_credentials.ReadPassword());

    public string UserName => _credentials.UserName;

    public string AccountKey => _credentials.AccountKey;

    public static string Domain => Environment.UserDomainName;

    public IReadOnlyList<string> StoredAccountNames => _credentials.StoredAccountNames;

    public bool HasStoredPasswordFor(string userName) => _credentials.HasStoredPasswordFor(userName);

    public bool SavePassword(string plainText)
    {
        return _credentials.SavePassword(plainText);
    }

    public void ClearPassword()
    {
        _credentials.ClearPassword();
    }

    public enum PasswordCheckResult
    {
        Valid,

        InvalidPassword,

        AccountDisabled,

        PasswordExpired,

        AccountRestricted,

        AccountLocked,

        PasswordMustChange,

        Unknown
    }

    public PasswordCheckResult VerifyPassword(string password, out int errorCode)
    {
        var (userName, domain) = ResolveLogonIdentity();
        return VerifyPassword(userName, domain, password, out errorCode);
    }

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

    private const int NameUserPrincipal = 8;

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1838", Justification = "Bounded Unicode buffer matches the existing Win32 marshalling contract.")]
    private static extern bool GetUserNameEx(
        int nameFormat,
        System.Text.StringBuilder userName,
        ref int userNameSize);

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
            AppLog.Warn("查询 Entra 加入状态失败，按已加入处理。", exception);
            return true;
        }
    }

    private static bool IsDomainJoined()
    {
        var buffer = IntPtr.Zero;
        try
        {
            if (NetGetJoinInformation(null, out buffer, out var status) != 0)
            {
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

    private (string UserName, string? Domain) ResolveLogonIdentity()
    {
        var raw = _settings.Current.Automation.AutoLoginUserName;

        if (!string.IsNullOrWhiteSpace(raw))
        {
            var configured = raw.Trim();

            var separator = configured.IndexOf('\\');
            if (separator > 0 && separator < configured.Length - 1)
            {
                return (configured[(separator + 1)..], configured[..separator]);
            }

            if (configured.Contains('@'))
            {
                if (IsKnownMicrosoftAccount(configured))
                {
                    return (configured, "MicrosoftAccount");
                }

                return IsDomainJoined() || IsEntraJoined()
                    ? (configured, null)
                    : (configured, "MicrosoftAccount");
            }

            if (string.Equals(configured, Environment.UserName, StringComparison.OrdinalIgnoreCase))
            {
                return (configured, Environment.UserDomainName);
            }

            return (configured, Environment.MachineName);
        }

        if (TryGetCurrentUserPrincipal(out var upn)
            && upn.Contains('@')
            && !IsDomainJoined()
            && !IsEntraJoined())
        {
            return (upn, "MicrosoftAccount");
        }

        return (Environment.UserName, Environment.UserDomainName);
    }

    internal (string UserName, string Domain, string Password)? GetCredential() =>
        TryGetCredential(out var credential) ? (credential.UserName, credential.Domain, credential.Password) : null;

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

        var (userName, domain) = ResolveLogonIdentity();
        credential = new RdpCredential(userName, domain ?? string.Empty, password);
        return true;
    }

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

    public static bool TryOpenSystemAutoLoginSettings(out string error)
    {
        error = string.Empty;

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

internal readonly record struct RdpCredential(string UserName, string Domain, string Password);

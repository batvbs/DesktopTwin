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
using DesktopTwin.Contracts;
using DesktopTwin.Credentials;
using DesktopTwin.Interop;
using DesktopTwin.Models;
using Microsoft.Win32;
using DesktopTwin.Localization;

namespace DesktopTwin.Services;

internal sealed class AutoLoginService : IDisposable, ISessionAutoLogin
{
    private const string CredentialDialogClassName = "Credential Dialog Xaml Host";

    private const string LegacyDialogClassName = "#32770";

    private static readonly string[] LegacyDialogTitleKeywords = ["安全", "Security", "凭据", "Credential"];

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

    private const int MaxFillAttempts = 1;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan WatchDuration = TimeSpan.FromSeconds(60);

    private readonly SettingsService _settings;
    private readonly AccountCredentialStore _credentials;
    private readonly CredentialDialogWatch _watch = new();
    private IntPtr _lastFilledDialog;
    private bool _disposed;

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
        ThrowIfDisposed();
        return _credentials.SavePassword(plainText);
    }

    public void ClearPassword()
    {
        ThrowIfDisposed();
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

    (string UserName, string Domain, string Password)? ISessionAutoLogin.GetCredential() =>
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

    public void StartWatching()
    {
        if (_disposed || _watch.IsStarted || !IsEnabled || !HasStoredPassword)
        {
            return;
        }

        _watch.Start(WatchAsync);
    }

    public void StopWatching() => _watch.Stop();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watch.Dispose();
    }

    private async Task WatchAsync(CancellationToken token)
    {
        _lastFilledDialog = IntPtr.Zero;
        var elapsed = Stopwatch.StartNew();
        var attempts = 0;

        AppLog.Info("自动登录：开始监听 Windows 凭据弹窗。");

        while (!token.IsCancellationRequested
               && attempts < MaxFillAttempts
               && elapsed.Elapsed < WatchDuration)
        {
            try
            {
                await Task.Delay(PollInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested || !IsEnabled)
            {
                return;
            }

            if (!TryFillCredentialDialog(token))
            {
                continue;
            }

            attempts++;
            AppLog.Info($"自动登录：已填写凭据弹窗（第 {attempts} 次，上限 {MaxFillAttempts}）。");

            if (attempts >= MaxFillAttempts)
            {
                AppLog.Warn("自动登录：已达到本次连接的重试上限，停止自动填写。");
            }
        }
    }

    private bool TryFillCredentialDialog(CancellationToken token)
    {
        var handle = FindCredentialDialog();
        if (handle == IntPtr.Zero || handle == _lastFilledDialog)
        {
            return false;
        }

        var password = _credentials.ReadPassword();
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
                    return false;
                }
            }

            if (passwordField is null)
            {
                return false;
            }

            var (resolvedUserName, resolvedDomain) = ResolveLogonIdentity();

            var dialogUserName = resolvedUserName;
            if (!string.IsNullOrEmpty(resolvedDomain)
                && !string.Equals(resolvedDomain, "MicrosoftAccount", StringComparison.OrdinalIgnoreCase))
            {
                dialogUserName = resolvedDomain + "\\" + resolvedUserName;
            }

            if (userNameField is not null)
            {
                TrySetValue(userNameField, dialogUserName, onlyWhenEmpty: true, token);
            }

            if (!TrySetValue(passwordField, password, onlyWhenEmpty: false, token))
            {
                return false;
            }

            if (!TryInvokeConfirm(dialog, token))
            {
                AppLog.Warn("自动登录：已填入密码，但没找到可点击的确认按钮。");
                return false;
            }

            _lastFilledDialog = handle;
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

    internal static IntPtr FindCredentialDialog()
    {
        var handle = WindowNativeMethods.FindWindowByClassName(CredentialDialogClassName);
        if (handle != IntPtr.Zero)
        {
            return handle;
        }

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

    private bool TrySetValue(AutomationElement element, string value, bool onlyWhenEmpty, CancellationToken token)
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

            if (token.IsCancellationRequested || !IsEnabled) return false;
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

    private bool TryInvokeConfirm(AutomationElement dialog, CancellationToken token)
    {
        var buttons = dialog.FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));

        string[] preferredNames =
        [
            "确定", "確定", "확인", "ОК",
            "OK", "Aceptar",
            "继续", "Continue",
            "登录", "Sign in",
            "提交", "Submit"
        ];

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
                    continue;
                }

                otherEnabled.Add(button);
            }
            catch (ElementNotAvailableException)
            {
                return false;
            }
        }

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

            if (token.IsCancellationRequested || !IsEnabled) return false;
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

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

internal readonly record struct RdpCredential(string UserName, string Domain, string Password);

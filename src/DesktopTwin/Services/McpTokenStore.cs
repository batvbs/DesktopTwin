using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace DesktopTwin.Services;

/// <summary>
/// MCP 访问令牌的独立存储。
///
/// 令牌不再写入用户可读的 settings.json，而是放在
/// <c>%ProgramData%\DesktopTwin\Secrets\mcp-token.json</c>，目录和文件 ACL
/// 只授予 Administrators 与 SYSTEM；不按当前用户授权，也不继承父目录权限。
/// 这样同用户的中等完整性进程无法直接读取令牌。
/// </summary>
internal static class McpTokenStore
{
    private const int TokenBytes = 32;
    private const string TokenFileName = "mcp-token.json";
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>默认令牌文件路径。</summary>
    public static string TokenPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DesktopTwin",
        "Secrets",
        TokenFileName);

    /// <summary>
    /// 读取现有令牌；不存在时按需迁移 settings.json 里的旧令牌，或生成新令牌。
    /// </summary>
    /// <param name="settingsPath">旧 settings.json 路径，用于一次性迁移。</param>
    /// <param name="createIfMissing">没有令牌时是否生成。</param>
    public static string Ensure(string settingsPath, bool createIfMissing)
    {
        EnsureDirectorySecurity();
        ReapplyFileSecurity();

        var existing = TryReadCore();
        if (McpSecretStore.IsSafeToken(existing))
        {
            return existing!;
        }

        var legacy = TryReadLegacyToken(settingsPath);
        if (McpSecretStore.IsSafeToken(legacy))
        {
            Write(legacy!);
            return legacy!;
        }

        if (!createIfMissing)
        {
            return string.Empty;
        }

        var token = McpSecretStore.CreateBase64Url(TokenBytes);
        Write(token);
        return token;
    }

    /// <summary>读取令牌；不存在或格式无效时返回 null。</summary>
    public static string? TryRead()
    {
        try
        {
            EnsureDirectorySecurity();
            ReapplyFileSecurity();
            return TryReadCore();
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or System.Security.SecurityException
                                              or InvalidOperationException)
        {
            AppLog.Warn("读取 MCP 令牌失败。", exception);
            return null;
        }
    }

    /// <summary>写入令牌，并重新施加管理员专用 ACL。</summary>
    public static void Write(string token)
    {
        if (!McpSecretStore.IsSafeToken(token))
        {
            throw new ArgumentException("MCP 令牌格式无效。", nameof(token));
        }

        EnsureDirectorySecurity();
        var path = TokenPath;
        var payload = JsonSerializer.Serialize(
            new TokenDocument { AccessToken = token },
            SerializerOptions);
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, payload);
        File.Move(temporaryPath, path, overwrite: true);
        ApplyFileSecurity(path);
    }

    /// <summary>从旧 settings.json 读取 AccessToken，用于一次性迁移。</summary>
    internal static string? TryReadLegacyToken(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
        {
            return null;
        }

        // 读取失败必须向上抛出，让迁移保护保持开启；只有成功解析且确认
        // 不存在旧令牌时才返回 null。
        using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("Mcp", out var mcp)
            || mcp.ValueKind != JsonValueKind.Object
            || !mcp.TryGetProperty("AccessToken", out var token)
            || token.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = token.GetString();
        return McpSecretStore.IsSafeToken(value) ? value : null;
    }

    private static string? TryReadCore()
    {
        var path = TokenPath;
        if (!File.Exists(path))
        {
            return null;
        }

        var payload = File.ReadAllText(path);
        try
        {
            var document = JsonSerializer.Deserialize<TokenDocument>(payload, SerializerOptions);
            return document?.AccessToken;
        }
        catch (JsonException exception)
        {
            // 受保护令牌文件内容损坏不能等同于读取失败：视为没有可用令牌，
            // 让 Ensure 有机会从合法旧令牌迁移；访问失败仍向上抛出。
            AppLog.Warn("MCP 令牌文件内容损坏，忽略并尝试迁移旧令牌。", exception);
            return null;
        }
    }

    private static void EnsureDirectorySecurity()
    {
        var directory = Path.GetDirectoryName(TokenPath)
                        ?? throw new InvalidOperationException("MCP 令牌目录无效。");
        if (Directory.Exists(directory))
        {
            // 首次运行前普通用户可能已经预建目录和令牌文件。只要目录
            // 是重解析点或所有者不是管理员/SYSTEM，就不采用其中的内容。
            if (!IsTrustedPath(directory, isDirectory: true))
            {
                throw new InvalidOperationException(
                    "MCP 令牌目录的来源不可信，拒绝读取或覆盖其中的令牌。");
            }
        }
        else
        {
            Directory.CreateDirectory(directory);
        }

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var administrators = new SecurityIdentifier(
            WellKnownSidType.BuiltinAdministratorsSid,
            null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.SetOwner(administrators);
        security.AddAccessRule(new FileSystemAccessRule(
            administrators,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            system,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
    }

    private static void ReapplyFileSecurity()
    {
        if (File.Exists(TokenPath))
        {
            if (!IsTrustedPath(TokenPath, isDirectory: false))
            {
                throw new InvalidOperationException(
                    "MCP 令牌文件的来源不可信，拒绝读取其中的令牌。");
            }

            ApplyFileSecurity(TokenPath);
        }
    }

    private static bool IsTrustedPath(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo info = isDirectory
                ? new DirectoryInfo(path)
                : new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            FileSystemSecurity security = isDirectory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
            var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return owner != null
                   && (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                       || owner.IsWellKnown(WellKnownSidType.LocalSystemSid));
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            AppLog.Warn($"无法验证 MCP 令牌路径的来源：{path}", exception);
            return false;
        }
    }

    private static void ApplyFileSecurity(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var administrators = new SecurityIdentifier(
            WellKnownSidType.BuiltinAdministratorsSid,
            null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.SetOwner(administrators);
        security.AddAccessRule(new FileSystemAccessRule(
            administrators,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            system,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private sealed class TokenDocument
    {
        public string AccessToken { get; set; } = string.Empty;
    }
}

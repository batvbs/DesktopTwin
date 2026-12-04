using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;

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
    private static int _tokenRotated;
    private static int _rotationRequired;
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// 安全修复导致令牌轮换时返回 true，并清除待通知标记。
    /// </summary>
    public static bool ConsumeTokenRotation() =>
        Interlocked.Exchange(ref _tokenRotated, 0) != 0;

    /// <summary>
    /// 统一加固 <c>%ProgramData%\DesktopTwin</c> 父目录：
    /// 管理员/SYSTEM 完全控制，普通用户仅可读取和遍历。
    /// </summary>
    internal static void HardenDesktopTwinRoot(string path)
    {
        if (File.Exists(path))
        {
            throw new IOException($"目录被同名文件占用：{path}");
        }

        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }

        if (IsReparsePoint(path))
        {
            throw new IOException($"拒绝使用重解析点目录：{path}");
        }

        ApplyParentDirectorySecurity(path, setOwner: true);
    }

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
        lock (Sync)
        {
            return EnsureCore(settingsPath, createIfMissing);
        }
    }

    private static string EnsureCore(string settingsPath, bool createIfMissing)
    {
        var directoryRepaired = EnsureDirectorySecurity();
        var fileTrusted = ReapplyFileSecurity();
        if (directoryRepaired || !fileTrusted)
        {
            // 记住必须轮换；MCP 关闭时先不生成令牌，等启用后再换。
            Interlocked.Exchange(ref _rotationRequired, 1);
            if (!createIfMissing)
            {
                return string.Empty;
            }

            // 目录或令牌文件曾经不可信：不读取旧令牌，直接轮换。
            var rotated = McpSecretStore.CreateBase64Url(TokenBytes);
            Write(rotated);
            Interlocked.Exchange(ref _rotationRequired, 0);
            Interlocked.Exchange(ref _tokenRotated, 1);
            return rotated;
        }

        if (Volatile.Read(ref _rotationRequired) != 0)
        {
            // 上次因 MCP 关闭只做了目录修复，没有生成令牌；现在启用
            // MCP，必须轮换，而不能把旧令牌重新迁回。
            var rotated = McpSecretStore.CreateBase64Url(TokenBytes);
            Write(rotated);
            Interlocked.Exchange(ref _rotationRequired, 0);
            Interlocked.Exchange(ref _tokenRotated, 1);
            return rotated;
        }

        var existing = TryReadCore(out var corrupted);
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
        if (corrupted)
        {
            // 内容损坏导致旧令牌被替换，现有客户端会认证失败，需要提示。
            Interlocked.Exchange(ref _tokenRotated, 1);
        }

        return token;
    }

    /// <summary>读取令牌；不存在或格式无效时返回 null。</summary>
    public static string? TryRead()
    {
        try
        {
            EnsureDirectorySecurity();
            if (!ReapplyFileSecurity())
            {
                return null;
            }

            return TryReadCore(out _);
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
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None))
            using (var writer = new StreamWriter(
                       stream,
                       new System.Text.UTF8Encoding(false)))
            {
                writer.Write(payload);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch (Exception exception) when (exception is IOException
                                                  or UnauthorizedAccessException)
            {
                AppLog.Warn($"清理 MCP 令牌临时文件失败：{temporaryPath}", exception);
            }
        }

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

    private static string? TryReadCore(out bool corrupted)
    {
        corrupted = false;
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
            corrupted = true;
            return null;
        }
    }

    /// <summary>
    /// 确保令牌目录可信；若原先不可信则尽量修复。
    /// </summary>
    /// <returns>是否执行过修复。修复后必须轮换令牌。</returns>
    private static bool EnsureDirectorySecurity()
    {
        var directory = Path.GetDirectoryName(TokenPath)
                        ?? throw new InvalidOperationException("MCP 令牌目录无效。");
        var parent = Path.GetDirectoryName(directory)
                     ?? throw new InvalidOperationException("MCP 令牌父目录无效。");
        var repaired = false;

        var parentExisted = Directory.Exists(parent);
        var parentTrusted = parentExisted
                            && IsTrustedPath(
                                parent,
                                isDirectory: true,
                                allowUsersReadOnly: true);
        if (!parentExisted)
        {
            Directory.CreateDirectory(parent);
        }
        else if (!parentTrusted)
        {
            RepairDirectory(parent, isParent: true);
            repaired = true;
        }

        // 即使所有者可信，父目录也不能保留普通用户写入权限，否则
        // Secrets 子目录仍可能在检查后被人替换。
        ApplyParentDirectorySecurity(parent, setOwner: !parentTrusted);

        var directoryExisted = Directory.Exists(directory);
        var directoryTrusted = directoryExisted && IsTrustedPath(directory, isDirectory: true);
        if (!directoryExisted)
        {
            Directory.CreateDirectory(directory);
        }
        else if (!directoryTrusted)
        {
            RepairDirectory(directory, isParent: false);
            repaired = true;
        }

        ApplyDirectorySecurity(directory, setOwner: !directoryTrusted);
        if (repaired)
        {
            CleanupTemporaryTokenFiles(directory);
        }

        return repaired;
    }

    private static void CleanupTemporaryTokenFiles(string directory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(
                         directory,
                         TokenFileName + "*.tmp"))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception exception) when (exception is IOException
                                                      or UnauthorizedAccessException)
                {
                    AppLog.Warn($"删除残留 MCP 令牌临时文件失败：{file}", exception);
                }
            }
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException)
        {
            AppLog.Warn($"枚举 MCP 令牌临时文件失败：{directory}", exception);
        }
    }

    private static void RepairDirectory(string path, bool isParent)
    {
        if (IsReparsePoint(path))
        {
            // 只删除链接本身，绝不递归删除目标内容。
            Directory.Delete(path, recursive: false);
        }

        Directory.CreateDirectory(path);
        if (isParent)
        {
            ApplyParentDirectorySecurity(path, setOwner: true);
        }
        else
        {
            ApplyDirectorySecurity(path, setOwner: true);
        }
    }

    private static void ApplyParentDirectorySecurity(string path, bool setOwner)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var administrators = new SecurityIdentifier(
            WellKnownSidType.BuiltinAdministratorsSid,
            null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        if (setOwner)
        {
            security.SetOwner(administrators);
        }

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
        // 允许普通用户遍历父目录以读取 Agent，但不能创建/替换子目录。
        security.AddAccessRule(new FileSystemAccessRule(
            users,
            FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void ApplyDirectorySecurity(string path, bool setOwner)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var administrators = new SecurityIdentifier(
            WellKnownSidType.BuiltinAdministratorsSid,
            null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        if (setOwner)
        {
            security.SetOwner(administrators);
        }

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
        new DirectoryInfo(path).SetAccessControl(security);
    }

    /// <returns>令牌文件是否可信；不可信时已删除，需要重新生成。</returns>
    private static bool ReapplyFileSecurity()
    {
        if (!File.Exists(TokenPath))
        {
            return true;
        }

        if (!IsTrustedPath(TokenPath, isDirectory: false, allowUsersReadOnly: false))
        {
            try
            {
                File.Delete(TokenPath);
            }
            catch (Exception exception) when (exception is IOException
                                                  or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    "MCP 令牌文件不可信且无法删除。", exception);
            }

            return false;
        }

        ApplyFileSecurity(TokenPath, setOwner: false);
        return true;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "无法检查 MCP 令牌路径是否为重解析点：" + path,
                exception);
        }
    }

    private static bool IsTrustedPath(
        string path,
        bool isDirectory,
        bool allowUsersReadOnly = false)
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
                ? new DirectoryInfo(path).GetAccessControl(
                    AccessControlSections.Owner | AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(
                    AccessControlSections.Owner | AccessControlSections.Access);
            var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner == null
                || (!owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                    && !owner.IsWellKnown(WellKnownSidType.LocalSystemSid)))
            {
                return false;
            }

            foreach (FileSystemAccessRule rule in security.GetAccessRules(
                         includeExplicit: true,
                         includeInherited: true,
                         targetType: typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }

                var sid = rule.IdentityReference as SecurityIdentifier;
                if (sid != null
                    && (sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                        || sid.IsWellKnown(WellKnownSidType.LocalSystemSid)))
                {
                    continue;
                }

                if (!allowUsersReadOnly)
                {
                    // 令牌目录/文件不允许任何非管理员 Allow 规则。
                    return false;
                }

                // 不要用 Modify/FullControl 做位测试：它们包含读/执行位，
                // 与 ReadAndExecute 取交集永远非零，会把只读 ACE 误判为可写。
                var writeRights = FileSystemRights.Write
                                  | FileSystemRights.Delete
                                  | FileSystemRights.DeleteSubdirectoriesAndFiles
                                  | FileSystemRights.ChangePermissions
                                  | FileSystemRights.TakeOwnership;
                if ((rule.FileSystemRights & writeRights) != 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            AppLog.Warn($"无法验证 MCP 令牌路径的来源：{path}", exception);
            return false;
        }
    }

    private static void ApplyFileSecurity(string path, bool setOwner = true)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var administrators = new SecurityIdentifier(
            WellKnownSidType.BuiltinAdministratorsSid,
            null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        if (setOwner)
        {
            security.SetOwner(administrators);
        }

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

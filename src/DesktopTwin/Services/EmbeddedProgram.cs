using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;

namespace DesktopTwin.Services;

/// <summary>
/// 把随主程序嵌入的辅助 exe 解压到按内容哈希命名的目录。
/// 只信任当前程序集里的资源；文件已存在时必须哈希一致。
/// </summary>
internal static class EmbeddedProgram
{
    internal static string Ensure(string resourceName, string? baseDirectory = null)
    {
        var bytes = ReadResourceBytes(resourceName);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var directory = Path.Combine(
            baseDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DesktopTwin",
                "Embedded"),
            hash);
        Directory.CreateDirectory(directory);
        EnsureCacheReadable(Path.GetDirectoryName(directory)!, includeFile: false);
        EnsureCacheReadable(directory, includeFile: false);
        var path = Path.Combine(directory, resourceName);
        // 同一个内容哈希的修复/发布必须跨进程串行；名字加入当前用户 SID，
        // 避免不同账户的独立缓存共用一把锁而被其他账户占住。
        var cacheOwner = WindowsIdentity.GetCurrent().User?.Value ?? "unknown";
        using var mutex = new Mutex(false,
            "Global\\DesktopTwin.Embedded." + cacheOwner + "." + hash);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (AbandonedMutexException)
            {
                // 上一个进程在发布期间退出；锁已经归当前线程所有。
                acquired = true;
            }

            if (!acquired)
            {
                throw new IOException($"等待内嵌程序缓存锁超时：{resourceName}");
            }

            if (File.Exists(path))
            {
                if (CryptographicOperations.FixedTimeEquals(
                        SHA256.HashData(File.ReadAllBytes(path)),
                        SHA256.HashData(bytes)))
                {
                    EnsureCacheReadable(directory, includeFile: true, path);
                    return path;
                }

                // 缓存文件损坏时删除它，继续用内嵌字节重新发布。
                // 否则同一个内容哈希会让后续每次启动都命中坏文件。
                File.Delete(path);
            }

            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                try
                {
                    File.Move(temporary, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    {
                        throw;
                    }
                }
            }
            finally
            {
                File.Delete(temporary);
            }

            EnsureCacheReadable(directory, includeFile: true, path);
            return path;
        }
        finally
        {
            if (acquired)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    /// <summary>
    /// 把需要以管理员权限运行的嵌入式程序释放到受保护的 ProgramData 目录。
    /// 目录和文件仅允许 Administrators/SYSTEM 写入，普通用户只能读取和执行；
    /// 这样计划任务打开映像前普通权限进程无法替换文件。
    /// </summary>
    /// <param name="resourceName">嵌入资源名。</param>
    /// <param name="productDirectory">
    /// 产品数据根目录；默认 <c>%ProgramData%\DesktopTwin</c>。测试可传入隔离目录。
    /// </param>
    internal static string EnsureProtected(string resourceName, string? productDirectory = null)
    {
        var bytes = ReadResourceBytes(resourceName);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var productRoot = Path.GetFullPath(productDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DesktopTwin"));
        var receiverRoot = Path.Combine(productRoot, "InputReceiver");
        SessionAgentService.EnsureProtectedDirectory(productRoot);
        SessionAgentService.EnsureProtectedDirectory(receiverRoot);
        var directory = Path.Combine(receiverRoot, hash);
        SessionAgentService.EnsureProtectedDirectory(directory);
        var path = Path.Combine(directory, resourceName);

        using var mutex = new Mutex(false, "Global\\DesktopTwin.ProtectedProgram." + hash);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                throw new IOException($"等待受保护程序缓存锁超时：{resourceName}");
            }

            if (File.Exists(path))
            {
                SessionAgentService.ProtectProtectedFile(path);
                if (File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                {
                    return path;
                }
            }

            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var retiredPath = path + ".old";
            try
            {
                using (File.Create(tempPath))
                {
                }

                // 先创建空文件并立即加固，再写入程序内容，不能先写完整 exe 再收紧 ACL。
                SessionAgentService.ProtectProtectedFile(tempPath);
                File.WriteAllBytes(tempPath, bytes);
                SessionAgentService.ValidateProtectedFile(tempPath);

                if (File.Exists(path))
                {
                    TryDeleteFile(retiredPath);
                    File.Move(path, retiredPath);
                }

                try
                {
                    File.Move(tempPath, path);
                }
                catch
                {
                    if (!File.Exists(path) && File.Exists(retiredPath))
                    {
                        File.Move(retiredPath, path);
                    }

                    throw;
                }

                SessionAgentService.ValidateProtectedFile(path);
                TryDeleteFile(retiredPath);
                AppLog.Info($"受保护程序已释放：{path}");
                return path;
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }
        finally
        {
            if (acquired)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private static byte[] ReadResourceBytes(string resourceName)
    {
        using var stream = typeof(EmbeddedProgram).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"缺少内嵌程序 {resourceName}。");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 旧文件/临时文件清理失败不影响当前已验证的新文件；下次启动会再清理。
        }
    }

    /// <summary>
    /// 接收端以普通权限运行时需要读取并执行缓存；令牌加固只应限制
    /// <c>Secrets</c>，不能把 <c>Embedded</c> 一并锁成管理员专用。
    /// </summary>
    private static void EnsureCacheReadable(
        string directory,
        bool includeFile,
        string? filePath = null)
    {
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var directoryInfo = new DirectoryInfo(directory);
        var security = directoryInfo.GetAccessControl(AccessControlSections.Access);
        var directoryRule = new FileSystemAccessRule(
            users,
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow);
        security.RemoveAccessRuleSpecific(directoryRule);
        security.AddAccessRule(directoryRule);
        directoryInfo.SetAccessControl(security);

        if (!includeFile || string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            return;
        }

        var fileInfo = new FileInfo(filePath);
        var fileSecurity = fileInfo.GetAccessControl(AccessControlSections.Access);
        var fileRule = new FileSystemAccessRule(
            users,
            FileSystemRights.ReadAndExecute,
            AccessControlType.Allow);
        fileSecurity.RemoveAccessRuleSpecific(fileRule);
        fileSecurity.AddAccessRule(fileRule);
        fileInfo.SetAccessControl(fileSecurity);
    }
}

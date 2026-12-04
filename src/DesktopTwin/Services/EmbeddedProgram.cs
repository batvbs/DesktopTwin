using System;
using System.IO;
using System.Security.Cryptography;

namespace DesktopTwin.Services;

/// <summary>
/// 把随主程序嵌入的辅助 exe 解压到按内容哈希命名的目录。
/// 只信任当前程序集里的资源；文件已存在时必须哈希一致。
/// </summary>
internal static class EmbeddedProgram
{
    internal static string Ensure(string resourceName, string? baseDirectory = null)
    {
        using var stream = typeof(EmbeddedProgram).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"缺少内嵌程序 {resourceName}。");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var directory = Path.Combine(
            baseDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DesktopTwin",
                "Embedded"),
            hash);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, resourceName);
        if (File.Exists(path))
        {
            if (!CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(File.ReadAllBytes(path)),
                    SHA256.HashData(bytes)))
            {
                throw new IOException($"内嵌程序 {resourceName} 校验失败。");
            }

            return path;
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

        return path;
    }
}

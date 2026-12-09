using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text;

namespace DesktopTwin.Services;

/// <summary>
/// 极简文件日志。桌面分身出问题时，用户几乎只能依赖日志定位原因，
/// 因此这里保证：线程安全、单文件按天滚动、写失败不影响主流程。
/// </summary>
public static class AppLog
{
    private const int RetainedDays = 14;
    private const int MaxLogBytes = 4 * 1024 * 1024;
    private static string? _lastLogDay;
    private static readonly Regex Secret = new(
        @"(?ix) (bearer\s+)[\w.+/=_-]+ | ((?:password|passwd|pwd|secret|token|api[-_]?key|authorization)\s*[""']?\s*(?:=|:)\s*)(?:bearer\s+)?(?:""[^""]*""|'[^']*'|[^\s,;}]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly object SyncRoot = new();
    private static string? _logDirectory;

    /// <summary>
    /// 日志目录，默认 <c>%AppData%\DesktopTwin\logs</c>。
    /// </summary>
    public static string LogDirectory => _logDirectory ??= EnsureDirectory();

    /// <summary>
    /// 写入一条信息级日志。
    /// </summary>
    public static void Info(string message)
    {
        Write("INFO ", message, exception: null);
    }

    /// <summary>
    /// 写入一条警告级日志。
    /// </summary>
    public static void Warn(string message, Exception? exception = null)
    {
        Write("WARN ", message, exception);
    }

    /// <summary>
    /// 写入一条错误级日志。
    /// </summary>
    public static void Error(string message, Exception? exception = null)
    {
        Write("ERROR", message, exception);
    }

    private static void Write(string level, string message, Exception? exception)
    {
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(" [").Append(level).Append("] ")
            .Append(message);

        if (exception is not null)
        {
            line.AppendLine().Append(exception);
        }

        var text = Redact(line.ToString());
        if (text.Length > 16384)
            text = text[..16384];
        System.Diagnostics.Debug.WriteLine(text);

        try
        {
            lock (SyncRoot)
            {
                var directory = LogDirectory;
                var day = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (day != _lastLogDay)
                {
                    CleanupOldFiles(directory);
                    _lastLogDay = day;
                }

                var file = Path.Combine(directory, $"desktop-twin-{day}.log");
                if (new FileInfo(file) is { Exists: true, Length: >= MaxLogBytes })
                    File.Move(file, Path.ChangeExtension(file, "previous.log"), overwrite: true);

                File.AppendAllText(file, text + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception writeException) when (writeException is IOException
                                                   or UnauthorizedAccessException)
        {
            // 日志写不进去不应影响功能，直接放弃这一条。
        }
    }

    internal static string ReadRecent()
    {
        lock (SyncRoot)
        {
            var file = Directory.EnumerateFiles(LogDirectory, "desktop-twin-*.log")
                .MaxBy(File.GetLastWriteTimeUtc);
            if (file is null)
                return string.Empty;

            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Position = Math.Max(0, stream.Length - 256 * 1024);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            if (stream.Position > 0)
                _ = reader.ReadLine();
            return Redact(reader.ReadToEnd());
        }
    }

    private static string Redact(string text) => Secret.Replace(text, "$1$2[redacted]");

    private static string EnsureDirectory()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DesktopTwin",
            "logs");

        try
        {
            Directory.CreateDirectory(directory);
            CleanupOldFiles(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Path.GetTempPath();
        }

        return directory;
    }

    private static void CleanupOldFiles(string directory)
    {
        var threshold = DateTime.Now.AddDays(-RetainedDays);
        foreach (var file in Directory.EnumerateFiles(directory, "desktop-twin-*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < threshold)
                {
                    File.Delete(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 清理失败可以忽略。
            }
        }
    }
}

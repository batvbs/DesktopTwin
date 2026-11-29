using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System;
using DesktopTwin.Services;

namespace DesktopTwin.Localization;

internal static class Locale
{
    public const string FileExtension = ".lng";

    private static readonly Dictionary<string, string> Entries =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool IsLoaded { get; private set; }

    public static string? LoadedPath { get; private set; }

    public static int LoadedCount => Entries.Count;

    public static string Get(string key)
    {
        if (Entries.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value))
        {
            return value;
        }

        return Strings.TryGet(key, out var fallback) ? fallback : key;
    }

    public static string Format(string key, params object?[] args)
    {
        var template = Get(key);
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            AppLog.Warn($"本地化字符串的占位符不合法：{key}");
            return template;
        }
    }

    public static void Initialize()
    {
        try
        {
            var path = ResolvePath();
            if (path is null)
            {
                AppLog.Info("没有找到外部语言文件，界面使用内置简体中文。");
                return;
            }

            var text = File.ReadAllText(path, Encoding.UTF8);
            var count = Load(text);
            IsLoaded = true;
            LoadedPath = path;
            MarkForeignLanguageIfNeeded();
            AppLog.Info($"已加载界面语言文件 {path}（{count} 条，共 {Strings.Count} 条内置文字）。");
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            AppLog.Warn("读取界面语言文件失败，继续使用内置简体中文。", exception);
        }
    }

    public static string? ResolvePath()
    {
        var (directory, baseName) = GetProgramIdentity();
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(baseName))
        {
            return null;
        }

        var candidate = Path.Combine(directory, baseName + FileExtension);
        return File.Exists(candidate) ? candidate : null;
    }

    public static (string Directory, string BaseName) GetProgramIdentity()
    {
        var executable = Environment.ProcessPath;
        var baseName = executable is null ? null : Path.GetFileNameWithoutExtension(executable);

        if (!string.IsNullOrEmpty(baseName)
            && !string.Equals(baseName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return (Path.GetDirectoryName(executable!) ?? string.Empty, baseName);
        }

        var assemblyName = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
        return (AppContext.BaseDirectory, assemblyName ?? "DesktopTwin");
    }

    public static int Load(string content)
    {
        Entries.Clear();
        var count = 0;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';')
            {
                continue;
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line.Substring(0, separator).Trim();
            if (key.Length == 0)
            {
                continue;
            }

            var value = Unescape(line.Substring(separator + 1));
            if (value.Length == 0)
            {
                Entries.Remove(key);
                continue;
            }

            Entries[key] = value;
            count++;
        }

        return count;
    }

    public static string BuildTemplate()
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 桌面分身 · 界面语言文件（简体中文原文）");
        builder.AppendLine("#");
        builder.AppendLine("# 用法：");
        builder.AppendLine("#   1. 把本文件与程序放在同一个目录，文件名改成与程序相同（如 DesktopTwin.lng）；");
        builder.AppendLine("#   2. 把等号右边的文字翻译成目标语言，保存为 UTF-8；");
        builder.AppendLine("#   3. 重新启动程序即可生效。程序不带语言切换入口，靠这个文件决定界面语言。");
        builder.AppendLine("#");
        builder.AppendLine("# 说明：");
        builder.AppendLine("#   - 以 # 或 ; 开头的行是注释，空行会被忽略；");
        builder.AppendLine("#   - 键名不要改，只改等号右边的内容；");
        builder.AppendLine("#   - 值里可以用 \\n 表示换行、\\t 表示制表符；");
        builder.AppendLine("#   - {0}、{1} 是占位符，翻译时保留它们的位置（顺序可以调整）；");
        builder.AppendLine("#   - 某个键不写或留空，程序会回退到内置简体中文。");
        builder.AppendLine();

        foreach (var entry in Strings.All)
        {
            builder.Append(entry.Key).Append('=').AppendLine(Escape(entry.Value));
        }

        return builder.ToString();
    }

    public static string Escape(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("\r\n", "\\n")
            .Replace("\n", "\\n")
            .Replace("\r", "\\n")
            .Replace("\t", "\\t");
    }

    public static string Unescape(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (current != '\\' || index == value.Length - 1)
            {
                builder.Append(current);
                continue;
            }

            index++;
            switch (value[index])
            {
                case 'n':
                    builder.Append('\n');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 't':
                    builder.Append('\t');
                    break;
                case '\\':
                    builder.Append('\\');
                    break;
                default:
                    builder.Append('\\').Append(value[index]);
                    break;
            }
        }

        return builder.ToString();
    }

    private static void MarkForeignLanguageIfNeeded()
    {
        if (LoadedCount >= Strings.Count)
        {
            AppLog.Info("界面语言文件覆盖了全部内置文字。");
        }
        else
        {
            AppLog.Info($"界面语言文件缺少 {Strings.Count - LoadedCount} 条，缺失的键回退到内置中文。");
        }
    }
}

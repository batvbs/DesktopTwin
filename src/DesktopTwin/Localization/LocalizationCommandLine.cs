using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System;
using Microsoft.Win32.SafeHandles;

namespace DesktopTwin.Localization;

internal static class LocalizationCommandLine
{
    public const string ExportSwitch = "--export-lng";

    public static bool TryHandle(string[] args)
    {
        if (!ContainsExportSwitch(args))
        {
            return false;
        }

        try
        {
            var (_, baseName) = Locale.GetProgramIdentity();
            var target = Path.Combine(Environment.CurrentDirectory, baseName + Locale.FileExtension);

            var backup = CreateBackupIfExists(target);

            File.WriteAllText(target, Locale.BuildTemplate(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var feedback = "Language template written: " + target
                + Environment.NewLine
                + Strings.Count + " entries. Translate the text on the right of each '=',"
                + Environment.NewLine
                + "save as UTF-8, keep the same file name next to the program"
                + Environment.NewLine
                + "(DesktopTwin.exe -> DesktopTwin.lng), then relaunch the app.";

            if (backup is not null)
            {
                feedback += Environment.NewLine
                    + Environment.NewLine
                    + "NOTE: this file already existed and was overwritten. The previous"
                    + Environment.NewLine
                    + "version was kept as: " + backup;
            }

            WriteFeedback(feedback);
            Services.AppLog.Info($"命令行导出语言模板：{target}（{Strings.Count} 条）"
                + (backup is null ? string.Empty : $"；原文件已备份为 {backup}"));
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            WriteFeedback("Failed to write the language template: " + exception.Message);
            Services.AppLog.Warn("命令行导出语言模板失败。", exception);
        }

        return true;
    }

    private static string? CreateBackupIfExists(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var backup = Path.Combine(
                Path.GetDirectoryName(path) ?? Environment.CurrentDirectory,
                Path.GetFileNameWithoutExtension(path) + ".bak-" + stamp + Locale.FileExtension);

            File.Move(path, backup);
            return backup;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException)
        {
            Services.AppLog.Warn("导出语言模板前备份原文件失败，将继续覆盖。", exception);
            return null;
        }
    }

    private static bool ContainsExportSwitch(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, ExportSwitch, StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "-export-lng", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteFeedback(string text)
    {
        try
        {
            if (Console.IsOutputRedirected)
            {
                using var stdout = Console.OpenStandardOutput();
                var payload = Encoding.UTF8.GetBytes(text + Environment.NewLine);
                stdout.Write(payload, 0, payload.Length);
                stdout.Flush();
                return;
            }

            if (!NativeConsole.TryAttachParentConsole())
            {
                return;
            }

            using var handle = NativeConsole.OpenConsoleOutput();
            if (handle.IsInvalid)
            {
                return;
            }

            NativeConsole.WriteConsole(handle, text + Environment.NewLine);
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or ArgumentException
                                              or NotSupportedException)
        {
        }
    }
}

internal static class NativeConsole
{
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WriteConsoleW(
        SafeFileHandle consoleOutput,
        string text,
        uint textLength,
        out uint written,
        IntPtr reserved);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    public static bool TryAttachParentConsole()
    {
        try
        {
            return AttachConsole(AttachParentProcess);
        }
        catch (Exception exception) when (exception is DllNotFoundException
                                              or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static void WriteConsole(SafeFileHandle consoleOutput, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        WriteConsoleW(
            consoleOutput,
            text,
            (uint)text.Length,
            out _,
            IntPtr.Zero);
    }

    public static SafeFileHandle OpenConsoleOutput()
    {
        return CreateFileW(
            "CONOUT$",
            GenericWrite | GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
    }
}

using System;
using System.Globalization;
using System.IO;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;
using Microsoft.Win32;

namespace DesktopTwin.Services;

/// <summary>
/// 在新分身登录时预设 Explorer 的会话内启动标记。Windows 没有公开的 Child Session
/// 自启动开关。这两个易失子键沿用 Explorer 自身的会话状态，不更改共享启动入口。
/// </summary>
internal static class ChildSessionStartup
{
    private const string ExplorerSessions = @"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo";

    internal static async Task SuppressExplorerStartupAsync(uint parentSessionId, CancellationToken cancellationToken)
    {
        string? previousKey = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var key = GetMarkerPath(ChildSessionNativeMethods.TryGetChildSessionId(), parentSessionId);
                if (key is not null)
                {
                    using var startup = Registry.CurrentUser.CreateSubKey(
                        key + @"\StartupHasBeenRun", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
                    using var run = Registry.CurrentUser.CreateSubKey(
                        key + @"\RunStuffHasBeenRun", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);

                    if (key != previousKey)
                    {
                        AppLog.Info("已为当前分身会话预设 Explorer 启动标记：" + key);
                        previousKey = key;
                    }
                }

                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            AppLog.Warn("无法设置分身会话的 Explorer 启动标记，Windows 将按原设置启动。", exception);
        }
    }

    internal static string? GetMarkerPath(uint? childSessionId, uint parentSessionId) =>
        childSessionId is { } id && id > 0 && id != uint.MaxValue && id != parentSessionId
            ? $@"{ExplorerSessions}\{id.ToString(CultureInfo.InvariantCulture)}"
            : null;
}

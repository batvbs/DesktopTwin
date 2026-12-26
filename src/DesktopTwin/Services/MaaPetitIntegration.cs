using System;
using System.IO;
using DesktopTwin.Models;

namespace DesktopTwin.Services;

/// <summary>
/// MaaPetit 原生客户端点击“桌面分身”时使用的受控入口。
///
/// 该模式只允许启动本程序同目录下的 MaaPetit.exe，不接收调用方提供的路径或参数。
/// 用户点击按钮本身就是本次自动启动和提权的明确意图，因此这里签发只对该固定
/// 目标有效的 DPAPI 凭据；普通桌面分身的其它启动目标不会被保留或执行。
/// </summary>
internal static class MaaPetitIntegration
{
    public const string LaunchSwitch = "--maa-petit";
    private const string ClientFileName = "MaaPetit.exe";
    private const string IsolatedClientFolder = "MaaPetitTwinInstance";

    /// <summary>判断本次进程是否由伴侣客户端以集成模式启动。</summary>
    public static bool IsRequested(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, LaunchSwitch, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 为当前进程签发本次启动凭据，并只保留同目录隔离客户端的自动启动目标。
    /// </summary>
    /// <param name="settings">待更新的设置服务。</param>
    /// <param name="baseDirectory">辅助程序所在目录；测试可传入临时目录。</param>
    public static bool ConfigureForCurrentClient(
        SettingsService settings,
        string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // 桌面分身里的 MaaPetit 使用独立的安装/数据目录。MaaPetit 的单实例锁按数据目录生效，
        // 直接启动同目录主程序会与主桌面的 MaaPetit 冲突并立即退出。
        var targetPath = Path.GetFullPath(Path.Combine(
            baseDirectory ?? AppContext.BaseDirectory,
            IsolatedClientFolder,
            ClientFileName));
        if (!File.Exists(targetPath))
        {
            AppLog.Warn($"MaaPetit 集成模式：未找到同目录客户端 {targetPath}，取消自动连接。");
            return false;
        }

        var workingDirectory = Path.GetDirectoryName(targetPath)!;
        const string arguments = "";
        var current = settings.Current.Launch.Targets.Find(item =>
            string.Equals(item.Path, targetPath, StringComparison.OrdinalIgnoreCase));
        var consent = current is not null && current.RunAsAdministrator
            && current.LaunchOnConnect
            && string.Equals(current.Arguments, arguments, StringComparison.Ordinal)
            && string.Equals(current.WorkingDirectory, workingDirectory, StringComparison.OrdinalIgnoreCase)
            && ElevatedLaunchConsent.IsValid(
                current.ElevatedLaunchConsent, targetPath, arguments, workingDirectory)
            ? current.ElevatedLaunchConsent
            : ElevatedLaunchConsent.Issue(targetPath, arguments, workingDirectory);

        if (string.IsNullOrWhiteSpace(consent))
        {
            AppLog.Warn("MaaPetit 集成模式：无法签发本次自动启动凭据，取消自动连接。");
            return false;
        }

        // 本入口专用于 MaaPetit。替换旧清单，避免之前试验留下的启动器或其它目标
        // 在用户点击时被一并拉起。这里只改分身自己的 settings.json。
        settings.UpdateLaunchTargets(targets =>
        {
            targets.Clear();
            targets.Add(new LaunchTarget
            {
                Path = targetPath,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RunAsAdministrator = true,
                LaunchOnConnect = true,
                ElevatedLaunchConsent = consent
            });
        });
        settings.Current.Session.StartupAppsEnabled = false;
        if (!settings.Flush())
        {
            AppLog.Warn("MaaPetit 集成模式：启动目标已准备，但设置暂未写入磁盘。");
        }

        AppLog.Info($"MaaPetit 集成模式：已准备在分身中启动 {targetPath}。");
        return true;
    }
}

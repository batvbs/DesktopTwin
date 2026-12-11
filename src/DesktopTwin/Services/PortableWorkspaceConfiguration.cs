using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using DesktopTwin.Models;

namespace DesktopTwin.Services;

internal sealed record PortableWorkspaceConfiguration(
    int FormatVersion, SessionSettings Session, WindowSettings Window, WorkspaceSettings Workspace,
    LaunchTarget[] Programs, string[] RecentPrograms, bool UuEnabled, string UuHotkey, bool UuLockEnabled)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    internal static PortableWorkspaceConfiguration From(AppSettings source) => new(
        1, source.Session, source.Window, source.Workspace,
        source.Launch.Targets.Select(target => new LaunchTarget
        {
            Path = target.Path, Arguments = target.Arguments, WorkingDirectory = target.WorkingDirectory,
            RunAsAdministrator = target.RunAsAdministrator, LaunchOnConnect = target.LaunchOnConnect
        }).ToArray(),
        source.Launch.RecentTargets.ToArray(), source.Automation.UuViewSwitchEnabled,
        source.Automation.UuViewSwitchHotkey, source.Automation.UuViewLockEnabled);

    internal static PortableWorkspaceConfiguration Read(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Configuration size exceeds 4 MiB.");
        var result = JsonSerializer.Deserialize<PortableWorkspaceConfiguration>(input, Options);
        if (result is not { FormatVersion: 1, Session: not null, Window: not null, Workspace: not null,
                Programs: not null, RecentPrograms: not null }
            || !SessionSettings.IsValidDesktopSize(result.Session.DesktopWidth, result.Session.DesktopHeight)
            || !Enum.IsDefined(result.Workspace.Performance) || result.Workspace.Volume is < 0 or > 100)
            throw new InvalidDataException("Unsupported or invalid DesktopTwin configuration.");

        return result;
    }

    internal void Write(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, Options));

    internal void ApplyTo(AppSettings settings)
    {
        settings.Session = Session;
        settings.Window = Window;
        settings.Workspace = Workspace;
        settings.Launch = new LaunchSettings
        {
            Targets = Programs.Where(target => target is not null && !string.IsNullOrWhiteSpace(target.Path))
                .Select(target => new LaunchTarget
                {
                    Path = target.Path, Arguments = target.Arguments ?? string.Empty,
                    WorkingDirectory = target.WorkingDirectory ?? string.Empty,
                    RunAsAdministrator = target.RunAsAdministrator, LaunchOnConnect = target.LaunchOnConnect
                }).ToList(),
            RecentTargets = RecentPrograms.Where(path => !string.IsNullOrWhiteSpace(path)).ToList()
        };
        settings.Automation.UuViewSwitchEnabled = UuEnabled;
        settings.Automation.UuViewSwitchHotkey = UuHotkey ?? "Ctrl+Alt+U";
        settings.Automation.UuViewLockEnabled = UuLockEnabled;
    }
}

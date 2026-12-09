using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;

namespace DesktopTwin.Services;

/// <summary>在子会话中读取显示模式，不依赖主会话的 DPI 或 RDP 配置值。</summary>
internal sealed record ChildSessionDisplay(Size PhysicalSize, Size LogicalSize, int Dpi)
{
    internal static async Task<ChildSessionDisplay?> ReadAsync(CancellationToken cancellationToken)
    {
        var sessionId = ChildSessionNativeMethods.TryGetChildSessionId();
        if (sessionId is null
            || ChildSessionNativeMethods.TryGetSessionLogonTime(sessionId.Value) is not { } logonTime)
        {
            return null;
        }

        var path = Path.Combine(Path.GetTempPath(), $"DesktopTwin-display-{Guid.NewGuid():N}.txt");
        string? taskName = null;
        try
        {
            taskName = await Task.Run(() =>
            {
                var agent = EmbeddedProgram.Ensure("DesktopTwin.Agent.exe");
                cancellationToken.ThrowIfCancellationRequested();
                return ChildSessionProcessLauncher.RunCommandInSession(
                    sessionId.Value, logonTime, agent, $"--read-display \"{path}\"", runAsAdministrator: false);
            }, cancellationToken).ConfigureAwait(false);

            var deadline = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < deadline)
            {
                if (File.Exists(path))
                {
                    try
                    {
                        var report = Parse(await File.ReadAllTextAsync(path, cancellationToken)
                            .ConfigureAwait(false), sessionId.Value);
                        if (report is not null
                            && ChildSessionNativeMethods.TryGetChildSessionId() == sessionId
                            && ChildSessionNativeMethods.TryGetSessionLogonTime(sessionId.Value) == logonTime)
                        {
                            return report;
                        }
                    }
                    catch (IOException)
                    {
                        // 文件已经创建，子会话还在写入。
                    }
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            if (taskName is not null)
                ChildSessionProcessLauncher.TryCancelTemporaryTask(taskName);
            File.Delete(path);
        }
    }

    internal static ChildSessionDisplay? Parse(string report, uint sessionId)
    {
        var fields = report.Trim().Split(',');
        if (fields.Length != 6)
            return null;

        var values = new int[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            if (!int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out values[i])
                || values[i] <= 0)
                return null;
        }

        return values[0] == sessionId
            ? new(new Size(values[1], values[2]), new Size(values[3], values[4]), values[5])
            : null;
    }
}

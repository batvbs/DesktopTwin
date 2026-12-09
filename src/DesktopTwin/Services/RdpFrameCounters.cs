using System;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Interop;

namespace DesktopTwin.Services;

/// <summary>Windows RDP 图形计数器，只采用能与当前分身会话名对应的实例。</summary>
internal sealed record RdpFrameCounters(uint? Input, uint? Output, uint? ServerSkipped, uint? ClientSkipped, uint? NetworkSkipped)
{
    internal static Task<RdpFrameCounters?> ReadAsync(uint? childId, CancellationToken cancellationToken) =>
        childId is { } sessionId ? Task.Run(() => Read(sessionId, cancellationToken), cancellationToken)
            : Task.FromResult<RdpFrameCounters?>(null);

    private static RdpFrameCounters? Read(uint sessionId, CancellationToken cancellationToken)
    {
        if (ChildSessionNativeMethods.TryGetChildSessionId() != sessionId
            || ChildSessionNativeMethods.TryGetSessionLogonTime(sessionId) is not { } logon
            || ChildSessionNativeMethods.QuerySessionStationName(sessionId) is not { Length: > 0 } station)
            return null;

        try
        {
            using var query = new ManagementObjectSearcher(
                "root\\cimv2",
                "SELECT Name, InputFramesPerSecond, OutputFramesPerSecond, "
                + "FramesSkippedPerSecondInsufficientServerResources, FramesSkippedPerSecondInsufficientClientResources, "
                + "FramesSkippedPerSecondInsufficientNetworkResources FROM Win32_PerfFormattedData_Counters_RemoteFXGraphics");
            query.Options.Timeout = TimeSpan.FromSeconds(2);
            using var rows = query.Get();
            RdpFrameCounters? sample = null;
            foreach (ManagementObject row in rows)
            {
                using (row)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (row["Name"] is not string instance || !MatchesStation(station, instance))
                        continue;
                    if (sample is not null)
                        return null;

                    sample = new(
                        ReadCounter(row, "InputFramesPerSecond"),
                        ReadCounter(row, "OutputFramesPerSecond"),
                        ReadCounter(row, "FramesSkippedPerSecondInsufficientServerResources"),
                        ReadCounter(row, "FramesSkippedPerSecondInsufficientClientResources"),
                        ReadCounter(row, "FramesSkippedPerSecondInsufficientNetworkResources"));
                }
            }

            return ChildSessionNativeMethods.TryGetChildSessionId() == sessionId
                && ChildSessionNativeMethods.TryGetSessionLogonTime(sessionId) == logon ? sample : null;
        }
        catch (Exception exception) when (exception is ManagementException or COMException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static uint? ReadCounter(ManagementObject row, string property) =>
        row[property] is uint frames ? frames : null;

    internal static bool MatchesStation(string station, string instance)
    {
        // Windows 的 WTS 与性能计数器可能分别写成 RDP-Tcp#37 和 RDP-Tcp 37。
        // 仅匹配完整会话名，排除同编号的其他传输及系统总计。
        if (string.IsNullOrWhiteSpace(station) || station.Equals("_Total", StringComparison.OrdinalIgnoreCase)
            || station.Equals("Console", StringComparison.OrdinalIgnoreCase))
            return false;

        return string.Equals(station.Replace('#', ' '), instance.Replace('#', ' '),
            StringComparison.OrdinalIgnoreCase);
    }
}

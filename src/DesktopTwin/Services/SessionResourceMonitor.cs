using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed class SessionResourceMonitor
{
    internal sealed record Usage(double? CpuPercent, long? PrivateBytes, double? GpuPercent, ulong? DedicatedVideoBytes);
    internal sealed record Sample(Usage Session, Usage Client, bool Partial);
    private sealed record Reading(int Pid, long StartedAt, double CpuSeconds, long Bytes);

    private readonly SemaphoreSlim _sampleGate = new(1);
    private Dictionary<(int Pid, long StartedAt), double> _previous = [];
    private long _previousTimestamp;
    private uint? _previousSession;

    internal async Task<Sample> ReadAsync(uint? sessionId)
    {
        await _sampleGate.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(() => Read(sessionId)).ConfigureAwait(false); }
        finally { _sampleGate.Release(); }
    }

    private Sample Read(uint? sessionId)
    {
        var session = new List<Reading>();
        var client = new List<Reading>();
        var partial = false;
        foreach (var process in sessionId.HasValue ? Process.GetProcesses() : [Process.GetCurrentProcess()])
        {
            using (process)
            {
                try
                {
                    var isClient = process.Id == Environment.ProcessId;
                    if (!isClient && process.SessionId != sessionId)
                        continue;
                    try
                    {
                        var reading = new Reading(process.Id, process.StartTime.ToFileTimeUtc(),
                            process.TotalProcessorTime.TotalSeconds, process.PrivateMemorySize64);
                        (isClient ? client : session).Add(reading);
                    }
                    catch (Win32Exception)
                    {
                        partial = true;
                    }
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
                {
                    // 进程可能在枚举后退出，或无法获取其会话号。
                }
            }
        }

        var timestamp = Stopwatch.GetTimestamp();
        var interval = _previousTimestamp == 0 ? 0 : Stopwatch.GetElapsedTime(_previousTimestamp, timestamp).TotalSeconds;
        var sessionIds = session.Select(reading => reading.Pid).ToHashSet();
        var clientIds = client.Select(reading => reading.Pid).ToHashSet();
        var gpuSession = new Dictionary<string, double>(StringComparer.Ordinal);
        var gpuClient = new Dictionary<string, double>(StringComparer.Ordinal);
        ulong videoSession = 0, videoClient = 0;

        var gpuAvailable = ReadGpuCounter("GPUEngine", "UtilizationPercentage", (pid, instance, value) =>
        {
            var engine = instance[instance.IndexOf('_', 4)..];
            var usage = sessionIds.Contains(pid) ? gpuSession : clientIds.Contains(pid) ? gpuClient : null;
            if (usage is not null)
                usage[engine] = usage.GetValueOrDefault(engine) + value;
        });
        var videoAvailable = ReadGpuCounter("GPUProcessMemory", "DedicatedUsage", (pid, _, value) =>
        {
            if (sessionIds.Contains(pid)) videoSession += value;
            else if (clientIds.Contains(pid)) videoClient += value;
        });

        Usage Summarize(List<Reading> readings, bool available, bool cpuComparable,
            Dictionary<string, double> gpu, ulong bytes)
        {
            if (!available || readings.Count == 0)
                return new(null, null, null, null);
            double? cpu = interval > 0 && cpuComparable
                ? Math.Clamp(readings.Sum(reading => _previous.TryGetValue((reading.Pid, reading.StartedAt), out var prior)
                    ? Math.Max(0, reading.CpuSeconds - prior) : 0) * 100 / interval / Environment.ProcessorCount, 0, 100)
                : null;
            return new(cpu, readings.Sum(reading => reading.Bytes),
                gpuAvailable ? Math.Min(100, gpu.Count == 0 ? 0 : gpu.Values.Max()) : null,
                videoAvailable ? bytes : null);
        }

        var sample = new Sample(
            Summarize(session, sessionId.HasValue, _previousSession == sessionId, gpuSession, videoSession),
            Summarize(client, true, true, gpuClient, videoClient), partial);
        _previous = session.Concat(client).ToDictionary(r => (r.Pid, r.StartedAt), r => r.CpuSeconds);
        _previousSession = sessionId;
        _previousTimestamp = timestamp;
        return sample;
    }

    private static bool ReadGpuCounter(string category, string property, Action<int, string, ulong> accept)
    {
        try
        {
            using var search = new ManagementObjectSearcher("root\\cimv2",
                $"SELECT Name, {property} FROM Win32_PerfFormattedData_GPUPerformanceCounters_{category}");
            search.Options.Timeout = TimeSpan.FromSeconds(2);
            using var rows = search.Get();
            var available = false;
            foreach (ManagementObject row in rows)
            {
                using (row)
                {
                    if (row["Name"] is not string name || !name.StartsWith("pid_", StringComparison.Ordinal))
                        continue;

                    var separator = name.IndexOf('_', 4);
                    if (separator < 0 || !int.TryParse(name.AsSpan(4, separator - 4), CultureInfo.InvariantCulture, out var pid)
                        || row[property] is not { } value)
                        continue;

                    available = true;
                    accept(pid, name, Convert.ToUInt64(value, CultureInfo.InvariantCulture));
                }
            }
            return available;
        }
        catch (Exception error) when (error is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }
}

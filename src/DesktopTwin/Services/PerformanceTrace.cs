using System;
using System.Diagnostics;

namespace DesktopTwin.Services;

internal sealed class PerformanceTrace : IDisposable
{
    private readonly string _stage;
    private readonly Stopwatch _timer = Stopwatch.StartNew();

    internal PerformanceTrace(string stage) => _stage = stage;

    public void Dispose() => AppLog.Info($"性能计时：{_stage} = {_timer.Elapsed.TotalMilliseconds:F0} ms");
}

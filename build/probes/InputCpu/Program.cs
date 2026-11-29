using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using DesktopTwin.Input;
using DesktopTwin.Services;

await new InputCpuRun(args).RunAsync();

internal sealed class InputCpuRun
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string[] _scenarios;
    private readonly string _commit, _output;
    private readonly int _sampleMilliseconds, _roundCount, _warmMilliseconds;
    private RelativeInputSession? _session;
    private Process? _receiver;
    private string? _receiverPath;
    private string _scenario = "idle";

    internal InputCpuRun(string[] args)
    {
        _scenarios = args[0] == "all" ? ["idle", "discovery", "active", "burst"] : [args[0]];
        _commit = args[1]; _output = args[2];
        _sampleMilliseconds = args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 5000;
        _roundCount = args.Length > 5 ? int.Parse(args[5], CultureInfo.InvariantCulture) : 3;
        _warmMilliseconds = args.Length > 6 ? int.Parse(args[6], CultureInfo.InvariantCulture) : 2000;
    }

    internal async Task RunAsync()
    {
        using var host = Process.GetCurrentProcess();
        try
        {
            _session = await RelativeInputSession.ConnectAsync((uint)host.SessionId, default, LaunchAsync);
            while (_session.Status is null) await Task.Delay(5);
            if (_receiver is null || _receiverPath is null) throw new IOException("Receiver did not start.");
            _ = RuntimeWork.Read(); _ = RuntimeWork.Read();
            _ = Cpu.Read(host.Handle); _ = Cpu.Read(_receiver.Handle);
            Warm();
            var rounds = new List<object>();
            foreach (var scenario in _scenarios)
            {
                _scenario = scenario;
                for (var round = 1; round <= _roundCount; round++) rounds.Add(Measure(host, round));
                _session.SetForegroundLease(false);
                Thread.Sleep(1600);
            }
            foreach (var result in rounds) Console.WriteLine(JsonSerializer.Serialize(result));
            await WriteReportAsync(host, rounds);
        }
        finally
        {
            _session?.Dispose();
            if (_session is not null) await _session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            await StopReceiverAsync();
        }
    }

    private Task LaunchAsync(string path, string arguments, CancellationToken _)
    {
        _receiverPath = path;
        _receiver = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true });
        return Task.CompletedTask;
    }

    private void Warm()
    {
        for (var i = 0; i < 1000; i++) RequestAndWait();
        foreach (var scenario in _scenarios) { _scenario = scenario; Drive(_warmMilliseconds); }
        _session!.SetForegroundLease(false);
        _ = NativeVersion();
        Thread.Sleep(20000);
    }

    private object Measure(Process host, int round)
    {
        var nativeBefore = NativeVersion();
        var sequence = _session!.Status!.Value.Sequence;
        var runtimeBefore = RuntimeWork.Read();
        var hostBefore = Cpu.Read(host.Handle);
        var receiverBefore = Cpu.Read(_receiver!.Handle);
        var started = Stopwatch.GetTimestamp();
        var work = Drive(_sampleMilliseconds);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var receiverAfter = Cpu.Read(_receiver.Handle);
        var hostAfter = Cpu.Read(host.Handle);
        var runtimeAfter = RuntimeWork.Read();
        var after = _session.Status ?? throw new IOException("No status.");
        if (!_session.Ready || _receiver.HasExited || after.HeldCount != 0 || after.InjectedMoves != 0)
            throw new IOException("Peer stopped or unexpected input: " + _session.Failure);
        return new { scenario = _scenario, round, wallMilliseconds = elapsed,
            pendingNativeOperations = (ushort)(NativeVersion() - nativeBefore),
            host = Cpu.Delta(hostBefore, hostAfter, elapsed), receiver = Cpu.Delta(receiverBefore, receiverAfter, elapsed),
            runtime = runtimeAfter.Delta(runtimeBefore), repliesObserved = after.Sequence - sequence,
            work.renewals, work.statusRequests, work.controlsSubmitted };
    }

    private async Task WriteReportAsync(Process host, List<object> rounds)
    {
        var result = new { scenarios = _scenarios, sampleMilliseconds = _sampleMilliseconds, sourceCommit = _commit,
            runtime = Environment.Version.ToString(), os = Environment.OSVersion.VersionString,
            logicalProcessors = Environment.ProcessorCount, hostProcessId = host.Id, receiverProcessId = _receiver!.Id,
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default",
            hostAssemblySha256 = Hash(typeof(RelativeInputSession).Assembly.Location), receiverSha256 = Hash(_receiverPath!),
            warmScenarioMilliseconds = _warmMilliseconds,
            warm = "1000 acknowledged queries, timed scenario warm-up, revoke, 20s quiet; 1.6s revoked between scenarios",
            rounds, scope = "Production session and unwrapped Framework receiver. Same sleeping driver; no WPF/RDP/game/SendInput. CPU time/cycles, JIT, managed work and pending native IO are separate counters. JSON after all windows. Counts are not kernel wakes or Joules." };
        await File.WriteAllTextAsync(_output, JsonSerializer.Serialize(result, JsonOptions));
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private async Task StopReceiverAsync()
    {
        if (_receiver is null) return;
        try { await _receiver.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { if (!_receiver.HasExited) _receiver.Kill(); _receiver.Dispose(); }
    }

    private void RequestAndWait()
    {
        var sequence = _session!.Status!.Value.Sequence;
        _session.RequestStatus();
        var wait = new SpinWait();
        var deadline = Environment.TickCount64 + 5000;
        while ((_session.Status?.Sequence ?? 0) <= sequence)
        {
            if (!_session.Ready || Environment.TickCount64 >= deadline) throw new IOException("Query did not finish.");
            wait.SpinOnce();
        }
    }

    private (int renewals, int statusRequests, int controlsSubmitted) Drive(int duration)
    {
        var renewals = 0; var requests = 0; var controls = 0;
        if (_scenario == "idle") { Thread.Sleep(duration); return (0, 0, 0); }
        var start = Environment.TickCount64;
        var nextLease = 0L; var nextQuery = 0L; var nextBurst = 0L;
        while (true)
        {
            var now = Environment.TickCount64 - start;
            if (now >= duration) break;
            if (_scenario == "discovery")
            {
                if (now >= nextQuery) { _session!.RequestStatus(); requests++; nextQuery = now + 250; }
                Thread.Sleep((int)Math.Max(1, Math.Min(nextQuery, duration) - now));
            }
            else
            {
                if (now >= nextLease) { _session!.SetForegroundLease(true); renewals++; nextLease = now + 32; }
                if (_scenario == "burst" && now >= nextBurst)
                {
                    for (var i = 0; i < 4; i++)
                    {
                        if (!_session!.TrySend(new(InputOperation.ReleasePointer))) throw new IOException("Control queue failed.");
                        controls++;
                    }
                    _session!.RequestStatus(); requests++; nextBurst = now + 20;
                }
                var next = _scenario == "burst" ? Math.Min(nextLease, nextBurst) : nextLease;
                Thread.Sleep((int)Math.Max(1, Math.Min(next, duration) - now));
            }
        }
        return (renewals, requests, controls);
    }

    private short NativeVersion()
    {
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var transport = typeof(RelativeInputSession).GetField("_transport", fields)!.GetValue(_session)!;
        var adapter = transport.GetType().GetField("_io", fields)!.GetValue(transport)!;
        var source = adapter.GetType().GetField("_source", fields)!.GetValue(adapter)!;
        return (short)source.GetType().GetProperty("Version")!.GetValue(source)!;
    }
}

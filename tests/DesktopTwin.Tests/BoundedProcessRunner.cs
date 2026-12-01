using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Tests;

internal static class BoundedProcessRunner
{
    internal static async Task<(string? Output, int ExitCode)> RunAsync(string fileName, string arguments, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            });
            if (process is null) return (null, -1);
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var completed = Task.WhenAll(output, process.WaitForExitAsync(deadline.Token));
            try
            {
                await completed.WaitAsync(deadline.Token).ConfigureAwait(false);
                return (await output.ConfigureAwait(false), process.ExitCode);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                await StopAsync(process).ConfigureAwait(false);
                process.StandardOutput.Dispose();
                _ = ObserveAsync(completed);
                return (null, -1);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or IOException)
        {
            Console.Error.WriteLine($"Could not run {Path.GetFileName(fileName)}: {error.Message}");
            return (null, -1);
        }
    }

    private static async Task StopAsync(Process process)
    {
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException)
        {
            Console.Error.WriteLine($"Could not confirm that the timed-out process tree exited: {error.Message}");
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }
}

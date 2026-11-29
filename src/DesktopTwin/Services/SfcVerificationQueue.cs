using System;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal static class SfcVerificationQueue
{
    internal static async Task<int> RunAsync(SemaphoreSlim gate, TimeSpan timeout,
        Func<bool> isCurrent, Func<int> verify, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isCurrent()) return -1;
        if (!await gate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false)) return -1;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return isCurrent() ? verify() : -1;
        }
        finally { gate.Release(); }
    }
}

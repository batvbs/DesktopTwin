using System;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTwin.Services;

internal sealed class SessionLogoffOperation
{
    internal Task<uint?> Request { get; }

    internal Task Completion { get; }

    internal SessionLogoffOperation(
        Task<uint?> request,
        Func<uint?> getCurrentSessionId,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        Request = request;
        Completion = ObserveAsync(getCurrentSessionId, timeout, timeProvider, cancellationToken);
    }

    private async Task ObserveAsync(
        Func<uint?> getCurrentSessionId,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var sessionId = await Request.ConfigureAwait(false);
        if (sessionId is null) return;

        var startedAt = timeProvider.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (getCurrentSessionId() != sessionId) return;
            if (timeProvider.GetElapsedTime(startedAt) >= timeout)
                throw new TimeoutException("Windows 仍在注销分身会话，请稍后重试。");
            await Task.Delay(TimeSpan.FromMilliseconds(200), timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }
}

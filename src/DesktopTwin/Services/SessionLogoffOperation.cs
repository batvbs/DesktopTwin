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
        Request = AwaitRequestAsync(request, timeout, timeProvider, cancellationToken);
        Completion = ObserveAsync(getCurrentSessionId, timeout, timeProvider, cancellationToken);
    }

    private static async Task<uint?> AwaitRequestAsync(Task<uint?> request, TimeSpan timeout,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        try { return await request.WaitAsync(timeout, timeProvider, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException exception)
        {
            throw new TimeoutException("Windows 未在期限内确认注销请求；请等待后检查会话状态。", exception);
        }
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

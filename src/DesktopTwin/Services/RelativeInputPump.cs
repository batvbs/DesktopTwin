using System;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Input;

namespace DesktopTwin.Services;

internal sealed class RelativeInputPump(RelativeInputTransport transport, InputPacketQueue queue, InputWakeSignal signal,
    Func<long> leaseUntil, Func<bool> takeStatusRequest, Action<RelativeInputStatus> publish,
    Func<long>? milliseconds = null)
{
    private const int HeartbeatMilliseconds = 50;
    private readonly Func<long> _now = milliseconds ?? (() => signal.Milliseconds);

    internal async Task RunAsync(uint sessionId, CancellationToken stop)
    {
        var armed = false;
        var acknowledgedRevocation = queue.RevocationVersion;
        publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, 0), sessionId).ConfigureAwait(false));
        var exchangedAt = _now();
        while (!stop.IsCancellationRequested)
        {
            signal.ClearPending();
            var allowed = _now() < leaseUntil();
            var requested = takeStatusRequest();
            var exchanged = false;
            var revocation = queue.RevocationVersion;
            if (revocation != acknowledgedRevocation)
            {
                publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, 0), sessionId).ConfigureAwait(false));
                armed = false;
                acknowledgedRevocation = revocation;
                exchangedAt = _now();
                continue;
            }
            if (allowed != armed)
            {
                publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, allowed ? 1 : 0), sessionId).ConfigureAwait(false));
                armed = allowed;
                exchangedAt = _now();
                exchanged = true;
            }
            if (queue.RevocationVersion != acknowledgedRevocation) continue;
            if (!armed)
            {
                if (_now() < leaseUntil()) continue;
                queue.Clear(acknowledgedRevocation);
            }
            else
            {
                while (!stop.IsCancellationRequested && queue.TryTake(acknowledgedRevocation, out var packet))
                {
                    if (_now() >= leaseUntil())
                    {
                        queue.Clear(acknowledgedRevocation);
                        publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, 0), sessionId).ConfigureAwait(false));
                        armed = false;
                        exchangedAt = _now();
                        exchanged = true;
                        break;
                    }
                    takeStatusRequest();
                    if (queue.RevocationVersion != acknowledgedRevocation) break;
                    publish(await transport.ExchangeAsync(packet, sessionId).ConfigureAwait(false));
                    exchangedAt = _now();
                    exchanged = true;
                }
            }
            if (queue.RevocationVersion != acknowledgedRevocation) continue;
            if (!exchanged && (requested || (armed && _now() - exchangedAt >= HeartbeatMilliseconds)))
            {
                publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, armed ? 1 : 0), sessionId).ConfigureAwait(false));
                exchangedAt = _now();
                exchanged = true;
            }
            if (stop.IsCancellationRequested) break;
            var wait = armed ? (int)Math.Clamp(HeartbeatMilliseconds - (_now() - exchangedAt), 0, HeartbeatMilliseconds)
                : Timeout.Infinite;
            await signal.WaitAsync(wait).ConfigureAwait(false);
        }
    }
}

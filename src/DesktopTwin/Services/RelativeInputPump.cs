using System;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Input;

namespace DesktopTwin.Services;

/// <summary>One serialized exchange owner prefers queued input replies over redundant status heartbeats.</summary>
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
            // Every producer publishes durable state before Set. Clear first, then recheck all state;
            // a racing producer either becomes visible below or leaves a new token for WaitAsync.
            signal.ClearPending();
            var allowed = _now() < leaseUntil();
            var requested = takeStatusRequest();
            var exchanged = false;
            var revocation = queue.RevocationVersion;
            if (revocation != acknowledgedRevocation)
            {
                publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, 0), sessionId).ConfigureAwait(false));
                armed = false;
                // A revocation arriving during this reply remains pending. Never acknowledge
                // a newer version on behalf of a reset that was already in flight.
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
            // Keep transitions in the queue throughout authorization IO, so a revocation can
            // invalidate them even if a new grant arrives before the old reply completes.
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
                    // A request published before this write is fulfilled by this packet's fresh reply.
                    // Requests arriving during the exchange remain pending for the next turn.
                    takeStatusRequest();
                    // A packet already removed before revocation belongs to the old lease.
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
            // Every new request, queue transition, revocation and shutdown leaves a wake token.
            // Wait directly after IO; a forced empty pass only repeats the same state inspection.
            if (stop.IsCancellationRequested) break;
            var wait = armed ? (int)Math.Clamp(HeartbeatMilliseconds - (_now() - exchangedAt), 0, HeartbeatMilliseconds)
                : Timeout.Infinite;
            await signal.WaitAsync(wait).ConfigureAwait(false);
        }
    }
}

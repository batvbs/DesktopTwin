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
        publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, 0), sessionId).ConfigureAwait(false));
        var exchangedAt = _now();
        while (!stop.IsCancellationRequested)
        {
            signal.ClearPending();
            var allowed = _now() < leaseUntil();
            var requested = takeStatusRequest();
            var exchanged = false;
            if (allowed != armed)
            {
                publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, allowed ? 1 : 0), sessionId).ConfigureAwait(false));
                armed = allowed;
                exchangedAt = _now();
                exchanged = true;
            }
            if (!armed)
            {
                if (_now() < leaseUntil()) continue;
                queue.Clear();
            }
            else
            {
                while (!stop.IsCancellationRequested && queue.TryTake(out var packet))
                {
                    if (_now() >= leaseUntil())
                    {
                        queue.Clear();
                        publish(await transport.ExchangeAsync(new(InputOperation.Heartbeat, 0), sessionId).ConfigureAwait(false));
                        armed = false;
                        exchangedAt = _now();
                        exchanged = true;
                        break;
                    }
                    takeStatusRequest();
                    publish(await transport.ExchangeAsync(packet, sessionId).ConfigureAwait(false));
                    exchangedAt = _now();
                    exchanged = true;
                }
            }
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

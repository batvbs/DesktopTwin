using System;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Input;

namespace DesktopTwin.Services;

internal sealed class RelativeInputPump(RelativeInputTransport transport, InputPacketQueue queue, InputWakeSignal signal,
    Func<InputLeaseSnapshot> readLease, Func<long, bool> isLeaseLive, Func<long, bool> clearExpiredLease,
    Func<bool> takeStatusRequest, Func<long> beginExchange, Action<RelativeInputStatus, long> publish,
    Func<long>? milliseconds = null,
    Func<long, IDisposable?>? beginSubmission = null)
{
    private const int HeartbeatMilliseconds = 50;
    private readonly Func<long> _now = milliseconds ?? (() => signal.Milliseconds);
    private readonly Func<long, IDisposable?>? _beginSubmission = beginSubmission;

    /// <summary>
    /// 发起一次交换并把回复标记为这次交换产生的。标记在发送前取得，
    /// 因而请求之前就在途的旧回复不会带上新序号。
    /// </summary>
    private async Task ExchangeAsync(uint sessionId, InputPacket packet, IDisposable? guard = null)
    {
        var exchange = beginExchange();
        var status = await transport.ExchangeAsync(packet, sessionId, guard).ConfigureAwait(false);
        publish(status, exchange);
    }

    internal async Task RunAsync(uint sessionId, CancellationToken stop)
    {
        var armed = false;
        var acknowledgedRevocation = queue.RevocationVersion;
        await ExchangeAsync(sessionId, new(InputOperation.Heartbeat, 0)).ConfigureAwait(false);
        var exchangedAt = _now();
        while (!stop.IsCancellationRequested)
        {
            signal.ClearPending();
            var lease = readLease();
            var allowed = _now() < lease.Deadline;
            var requested = takeStatusRequest();
            var exchanged = false;
            var revocation = queue.RevocationVersion;
            if (revocation != acknowledgedRevocation)
            {
                await ExchangeAsync(sessionId, new(InputOperation.Heartbeat, 0)).ConfigureAwait(false);
                armed = false;
                acknowledgedRevocation = revocation;
                exchangedAt = _now();
                continue;
            }
            if (allowed != armed)
            {
                // 读快照后租约可能刚好变化；发送授予/撤销前再确认一次。
                lease = readLease();
                allowed = _now() < lease.Deadline;
                await ExchangeAsync(sessionId, new(InputOperation.Heartbeat, allowed ? 1 : 0)).ConfigureAwait(false);
                armed = allowed;
                exchangedAt = _now();
                exchanged = true;
            }
            if (queue.RevocationVersion != acknowledgedRevocation) continue;
            if (!armed)
            {
                // 状态查询可能刚授予或续期租约；用会话锁内的当前期限判断，
                // 不能拿之前读到的旧快照清空刚获得授权的输入。
                if (isLeaseLive(acknowledgedRevocation)
                    || !clearExpiredLease(acknowledgedRevocation))
                {
                    continue;
                }
            }
            else
            {
                while (!stop.IsCancellationRequested && queue.TryTake(acknowledgedRevocation, out var packet))
                {
                    if (queue.RevocationVersion != acknowledgedRevocation) break;
                    // 期限判断必须在会话锁内读取当前值：若租约已续期，
                    // 出队的包仍属于同一代次，应继续发送。
                    if (!isLeaseLive(acknowledgedRevocation)
                        && clearExpiredLease(acknowledgedRevocation))
                    {
                        await ExchangeAsync(sessionId, new(InputOperation.Heartbeat, 0)).ConfigureAwait(false);
                        armed = false;
                        exchangedAt = _now();
                        exchanged = true;
                        break;
                    }

                    takeStatusRequest();
                    if (queue.RevocationVersion != acknowledgedRevocation) break;
                    if (!isLeaseLive(acknowledgedRevocation)
                        && clearExpiredLease(acknowledgedRevocation))
                    {
                        await ExchangeAsync(sessionId, new(InputOperation.Heartbeat, 0)).ConfigureAwait(false);
                        armed = false;
                        exchangedAt = _now();
                        exchanged = true;
                        break;
                    }

                    if (queue.RevocationVersion != acknowledgedRevocation) break;

                    var guard = _beginSubmission?.Invoke(acknowledgedRevocation);
                    if (_beginSubmission is not null && guard is null)
                    {
                        break;
                    }

                    try
                    {
                        await ExchangeAsync(sessionId, packet, guard).ConfigureAwait(false);
                    }
                    finally
                    {
                        guard?.Dispose();
                    }
                    exchangedAt = _now();
                    exchanged = true;
                }
            }
            if (queue.RevocationVersion != acknowledgedRevocation) continue;
            if (!exchanged && (requested || (armed && _now() - exchangedAt >= HeartbeatMilliseconds)))
            {
                // 发送心跳前用会话锁内的当前租约判断；续期后不能因为
                // 之前读到的旧期限而误发撤销。
                var stillAllowed = armed && isLeaseLive(acknowledgedRevocation);
                await ExchangeAsync(sessionId, new(InputOperation.Heartbeat, stillAllowed ? 1 : 0)).ConfigureAwait(false);
                armed = stillAllowed;
                exchangedAt = _now();
                exchanged = true;
            }
            if (stop.IsCancellationRequested) break;
            var now = _now();
            var wait = armed
                ? (int)Math.Clamp(
                    Math.Min(HeartbeatMilliseconds - (now - exchangedAt), readLease().Deadline - now),
                    0,
                    HeartbeatMilliseconds)
                : Timeout.Infinite;
            await signal.WaitAsync(wait).ConfigureAwait(false);
        }
    }
}

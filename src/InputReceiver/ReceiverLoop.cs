using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using DesktopTwin.Input;

namespace DesktopTwinInputReceiver
{
    internal static class ReceiverLoop
    {
        internal static void Run(ReceiverPipeStream pipe, int session, InputLease lease)
        {
            try
            {
                using (var watchdog = new LeaseWatchdog(pipe))
                {
                    while (true)
                    {
                        var packet = RelativeInputProtocol.ReadPacket(pipe, pipe.RequestBytes);
                        var receivedAt = Stopwatch.GetTimestamp();
                        if (watchdog.ExpiredAt(receivedAt))
                        {
                            // 定时器可能迟到；租约已经过期时不能再应用这条输入，
                            // 直接结束通道，finally 会释放仍按住按键/鼠标。
                            pipe.Cancel();
                            return;
                        }
                        lease.Apply(packet);
                        watchdog.Renew(lease.Armed, receivedAt);
                        ReceiverInput.WriteStatus(pipe.StatusBytes, session, lease);
                        pipe.Write(pipe.StatusBytes, 0, pipe.StatusBytes.Length);
                        if (packet.Operation == InputOperation.Close) return;
                    }
                }
            }
            finally
            {
                try { lease.Reset(); }
                catch (Win32Exception) { }
            }
        }

        internal sealed class LeaseWatchdog : IDisposable
        {
            private readonly object _gate = new object();
            private readonly ReceiverPipeStream _pipe;
            private readonly Timer _timer;
            private long _expiresAt = Stopwatch.GetTimestamp() + 20 * Stopwatch.Frequency;
            private bool _armed, _first = true, _disposed;

            internal LeaseWatchdog(ReceiverPipeStream pipe)
            {
                _pipe = pipe;
                _timer = new Timer(_ => Observe(), null, 20000, Timeout.Infinite);
            }

            internal void Renew(bool armed, long receivedAt)
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    if (armed)
                    {
                        _expiresAt = receivedAt + RelativeInputProtocol.LeaseMilliseconds * Stopwatch.Frequency / 1000;
                        if (!_armed) _timer.Change(RelativeInputProtocol.LeaseMilliseconds, Timeout.Infinite);
                    }
                    else if (_armed || _first)
                    {
                        _expiresAt = long.MaxValue;
                        _timer.Change(Timeout.Infinite, Timeout.Infinite);
                    }
                    _armed = armed;
                    _first = false;
                }
            }

            internal bool ExpiredAt(long timestamp)
            {
                lock (_gate)
                {
                    return !_disposed
                           && _expiresAt != long.MaxValue
                           && timestamp >= _expiresAt;
                }
            }

            internal void Observe()
            {
                lock (_gate)
                {
                    if (_disposed || _expiresAt == long.MaxValue) return;
                    var remaining = (_expiresAt - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                    if (remaining <= 0) { _pipe.Cancel(); return; }
                    _timer.Change((int)remaining + 1, Timeout.Infinite);
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _disposed = true;
                    _timer.Dispose();
                }
            }
        }
    }
}

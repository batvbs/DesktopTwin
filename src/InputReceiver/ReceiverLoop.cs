using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using DesktopTwin.Input;

namespace DesktopTwinInputReceiver
{
    internal static class ReceiverLoop
    {
        internal static int Run(ReceiverPipeStream pipe, int session, InputLease lease)
        {
            var resetFailed = false;
            Exception loopError = null;
            try
            {
                using (var watchdog = new LeaseWatchdog(pipe))
                {
                    while (true)
                    {
                        var packet = RelativeInputProtocol.ReadPacket(pipe, pipe.RequestBytes);
                        // 过期判断、应用输入和续租必须在同一把锁里完成，
                        // 否则定时器可能恰好在这之间取消租约。
                        if (!watchdog.ApplyIfLive(packet, lease))
                        {
                            // 定时器可能迟到；租约已经过期时不能再应用这条输入，
                            // 直接结束通道，finally 会释放仍按住按键/鼠标。
                            pipe.Cancel();
                            break;
                        }
                        ReceiverInput.WriteStatus(pipe.StatusBytes, session, lease);
                        pipe.Write(pipe.StatusBytes, 0, pipe.StatusBytes.Length);
                        if (packet.Operation == InputOperation.Close) break;
                    }
                }
            }
            catch (Exception error)
            {
                // 先保留原始传输错误；如果清理也无法释放输入，退出码 5 优先。
                loopError = error;
            }
            finally
            {
                // 取消后不要立刻放弃：目标前台可能在高完整性应用上短暂拒绝
                // SendInput。保持通道已 disarm，在有限时间内重试剩余释放。
                var deadline = Stopwatch.GetTimestamp() + 30L * Stopwatch.Frequency;
                while (lease.HeldCount > 0 && Stopwatch.GetTimestamp() < deadline)
                {
                    try { lease.Reset(); }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("Failed to release held input: " + error.Message);
                    }

                    if (lease.HeldCount == 0) break;
                    Thread.Sleep(50);
                }

                resetFailed = lease.HeldCount != 0;
                if (resetFailed)
                {
                    Console.Error.WriteLine(
                        "Failed to release held input after retries; held=" + lease.HeldCount);
                }
            }

            if (resetFailed)
            {
                if (loopError != null)
                {
                    Console.Error.WriteLine(
                        "Input loop failed before cleanup: " + loopError);
                }

                return 5;
            }

            if (loopError != null)
            {
                ExceptionDispatchInfo.Capture(loopError).Throw();
            }

            return 0;
        }

        internal sealed class LeaseWatchdog : IDisposable
        {
            private readonly object _gate = new object();
            private readonly ReceiverPipeStream _pipe;
            private readonly Timer _timer;
            private long _expiresAt = Stopwatch.GetTimestamp() + 20 * Stopwatch.Frequency;
            private bool _armed, _first = true, _disposed, _expired;

            internal LeaseWatchdog(ReceiverPipeStream pipe)
            {
                _pipe = pipe;
                _timer = new Timer(_ => Observe(), null, 20000, Timeout.Infinite);
            }

            internal bool ApplyIfLive(InputPacket packet, InputLease lease)
            {
                lock (_gate)
                {
                    var now = Stopwatch.GetTimestamp();
                    if (_disposed || _expired || (_expiresAt != long.MaxValue && now >= _expiresAt))
                        return false;
                    lease.Apply(packet);
                    RenewCore(lease.Armed, now);
                    return true;
                }
            }

            private void RenewCore(bool armed, long receivedAt)
            {
                if (_disposed || _expired) return;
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

            internal void Observe()
            {
                lock (_gate)
                {
                    if (_disposed || _expiresAt == long.MaxValue) return;
                    var remainingTicks = _expiresAt - Stopwatch.GetTimestamp();
                    if (remainingTicks <= 0)
                    {
                        // 过期是终态：先记录，再取消管道。
                        _expired = true;
                        _expiresAt = long.MaxValue;
                        _pipe.Cancel();
                        return;
                    }
                    // 还有不足 1ms 时不能因为整数除法取整成 0 而提前取消。
                    var remainingMs = (remainingTicks * 1000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency;
                    _timer.Change((int)remainingMs + 1, Timeout.Infinite);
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

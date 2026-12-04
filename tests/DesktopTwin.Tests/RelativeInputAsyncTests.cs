using System.IO;
using System.Reflection;
using System.Threading.Tasks.Sources;
using DesktopTwin.Input;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class RelativeInputAsyncTests
{
    [Fact]
    public async Task ABlockedWriteExpiresWithoutStartingARead()
    {
        using var blocked = new DelayedReplyStream(Timeout.Infinite, 0);
        using var transport = new RelativeInputTransport(blocked, default);
        // 独立超时：即使传输截止时间失效，测试也只会失败而不是挂住。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.ExchangeAsync(new(InputOperation.Heartbeat), 17).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(blocked.WriteCompleted);
        Assert.Equal(0, blocked.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WarmReleaseExchangesDoNotAllocateWhenIoCompletesInlineOrSuspends(bool suspend)
    {
        using var stream = new ControlledReplyStream(suspend);
        using var transport = new RelativeInputTransport(stream, default);
        for (var i = 0; i < 1000; i++) ExchangeOnce(transport, stream);
        var before = GC.GetAllocatedBytesForCurrentThread();
        long checksum = 0;
        for (var i = 0; i < 10000; i++) checksum += ExchangeOnce(transport, stream).SessionId;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(170000, checksum);
#if !DEBUG
        Assert.Equal(0, allocated);
#endif
        Assert.Equal(11000, stream.Writes);
        Assert.Equal(suspend ? 22000 : 11000, stream.Reads);
        Assert.Equal(suspend ? stream.Writes : 0, stream.ConsumedWrites);
        Assert.Equal(suspend ? stream.Reads : 0, stream.ConsumedReads);
    }

    [Fact]
    public void SuspendedFramesKeepSnapshotsAndConsumeEveryIoResultExactlyOnce()
    {
        using var stream = new ControlledReplyStream(true);
        using var transport = new RelativeInputTransport(stream, default);
        var first = ExchangeOnce(transport, stream);
        var second = ExchangeOnce(transport, stream);
        var request = stream.Request.ToArray();
        Assert.Equal((1L, 2L), (first.InjectedMoves, second.InjectedMoves));
        Assert.Equal((2, 4), (stream.ConsumedWrites, stream.ConsumedReads));
        Assert.Equal((InputOperation.Move, -90000, 60000),
            ((InputOperation)request[0], RelativeInputProtocol.ReadInt32(request, 1), RelativeInputProtocol.ReadInt32(request, 5)));
    }

    [Fact]
    public async Task WriteAndReadShareOneDeadlineAndAPendingWriteObservesCancellation()
    {
        using var stop = new CancellationTokenSource();
        using var blocked = new DelayedReplyStream(Timeout.Infinite, 0);
        // 拉长交换截止时间，确保这次取消只可能来自调用方。
        using (var transport = new RelativeInputTransport(blocked, stop.Token, 60000))
        {
            var callerCancellationDeadline = Assert.IsType<InputExchangeDeadline>(
                typeof(RelativeInputTransport)
                    .GetField("_deadline", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(transport));
            var expired = Assert.IsAssignableFrom<FieldInfo>(
                typeof(InputExchangeDeadline).GetField("_expired", BindingFlags.Instance | BindingFlags.NonPublic));
            var exchange = transport.ExchangeAsync(new(InputOperation.Heartbeat), 17);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                exchange.AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(stop.IsCancellationRequested);
            // 这次必须是调用方取消，而不是交换截止时间先到期。
            Assert.False(Assert.IsType<bool>(expired.GetValue(callerCancellationDeadline)));
            Assert.False(blocked.WriteCompleted);
            Assert.Equal(0, blocked.Reads);
        }

        using var delayed = new DelayedReplyStream(0, Timeout.Infinite);
        using var budgeted = new RelativeInputTransport(delayed, default);
        var deadlineField = Assert.IsAssignableFrom<FieldInfo>(typeof(RelativeInputTransport).GetField("_deadline", BindingFlags.Instance | BindingFlags.NonPublic));
        var deadline = Assert.IsType<InputExchangeDeadline>(deadlineField.GetValue(budgeted));
        var expiryField = Assert.IsAssignableFrom<FieldInfo>(typeof(InputExchangeDeadline).GetField("_expiresAt", BindingFlags.Instance | BindingFlags.NonPublic));
        long writeDeadline = 0, readDeadline = 0;
        delayed.Writing = () => writeDeadline = Assert.IsType<long>(expiryField.GetValue(deadline));
        delayed.Reading = () => readDeadline = Assert.IsType<long>(expiryField.GetValue(deadline));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            budgeted.ExchangeAsync(new(InputOperation.Heartbeat), 17).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(delayed.WriteCompleted);
        Assert.Equal(1, delayed.Reads);
        Assert.False(delayed.ReadCompleted);
        Assert.True(writeDeadline > 0);
        Assert.Equal(writeDeadline, readDeadline);
        Assert.Equal(delayed.WriteToken, delayed.ReadToken);
    }

    private static RelativeInputStatus ExchangeOnce(RelativeInputTransport transport, ControlledReplyStream stream)
    {
        var exchange = transport.ExchangeAsync(new(InputOperation.Move, -90000, 60000), 17);
        if (stream.Suspend)
        {
            if (exchange.IsCompleted || stream.ReadPending) throw new InvalidOperationException("Write was not awaited.");
            stream.CompleteWrite();
            if (exchange.IsCompleted || !stream.ReadPending) throw new InvalidOperationException("Read was not awaited.");
            stream.CompleteRead(5);
            if (exchange.IsCompleted || !stream.ReadPending) throw new InvalidOperationException("Partial frame was published.");
            stream.CompleteRead(31);
        }
        if (!exchange.IsCompletedSuccessfully) throw new InvalidOperationException("Frame did not complete inline.");
        return exchange.Result;
    }

    private sealed class ControlledReplyStream(bool suspend) : TestStream, IValueTaskSource, IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<bool> _write;
        private ManualResetValueTaskSourceCore<int> _read;
        private readonly byte[] _status = new byte[RelativeInputProtocol.StatusBytes];
        private Memory<byte> _destination;
        private int _offset;
        internal bool Suspend => suspend;
        internal bool ReadPending { get; private set; }
        internal ReadOnlyMemory<byte> Request { get; private set; }
        internal int Writes { get; private set; }
        internal int Reads { get; private set; }
        internal int ConsumedWrites { get; private set; }
        internal int ConsumedReads { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Request = buffer;
            Writes++;
            _offset = 0;
            RelativeInputProtocol.WriteInt32(_status, 0, 17);
            RelativeInputProtocol.WriteInt64(_status, 20, Writes);
            if (!suspend) return ValueTask.CompletedTask;
            _write.Reset();
            return new ValueTask(this, _write.Version);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (!suspend) { _status.CopyTo(buffer); return ValueTask.FromResult(_status.Length); }
            _destination = buffer;
            ReadPending = true;
            _read.Reset();
            return new ValueTask<int>(this, _read.Version);
        }

        internal void CompleteWrite() => _write.SetResult(true);
        internal void CompleteRead(int count)
        {
            _status.AsMemory(_offset, count).CopyTo(_destination);
            _offset += count;
            ReadPending = false;
            _read.SetResult(count);
        }

        void IValueTaskSource.GetResult(short token) { ConsumedWrites++; _write.GetResult(token); }
        int IValueTaskSource<int>.GetResult(short token) { ConsumedReads++; return _read.GetResult(token); }
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _write.GetStatus(token);
        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _read.GetStatus(token);
        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _write.OnCompleted(continuation, state, token, flags);
        void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _read.OnCompleted(continuation, state, token, flags);
    }

    private sealed class DelayedReplyStream(int writeDelay, int readDelay) : TestStream
    {
        internal Action? Writing, Reading;
        internal CancellationToken WriteToken, ReadToken;
        internal bool WriteCompleted { get; private set; }
        internal bool ReadCompleted { get; private set; }
        internal int Reads { get; private set; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteToken = cancellationToken;
            Writing?.Invoke();
            await Task.Delay(writeDelay, cancellationToken);
            WriteCompleted = true;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadToken = cancellationToken;
            Reading?.Invoke();
            Reads++;
            await Task.Delay(readDelay, cancellationToken);
            ReadCompleted = true;
            return 0;
        }
    }

    private abstract class TestStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Input;

namespace DesktopTwin.Services;

internal sealed class RelativeInputTransport : IDisposable
{
    private readonly Stream _stream;
    private Stream? _io;
    private readonly InputExchangeDeadline _deadline;
    private readonly byte[] _requestBytes = new byte[RelativeInputProtocol.PacketBytes];
    private readonly byte[] _statusBytes = new byte[RelativeInputProtocol.StatusBytes];

    internal RelativeInputTransport(Stream stream, CancellationToken stop, int exchangeTimeoutMilliseconds = 1000)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        if (stream is not PipeStream { IsAsync: true }) _io = stream;
        _deadline = new InputExchangeDeadline(stop, exchangeTimeoutMilliseconds);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<RelativeInputStatus> ExchangeAsync(
        InputPacket packet,
        uint sessionId,
        IDisposable? writeGuard = null)
    {
        var io = _io ??= new InputPipeStream((PipeStream)_stream, _requestBytes, _statusBytes, _deadline.Token);
        if (writeGuard is null
            && io is InputPipeStream
            && !InputPipeStream.IsIoWorker)
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            _deadline.Begin();
            RelativeInputProtocol.WritePacket(_requestBytes, packet);
            var write = io.WriteAsync(_requestBytes, _deadline.Token);
            // 写入已经开始后即可释放租约锁；等待接收端回复不占用这个边界。
            writeGuard?.Dispose();
            writeGuard = null;
            await write.ConfigureAwait(false);
            await io.ReadExactlyAsync(_statusBytes, _deadline.Token).ConfigureAwait(false);
            var status = RelativeInputStatus.Read(_statusBytes);
            if (!_deadline.TryComplete())
            {
                throw new OperationCanceledException(_deadline.Token);
            }

            if (status.SessionId != sessionId) throw new IOException("Input receiver session changed.");
            return status;
        }
        finally
        {
            writeGuard?.Dispose();
            _deadline.End();
        }
    }

    public void Dispose()
    {
        if (_io != _stream) _io?.Dispose();
        _deadline.Dispose();
    }
}

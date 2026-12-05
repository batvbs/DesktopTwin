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
    internal async ValueTask<RelativeInputStatus> ExchangeAsync(InputPacket packet, uint sessionId)
    {
        var io = _io ??= new InputPipeStream((PipeStream)_stream, _requestBytes, _statusBytes, _deadline.Token);
        if (io is InputPipeStream && !InputPipeStream.IsIoWorker)
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        _deadline.Begin();
        try
        {
            RelativeInputProtocol.WritePacket(_requestBytes, packet);
            await io.WriteAsync(_requestBytes, _deadline.Token).ConfigureAwait(false);
            await io.ReadExactlyAsync(_statusBytes, _deadline.Token).ConfigureAwait(false);
            var status = RelativeInputStatus.Read(_statusBytes);
            if (!_deadline.TryComplete())
            {
                throw new OperationCanceledException(_deadline.Token);
            }

            if (status.SessionId != sessionId) throw new IOException("Input receiver session changed.");
            return status;
        }
        finally { _deadline.End(); }
    }

    public void Dispose()
    {
        if (_io != _stream) _io?.Dispose();
        _deadline.Dispose();
    }
}

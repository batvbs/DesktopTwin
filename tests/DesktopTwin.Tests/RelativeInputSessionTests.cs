using System.IO.Pipes;
using System.Reflection;
using DesktopTwin.Input;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class RelativeInputSessionTests
{
    [Fact]
    public async Task GrantsAndExpiryUseTheSameMonotonicClockAsThePump()
    {
        var clock = new ManualInputClock();
        using var session = new RelativeInputSession(clock);
        var pipeField = Assert.IsAssignableFrom<FieldInfo>(typeof(RelativeInputSession).GetField("_pipe", BindingFlags.Instance | BindingFlags.NonPublic));
        var pipe = Assert.IsType<NamedPipeServerStream>(pipeField.GetValue(session));
        using var peer = new NamedPipeClientStream(".", session.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.WhenAll(pipe.WaitForConnectionAsync(timeout.Token), peer.ConnectAsync(timeout.Token));
        session.SetForegroundLease(true);
        var run = Assert.IsAssignableFrom<MethodInfo>(typeof(RelativeInputSession).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic));
        var loop = Assert.IsAssignableFrom<Task>(run.Invoke(session, [17u]));
        var loopField = Assert.IsAssignableFrom<FieldInfo>(typeof(RelativeInputSession).GetField("_loop", BindingFlags.Instance | BindingFlags.NonPublic));
        loopField.SetValue(session, loop);
        await ReplyToHeartbeat(0);
        await ReplyToHeartbeat(1);
        while ((session.Status?.Sequence ?? 0) < 2 || !clock.Timer.Scheduled) await Task.Delay(1, timeout.Token);
        clock.Advance(250);
        clock.Timer.FireQueued();
        await ReplyToHeartbeat(0);
        session.Dispose();
        await loop.WaitAsync(timeout.Token);
        Assert.Equal(0, await peer.ReadAsync(new byte[1], timeout.Token));

        async Task ReplyToHeartbeat(int allowed)
        {
            var request = new byte[RelativeInputProtocol.PacketBytes];
            await peer.ReadExactlyAsync(request, timeout.Token);
            Assert.Equal((byte)InputOperation.Heartbeat, request[0]);
            Assert.Equal(allowed, RelativeInputProtocol.ReadInt32(request, 1));
            var reply = new byte[RelativeInputProtocol.StatusBytes];
            RelativeInputProtocol.WriteInt32(reply, 0, 17);
            await peer.WriteAsync(reply, timeout.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExchangeFailureClosesThePeerBeforeSessionDisposal(bool missingReply)
    {
        using var session = new RelativeInputSession();
        var pipeField = Assert.IsAssignableFrom<FieldInfo>(typeof(RelativeInputSession).GetField("_pipe", BindingFlags.Instance | BindingFlags.NonPublic));
        var pipe = Assert.IsType<NamedPipeServerStream>(pipeField.GetValue(session));
        using var peer = new NamedPipeClientStream(".", session.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.WhenAll(pipe.WaitForConnectionAsync(timeout.Token), peer.ConnectAsync(timeout.Token));
        var run = Assert.IsAssignableFrom<MethodInfo>(typeof(RelativeInputSession).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic));
        var loop = Assert.IsAssignableFrom<Task>(run.Invoke(session, [17u]));
        await peer.ReadExactlyAsync(new byte[RelativeInputProtocol.PacketBytes], timeout.Token);
        if (!missingReply)
        {
            var reply = new byte[RelativeInputProtocol.StatusBytes];
            RelativeInputProtocol.WriteInt32(reply, 0, 18);
            await peer.WriteAsync(reply, timeout.Token);
        }
        await loop.WaitAsync(timeout.Token);
        Assert.NotNull(session.Failure);
        Assert.False(session.Ready);
        Assert.Equal(0, await peer.ReadAsync(new byte[1], timeout.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
    }
}

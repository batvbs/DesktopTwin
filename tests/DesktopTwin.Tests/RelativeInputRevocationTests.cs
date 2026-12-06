using System.IO.Pipes;
using System.Reflection;
using DesktopTwin.Input;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class RelativeInputRevocationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationAndRenewalReleaseHeldInputBeforeFreshInput(bool button)
    {
        await using var rig = await PipeRig.CreateAsync();
        var operation = button ? InputOperation.Button : InputOperation.Key;
        rig.Session.SetForegroundLease(true);
        rig.Send(new(operation, 1, 1));
        rig.Send(new(operation, 1, 0));
        rig.Start();
        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ReceiveAsync(operation, 1, 1);
        Assert.Equal(1, rig.Lease.HeldCount);

        rig.Session.SetForegroundLease(false);
        rig.Session.SetForegroundLease(true);
        rig.Send(new(InputOperation.Move, 7, 9));
        await rig.ReplyAsync();

        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        Assert.Equal(0, rig.Lease.HeldCount);
        Assert.Single(rig.Injected, p => p.Operation == operation && p.Y == 0);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ExchangeAsync(InputOperation.Move, 7, 9);
        Assert.Equal(1, rig.Lease.Moves);
    }

    [Fact]
    public async Task ReleasingForegroundLeaseSendsRevokeGrantAndReleaseInOrder()
    {
        await using var rig = await PipeRig.CreateAsync();
        rig.Session.SetForegroundLease(true);
        rig.Send(new(InputOperation.Button, 1, 1));
        rig.Start();
        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ExchangeAsync(InputOperation.Button, 1, 1);

        rig.Session.ReleaseForegroundLease();

        // 先撤销旧队列，再短暂授权一个 ReleasePointer，最后让接收端释放按键。
        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ExchangeAsync(InputOperation.ReleasePointer, 0);
        Assert.DoesNotContain(rig.Injected, p => p.Operation == InputOperation.Move);
    }

    [Fact]
    public async Task RevocationDuringResetReplyRequiresAnotherResetBeforeRegrant()
    {
        await using var rig = await PipeRig.CreateAsync();
        rig.Session.SetForegroundLease(true);
        rig.Send(new(InputOperation.Button, 1, 1));
        rig.Start();
        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ReceiveAsync(InputOperation.Button, 1, 1);
        rig.RevokeAndRegrant();
        await rig.ReplyAsync();
        await rig.ReceiveAsync(InputOperation.Heartbeat, 0);

        rig.RevokeAndRegrant();
        rig.Send(new(InputOperation.Move, 3, 4));
        await rig.ReplyAsync();
        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ExchangeAsync(InputOperation.Move, 3, 4);
        Assert.Equal(0, rig.Lease.HeldCount);
    }

    [Fact]
    public async Task ExpiredLeaseRenewalReleasesHeldInputBeforeFreshInput()
    {
        await using var rig = await PipeRig.CreateAsync();
        rig.Session.SetForegroundLease(true);
        rig.Send(new(InputOperation.Button, 1, 1));
        rig.Start();
        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ReceiveAsync(InputOperation.Button, 1, 1);
        rig.Clock.Advance(250);
        rig.Session.SetForegroundLease(true);
        rig.Send(new(InputOperation.Move, 3, 4));
        await rig.ReplyAsync();
        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        Assert.Equal(0, rig.Lease.HeldCount);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ExchangeAsync(InputOperation.Move, 3, 4);
    }

    [Fact]
    public async Task ActiveLeaseRenewalPreservesHeldInputWithoutReset()
    {
        await using var rig = await PipeRig.CreateAsync();
        rig.Session.SetForegroundLease(true);
        rig.Send(new(InputOperation.Button, 1, 1));
        rig.Start();
        await rig.ExchangeAsync(InputOperation.Heartbeat, 0);
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        await rig.ReceiveAsync(InputOperation.Button, 1, 1);
        rig.Clock.Advance(32);
        rig.Session.SetForegroundLease(true);
        rig.Session.RequestStatus();
        await rig.ReplyAsync();
        await rig.ExchangeAsync(InputOperation.Heartbeat, 1);
        Assert.Equal(1, rig.Lease.HeldCount);
        Assert.DoesNotContain(rig.Injected, p => p.Operation == InputOperation.Button && p.Y == 0);
    }

    private sealed class PipeRig : IAsyncDisposable
    {
        internal readonly ManualInputClock Clock = new();
        internal readonly RelativeInputSession Session;
        internal readonly List<InputPacket> Injected = [];
        internal readonly InputLease Lease;
        private readonly NamedPipeClientStream _peer;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
        private Task _loop = Task.CompletedTask;

        private PipeRig()
        {
            Session = new RelativeInputSession(Clock);
            Lease = new InputLease(Injected.Add);
            _peer = new NamedPipeClientStream(".", Session.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        }

        internal static async Task<PipeRig> CreateAsync()
        {
            var rig = new PipeRig();
            try
            {
                var pipe = (NamedPipeServerStream)Field("_pipe").GetValue(rig.Session)!;
                await Task.WhenAll(pipe.WaitForConnectionAsync(rig._timeout.Token), rig._peer.ConnectAsync(rig._timeout.Token));
                Field("_ready").SetValue(rig.Session, 1);
                return rig;
            }
            catch { await rig.DisposeAsync(); throw; }
        }

        internal void Start()
        {
            var run = typeof(RelativeInputSession).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            _loop = (Task)run.Invoke(Session, [17u])!;
            Field("_loop").SetValue(Session, _loop);
        }

        internal void Send(InputPacket packet) => Assert.True(Session.TrySend(packet));
        internal void RevokeAndRegrant() { Session.SetForegroundLease(false); Session.SetForegroundLease(true); }

        internal async Task ReceiveAsync(InputOperation operation, int x, int y = 0)
        {
            var bytes = new byte[RelativeInputProtocol.PacketBytes];
            await _peer.ReadExactlyAsync(bytes, _timeout.Token);
            var packet = new InputPacket((InputOperation)bytes[0], RelativeInputProtocol.ReadInt32(bytes, 1),
                RelativeInputProtocol.ReadInt32(bytes, 5));
            Assert.Equal((operation, x, y), (packet.Operation, packet.X, packet.Y));
            Lease.Apply(packet);
        }

        internal async Task ReplyAsync()
        {
            var bytes = new byte[RelativeInputProtocol.StatusBytes];
            RelativeInputProtocol.WriteInt32(bytes, 0, 17);
            RelativeInputProtocol.WriteInt32(bytes, 32, Lease.HeldCount);
            await _peer.WriteAsync(bytes, _timeout.Token);
        }

        internal async Task ExchangeAsync(InputOperation operation, int x, int y = 0)
        {
            await ReceiveAsync(operation, x, y);
            await ReplyAsync();
        }

        private static FieldInfo Field(string name) => typeof(RelativeInputSession)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

        public async ValueTask DisposeAsync()
        {
            Session.Dispose();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)); }
            finally { Lease.Reset(); _peer.Dispose(); _timeout.Dispose(); }
        }
    }
}

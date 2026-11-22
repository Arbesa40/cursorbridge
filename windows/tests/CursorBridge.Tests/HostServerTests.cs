using System.Net;
using System.Net.Sockets;
using CursorBridge.Core;
using CursorBridge.Protocol;
using Xunit;

namespace CursorBridge.Tests;

public sealed class HostServerTests : IAsyncLifetime
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "cb-tests-" + Guid.NewGuid().ToString("N"));
    private HostServer _server = null!;
    private PairedDeviceStore _store = null!;

    public Task InitializeAsync()
    {
        var identity = HostIdentity.LoadOrCreate(_dataDir, "Test PC");
        _store = new PairedDeviceStore(_dataDir);
        _server = new HostServer(identity, _store, new HostOptions
        {
            BindAddress = IPAddress.Loopback, ControlPort = 0, RealtimePort = 0, DiscoveryPort = 0,
        });
        _server.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }

    private sealed class TestPhone : IAsyncDisposable
    {
        public byte[] DeviceId { get; } = CryptoUtil.RandomBytes(16);
        public byte[]? Psk;
        public byte[]? HostId;
        public string? LastSas;
        public TcpClient? Tcp;
        public ControlChannel? Channel;
        public SessionKeys? Keys;
        public int SessionId;

        public async Task<Message?> ConnectAsync(int port, HelloMode mode, bool acceptSas = true)
        {
            Tcp = new TcpClient { NoDelay = true };
            await Tcp.ConnectAsync(IPAddress.Loopback, port);
            Channel = new ControlChannel(Tcp.GetStream());
            var nonce = CryptoUtil.RandomBytes(32);
            await Channel.SendAsync(new HelloMessage(ProtocolConstants.Version, mode, DeviceId, new byte[16], "xUnit Phone", nonce));
            var reply = await Channel.ReceiveAsync(TimeSpan.FromSeconds(10), default);
            byte[] hostNonce;
            switch (reply)
            {
                case ResumeAcceptedMessage r:
                    HostId = r.HostId;
                    hostNonce = r.Nonce;
                    SessionId = r.SessionId;
                    break;
                case PairCommitMessage c:
                {
                    using var kp = P256KeyPair.Generate();
                    await Channel.SendAsync(new PairPublicKeyMessage(kp.EncodedPublicKey));
                    var reveal = Assert.IsType<PairRevealMessage>(await Channel.ReceiveAsync(TimeSpan.FromSeconds(10), default));
                    Assert.Equal(c.Commitment, PairingMath.Commitment(reveal.PublicKey));
                    var transcript = PairingMath.Transcript(DeviceId, c.HostId, nonce, c.Nonce, kp.EncodedPublicKey, reveal.PublicKey);
                    var psk = PairingMath.Psk(kp.Agree(reveal.PublicKey), transcript);
                    LastSas = PairingMath.Sas(transcript);
                    if (!acceptSas)
                    {
                        await Channel.SendAsync(new PairConfirmMessage(false, new byte[32]));
                        return null;
                    }
                    await Channel.SendAsync(new PairConfirmMessage(true, PairingMath.PhoneConfirmMac(psk, transcript)));
                    var result = await Channel.ReceiveAsync(TimeSpan.FromSeconds(10), default);
                    if (result is not PairResultMessage pr) return result;
                    Assert.Equal(PairingMath.HostConfirmMac(psk, transcript), pr.Mac);
                    Psk = psk;
                    HostId = c.HostId;
                    hostNonce = c.Nonce;
                    SessionId = pr.SessionId;
                    break;
                }
                default:
                    return reply;
            }
            Keys = SessionKeys.Derive(Psk!, nonce, hostNonce, DeviceId, HostId!);
            Channel.EnableEncryption(Keys.ControlPhoneToHost, ProtocolConstants.DirPhoneToHost, Keys.ControlHostToPhone, ProtocolConstants.DirHostToPhone, SessionId);
            await Channel.SendAsync(SessionReadyMessage.Instance);
            return await Channel.ReceiveAsync(TimeSpan.FromSeconds(10), default);
        }

        public async ValueTask DisposeAsync()
        {
            if (Channel != null) await Channel.DisposeAsync();
            Tcp?.Dispose();
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"timed out waiting for {what}");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task PairsResumesAndStreamsPointerOverUdp()
    {
        PairingRequest? seen = null;
        _server.PairingRequested += r =>
        {
            seen = r;
            r.Accept();
        };

        await using (var phone = new TestPhone())
        {
            Assert.IsType<SessionReadyMessage>(await phone.ConnectAsync(_server.BoundControlPort, HelloMode.Pair));
            Assert.Equal(phone.LastSas, seen!.Sas);
            Assert.Single(_store.All());

            await phone.Channel!.SendAsync(new DeviceInfoMessage(1080, 2400, Rotation.Rotation0, 420, "Test"));
            await WaitUntil(() => _server.ActiveSession?.DeviceInfo != null, "device info");

            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var rt = new RealtimeCodec(phone.SessionId, phone.Keys!.RealtimePhoneToHost, ProtocolConstants.DirPhoneToHost,
                phone.Keys.RealtimeHostToPhone, ProtocolConstants.DirHostToPhone);
            var hostRt = new IPEndPoint(IPAddress.Loopback, _server.BoundRealtimePort);
            await udp.SendAsync(rt.Seal(new RealtimeHelloMessage(1)), hostRt);
            var ack = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsType<RealtimeHelloAckMessage>(rt.Open(ack.Buffer));
            await phone.Channel.SendAsync(RealtimeReadyMessage.Instance);
            await WaitUntil(() => _server.ActiveSession?.PointerTransport == PointerTransport.Udp, "UDP transport");

            await _server.ActiveSession!.SendPointerAsync(10.5f, 20.25f);
            var pkt = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var move = Assert.IsType<PointerMoveMessage>(rt.Open(pkt.Buffer));
            Assert.Equal(10.5f, move.X);
            Assert.Equal(20.25f, move.Y);

            await phone.Channel.SendAsync(new ByeMessage(ByeReason.Normal));
            await WaitUntil(() => _server.ActiveSession == null, "session end");

            await ResumeWithSameIdentity(phone);
        }
    }

    private async Task ResumeWithSameIdentity(TestPhone paired)
    {
        await paired.DisposeAsync();
        paired.Tcp = null;
        paired.Channel = null;
        var reply = await paired.ConnectAsync(_server.BoundControlPort, HelloMode.Resume);
        Assert.IsType<SessionReadyMessage>(reply);
        await WaitUntil(() => _server.ActiveSession is { NewlyPaired: false }, "resumed session");
    }

    [Fact]
    public async Task UnknownDeviceCannotResume()
    {
        await using var phone = new TestPhone();
        var reply = Assert.IsType<HandshakeErrorMessage>(await phone.ConnectAsync(_server.BoundControlPort, HelloMode.Resume));
        Assert.Equal(ErrorCode.UnknownDevice, reply.Code);
    }

    [Fact]
    public async Task HostRejectionIsReportedAndNothingIsStored()
    {
        _server.PairingRequested += r => r.Reject();
        await using var phone = new TestPhone();
        var reply = Assert.IsType<HandshakeErrorMessage>(await phone.ConnectAsync(_server.BoundControlPort, HelloMode.Pair));
        Assert.Equal(ErrorCode.PairingRejected, reply.Code);
        Assert.Empty(_store.All());
    }

    [Fact]
    public async Task PhoneRejectionCancelsTheHostPrompt()
    {
        PairingRequest? seen = null;
        _server.PairingRequested += r => seen = r;
        await using var phone = new TestPhone();
        Assert.Null(await phone.ConnectAsync(_server.BoundControlPort, HelloMode.Pair, acceptSas: false));
        await WaitUntil(() => seen != null && !seen.IsPending, "prompt cancelled");
        Assert.False(await seen!.Decision);
        Assert.Empty(_store.All());
    }

    [Fact]
    public async Task DiscoveryAnswersProbes()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendAsync(DiscoveryCodec.EncodeProbe(new DiscoveryProbe(77)), new IPEndPoint(IPAddress.Loopback, _server.BoundDiscoveryPort));
        var r = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var a = DiscoveryCodec.DecodeAnnouncement(r.Buffer);
        Assert.NotNull(a);
        Assert.Equal(77, a!.ProbeId);
        Assert.Equal(_server.BoundControlPort, a.ControlPort);
        Assert.Equal("Test PC", a.HostName);
    }
}

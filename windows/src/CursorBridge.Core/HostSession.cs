using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using CursorBridge.Protocol;

namespace CursorBridge.Core;

public enum PointerTransport { Tcp, Udp }

// One active phone session
[SupportedOSPlatform("windows")]
public sealed class HostSession
{
    private readonly HostServer _server;
    private readonly ControlChannel _channel;
    private readonly CancellationTokenSource _cts = new();
    private IPEndPoint? _udpPeer;
    private volatile bool _udpReady;
    private long _pointerSent;
    private int _pingId;
    private readonly object _rttLock = new();
    private ByeReason? _localEndReason;
    private readonly ClipReceiver _clipReceiver = new();
    private int _clipIds;

    internal HostSession(HostServer server, ControlChannel channel, HandshakeResult result, EndPoint? remote, string transport)
    {
        Transport = transport;
        _server = server;
        _channel = channel;
        SessionId = result.SessionId;
        DeviceId = result.DeviceId;
        DeviceName = result.DeviceName;
        NewlyPaired = result.NewlyPaired;
        RemoteEndPoint = remote;
        Realtime = new RealtimeCodec(result.SessionId,
            result.Keys.RealtimeHostToPhone, ProtocolConstants.DirHostToPhone,
            result.Keys.RealtimePhoneToHost, ProtocolConstants.DirPhoneToHost);
    }

    public int SessionId { get; }
    public byte[] DeviceId { get; }
    public string DeviceName { get; }
    public bool NewlyPaired { get; }
    public EndPoint? RemoteEndPoint { get; }

    public string Transport { get; }
    public DeviceInfoMessage? DeviceInfo { get; private set; }
    public double RttMillis { get; private set; }
    public double LastRttMillis { get; private set; }
    public long PointerMessagesSent => Interlocked.Read(ref _pointerSent);
    public PointerTransport PointerTransport => _udpReady && Volatile.Read(ref _udpPeer) != null ? PointerTransport.Udp : PointerTransport.Tcp;

    internal RealtimeCodec Realtime { get; }

    public event Action<HostSession, DeviceInfoMessage>? DeviceInfoChanged;

    public event Action<HostSession, ClipKind, byte[]>? ClipboardReceived;

    public Task SendAsync(Message message) => _channel.SendAsync(message, _cts.Token);

    public async Task SendClipboardAsync(ClipKind kind, byte[] data)
    {
        if (data.Length > ProtocolConstants.MaxClipBytes) return;
        var id = Interlocked.Increment(ref _clipIds);
        foreach (var m in ClipTransfer.Messages(id, kind, data))
            await _channel.SendAsync(m, _cts.Token).ConfigureAwait(false);
    }

    public bool IsActive => !_cts.IsCancellationRequested;

    private static long NowMicros() => (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));

    public async ValueTask SendPointerAsync(float x, float y, bool visible = true)
    {
        var msg = new PointerMoveMessage(x, y, visible ? PointerMoveMessage.FlagVisible : 0);
        var peer = Volatile.Read(ref _udpPeer);
        if (_udpReady && peer != null)
            await _server.SendRealtimeAsync(Realtime.Seal(msg), peer).ConfigureAwait(false);
        else
            await _channel.SendAsync(msg, _cts.Token).ConfigureAwait(false);
        Interlocked.Increment(ref _pointerSent);
    }

    internal async ValueTask HandleRealtimeAsync(byte[] packet, IPEndPoint from)
    {
        if (Realtime.Open(packet) is RealtimeHelloMessage hello)
        {
            Volatile.Write(ref _udpPeer, from);
            await _server.SendRealtimeAsync(Realtime.Seal(new RealtimeHelloAckMessage(hello.Counter)), from).ConfigureAwait(false);
        }
    }

    internal async Task<string> RunAsync(CancellationToken serverToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken, _cts.Token);
        var ct = linked.Token;
        var pinger = PingLoopAsync(ct);
        try
        {
            while (true)
            {
                var m = await _channel.ReceiveAsync(ProtocolConstants.IdleTimeout, ct).ConfigureAwait(false);
                switch (m)
                {
                    case PingMessage p:
                        await _channel.SendAsync(new PongMessage(p.Id, p.TimeMicros), ct).ConfigureAwait(false);
                        break;
                    case PongMessage p:
                        var sample = (NowMicros() - p.EchoedTimeMicros) / 1000.0;
                        if (sample >= 0)
                        {
                            lock (_rttLock)
                            {
                                LastRttMillis = sample;
                                RttMillis = RttMillis == 0 ? sample : RttMillis + (sample - RttMillis) / 8.0;
                            }
                        }
                        break;
                    case DeviceInfoMessage d:
                        DeviceInfo = d;
                        DeviceInfoChanged?.Invoke(this, d);
                        break;
                    case RealtimeReadyMessage:
                        _udpReady = true;
                        break;
                    case RealtimeLostMessage:
                        _udpReady = false;
                        break;
                    case ClipOfferMessage or ClipChunkMessage or ClipEndMessage:
                        if (_clipReceiver.Accept(m) is { } clip) ClipboardReceived?.Invoke(this, clip.Kind, clip.Data);
                        break;
                    case ByeMessage b:
                        return $"phone ended the session ({b.Reason})";
                }
            }
        }
        catch (TimeoutException)
        {
            return "phone stopped responding";
        }
        catch (OperationCanceledException)
        {
            return _localEndReason is { } r ? $"ended locally ({r})" : "host shutting down";
        }
        catch (AuthenticationException)
        {
            return "received a forged or corrupted frame";
        }
        catch (Exception e) when (e is IOException or ProtocolException or ObjectDisposedException)
        {
            return $"connection lost ({e.Message})";
        }
        finally
        {
            _cts.Cancel();
            try
            {
                await pinger.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(ProtocolConstants.PingInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await _channel.SendAsync(new PingMessage(Interlocked.Increment(ref _pingId), NowMicros()), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            _cts.Cancel();
        }
    }

    public async Task EndAsync(ByeReason reason)
    {
        _localEndReason = reason;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _channel.SendAsync(new ByeMessage(reason), cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        _cts.Cancel();
    }
}

using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using CursorBridge.Protocol;

namespace CursorBridge.Core;

public sealed class HostOptions
{
    public IPAddress BindAddress { get; init; } = IPAddress.Any;
    public int ControlPort { get; init; } = ProtocolConstants.ControlPort;
    public int RealtimePort { get; init; } = ProtocolConstants.RealtimePort;
    public int DiscoveryPort { get; init; } = ProtocolConstants.DiscoveryPort;

    public bool AllowPairing { get; set; } = true;

    public int MaxPendingHandshakes { get; init; } = 4;
}

// Accepts phones and runs their sessions
[SupportedOSPlatform("windows")]
public sealed class HostServer : IAsyncDisposable
{
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    private readonly HostIdentity _identity;
    private readonly PairedDeviceStore _store;
    private readonly HostOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sessionLock = new();
    private readonly SemaphoreSlim _handshakeSlots;
    private readonly List<Task> _loops = new();
    private TcpListener? _listener;
    private UdpClient? _realtime;
    private UdpClient? _discovery;
    private HostSession? _active;

    public HostServer(HostIdentity identity, PairedDeviceStore store, HostOptions? options = null)
    {
        _identity = identity;
        _store = store;
        _options = options ?? new HostOptions();
        _handshakeSlots = new SemaphoreSlim(_options.MaxPendingHandshakes);
    }

    public HostIdentity Identity => _identity;
    public PairedDeviceStore Store => _store;
    public HostOptions Options => _options;
    public HostSession? ActiveSession => Volatile.Read(ref _active);

    public int BoundControlPort => ((IPEndPoint)_listener!.LocalEndpoint).Port;
    public int BoundRealtimePort => ((IPEndPoint)_realtime!.Client.LocalEndPoint!).Port;
    public int BoundDiscoveryPort => ((IPEndPoint)_discovery!.Client.LocalEndPoint!).Port;

    public event Action<string>? Log;
    public event Action<PairingRequest>? PairingRequested;
    public event Action<HostSession>? SessionStarted;
    public event Action<HostSession, string>? SessionEnded;

    private void Info(string message) => Log?.Invoke(message);

    public void Start()
    {
        if (_listener != null) throw new InvalidOperationException("already started");

        _listener = new TcpListener(_options.BindAddress, _options.ControlPort);
        _listener.Start();

        _realtime = new UdpClient(new IPEndPoint(_options.BindAddress, _options.RealtimePort));
        _realtime.Client.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);

        _discovery = new UdpClient(new IPEndPoint(_options.BindAddress, _options.DiscoveryPort)) { EnableBroadcast = true };
        _discovery.Client.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);

        _loops.Add(Task.Run(AcceptLoopAsync));
        _loops.Add(Task.Run(RealtimeLoopAsync));
        _loops.Add(Task.Run(DiscoveryLoopAsync));
        Info($"listening: control tcp/{BoundControlPort}, realtime udp/{BoundRealtimePort}, discovery udp/{BoundDiscoveryPort} " +
             $"as '{_identity.HostName}' ({_identity.HostIdHex[..8]})");
    }

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException e)
            {
                Info($"accept failed: {e.SocketErrorCode}");
                continue;
            }
            _ = Task.Run(() => HandleConnectionAsync(client, ct), ct);
        }
    }

    private Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        var remote = client.Client.RemoteEndPoint;
        try
        {
            client.NoDelay = true;
            var transport = remote is IPEndPoint ip && IPAddress.IsLoopback(ip.Address) ? "USB" : "Wi-Fi";
            return ServeAsync(client.GetStream(), remote, transport, client, ct);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            client.Dispose();
            return Task.CompletedTask;
        }
    }

    public Task ServeExternalAsync(Stream stream, EndPoint? remote, string transport, IDisposable owner) =>
        ServeAsync(stream, remote, transport, owner, _cts.Token);

    private async Task ServeAsync(Stream stream, EndPoint? remote, string transport, IDisposable owner, CancellationToken ct)
    {
        if (!await _handshakeSlots.WaitAsync(0, ct).ConfigureAwait(false))
        {
            Info($"{remote.Describe()}: too many pending handshakes, dropping");
            owner.Dispose();
            return;
        }

        HostSession? session = null;
        var slotHeld = true;
        try
        {
            await using var channel = new ControlChannel(stream);
            var handshake = new HostHandshake(_identity, _store, IsBusyFor, PresentPairing, Info);
            HandshakeResult? result;
            try
            {
                result = await handshake.RunAsync(channel, remote, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ProtocolException or TimeoutException or ObjectDisposedException)
            {
                Info($"{remote.Describe()}: handshake aborted ({e.Message})");
                return;
            }
            finally
            {
                _handshakeSlots.Release();
                slotHeld = false;
            }
            if (result == null) return;

            session = new HostSession(this, channel, result, remote, transport);
            HostSession? replaced;
            lock (_sessionLock)
            {
                replaced = _active;
                if (replaced != null && !replaced.DeviceId.AsSpan().SequenceEqual(session.DeviceId))
                {
                    Info($"{remote.Describe()}: '{session.DeviceName}' authenticated but another phone took the slot; closing");
                    session = null;
                    replaced = null;
                }
                else
                {
                    Volatile.Write(ref _active, session);
                }
            }
            if (session == null)
            {
                await channel.SendAsync(new ByeMessage(ByeReason.Shutdown), ct).ConfigureAwait(false);
                return;
            }
            if (replaced != null) await replaced.EndAsync(ByeReason.Replaced).ConfigureAwait(false);

            Info($"{remote.Describe()}: session {session.SessionId:x8} with '{session.DeviceName}'" + (session.NewlyPaired ? " (newly paired)" : ""));
            SessionStarted?.Invoke(session);
            var reason = await session.RunAsync(ct).ConfigureAwait(false);
            Info($"session with '{session.DeviceName}' ended: {reason}");
            SessionEnded?.Invoke(session, reason);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            if (session != null) SessionEnded?.Invoke(session, e.Message);
        }
        finally
        {
            if (slotHeld) _handshakeSlots.Release();
            if (session != null)
            {
                lock (_sessionLock)
                {
                    if (ReferenceEquals(_active, session)) Volatile.Write(ref _active, null);
                }
            }
            owner.Dispose();
        }
    }

    private bool IsBusyFor(byte[] deviceId)
    {
        var active = ActiveSession;
        return active != null && !active.DeviceId.AsSpan().SequenceEqual(deviceId);
    }

    private bool PresentPairing(PairingRequest request)
    {
        var handler = PairingRequested;
        if (!_options.AllowPairing || handler == null) return false;
        Info($"pairing request from '{request.DeviceName}' ({request.Remote.Describe()}), code {request.FormattedSas}");
        handler(request);
        return true;
    }

    internal async ValueTask SendRealtimeAsync(byte[] packet, IPEndPoint to)
    {
        var udp = _realtime;
        if (udp == null) return;
        try
        {
            await udp.SendAsync(packet, to, _cts.Token).ConfigureAwait(false);
        }
        catch (SocketException)
        {
        }
    }

    private async Task RealtimeLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try
            {
                r = await _realtime!.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            var session = ActiveSession;
            if (session == null || RealtimeCodec.PeekSessionId(r.Buffer) != session.SessionId) continue;
            await session.HandleRealtimeAsync(r.Buffer, r.RemoteEndPoint).ConfigureAwait(false);
        }
    }

    private async Task DiscoveryLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try
            {
                r = await _discovery!.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            var probe = DiscoveryCodec.DecodeProbe(r.Buffer);
            if (probe == null) continue;
            var reply = DiscoveryCodec.EncodeAnnouncement(new HostAnnouncement(
                probe.ProbeId, _identity.HostId, BoundControlPort, BoundRealtimePort, _identity.HostName));
            try
            {
                await _discovery.SendAsync(reply, r.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (SocketException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        var active = ActiveSession;
        if (active != null) await active.EndAsync(ByeReason.Shutdown).ConfigureAwait(false);
        _cts.Cancel();
        _listener?.Stop();
        _realtime?.Dispose();
        _discovery?.Dispose();
        try
        {
            await Task.WhenAll(_loops).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
        _cts.Dispose();
    }
}

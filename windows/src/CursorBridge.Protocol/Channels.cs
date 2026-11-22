using System.Buffers.Binary;
using System.Net;

namespace CursorBridge.Protocol;

// Length prefixed message framing with optional encryption
public sealed class ControlChannel : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _lengthBuffer = new byte[4];
    private SecureState? _secure;

    private sealed class SecureState(AeadCipher send, AeadCipher recv, byte[] aad)
    {
        public AeadCipher Send { get; } = send;
        public AeadCipher Recv { get; } = recv;
        public byte[] Aad { get; } = aad;
        public long SendCounter;
        public long RecvCounter;
    }

    public ControlChannel(Stream stream) => _stream = stream;

    public bool IsEncrypted => Volatile.Read(ref _secure) != null;

    public void EnableEncryption(byte[] sendKey, int sendLabel, byte[] recvKey, int recvLabel, int sessionId)
    {
        var aad = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(aad, sessionId);
        Volatile.Write(ref _secure, new SecureState(new AeadCipher(sendKey, sendLabel), new AeadCipher(recvKey, recvLabel), aad));
    }

    public async Task SendAsync(Message message, CancellationToken ct = default)
    {
        var plain = MessageCodec.Encode(message);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var s = _secure;
            var body = s == null ? plain : s.Send.Seal(s.SendCounter++, s.Aad, plain);
            if (body.Length > ProtocolConstants.MaxControlFrame) throw new ProtocolException($"frame too large: {body.Length}");
            var frame = new byte[4 + body.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
            body.CopyTo(frame, 4);
            await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<Message> ReceiveAsync(CancellationToken ct = default)
    {
        await _stream.ReadExactlyAsync(_lengthBuffer, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadInt32BigEndian(_lengthBuffer);
        if (len <= 0 || len > ProtocolConstants.MaxControlFrame) throw new ProtocolException($"invalid frame length {len}");
        var body = new byte[len];
        await _stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        var s = _secure;
        var plain = s == null ? body : s.Recv.Open(s.RecvCounter++, s.Aad, body);
        return MessageCodec.Decode(plain);
    }

    public async Task<Message> ReceiveAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await ReceiveAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no message within {timeout.TotalSeconds:0.#} s");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        _secure?.Send.Dispose();
        _secure?.Recv.Dispose();
        _writeLock.Dispose();
    }
}

// Encrypted replay protected datagrams for the realtime channel
public sealed class RealtimeCodec : IDisposable
{
    public const int HeaderLength = 12;

    private readonly AeadCipher _send;
    private readonly AeadCipher _recv;
    private long _sendSeq;
    private long _highestReceived;
    private readonly object _recvLock = new();

    public int SessionId { get; }

    public RealtimeCodec(int sessionId, byte[] sendKey, int sendLabel, byte[] recvKey, int recvLabel)
    {
        SessionId = sessionId;
        _send = new AeadCipher(sendKey, sendLabel);
        _recv = new AeadCipher(recvKey, recvLabel);
    }

    public byte[] Seal(Message message)
    {
        var seq = Interlocked.Increment(ref _sendSeq);
        var header = new byte[HeaderLength];
        BinaryPrimitives.WriteInt32BigEndian(header, SessionId);
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(4), seq);
        var sealed_ = _send.Seal(seq, header, MessageCodec.Encode(message));
        return CryptoUtil.Concat(header, sealed_);
    }

    public Message? Open(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderLength + ProtocolConstants.AeadTagLength + 1) return null;
        if (BinaryPrimitives.ReadInt32BigEndian(packet) != SessionId) return null;
        var seq = BinaryPrimitives.ReadInt64BigEndian(packet[4..]);
        lock (_recvLock)
        {
            if (seq <= _highestReceived) return null;
            byte[] plain;
            try
            {
                plain = _recv.Open(seq, packet[..HeaderLength], packet[HeaderLength..]);
            }
            catch (AuthenticationException)
            {
                return null;
            }
            _highestReceived = seq;
            try
            {
                return MessageCodec.Decode(plain);
            }
            catch (ProtocolException)
            {
                return null;
            }
        }
    }

    public static int? PeekSessionId(ReadOnlySpan<byte> packet) =>
        packet.Length < HeaderLength ? null : BinaryPrimitives.ReadInt32BigEndian(packet);

    public void Dispose()
    {
        _send.Dispose();
        _recv.Dispose();
    }
}

public sealed record DiscoveryProbe(int ProbeId);

public sealed record HostAnnouncement(int ProbeId, byte[] HostId, int ControlPort, int RealtimePort, string HostName);

// Plaintext discovery datagrams
public static class DiscoveryCodec
{
    public const int TypeProbe = 0x01;
    public const int TypeAnnounce = 0x02;

    public static byte[] EncodeProbe(DiscoveryProbe p) =>
        new WireWriter(11).Bytes(ProtocolConstants.DiscoveryMagic).U16(ProtocolConstants.Version).U8(TypeProbe).U32(p.ProbeId).ToArray();

    public static byte[] EncodeAnnouncement(HostAnnouncement a) =>
        new WireWriter(64).Bytes(ProtocolConstants.DiscoveryMagic).U16(ProtocolConstants.Version).U8(TypeAnnounce).U32(a.ProbeId)
            .Fixed(a.HostId, ProtocolConstants.IdLength).U16(a.ControlPort).U16(a.RealtimePort).Str(a.HostName).ToArray();

    public static DiscoveryProbe? DecodeProbe(ReadOnlySpan<byte> data)
    {
        try
        {
            var r = new WireReader(data);
            if (!Header(ref r, TypeProbe)) return null;
            return new DiscoveryProbe(r.U32());
        }
        catch (ProtocolException)
        {
            return null;
        }
    }

    public static HostAnnouncement? DecodeAnnouncement(ReadOnlySpan<byte> data)
    {
        try
        {
            var r = new WireReader(data);
            if (!Header(ref r, TypeAnnounce)) return null;
            return new HostAnnouncement(r.U32(), r.Fixed(ProtocolConstants.IdLength), r.U16(), r.U16(), r.Str());
        }
        catch (ProtocolException)
        {
            return null;
        }
    }

    private static bool Header(ref WireReader r, int expectedType)
    {
        if (!r.Fixed(4).AsSpan().SequenceEqual(ProtocolConstants.DiscoveryMagic)) return false;
        if (r.U16() != ProtocolConstants.Version) return false;
        return r.U8() == expectedType;
    }
}

public static class EndpointExtensions
{
    public static string Describe(this EndPoint? ep) => ep?.ToString() ?? "?";
}

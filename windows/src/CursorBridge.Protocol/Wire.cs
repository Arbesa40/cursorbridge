using System.Buffers.Binary;
using System.Text;

namespace CursorBridge.Protocol;

// Wire constants shared by every peer
public static class ProtocolConstants
{
    public const int Version = 1;

    public const int DiscoveryPort = 48650;
    public const int ControlPort = 48651;
    public const int RealtimePort = 48652;

    public static ReadOnlySpan<byte> DiscoveryMagic => "CBRG"u8;

    public const int IdLength = 16;
    public const int NonceLength = 32;
    public const int PublicKeyLength = 65;
    public const int MacLength = 32;
    public const int PskLength = 32;
    public const int AeadTagLength = 16;

    public const int MaxControlFrame = 1 << 20;
    public const int MaxNameBytes = 256;
    public const int MaxDatagram = 1400;

    public const int ClipChunkSize = 48 * 1024;

    public const int MaxClipBytes = 16 * 1024 * 1024;

    public const int DirHostToPhone = 0x48325020;

    public const int DirPhoneToHost = 0x50324820;

    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan HandshakeStepTimeout = TimeSpan.FromSeconds(15);
}

// Domain separation labels for hashing and key derivation
public static class Labels
{
    public const string Pair = "cursorbridge/v1/pair";
    public const string Commit = "cursorbridge/v1/commit";
    public const string Sas = "cursorbridge/v1/sas";
    public const string Psk = "cursorbridge/v1/psk";
    public const string Session = "cursorbridge/v1/session";
    public const string PhoneConfirm = "cursorbridge/v1/phone-confirm";
    public const string HostConfirm = "cursorbridge/v1/host-confirm";
}

public class ProtocolException(string message, Exception? inner = null) : IOException(message, inner);

public sealed class AuthenticationException(string message, Exception? inner = null) : ProtocolException(message, inner);

// Big endian growable writer
public sealed class WireWriter(int initialCapacity = 64)
{
    private byte[] _buf = new byte[initialCapacity];
    private int _pos;

    public int Length => _pos;

    private Span<byte> Take(int n)
    {
        if (_pos + n > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _pos + n));
        var span = _buf.AsSpan(_pos, n);
        _pos += n;
        return span;
    }

    public WireWriter U8(int v) { Take(1)[0] = (byte)v; return this; }
    public WireWriter U16(int v) { BinaryPrimitives.WriteUInt16BigEndian(Take(2), (ushort)v); return this; }
    public WireWriter U32(int v) { BinaryPrimitives.WriteInt32BigEndian(Take(4), v); return this; }
    public WireWriter U64(long v) { BinaryPrimitives.WriteInt64BigEndian(Take(8), v); return this; }
    public WireWriter F32(float v) { BinaryPrimitives.WriteSingleBigEndian(Take(4), v); return this; }
    public WireWriter Bool(bool v) => U8(v ? 1 : 0);
    public WireWriter Bytes(ReadOnlySpan<byte> b) { b.CopyTo(Take(b.Length)); return this; }

    public WireWriter Fixed(ReadOnlySpan<byte> b, int length)
    {
        if (b.Length != length) throw new ArgumentException($"expected {length} bytes, got {b.Length}");
        return Bytes(b);
    }

    public WireWriter Str(string s)
    {
        var encoded = TruncateUtf8(s, ProtocolConstants.MaxNameBytes);
        U16(encoded.Length);
        return Bytes(encoded);
    }

    public WireWriter Blob(ReadOnlySpan<byte> b)
    {
        U32(b.Length);
        return Bytes(b);
    }

    public byte[] ToArray() => _buf.AsSpan(0, _pos).ToArray();

    public static byte[] TruncateUtf8(string s, int maxBytes)
    {
        var full = Encoding.UTF8.GetBytes(s);
        if (full.Length <= maxBytes) return full;
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in s.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > maxBytes) break;
            sb.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}

public ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _buf;
    private int _pos;

    public WireReader(ReadOnlySpan<byte> buf)
    {
        _buf = buf;
        _pos = 0;
    }

    public readonly int Remaining => _buf.Length - _pos;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (Remaining < n) throw new ProtocolException($"truncated message: need {n} bytes, have {Remaining}");
        var s = _buf.Slice(_pos, n);
        _pos += n;
        return s;
    }

    public int U8() => Take(1)[0];
    public int U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public int U32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
    public long U64() => BinaryPrimitives.ReadInt64BigEndian(Take(8));
    public float F32() => BinaryPrimitives.ReadSingleBigEndian(Take(4));
    public bool Bool() => U8() != 0;
    public byte[] Fixed(int n) => Take(n).ToArray();

    public string Str()
    {
        var len = U16();
        if (len > ProtocolConstants.MaxNameBytes) throw new ProtocolException($"string too long: {len}");
        return Encoding.UTF8.GetString(Take(len));
    }

    public byte[] Blob()
    {
        var len = U32();
        if (len < 0 || len > ProtocolConstants.MaxControlFrame) throw new ProtocolException($"blob too long: {len}");
        return Take(len).ToArray();
    }

    public byte[] Rest() => Take(Remaining).ToArray();
}

public static class Hex
{
    public static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
    public static byte[] Decode(string hex) => Convert.FromHexString(hex);
}

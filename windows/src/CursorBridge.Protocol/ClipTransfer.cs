using System.Security.Cryptography;

namespace CursorBridge.Protocol;

// Splits a clipboard payload into offer chunk and end messages
public static class ClipTransfer
{
    public static IEnumerable<Message> Messages(int id, ClipKind kind, byte[] data)
    {
        if (data.Length > ProtocolConstants.MaxClipBytes) throw new ArgumentException($"clipboard payload too large: {data.Length}");
        yield return new ClipOfferMessage(id, kind, data.Length);
        for (var offset = 0; offset < data.Length; offset += ProtocolConstants.ClipChunkSize)
        {
            var len = Math.Min(ProtocolConstants.ClipChunkSize, data.Length - offset);
            yield return new ClipChunkMessage(id, data[offset..(offset + len)]);
        }
        yield return new ClipEndMessage(id, SHA256.HashData(data));
    }
}

// Reassembles one incoming clipboard transfer at a time
public sealed class ClipReceiver
{
    private int _id;
    private ClipKind _kind;
    private int _expected;
    private MemoryStream? _buffer;

    public (ClipKind Kind, byte[] Data)? Accept(Message m)
    {
        switch (m)
        {
            case ClipOfferMessage o:
                if (o.TotalBytes < 0 || o.TotalBytes > ProtocolConstants.MaxClipBytes)
                {
                    _buffer = null;
                    return null;
                }
                _id = o.Id;
                _kind = o.Kind;
                _expected = o.TotalBytes;
                _buffer = new MemoryStream(o.TotalBytes);
                return null;
            case ClipChunkMessage c:
                if (_buffer == null) return null;
                if (c.Id != _id || _buffer.Length + c.Data.Length > _expected)
                {
                    _buffer = null;
                    return null;
                }
                _buffer.Write(c.Data);
                return null;
            case ClipEndMessage e:
            {
                var b = _buffer;
                _buffer = null;
                if (b == null || e.Id != _id || b.Length != _expected) return null;
                var data = b.ToArray();
                return CryptographicOperations.FixedTimeEquals(SHA256.HashData(data), e.Sha256) ? (_kind, data) : null;
            }
            default:
                return null;
        }
    }
}

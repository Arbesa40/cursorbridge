namespace CursorBridge.Protocol;

// Message type identifiers
public static class MsgType
{
    public const int Hello = 0x01;
    public const int ResumeAccepted = 0x02;
    public const int PairCommit = 0x03;
    public const int PairPublicKey = 0x04;
    public const int PairReveal = 0x05;
    public const int PairConfirm = 0x06;
    public const int PairResult = 0x07;
    public const int HandshakeError = 0x0F;

    public const int SessionReady = 0x10;
    public const int DeviceInfo = 0x11;
    public const int Ping = 0x12;
    public const int Pong = 0x13;
    public const int Bye = 0x14;

    public const int RealtimeHello = 0x21;
    public const int RealtimeHelloAck = 0x22;
    public const int RealtimeReady = 0x23;
    public const int RealtimeLost = 0x25;

    public const int PointerMove = 0x30;
    public const int PointerButton = 0x31;
    public const int PointerScroll = 0x32;

    public const int Key = 0x40;
    public const int Text = 0x41;

    public const int ClipOffer = 0x50;
    public const int ClipChunk = 0x51;
    public const int ClipEnd = 0x52;
}

public enum HelloMode { Pair = 1, Resume = 2 }

public enum ErrorCode
{
    VersionMismatch = 1,
    UnknownDevice = 2,
    PairingRejected = 3,
    PairingTimeout = 4,
    BadMessage = 5,
    Busy = 6,
    AuthFailed = 7,
    Internal = 8,
}

public enum ByeReason { Normal = 0, Shutdown = 1, Replaced = 2, IdleTimeout = 3, ProtocolError = 4 }

public enum Rotation { Rotation0 = 0, Rotation90 = 1, Rotation180 = 2, Rotation270 = 3 }

public abstract record Message(int Type);

public sealed record HelloMessage(int Version, HelloMode Mode, byte[] DeviceId, byte[] KnownHostId, string DeviceName, byte[] Nonce)
    : Message(MsgType.Hello);

public sealed record ResumeAcceptedMessage(byte[] HostId, string HostName, byte[] Nonce, int SessionId) : Message(MsgType.ResumeAccepted);

public sealed record PairCommitMessage(byte[] HostId, string HostName, byte[] Nonce, byte[] Commitment) : Message(MsgType.PairCommit);

public sealed record PairPublicKeyMessage(byte[] PublicKey) : Message(MsgType.PairPublicKey);

public sealed record PairRevealMessage(byte[] PublicKey) : Message(MsgType.PairReveal);

public sealed record PairConfirmMessage(bool Accepted, byte[] Mac) : Message(MsgType.PairConfirm);

public sealed record PairResultMessage(bool Accepted, byte[] Mac, int SessionId) : Message(MsgType.PairResult);

public sealed record HandshakeErrorMessage(ErrorCode Code, string Text) : Message(MsgType.HandshakeError);

public sealed record SessionReadyMessage() : Message(MsgType.SessionReady)
{
    public static readonly SessionReadyMessage Instance = new();
}

public sealed record DeviceInfoMessage(int WidthPx, int HeightPx, Rotation Rotation, int DensityDpi, string Model) : Message(MsgType.DeviceInfo);

public sealed record PingMessage(int Id, long TimeMicros) : Message(MsgType.Ping);

public sealed record PongMessage(int Id, long EchoedTimeMicros) : Message(MsgType.Pong);

public sealed record ByeMessage(ByeReason Reason) : Message(MsgType.Bye);

public sealed record RealtimeHelloMessage(int Counter) : Message(MsgType.RealtimeHello);

public sealed record RealtimeHelloAckMessage(int Counter) : Message(MsgType.RealtimeHelloAck);

public sealed record RealtimeReadyMessage() : Message(MsgType.RealtimeReady)
{
    public static readonly RealtimeReadyMessage Instance = new();
}

public sealed record RealtimeLostMessage() : Message(MsgType.RealtimeLost)
{
    public static readonly RealtimeLostMessage Instance = new();
}

public sealed record PointerMoveMessage(float X, float Y, int Flags) : Message(MsgType.PointerMove)
{
    public const int FlagVisible = 0x01;
    public bool Visible => (Flags & FlagVisible) != 0;
}

public enum MouseButton { Left = 0, Right = 1, Middle = 2, Back = 3, Forward = 4 }

public sealed record PointerButtonMessage(MouseButton Button, bool Down, float X, float Y) : Message(MsgType.PointerButton);

public sealed record PointerScrollMessage(float Dx, float Dy, float X, float Y) : Message(MsgType.PointerScroll);

public sealed record KeyMessage(int VirtualKey, int Modifiers) : Message(MsgType.Key)
{
    public const int ModShift = 0x01;
    public const int ModCtrl = 0x02;
    public const int ModAlt = 0x04;
    public const int ModMeta = 0x08;
}

public sealed record TextMessage(string Text) : Message(MsgType.Text);

public enum ClipKind { Text = 1, Png = 2 }

public sealed record ClipOfferMessage(int Id, ClipKind Kind, int TotalBytes) : Message(MsgType.ClipOffer);

public sealed record ClipChunkMessage(int Id, byte[] Data) : Message(MsgType.ClipChunk);

public sealed record ClipEndMessage(int Id, byte[] Sha256) : Message(MsgType.ClipEnd);

public sealed record UnknownMessage(int UnknownType, byte[] Payload) : Message(UnknownType);

// Encodes and decodes every protocol message
public static class MessageCodec
{
    public static byte[] Encode(Message m)
    {
        var w = new WireWriter();
        w.U8(m.Type);
        switch (m)
        {
            case HelloMessage h:
                w.U16(h.Version).U8((int)h.Mode)
                    .Fixed(h.DeviceId, ProtocolConstants.IdLength).Fixed(h.KnownHostId, ProtocolConstants.IdLength)
                    .Str(h.DeviceName).Fixed(h.Nonce, ProtocolConstants.NonceLength);
                break;
            case ResumeAcceptedMessage r:
                w.Fixed(r.HostId, ProtocolConstants.IdLength).Str(r.HostName).Fixed(r.Nonce, ProtocolConstants.NonceLength).U32(r.SessionId);
                break;
            case PairCommitMessage c:
                w.Fixed(c.HostId, ProtocolConstants.IdLength).Str(c.HostName).Fixed(c.Nonce, ProtocolConstants.NonceLength).Fixed(c.Commitment, 32);
                break;
            case PairPublicKeyMessage p:
                w.Fixed(p.PublicKey, ProtocolConstants.PublicKeyLength);
                break;
            case PairRevealMessage p:
                w.Fixed(p.PublicKey, ProtocolConstants.PublicKeyLength);
                break;
            case PairConfirmMessage c:
                w.Bool(c.Accepted).Fixed(c.Mac, ProtocolConstants.MacLength);
                break;
            case PairResultMessage r:
                w.Bool(r.Accepted).Fixed(r.Mac, ProtocolConstants.MacLength).U32(r.SessionId);
                break;
            case HandshakeErrorMessage e:
                w.U16((int)e.Code).Str(e.Text);
                break;
            case SessionReadyMessage:
            case RealtimeReadyMessage:
            case RealtimeLostMessage:
                break;
            case DeviceInfoMessage d:
                w.U32(d.WidthPx).U32(d.HeightPx).U8((int)d.Rotation).U16(d.DensityDpi).Str(d.Model);
                break;
            case PingMessage p:
                w.U32(p.Id).U64(p.TimeMicros);
                break;
            case PongMessage p:
                w.U32(p.Id).U64(p.EchoedTimeMicros);
                break;
            case ByeMessage b:
                w.U16((int)b.Reason);
                break;
            case RealtimeHelloMessage h:
                w.U32(h.Counter);
                break;
            case RealtimeHelloAckMessage a:
                w.U32(a.Counter);
                break;
            case PointerMoveMessage p:
                w.F32(p.X).F32(p.Y).U8(p.Flags);
                break;
            case PointerButtonMessage b:
                w.U8((int)b.Button).Bool(b.Down).F32(b.X).F32(b.Y);
                break;
            case PointerScrollMessage sc:
                w.F32(sc.Dx).F32(sc.Dy).F32(sc.X).F32(sc.Y);
                break;
            case KeyMessage k:
                w.U16(k.VirtualKey).U8(k.Modifiers);
                break;
            case TextMessage t:
                w.Str(t.Text);
                break;
            case ClipOfferMessage o:
                w.U32(o.Id).U8((int)o.Kind).U32(o.TotalBytes);
                break;
            case ClipChunkMessage c:
                w.U32(c.Id).Blob(c.Data);
                break;
            case ClipEndMessage e:
                w.U32(e.Id).Fixed(e.Sha256, 32);
                break;
            case UnknownMessage u:
                w.Bytes(u.Payload);
                break;
            default:
                throw new ArgumentException($"cannot encode {m.GetType().Name}");
        }
        return w.ToArray();
    }

    public static Message Decode(ReadOnlySpan<byte> data)
    {
        var r = new WireReader(data);
        var type = r.U8();
        switch (type)
        {
            case MsgType.Hello:
            {
                var version = r.U16();
                var modeCode = r.U8();
                if (modeCode != (int)HelloMode.Pair && modeCode != (int)HelloMode.Resume)
                    throw new ProtocolException($"unknown hello mode {modeCode}");
                return new HelloMessage(version, (HelloMode)modeCode, r.Fixed(ProtocolConstants.IdLength),
                    r.Fixed(ProtocolConstants.IdLength), r.Str(), r.Fixed(ProtocolConstants.NonceLength));
            }
            case MsgType.ResumeAccepted:
                return new ResumeAcceptedMessage(r.Fixed(ProtocolConstants.IdLength), r.Str(), r.Fixed(ProtocolConstants.NonceLength), r.U32());
            case MsgType.PairCommit:
                return new PairCommitMessage(r.Fixed(ProtocolConstants.IdLength), r.Str(), r.Fixed(ProtocolConstants.NonceLength), r.Fixed(32));
            case MsgType.PairPublicKey:
                return new PairPublicKeyMessage(r.Fixed(ProtocolConstants.PublicKeyLength));
            case MsgType.PairReveal:
                return new PairRevealMessage(r.Fixed(ProtocolConstants.PublicKeyLength));
            case MsgType.PairConfirm:
                return new PairConfirmMessage(r.Bool(), r.Fixed(ProtocolConstants.MacLength));
            case MsgType.PairResult:
                return new PairResultMessage(r.Bool(), r.Fixed(ProtocolConstants.MacLength), r.U32());
            case MsgType.HandshakeError:
            {
                var code = r.U16();
                var known = Enum.IsDefined(typeof(ErrorCode), code) ? (ErrorCode)code : ErrorCode.Internal;
                return new HandshakeErrorMessage(known, r.Str());
            }
            case MsgType.SessionReady:
                return SessionReadyMessage.Instance;
            case MsgType.DeviceInfo:
            {
                var w = r.U32();
                var h = r.U32();
                var rot = r.U8();
                if (rot > 3) throw new ProtocolException($"bad rotation {rot}");
                return new DeviceInfoMessage(w, h, (Rotation)rot, r.U16(), r.Str());
            }
            case MsgType.Ping:
                return new PingMessage(r.U32(), r.U64());
            case MsgType.Pong:
                return new PongMessage(r.U32(), r.U64());
            case MsgType.Bye:
            {
                var code = r.U16();
                return new ByeMessage(Enum.IsDefined(typeof(ByeReason), code) ? (ByeReason)code : ByeReason.Normal);
            }
            case MsgType.RealtimeHello:
                return new RealtimeHelloMessage(r.U32());
            case MsgType.RealtimeHelloAck:
                return new RealtimeHelloAckMessage(r.U32());
            case MsgType.RealtimeReady:
                return RealtimeReadyMessage.Instance;
            case MsgType.RealtimeLost:
                return RealtimeLostMessage.Instance;
            case MsgType.PointerMove:
                return new PointerMoveMessage(r.F32(), r.F32(), r.U8());
            case MsgType.PointerButton:
            {
                var b = r.U8();
                if (b > 4) return new UnknownMessage(type, Array.Empty<byte>());
                return new PointerButtonMessage((MouseButton)b, r.Bool(), r.F32(), r.F32());
            }
            case MsgType.PointerScroll:
                return new PointerScrollMessage(r.F32(), r.F32(), r.F32(), r.F32());
            case MsgType.Key:
                return new KeyMessage(r.U16(), r.U8());
            case MsgType.Text:
                return new TextMessage(r.Str());
            case MsgType.ClipOffer:
            {
                var id = r.U32();
                var kind = r.U8();
                if (kind is not (1 or 2)) return new UnknownMessage(type, Array.Empty<byte>());
                return new ClipOfferMessage(id, (ClipKind)kind, r.U32());
            }
            case MsgType.ClipChunk:
                return new ClipChunkMessage(r.U32(), r.Blob());
            case MsgType.ClipEnd:
                return new ClipEndMessage(r.U32(), r.Fixed(32));
            default:
                return new UnknownMessage(type, r.Rest());
        }
    }
}

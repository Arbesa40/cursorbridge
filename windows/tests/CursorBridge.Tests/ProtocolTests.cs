using CursorBridge.Protocol;
using Xunit;

namespace CursorBridge.Tests;

public class ProtocolTests
{
    [Fact]
    public void HkdfMatchesRfc5869TestCase1()
    {
        var okm = CryptoUtil.Hkdf(Enumerable.Repeat((byte)0x0b, 22).ToArray(), Hex.Decode("000102030405060708090a0b0c"),
            Hex.Decode("f0f1f2f3f4f5f6f7f8f9"), 42);
        Assert.Equal("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865", Hex.Encode(okm));
    }

    public static IEnumerable<object[]> AllMessages()
    {
        using var kp = P256KeyPair.Generate();
        var pub = kp.EncodedPublicKey;
        Message[] msgs =
        [
            new HelloMessage(1, HelloMode.Resume, new byte[16], new byte[16], "Phone", new byte[32]),
            new ResumeAcceptedMessage(new byte[16], "PC", new byte[32], -5),
            new PairCommitMessage(new byte[16], "PC", new byte[32], new byte[32]),
            new PairPublicKeyMessage(pub), new PairRevealMessage(pub),
            new PairConfirmMessage(true, new byte[32]), new PairResultMessage(false, new byte[32], 77),
            new HandshakeErrorMessage(ErrorCode.Busy, "busy"), SessionReadyMessage.Instance,
            new DeviceInfoMessage(2400, 1080, Rotation.Rotation270, 560, "Model"),
            new PingMessage(int.MaxValue, long.MaxValue), new PongMessage(-1, 1), new ByeMessage(ByeReason.Replaced),
            new RealtimeHelloMessage(3), new RealtimeHelloAckMessage(3), RealtimeReadyMessage.Instance, RealtimeLostMessage.Instance,
            new PointerMoveMessage(-1.5f, 99999.75f, 1),
            new PointerButtonMessage(MouseButton.Right, true, 10.5f, 20.25f),
            new PointerScrollMessage(-1f, 2.5f, 100f, 200f),
            new KeyMessage(0x41, KeyMessage.ModCtrl | KeyMessage.ModShift), new TextMessage("héllo ✓"),
            new ClipOfferMessage(9, ClipKind.Png, 123456), new ClipChunkMessage(9, new byte[] { 1, 2, 3 }),
            new ClipEndMessage(9, new byte[32]),
        ];
        return msgs.Select(m => new object[] { m });
    }

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void MessagesRoundTrip(Message m)
    {
        var bytes = MessageCodec.Encode(m);
        Assert.Equal(bytes, MessageCodec.Encode(MessageCodec.Decode(bytes)));
    }

    [Fact]
    public void UnknownTypesArePreservedAndTruncationRejected()
    {
        var u = Assert.IsType<UnknownMessage>(MessageCodec.Decode(new byte[] { 0x7E, 1, 2 }));
        Assert.Equal(0x7E, u.Type);
        var ping = MessageCodec.Encode(new PingMessage(1, 2));
        Assert.Throws<ProtocolException>(() => MessageCodec.Decode(ping.AsSpan(0, ping.Length - 1)));
    }

    [Fact]
    public void NamesTruncateOnCodePointBoundary()
    {
        var encoded = WireWriter.TruncateUtf8(new string('é', 200), ProtocolConstants.MaxNameBytes);
        Assert.Equal(256, encoded.Length);
        Assert.Equal(new string('é', 128), System.Text.Encoding.UTF8.GetString(encoded));
    }

    [Fact]
    public void EcdhAgreesAndRejectsOffCurvePoints()
    {
        using var a = P256KeyPair.Generate();
        using var b = P256KeyPair.Generate();
        Assert.Equal(a.Agree(b.EncodedPublicKey), b.Agree(a.EncodedPublicKey));
        var bad = (byte[])b.EncodedPublicKey.Clone();
        bad[64] ^= 1;
        Assert.Throws<ProtocolException>(() => a.Agree(bad));
    }

    [Fact]
    public void AeadRejectsTamperingWrongCounterAndWrongDirection()
    {
        var key = CryptoUtil.RandomBytes(32);
        using var sender = new AeadCipher(key, ProtocolConstants.DirHostToPhone);
        var ct = sender.Seal(1, new byte[] { 9 }, new byte[] { 1, 2, 3 });
        using var good = new AeadCipher(key, ProtocolConstants.DirHostToPhone);
        Assert.Equal(new byte[] { 1, 2, 3 }, good.Open(1, new byte[] { 9 }, ct));
        using var wrongDir = new AeadCipher(key, ProtocolConstants.DirPhoneToHost);
        Assert.Throws<AuthenticationException>(() => wrongDir.Open(1, new byte[] { 9 }, ct));
        Assert.Throws<AuthenticationException>(() => good.Open(2, new byte[] { 9 }, ct));
        Assert.Throws<AuthenticationException>(() => good.Open(1, new byte[] { 8 }, ct));
        ct[0] ^= 1;
        Assert.Throws<AuthenticationException>(() => good.Open(1, new byte[] { 9 }, ct));
    }

    [Fact]
    public void RealtimeCodecDropsReplaysStalePacketsAndForeignSessions()
    {
        byte[] k1 = CryptoUtil.RandomBytes(32), k2 = CryptoUtil.RandomBytes(32);
        using var sender = new RealtimeCodec(5, k1, ProtocolConstants.DirHostToPhone, k2, ProtocolConstants.DirPhoneToHost);
        using var receiver = new RealtimeCodec(5, k2, ProtocolConstants.DirPhoneToHost, k1, ProtocolConstants.DirHostToPhone);
        var p1 = sender.Seal(new PointerMoveMessage(1, 1, 1));
        var p2 = sender.Seal(new PointerMoveMessage(2, 2, 1));
        Assert.Equal(2f, Assert.IsType<PointerMoveMessage>(receiver.Open(p2)).X);
        Assert.Null(receiver.Open(p1));
        Assert.Null(receiver.Open(p2));
        using var other = new RealtimeCodec(6, k2, ProtocolConstants.DirPhoneToHost, k1, ProtocolConstants.DirHostToPhone);
        Assert.Null(other.Open(sender.Seal(new PointerMoveMessage(3, 3, 1))));
    }

    [Fact]
    public void ClipboardTransferReassemblesAndRejectsTampering()
    {
        var data = new byte[ProtocolConstants.ClipChunkSize * 2 + 17];
        new Random(42).NextBytes(data);
        var msgs = ClipTransfer.Messages(5, ClipKind.Png, data).ToList();
        Assert.Equal(2 + 3, msgs.Count);

        var rx = new ClipReceiver();
        (ClipKind Kind, byte[] Data)? done = null;
        foreach (var m in msgs) done = rx.Accept(MessageCodec.Decode(MessageCodec.Encode(m))) ?? done;
        Assert.NotNull(done);
        Assert.Equal(ClipKind.Png, done!.Value.Kind);
        Assert.Equal(data, done.Value.Data);

        var tampered = new ClipReceiver();
        tampered.Accept(msgs[0]);
        tampered.Accept(new ClipChunkMessage(5, new byte[data.Length]));
        Assert.Null(tampered.Accept(msgs[^1]));
    }
}

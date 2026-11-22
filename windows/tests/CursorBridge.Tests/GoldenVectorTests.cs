using CursorBridge.Protocol;
using Xunit;

namespace CursorBridge.Tests;

public class GoldenVectorTests
{
    private static byte[] Seq(int start, int n) => Enumerable.Range(start, n).Select(i => (byte)i).ToArray();

    private static readonly byte[] DeviceId = Seq(0x00, 16);
    private static readonly byte[] HostId = Seq(0x10, 16);
    private static readonly byte[] PhoneNonce = Seq(0x20, 32);
    private static readonly byte[] HostNonce = Seq(0x40, 32);
    private const int SessionId = 0x01020304;

    private const string PhonePrivate = "a6f0ff9e3d0b8c5bfc6b1f7a9c4e2d1b0a8f7e6d5c4b3a291807f6e5d4c3b2a1";
    private const string HostPrivate = "1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f901";
    private const string PhonePublic = "049ecde947f2281b4113a1457b41e6badd558b8885883d364ce503628253a04bcdabab092093bacc3026498364e426c65dcc60b689cc3cfc774adbf8a22e1ebc6f";
    private const string HostPublic = "0415cb03a2d80ab12f1b5029ccef626b8686bb2410724f2267baf83745501fe1d919cfe4caf114eda30464e951446750b591e8d6da7681add70c40f5106a94211b";

    private static readonly Dictionary<string, string> Expected = new()
    {
        ["ecdh_shared"] = "8524b305831873349d1defd88adeaa048cc2a0313e487f8dc2a6d1232d9d4d14",
        ["transcript"] = "4ae3d254fe248d54ea17ae3bd0be12fca99cc9c670cf038d1c1e0a405afbdc4b",
        ["commitment"] = "9a9dc1d98c9d12c33adebae7c691f0abde0528ff020b8de760e6d3fa84663ea6",
        ["sas"] = "503080",
        ["psk"] = "cf7a155bb7e7a025bc848d2482aed762feea88d529d4c28d8dd7559afd520359",
        ["phone_confirm_mac"] = "80c0b170c93151ca16c222852a1421a47360889f2f69c1cfe85095ca85d2772c",
        ["host_confirm_mac"] = "064994b81b0fe3d6f51bc59fa4a8392b22907ac08140c3ef97f83f89934b6abd",
        ["key_control_h2p"] = "81efedff296474f58167618dbfc6925e2ec1c70c8c54ae9d07b517fb7f0f3fbc",
        ["key_control_p2h"] = "c31e5b5b74a04cf43242aea4fa9759ec178248eef60028bc011ea93615920712",
        ["key_realtime_h2p"] = "6ea09d93d307ac5e16cfa15f2f55dc0a5330fa8b8598385cb35a7cc80fac1fcc",
        ["key_realtime_p2h"] = "c0193169110263248237e4779d40c6ebb41e6897c5bde7bed53b9b0ed366acb2",
        ["msg_hello"] = "01000101000102030405060708090a0b0c0d0e0f00000000000000000000000000000000000b506978656c203920e29c93202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f",
        ["msg_device_info"] = "1100000438000009600101a40005506978656c",
        ["msg_pointer_move"] = "3042f7000043e4200001",
        ["control_frame_ping"] = "5a454264b57dc9c8c1f7bbc2ffa4e150685a7e349a35f1885ef6fe2561",
        ["realtime_pointer_seq1"] = "010203040000000000000001a21880b69fca4637b6864955e71d4caaf4dfab1abf33c40fd12d",
        ["discovery_announce"] = "43425247000102cafebabe101112131415161718191a1b1c1d1e1fbe0bbe0c000e4445534b544f502dc386c398c385",
        ["discovery_probe"] = "434252470001010badf00d",
    };

    private static Dictionary<string, string> Compute()
    {
        var o = new Dictionary<string, string>();
        var phonePub = Hex.Decode(PhonePublic);
        var hostPub = Hex.Decode(HostPublic);
        using var phone = P256KeyPair.FromRaw(Hex.Decode(PhonePrivate), phonePub);
        using var host = P256KeyPair.FromRaw(Hex.Decode(HostPrivate), hostPub);
        var shared = phone.Agree(hostPub);
        Assert.Equal(Hex.Encode(shared), Hex.Encode(host.Agree(phonePub)));
        o["ecdh_shared"] = Hex.Encode(shared);

        var transcript = PairingMath.Transcript(DeviceId, HostId, PhoneNonce, HostNonce, phonePub, hostPub);
        o["transcript"] = Hex.Encode(transcript);
        o["commitment"] = Hex.Encode(PairingMath.Commitment(hostPub));
        o["sas"] = PairingMath.Sas(transcript);
        var psk = PairingMath.Psk(shared, transcript);
        o["psk"] = Hex.Encode(psk);
        o["phone_confirm_mac"] = Hex.Encode(PairingMath.PhoneConfirmMac(psk, transcript));
        o["host_confirm_mac"] = Hex.Encode(PairingMath.HostConfirmMac(psk, transcript));

        var keys = SessionKeys.Derive(psk, PhoneNonce, HostNonce, DeviceId, HostId);
        o["key_control_h2p"] = Hex.Encode(keys.ControlHostToPhone);
        o["key_control_p2h"] = Hex.Encode(keys.ControlPhoneToHost);
        o["key_realtime_h2p"] = Hex.Encode(keys.RealtimeHostToPhone);
        o["key_realtime_p2h"] = Hex.Encode(keys.RealtimePhoneToHost);

        o["msg_hello"] = Hex.Encode(MessageCodec.Encode(
            new HelloMessage(ProtocolConstants.Version, HelloMode.Pair, DeviceId, new byte[16], "Pixel 9 \u2713", PhoneNonce)));
        o["msg_device_info"] = Hex.Encode(MessageCodec.Encode(new DeviceInfoMessage(1080, 2400, Rotation.Rotation90, 420, "Pixel")));
        o["msg_pointer_move"] = Hex.Encode(MessageCodec.Encode(new PointerMoveMessage(123.5f, 456.25f, PointerMoveMessage.FlagVisible)));

        var aad = new WireWriter().U32(SessionId).ToArray();
        using (var cipher = new AeadCipher(keys.ControlHostToPhone, ProtocolConstants.DirHostToPhone))
            o["control_frame_ping"] = Hex.Encode(cipher.Seal(7, aad, MessageCodec.Encode(new PingMessage(42, 123456789L))));

        using (var rt = new RealtimeCodec(SessionId, keys.RealtimeHostToPhone, ProtocolConstants.DirHostToPhone,
                   keys.RealtimePhoneToHost, ProtocolConstants.DirPhoneToHost))
            o["realtime_pointer_seq1"] = Hex.Encode(rt.Seal(new PointerMoveMessage(123.5f, 456.25f, PointerMoveMessage.FlagVisible)));

        o["discovery_announce"] = Hex.Encode(DiscoveryCodec.EncodeAnnouncement(
            new HostAnnouncement(unchecked((int)0xCAFEBABE), HostId, 48651, 48652, "DESKTOP-\u00c6\u00d8\u00c5")));
        o["discovery_probe"] = Hex.Encode(DiscoveryCodec.EncodeProbe(new DiscoveryProbe(0x0BADF00D)));
        return o;
    }

    public static IEnumerable<object[]> VectorNames() => Expected.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(VectorNames))]
    public void MatchesKotlinImplementation(string name)
    {
        var actual = Compute();
        Assert.True(actual.ContainsKey(name), $"vector {name} not computed");
        Assert.Equal(Expected[name], actual[name]);
    }

    [Fact]
    public void ComputesExactlyTheSharedVectorSet() =>
        Assert.Equal(Expected.Keys.OrderBy(k => k), Compute().Keys.OrderBy(k => k));

    [Fact]
    public void RealtimeVectorDecodesOnThePhoneSide()
    {
        var keys = SessionKeys.Derive(Hex.Decode(Expected["psk"]), PhoneNonce, HostNonce, DeviceId, HostId);
        using var phoneSide = new RealtimeCodec(SessionId, keys.RealtimePhoneToHost, ProtocolConstants.DirPhoneToHost,
            keys.RealtimeHostToPhone, ProtocolConstants.DirHostToPhone);
        var msg = Assert.IsType<PointerMoveMessage>(phoneSide.Open(Hex.Decode(Expected["realtime_pointer_seq1"])));
        Assert.Equal(123.5f, msg.X);
        Assert.Equal(456.25f, msg.Y);
    }
}

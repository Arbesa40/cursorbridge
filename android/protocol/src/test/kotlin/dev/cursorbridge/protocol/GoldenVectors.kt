package dev.cursorbridge.protocol

// Deterministic vectors checked by both implementations
object GoldenVectors {
    private fun seq(start: Int, n: Int) = ByteArray(n) { (start + it).toByte() }

    val deviceId = seq(0x00, 16)
    val hostId = seq(0x10, 16)
    val phoneNonce = seq(0x20, 32)
    val hostNonce = seq(0x40, 32)
    const val SESSION_ID = 0x01020304

    const val PHONE_PRIVATE = "a6f0ff9e3d0b8c5bfc6b1f7a9c4e2d1b0a8f7e6d5c4b3a291807f6e5d4c3b2a1"
    const val HOST_PRIVATE = "1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f901"

    fun compute(phonePublicHex: String, hostPublicHex: String): LinkedHashMap<String, String> {
        val out = LinkedHashMap<String, String>()
        val phonePub = Hex.decode(phonePublicHex)
        val hostPub = Hex.decode(hostPublicHex)
        val phone = P256KeyPair.fromRaw(Hex.decode(PHONE_PRIVATE), phonePub)
        val host = P256KeyPair.fromRaw(Hex.decode(HOST_PRIVATE), hostPub)
        val shared = phone.agree(hostPub)
        check(shared.contentEquals(host.agree(phonePub))) { "ECDH asymmetric" }
        out["ecdh_shared"] = shared.toHex()

        val transcript = PairingMath.transcript(deviceId, hostId, phoneNonce, hostNonce, phonePub, hostPub)
        out["transcript"] = transcript.toHex()
        out["commitment"] = PairingMath.commitment(hostPub).toHex()
        out["sas"] = PairingMath.sas(transcript)
        val psk = PairingMath.psk(shared, transcript)
        out["psk"] = psk.toHex()
        out["phone_confirm_mac"] = PairingMath.phoneConfirmMac(psk, transcript).toHex()
        out["host_confirm_mac"] = PairingMath.hostConfirmMac(psk, transcript).toHex()

        val keys = SessionKeys.derive(psk, phoneNonce, hostNonce, deviceId, hostId)
        out["key_control_h2p"] = keys.controlHostToPhone.toHex()
        out["key_control_p2h"] = keys.controlPhoneToHost.toHex()
        out["key_realtime_h2p"] = keys.realtimeHostToPhone.toHex()
        out["key_realtime_p2h"] = keys.realtimePhoneToHost.toHex()

        out["msg_hello"] = MessageCodec.encode(
            Hello(Protocol.VERSION, HelloMode.PAIR, deviceId, ByteArray(16), "Pixel 9 ✓", phoneNonce),
        ).toHex()
        out["msg_device_info"] = MessageCodec.encode(DeviceInfo(1080, 2400, Rotation.ROTATION_90, 420, "Pixel")).toHex()
        out["msg_pointer_move"] = MessageCodec.encode(PointerMove(123.5f, 456.25f, PointerMove.FLAG_VISIBLE)).toHex()

        val aad = WireWriter().u32(SESSION_ID).toByteArray()
        out["control_frame_ping"] = AeadCipher(keys.controlHostToPhone, Protocol.DIR_HOST_TO_PHONE)
            .seal(7, aad, MessageCodec.encode(Ping(42, 123456789L))).toHex()

        val rt = RealtimeCodec(
            SESSION_ID, keys.realtimeHostToPhone, Protocol.DIR_HOST_TO_PHONE,
            keys.realtimePhoneToHost, Protocol.DIR_PHONE_TO_HOST,
        )
        out["realtime_pointer_seq1"] = rt.seal(PointerMove(123.5f, 456.25f, PointerMove.FLAG_VISIBLE)).toHex()

        out["discovery_announce"] = DiscoveryCodec.encodeAnnouncement(
            HostAnnouncement(0xCAFEBABE.toInt(), hostId, 48651, 48652, "DESKTOP-ÆØÅ"),
        ).toHex()
        out["discovery_probe"] = DiscoveryCodec.encodeProbe(DiscoveryProbe(0x0BADF00D)).toHex()
        return out
    }
}

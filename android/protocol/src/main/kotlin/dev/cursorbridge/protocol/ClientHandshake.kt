package dev.cursorbridge.protocol

class PairedHost(val hostId: ByteArray, val hostName: String, val psk: ByteArray) {
    val hostIdHex: String get() = Hex.encode(hostId)
}

interface PairedHostStore {
    fun load(hostId: ByteArray): PairedHost?
    fun save(host: PairedHost)
    fun remove(hostId: ByteArray)
    fun all(): List<PairedHost>
}

fun interface SasConfirmation {
    fun confirm(hostName: String, sas: String): Boolean
}

class ClientIdentity(val deviceId: ByteArray, val deviceName: String) {
    init {
        require(deviceId.size == Protocol.ID_LENGTH)
    }
}

class SessionInfo(
    val sessionId: Int,
    val hostId: ByteArray,
    val hostName: String,
    val keys: SessionKeys,
    val newlyPaired: Boolean,
)

class HandshakeFailedException(
    val code: ErrorCode,
    message: String,
    val hostId: ByteArray? = null,
) : ProtocolException("${code.name}: $message")

// Phone side of the pairing and resume handshake
class ClientHandshake(
    private val identity: ClientIdentity,
    private val store: PairedHostStore,
    private val sasConfirmation: SasConfirmation,
) {
    fun run(channel: ControlChannel, mode: HelloMode, expectedHostId: ByteArray? = null): SessionInfo {
        val phoneNonce = Crypto.randomBytes(Protocol.NONCE_LENGTH)
        channel.send(
            Hello(
                version = Protocol.VERSION,
                mode = mode,
                deviceId = identity.deviceId,
                knownHostId = expectedHostId ?: ByteArray(Protocol.ID_LENGTH),
                deviceName = identity.deviceName,
                nonce = phoneNonce,
            ),
        )
        return when (val reply = channel.receive()) {
            is ResumeAccepted -> resume(channel, mode, expectedHostId, phoneNonce, reply)
            is PairCommit -> pair(channel, mode, phoneNonce, reply)
            is HandshakeError -> throw HandshakeFailedException(reply.code, reply.text)
            else -> fail(channel, ErrorCode.BAD_MESSAGE, "unexpected message 0x%02x".format(reply.type))
        }
    }

    private fun resume(
        channel: ControlChannel, mode: HelloMode, expectedHostId: ByteArray?,
        phoneNonce: ByteArray, reply: ResumeAccepted,
    ): SessionInfo {
        if (mode != HelloMode.RESUME) fail(channel, ErrorCode.BAD_MESSAGE, "host offered resume during pairing")
        if (expectedHostId != null && !expectedHostId.contentEquals(reply.hostId)) {
            fail(channel, ErrorCode.UNKNOWN_DEVICE, "connected to a different host than expected")
        }
        val paired = store.load(reply.hostId)
            ?: fail(channel, ErrorCode.UNKNOWN_DEVICE, "no pairing stored for host ${Hex.encode(reply.hostId)}")
        val keys = SessionKeys.derive(paired.psk, phoneNonce, reply.nonce, identity.deviceId, reply.hostId)
        establish(channel, keys, reply.sessionId, reply.hostId)
        return SessionInfo(reply.sessionId, reply.hostId, reply.hostName, keys, newlyPaired = false)
    }

    private fun pair(channel: ControlChannel, mode: HelloMode, phoneNonce: ByteArray, commit: PairCommit): SessionInfo {
        if (mode != HelloMode.PAIR) fail(channel, ErrorCode.BAD_MESSAGE, "host started pairing during resume")
        val keyPair = P256KeyPair.generate()
        channel.send(PairPublicKey(keyPair.encodedPublicKey))

        val reveal = when (val m = channel.receive()) {
            is PairReveal -> m
            is HandshakeError -> throw HandshakeFailedException(m.code, m.text)
            else -> fail(channel, ErrorCode.BAD_MESSAGE, "expected PAIR_REVEAL")
        }
        if (!Crypto.constantTimeEquals(PairingMath.commitment(reveal.publicKey), commit.commitment)) {
            fail(channel, ErrorCode.AUTH_FAILED, "host key does not match its commitment")
        }
        val shared = keyPair.agree(reveal.publicKey)
        val transcript = PairingMath.transcript(
            identity.deviceId, commit.hostId, phoneNonce, commit.nonce, keyPair.encodedPublicKey, reveal.publicKey,
        )
        val psk = PairingMath.psk(shared, transcript)
        val sas = PairingMath.sas(transcript)

        if (!sasConfirmation.confirm(commit.hostName, sas)) {
            channel.send(PairConfirm(false, ByteArray(Protocol.MAC_LENGTH)))
            throw HandshakeFailedException(ErrorCode.PAIRING_REJECTED, "pairing rejected on this device")
        }
        channel.send(PairConfirm(true, PairingMath.phoneConfirmMac(psk, transcript)))

        val result = when (val m = channel.receive()) {
            is PairResult -> m
            is HandshakeError -> throw HandshakeFailedException(m.code, m.text)
            else -> fail(channel, ErrorCode.BAD_MESSAGE, "expected PAIR_RESULT")
        }
        if (!result.accepted) throw HandshakeFailedException(ErrorCode.PAIRING_REJECTED, "pairing rejected on the PC")
        if (!Crypto.constantTimeEquals(result.mac, PairingMath.hostConfirmMac(psk, transcript))) {
            fail(channel, ErrorCode.AUTH_FAILED, "host confirmation MAC invalid")
        }
        store.save(PairedHost(commit.hostId, commit.hostName, psk))
        val keys = SessionKeys.derive(psk, phoneNonce, commit.nonce, identity.deviceId, commit.hostId)
        establish(channel, keys, result.sessionId, commit.hostId)
        return SessionInfo(result.sessionId, commit.hostId, commit.hostName, keys, newlyPaired = true)
    }

    private fun establish(channel: ControlChannel, keys: SessionKeys, sessionId: Int, hostId: ByteArray) {
        channel.enableEncryption(
            sendKey = keys.controlPhoneToHost, sendLabel = Protocol.DIR_PHONE_TO_HOST,
            recvKey = keys.controlHostToPhone, recvLabel = Protocol.DIR_HOST_TO_PHONE,
            sessionId = sessionId,
        )
        channel.send(SessionReady)
        val first = try {
            channel.receive()
        } catch (e: AuthenticationException) {
            throw HandshakeFailedException(ErrorCode.AUTH_FAILED, "host could not prove knowledge of the pairing key", hostId)
        }
        if (first !is SessionReady) throw HandshakeFailedException(ErrorCode.BAD_MESSAGE, "expected SESSION_READY", hostId)
    }

    private fun fail(channel: ControlChannel, code: ErrorCode, text: String): Nothing {
        try {
            if (!channel.isEncrypted) channel.send(HandshakeError(code, text))
        } catch (_: Exception) {
        }
        throw HandshakeFailedException(code, text)
    }
}

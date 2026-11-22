package dev.cursorbridge.protocol

// Message type identifiers
object MsgType {
    const val HELLO = 0x01
    const val RESUME_ACCEPTED = 0x02
    const val PAIR_COMMIT = 0x03
    const val PAIR_PUBLIC_KEY = 0x04
    const val PAIR_REVEAL = 0x05
    const val PAIR_CONFIRM = 0x06
    const val PAIR_RESULT = 0x07
    const val HANDSHAKE_ERROR = 0x0F

    const val SESSION_READY = 0x10
    const val DEVICE_INFO = 0x11
    const val PING = 0x12
    const val PONG = 0x13
    const val BYE = 0x14

    const val REALTIME_HELLO = 0x21
    const val REALTIME_HELLO_ACK = 0x22
    const val REALTIME_READY = 0x23
    const val REALTIME_LOST = 0x25

    const val POINTER_MOVE = 0x30
    const val POINTER_BUTTON = 0x31
    const val POINTER_SCROLL = 0x32

    const val KEY = 0x40
    const val TEXT = 0x41

    const val CLIP_OFFER = 0x50
    const val CLIP_CHUNK = 0x51
    const val CLIP_END = 0x52
}

enum class HelloMode(val code: Int) {
    PAIR(1), RESUME(2);

    companion object {
        fun fromCode(code: Int): HelloMode =
            entries.firstOrNull { it.code == code } ?: throw ProtocolException("unknown hello mode $code")
    }
}

enum class ErrorCode(val code: Int) {
    VERSION_MISMATCH(1),
    UNKNOWN_DEVICE(2),
    PAIRING_REJECTED(3),
    PAIRING_TIMEOUT(4),
    BAD_MESSAGE(5),
    BUSY(6),
    AUTH_FAILED(7),
    INTERNAL(8);

    companion object {
        fun fromCode(code: Int): ErrorCode = entries.firstOrNull { it.code == code } ?: INTERNAL
    }
}

enum class ByeReason(val code: Int) {
    NORMAL(0), SHUTDOWN(1), REPLACED(2), IDLE_TIMEOUT(3), PROTOCOL_ERROR(4);

    companion object {
        fun fromCode(code: Int): ByeReason = entries.firstOrNull { it.code == code } ?: NORMAL
    }
}

enum class Rotation(val code: Int) {
    ROTATION_0(0), ROTATION_90(1), ROTATION_180(2), ROTATION_270(3);

    val isPortraitNatural: Boolean get() = this == ROTATION_0 || this == ROTATION_180

    companion object {
        fun fromCode(code: Int): Rotation =
            entries.firstOrNull { it.code == code } ?: throw ProtocolException("bad rotation $code")
    }
}

sealed class Message(val type: Int)

class Hello(
    val version: Int,
    val mode: HelloMode,
    val deviceId: ByteArray,
    val knownHostId: ByteArray,
    val deviceName: String,
    val nonce: ByteArray,
) : Message(MsgType.HELLO)

class ResumeAccepted(
    val hostId: ByteArray,
    val hostName: String,
    val nonce: ByteArray,
    val sessionId: Int,
) : Message(MsgType.RESUME_ACCEPTED)

class PairCommit(
    val hostId: ByteArray,
    val hostName: String,
    val nonce: ByteArray,
    val commitment: ByteArray,
) : Message(MsgType.PAIR_COMMIT)

class PairPublicKey(val publicKey: ByteArray) : Message(MsgType.PAIR_PUBLIC_KEY)

class PairReveal(val publicKey: ByteArray) : Message(MsgType.PAIR_REVEAL)

class PairConfirm(val accepted: Boolean, val mac: ByteArray) : Message(MsgType.PAIR_CONFIRM)

class PairResult(val accepted: Boolean, val mac: ByteArray, val sessionId: Int) : Message(MsgType.PAIR_RESULT)

class HandshakeError(val code: ErrorCode, val text: String) : Message(MsgType.HANDSHAKE_ERROR)

object SessionReady : Message(MsgType.SESSION_READY)

class DeviceInfo(
    val widthPx: Int,
    val heightPx: Int,
    val rotation: Rotation,
    val densityDpi: Int,
    val model: String,
) : Message(MsgType.DEVICE_INFO) {
    fun sameGeometry(other: DeviceInfo?): Boolean =
        other != null && other.widthPx == widthPx && other.heightPx == heightPx &&
            other.rotation == rotation && other.densityDpi == densityDpi
}

class Ping(val id: Int, val timeMicros: Long) : Message(MsgType.PING)

class Pong(val id: Int, val echoedTimeMicros: Long) : Message(MsgType.PONG)

class Bye(val reason: ByeReason) : Message(MsgType.BYE)

class RealtimeHello(val counter: Int) : Message(MsgType.REALTIME_HELLO)

class RealtimeHelloAck(val counter: Int) : Message(MsgType.REALTIME_HELLO_ACK)

object RealtimeReady : Message(MsgType.REALTIME_READY)

object RealtimeLost : Message(MsgType.REALTIME_LOST)

class PointerMove(
    val x: Float,
    val y: Float,
    val flags: Int,
) : Message(MsgType.POINTER_MOVE) {
    val visible: Boolean get() = (flags and FLAG_VISIBLE) != 0

    companion object {
        const val FLAG_VISIBLE = 0x01
    }
}

enum class MouseButton(val code: Int) {
    LEFT(0), RIGHT(1), MIDDLE(2), BACK(3), FORWARD(4);

    companion object {
        fun fromCode(code: Int): MouseButton? = entries.firstOrNull { it.code == code }
    }
}

class PointerButton(val button: MouseButton, val down: Boolean, val x: Float, val y: Float) : Message(MsgType.POINTER_BUTTON)

class PointerScroll(val dx: Float, val dy: Float, val x: Float, val y: Float) : Message(MsgType.POINTER_SCROLL)

class KeyPress(val virtualKey: Int, val modifiers: Int) : Message(MsgType.KEY) {
    val shift: Boolean get() = (modifiers and MOD_SHIFT) != 0
    val ctrl: Boolean get() = (modifiers and MOD_CTRL) != 0
    val alt: Boolean get() = (modifiers and MOD_ALT) != 0
    val meta: Boolean get() = (modifiers and MOD_META) != 0

    companion object {
        const val MOD_SHIFT = 0x01
        const val MOD_CTRL = 0x02
        const val MOD_ALT = 0x04
        const val MOD_META = 0x08
    }
}

class TextInput(val text: String) : Message(MsgType.TEXT)

enum class ClipKind(val code: Int) {
    TEXT(1), PNG(2);

    companion object {
        fun fromCode(code: Int): ClipKind? = entries.firstOrNull { it.code == code }
    }
}

class ClipOffer(val id: Int, val kind: ClipKind, val totalBytes: Int) : Message(MsgType.CLIP_OFFER)

class ClipChunk(val id: Int, val data: ByteArray) : Message(MsgType.CLIP_CHUNK)

class ClipEnd(val id: Int, val sha256: ByteArray) : Message(MsgType.CLIP_END)

class UnknownMessage(type: Int, val payload: ByteArray) : Message(type)

// Encodes and decodes every protocol message
object MessageCodec {
    fun encode(m: Message): ByteArray {
        val w = WireWriter()
        w.u8(m.type)
        when (m) {
            is Hello -> w.u16(m.version).u8(m.mode.code)
                .fixed(m.deviceId, Protocol.ID_LENGTH).fixed(m.knownHostId, Protocol.ID_LENGTH)
                .str(m.deviceName).fixed(m.nonce, Protocol.NONCE_LENGTH)
            is ResumeAccepted -> w.fixed(m.hostId, Protocol.ID_LENGTH).str(m.hostName)
                .fixed(m.nonce, Protocol.NONCE_LENGTH).u32(m.sessionId)
            is PairCommit -> w.fixed(m.hostId, Protocol.ID_LENGTH).str(m.hostName)
                .fixed(m.nonce, Protocol.NONCE_LENGTH).fixed(m.commitment, 32)
            is PairPublicKey -> w.fixed(m.publicKey, Protocol.PUBLIC_KEY_LENGTH)
            is PairReveal -> w.fixed(m.publicKey, Protocol.PUBLIC_KEY_LENGTH)
            is PairConfirm -> w.bool(m.accepted).fixed(m.mac, Protocol.MAC_LENGTH)
            is PairResult -> w.bool(m.accepted).fixed(m.mac, Protocol.MAC_LENGTH).u32(m.sessionId)
            is HandshakeError -> w.u16(m.code.code).str(m.text)
            SessionReady -> Unit
            is DeviceInfo -> w.u32(m.widthPx).u32(m.heightPx).u8(m.rotation.code).u16(m.densityDpi).str(m.model)
            is Ping -> w.u32(m.id).u64(m.timeMicros)
            is Pong -> w.u32(m.id).u64(m.echoedTimeMicros)
            is Bye -> w.u16(m.reason.code)
            is RealtimeHello -> w.u32(m.counter)
            is RealtimeHelloAck -> w.u32(m.counter)
            RealtimeReady -> Unit
            RealtimeLost -> Unit
            is PointerMove -> w.f32(m.x).f32(m.y).u8(m.flags)
            is PointerButton -> w.u8(m.button.code).bool(m.down).f32(m.x).f32(m.y)
            is PointerScroll -> w.f32(m.dx).f32(m.dy).f32(m.x).f32(m.y)
            is KeyPress -> w.u16(m.virtualKey).u8(m.modifiers)
            is TextInput -> w.str(m.text)
            is ClipOffer -> w.u32(m.id).u8(m.kind.code).u32(m.totalBytes)
            is ClipChunk -> w.u32(m.id).blob(m.data)
            is ClipEnd -> w.u32(m.id).fixed(m.sha256, 32)
            is UnknownMessage -> w.bytes(m.payload)
        }
        return w.toByteArray()
    }

    fun decode(buf: ByteArray, offset: Int = 0, length: Int = buf.size - offset): Message {
        val r = WireReader(buf, offset, length)
        return when (val type = r.u8()) {
            MsgType.HELLO -> Hello(
                version = r.u16(),
                mode = HelloMode.fromCode(r.u8()),
                deviceId = r.fixed(Protocol.ID_LENGTH),
                knownHostId = r.fixed(Protocol.ID_LENGTH),
                deviceName = r.str(),
                nonce = r.fixed(Protocol.NONCE_LENGTH),
            )
            MsgType.RESUME_ACCEPTED -> ResumeAccepted(
                r.fixed(Protocol.ID_LENGTH), r.str(), r.fixed(Protocol.NONCE_LENGTH), r.u32(),
            )
            MsgType.PAIR_COMMIT -> PairCommit(
                r.fixed(Protocol.ID_LENGTH), r.str(), r.fixed(Protocol.NONCE_LENGTH), r.fixed(32),
            )
            MsgType.PAIR_PUBLIC_KEY -> PairPublicKey(r.fixed(Protocol.PUBLIC_KEY_LENGTH))
            MsgType.PAIR_REVEAL -> PairReveal(r.fixed(Protocol.PUBLIC_KEY_LENGTH))
            MsgType.PAIR_CONFIRM -> PairConfirm(r.bool(), r.fixed(Protocol.MAC_LENGTH))
            MsgType.PAIR_RESULT -> PairResult(r.bool(), r.fixed(Protocol.MAC_LENGTH), r.u32())
            MsgType.HANDSHAKE_ERROR -> HandshakeError(ErrorCode.fromCode(r.u16()), r.str())
            MsgType.SESSION_READY -> SessionReady
            MsgType.DEVICE_INFO -> DeviceInfo(r.u32(), r.u32(), Rotation.fromCode(r.u8()), r.u16(), r.str())
            MsgType.PING -> Ping(r.u32(), r.u64())
            MsgType.PONG -> Pong(r.u32(), r.u64())
            MsgType.BYE -> Bye(ByeReason.fromCode(r.u16()))
            MsgType.REALTIME_HELLO -> RealtimeHello(r.u32())
            MsgType.REALTIME_HELLO_ACK -> RealtimeHelloAck(r.u32())
            MsgType.REALTIME_READY -> RealtimeReady
            MsgType.REALTIME_LOST -> RealtimeLost
            MsgType.POINTER_MOVE -> PointerMove(r.f32(), r.f32(), r.u8())
            MsgType.POINTER_BUTTON -> {
                val button = MouseButton.fromCode(r.u8())
                if (button == null) UnknownMessage(type, ByteArray(0))
                else PointerButton(button, r.bool(), r.f32(), r.f32())
            }
            MsgType.POINTER_SCROLL -> PointerScroll(r.f32(), r.f32(), r.f32(), r.f32())
            MsgType.KEY -> KeyPress(r.u16(), r.u8())
            MsgType.TEXT -> TextInput(r.str())
            MsgType.CLIP_OFFER -> {
                val id = r.u32()
                val kind = ClipKind.fromCode(r.u8())
                if (kind == null) UnknownMessage(type, ByteArray(0)) else ClipOffer(id, kind, r.u32())
            }
            MsgType.CLIP_CHUNK -> ClipChunk(r.u32(), r.blob())
            MsgType.CLIP_END -> ClipEnd(r.u32(), r.fixed(32))
            else -> UnknownMessage(type, r.rest())
        }
    }
}

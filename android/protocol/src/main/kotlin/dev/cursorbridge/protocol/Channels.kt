package dev.cursorbridge.protocol

import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.Socket
import java.util.concurrent.atomic.AtomicLong

// Length prefixed message framing with optional encryption
class ControlChannel(rawInput: InputStream, rawOutput: OutputStream, private val closer: Closeable) : Closeable {
    constructor(socket: Socket) : this(socket.getInputStream(), socket.getOutputStream(), socket)

    private val input = DataInputStream(BufferedInputStream(rawInput, 16 * 1024))
    private val output = BufferedOutputStream(rawOutput, 16 * 1024)
    private val writeLock = Any()

    private class SecureState(val send: AeadCipher, val recv: AeadCipher, val aad: ByteArray) {
        var sendCounter = 0L
        var recvCounter = 0L
    }

    @Volatile
    private var secure: SecureState? = null

    val isEncrypted: Boolean get() = secure != null

    fun enableEncryption(sendKey: ByteArray, sendLabel: Int, recvKey: ByteArray, recvLabel: Int, sessionId: Int) {
        synchronized(writeLock) {
            secure = SecureState(AeadCipher(sendKey, sendLabel), AeadCipher(recvKey, recvLabel), WireWriter(4).u32(sessionId).toByteArray())
        }
    }

    fun send(message: Message) {
        val plain = MessageCodec.encode(message)
        synchronized(writeLock) {
            val s = secure
            val body = if (s == null) plain else s.send.seal(s.sendCounter++, s.aad, plain)
            if (body.size > Protocol.MAX_CONTROL_FRAME) throw ProtocolException("frame too large: ${body.size}")
            output.write(WireWriter(4).u32(body.size).toByteArray())
            output.write(body)
            output.flush()
        }
    }

    fun receive(): Message {
        val len = input.readInt()
        if (len <= 0 || len > Protocol.MAX_CONTROL_FRAME) throw ProtocolException("invalid frame length $len")
        val body = ByteArray(len)
        input.readFully(body)
        val s = secure
        val plain = if (s == null) body else s.recv.open(s.recvCounter++, s.aad, body)
        return MessageCodec.decode(plain)
    }

    override fun close() {
        try {
            closer.close()
        } catch (_: Exception) {
        }
    }
}

// Encrypted replay protected datagrams for the realtime channel
class RealtimeCodec(
    val sessionId: Int,
    sendKey: ByteArray, sendLabel: Int,
    recvKey: ByteArray, recvLabel: Int,
) {
    private val sendCipher = AeadCipher(sendKey, sendLabel)
    private val recvCipher = AeadCipher(recvKey, recvLabel)
    private val sendSeq = AtomicLong(0)

    @Volatile
    private var highestReceived = 0L

    fun seal(message: Message): ByteArray {
        val seq = sendSeq.incrementAndGet()
        val header = WireWriter(HEADER).u32(sessionId).u64(seq).toByteArray()
        return header + sendCipher.seal(seq, header, MessageCodec.encode(message))
    }

    @Synchronized
    fun open(packet: ByteArray, offset: Int = 0, length: Int = packet.size - offset): Message? {
        if (length < HEADER + Protocol.AEAD_TAG_LENGTH + 1) return null
        val r = WireReader(packet, offset, length)
        if (r.u32() != sessionId) return null
        val seq = r.u64()
        if (seq <= highestReceived) return null
        val header = packet.copyOfRange(offset, offset + HEADER)
        val plain = try {
            recvCipher.open(seq, header, packet, offset + HEADER, length - HEADER)
        } catch (_: AuthenticationException) {
            return null
        }
        highestReceived = seq
        return try {
            MessageCodec.decode(plain)
        } catch (_: ProtocolException) {
            null
        }
    }

    companion object {
        const val HEADER = 12

        fun peekSessionId(packet: ByteArray, offset: Int, length: Int): Int? =
            if (length < HEADER) null else WireReader(packet, offset, 4).u32()
    }
}

package dev.cursorbridge.protocol

import java.io.IOException
import java.nio.charset.StandardCharsets

open class ProtocolException(message: String, cause: Throwable? = null) : IOException(message, cause)

class AuthenticationException(message: String, cause: Throwable? = null) : ProtocolException(message, cause)

// Big endian growable writer
class WireWriter(initialCapacity: Int = 64) {
    private var buf = ByteArray(initialCapacity)
    private var pos = 0

    val size: Int get() = pos

    private fun ensure(extra: Int) {
        if (pos + extra > buf.size) buf = buf.copyOf(maxOf(buf.size * 2, pos + extra))
    }

    fun u8(v: Int): WireWriter {
        ensure(1); buf[pos++] = v.toByte(); return this
    }

    fun u16(v: Int): WireWriter {
        ensure(2)
        buf[pos++] = (v ushr 8).toByte(); buf[pos++] = v.toByte()
        return this
    }

    fun u32(v: Int): WireWriter {
        ensure(4)
        buf[pos++] = (v ushr 24).toByte(); buf[pos++] = (v ushr 16).toByte()
        buf[pos++] = (v ushr 8).toByte(); buf[pos++] = v.toByte()
        return this
    }

    fun u64(v: Long): WireWriter {
        ensure(8)
        for (shift in 56 downTo 0 step 8) buf[pos++] = (v ushr shift).toByte()
        return this
    }

    fun f32(v: Float): WireWriter = u32(java.lang.Float.floatToRawIntBits(v))

    fun bool(v: Boolean): WireWriter = u8(if (v) 1 else 0)

    fun bytes(b: ByteArray): WireWriter {
        ensure(b.size); System.arraycopy(b, 0, buf, pos, b.size); pos += b.size
        return this
    }

    fun fixed(b: ByteArray, length: Int): WireWriter {
        require(b.size == length) { "expected $length bytes, got ${b.size}" }
        return bytes(b)
    }

    fun str(s: String): WireWriter {
        val encoded = truncateUtf8(s, Protocol.MAX_NAME_BYTES)
        u16(encoded.size)
        return bytes(encoded)
    }

    fun blob(b: ByteArray): WireWriter {
        u32(b.size)
        return bytes(b)
    }

    fun toByteArray(): ByteArray = buf.copyOf(pos)

    companion object {
        fun truncateUtf8(s: String, maxBytes: Int): ByteArray {
            val full = s.toByteArray(StandardCharsets.UTF_8)
            if (full.size <= maxBytes) return full
            val out = StringBuilder()
            var used = 0
            var i = 0
            while (i < s.length) {
                val cp = s.codePointAt(i)
                val len = when {
                    cp < 0x80 -> 1
                    cp < 0x800 -> 2
                    cp < 0x10000 -> 3
                    else -> 4
                }
                if (used + len > maxBytes) break
                out.appendCodePoint(cp)
                used += len
                i += Character.charCount(cp)
            }
            return out.toString().toByteArray(StandardCharsets.UTF_8)
        }
    }
}

// Big endian bounds checked reader
class WireReader(private val buf: ByteArray, offset: Int = 0, length: Int = buf.size - offset) {
    private var pos = offset
    private val end = offset + length

    init {
        if (offset < 0 || length < 0 || end > buf.size) throw ProtocolException("invalid buffer slice")
    }

    val remaining: Int get() = end - pos

    private fun need(n: Int) {
        if (remaining < n) throw ProtocolException("truncated message: need $n bytes, have $remaining")
    }

    fun u8(): Int {
        need(1); return buf[pos++].toInt() and 0xFF
    }

    fun u16(): Int {
        need(2)
        val v = ((buf[pos].toInt() and 0xFF) shl 8) or (buf[pos + 1].toInt() and 0xFF)
        pos += 2
        return v
    }

    fun u32(): Int {
        need(4)
        val v = ((buf[pos].toInt() and 0xFF) shl 24) or ((buf[pos + 1].toInt() and 0xFF) shl 16) or
            ((buf[pos + 2].toInt() and 0xFF) shl 8) or (buf[pos + 3].toInt() and 0xFF)
        pos += 4
        return v
    }

    fun u64(): Long {
        need(8)
        var v = 0L
        repeat(8) { v = (v shl 8) or (buf[pos++].toLong() and 0xFF) }
        return v
    }

    fun f32(): Float = java.lang.Float.intBitsToFloat(u32())

    fun bool(): Boolean = u8() != 0

    fun fixed(n: Int): ByteArray {
        need(n)
        val out = buf.copyOfRange(pos, pos + n)
        pos += n
        return out
    }

    fun str(): String {
        val len = u16()
        if (len > Protocol.MAX_NAME_BYTES) throw ProtocolException("string too long: $len")
        return String(fixed(len), StandardCharsets.UTF_8)
    }

    fun blob(): ByteArray {
        val len = u32()
        if (len < 0 || len > Protocol.MAX_CONTROL_FRAME) throw ProtocolException("blob too long: $len")
        return fixed(len)
    }

    fun rest(): ByteArray = fixed(remaining)
}

internal fun ByteArray.toHex(): String {
    val sb = StringBuilder(size * 2)
    for (b in this) {
        val v = b.toInt() and 0xFF
        sb.append("0123456789abcdef"[v ushr 4]).append("0123456789abcdef"[v and 0xF])
    }
    return sb.toString()
}

object Hex {
    fun encode(bytes: ByteArray): String = bytes.toHex()

    fun decode(hex: String): ByteArray {
        val clean = hex.filterNot { it.isWhitespace() }
        require(clean.length % 2 == 0) { "odd-length hex" }
        return ByteArray(clean.length / 2) { i ->
            val hi = Character.digit(clean[2 * i], 16)
            val lo = Character.digit(clean[2 * i + 1], 16)
            require(hi >= 0 && lo >= 0) { "invalid hex digit" }
            ((hi shl 4) or lo).toByte()
        }
    }
}

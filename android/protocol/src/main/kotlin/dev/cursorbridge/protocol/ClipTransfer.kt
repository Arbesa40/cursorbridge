package dev.cursorbridge.protocol

import java.io.ByteArrayOutputStream
import java.security.MessageDigest

// Splits a clipboard payload into offer chunk and end messages
object ClipTransfer {
    fun messages(id: Int, kind: ClipKind, data: ByteArray): List<Message> {
        require(data.size <= Protocol.MAX_CLIP_BYTES) { "clipboard payload too large: ${data.size}" }
        val out = ArrayList<Message>(2 + data.size / Protocol.CLIP_CHUNK_SIZE + 1)
        out += ClipOffer(id, kind, data.size)
        var offset = 0
        while (offset < data.size) {
            val end = minOf(data.size, offset + Protocol.CLIP_CHUNK_SIZE)
            out += ClipChunk(id, data.copyOfRange(offset, end))
            offset = end
        }
        out += ClipEnd(id, sha256(data))
        return out
    }

    fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)
}

// Reassembles one incoming clipboard transfer at a time
class ClipReceiver {
    private var id = 0
    private var kind: ClipKind? = null
    private var expected = 0
    private var buffer: ByteArrayOutputStream? = null

    class Completed(val kind: ClipKind, val data: ByteArray)

    fun accept(m: Message): Completed? {
        when (m) {
            is ClipOffer -> {
                if (m.totalBytes < 0 || m.totalBytes > Protocol.MAX_CLIP_BYTES) {
                    reset()
                    return null
                }
                id = m.id
                kind = m.kind
                expected = m.totalBytes
                buffer = ByteArrayOutputStream(m.totalBytes)
            }
            is ClipChunk -> {
                val b = buffer ?: return null
                if (m.id != id || b.size() + m.data.size > expected) {
                    reset()
                    return null
                }
                b.write(m.data)
            }
            is ClipEnd -> {
                val b = buffer ?: return null
                val k = kind
                val ok = m.id == id && k != null && b.size() == expected &&
                    MessageDigest.isEqual(ClipTransfer.sha256(b.toByteArray()), m.sha256)
                val data = b.toByteArray()
                reset()
                return if (ok && k != null) Completed(k, data) else null
            }
            else -> Unit
        }
        return null
    }

    private fun reset() {
        buffer = null
        kind = null
        expected = 0
    }
}

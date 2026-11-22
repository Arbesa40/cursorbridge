package dev.cursorbridge.protocol

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException

class DiscoveryProbe(val probeId: Int)

class HostAnnouncement(
    val probeId: Int,
    val hostId: ByteArray,
    val controlPort: Int,
    val realtimePort: Int,
    val hostName: String,
)

class DiscoveredHost(val address: InetAddress, val announcement: HostAnnouncement) {
    val hostIdHex: String get() = Hex.encode(announcement.hostId)
}

// Plaintext discovery datagrams
object DiscoveryCodec {
    const val TYPE_PROBE = 0x01
    const val TYPE_ANNOUNCE = 0x02

    fun encodeProbe(p: DiscoveryProbe): ByteArray =
        WireWriter(11).bytes(Protocol.DISCOVERY_MAGIC).u16(Protocol.VERSION).u8(TYPE_PROBE).u32(p.probeId).toByteArray()

    fun encodeAnnouncement(a: HostAnnouncement): ByteArray =
        WireWriter(64).bytes(Protocol.DISCOVERY_MAGIC).u16(Protocol.VERSION).u8(TYPE_ANNOUNCE).u32(a.probeId)
            .fixed(a.hostId, Protocol.ID_LENGTH).u16(a.controlPort).u16(a.realtimePort).str(a.hostName).toByteArray()

    private fun header(buf: ByteArray, len: Int, expectedType: Int): WireReader? {
        return try {
            val r = WireReader(buf, 0, len)
            if (!r.fixed(4).contentEquals(Protocol.DISCOVERY_MAGIC)) return null
            if (r.u16() != Protocol.VERSION) return null
            if (r.u8() != expectedType) return null
            r
        } catch (_: ProtocolException) {
            null
        }
    }

    fun decodeProbe(buf: ByteArray, len: Int): DiscoveryProbe? = try {
        header(buf, len, TYPE_PROBE)?.let { DiscoveryProbe(it.u32()) }
    } catch (_: ProtocolException) {
        null
    }

    fun decodeAnnouncement(buf: ByteArray, len: Int): HostAnnouncement? = try {
        header(buf, len, TYPE_ANNOUNCE)?.let {
            HostAnnouncement(it.u32(), it.fixed(Protocol.ID_LENGTH), it.u16(), it.u16(), it.str())
        }
    } catch (_: ProtocolException) {
        null
    }
}

// Broadcasts probes and collects host announcements
class DiscoveryClient(private val port: Int = Protocol.DISCOVERY_PORT) {
    fun discover(targets: Collection<InetAddress>, timeoutMs: Long = 1500, rounds: Int = 3): List<DiscoveredHost> {
        val found = LinkedHashMap<String, DiscoveredHost>()
        val probeId = Crypto.randomBytes(4).let { WireReader(it).u32() }
        val probe = DiscoveryCodec.encodeProbe(DiscoveryProbe(probeId))
        DatagramSocket(null as InetSocketAddress?).use { socket ->
            socket.reuseAddress = true
            socket.broadcast = true
            socket.bind(InetSocketAddress(0))
            val deadline = System.currentTimeMillis() + timeoutMs
            val roundInterval = timeoutMs / (rounds + 1)
            var nextRound = 0L
            var sentRounds = 0
            val buf = ByteArray(Protocol.MAX_DATAGRAM)
            while (true) {
                val now = System.currentTimeMillis()
                if (now >= deadline) break
                if (sentRounds < rounds && now >= nextRound) {
                    for (t in targets) {
                        try {
                            socket.send(DatagramPacket(probe, probe.size, t, port))
                        } catch (_: Exception) {
                        }
                    }
                    sentRounds++
                    nextRound = now + roundInterval
                }
                val wait = (minOf(deadline, if (sentRounds < rounds) nextRound else deadline) - now).coerceAtLeast(1)
                socket.soTimeout = wait.toInt()
                val packet = DatagramPacket(buf, buf.size)
                try {
                    socket.receive(packet)
                } catch (_: SocketTimeoutException) {
                    continue
                }
                val a = DiscoveryCodec.decodeAnnouncement(packet.data, packet.length) ?: continue
                if (a.probeId != probeId) continue
                val key = Hex.encode(a.hostId)
                if (!found.containsKey(key)) found[key] = DiscoveredHost(packet.address, a)
            }
        }
        return found.values.toList()
    }
}

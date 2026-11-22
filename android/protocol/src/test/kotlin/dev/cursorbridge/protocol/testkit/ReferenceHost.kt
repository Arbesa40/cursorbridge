package dev.cursorbridge.protocol.testkit

import dev.cursorbridge.protocol.AuthenticationException
import dev.cursorbridge.protocol.Bye
import dev.cursorbridge.protocol.ByeReason
import dev.cursorbridge.protocol.ControlChannel
import dev.cursorbridge.protocol.Crypto
import dev.cursorbridge.protocol.DeviceInfo
import dev.cursorbridge.protocol.DiscoveryCodec
import dev.cursorbridge.protocol.ErrorCode
import dev.cursorbridge.protocol.HandshakeError
import dev.cursorbridge.protocol.Hello
import dev.cursorbridge.protocol.HelloMode
import dev.cursorbridge.protocol.Hex
import dev.cursorbridge.protocol.HostAnnouncement
import dev.cursorbridge.protocol.P256KeyPair
import dev.cursorbridge.protocol.PairCommit
import dev.cursorbridge.protocol.PairConfirm
import dev.cursorbridge.protocol.PairPublicKey
import dev.cursorbridge.protocol.PairResult
import dev.cursorbridge.protocol.PairReveal
import dev.cursorbridge.protocol.PairingMath
import dev.cursorbridge.protocol.Ping
import dev.cursorbridge.protocol.PointerMove
import dev.cursorbridge.protocol.Pong
import dev.cursorbridge.protocol.Protocol
import dev.cursorbridge.protocol.RealtimeCodec
import dev.cursorbridge.protocol.RealtimeHello
import dev.cursorbridge.protocol.RealtimeHelloAck
import dev.cursorbridge.protocol.RealtimeLost
import dev.cursorbridge.protocol.RealtimeReady
import dev.cursorbridge.protocol.ResumeAccepted
import dev.cursorbridge.protocol.SessionKeys
import dev.cursorbridge.protocol.SessionReady
import dev.cursorbridge.protocol.WireReader
import java.io.Closeable
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.SocketAddress
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

// Minimal host used to test the phone stack on loopback
class ReferenceHost(
    val hostName: String = "Reference Host",
    private val enableRealtime: Boolean = true,
    @Volatile var sasDecision: (deviceName: String, sas: String) -> Boolean = { _, _ -> true },
) : Closeable {
    val hostId: ByteArray = Crypto.randomBytes(Protocol.ID_LENGTH)
    private val loopback = InetAddress.getLoopbackAddress()
    private val server = ServerSocket(0, 16, loopback)
    private val udp: DatagramSocket? = if (enableRealtime) DatagramSocket(0, loopback) else null
    private val discovery = DatagramSocket(0, loopback)
    private val timer = Executors.newSingleThreadScheduledExecutor()
    @Volatile private var closed = false

    val controlPort: Int get() = server.localPort
    val discoveryPort: Int get() = discovery.localPort
    val realtimePort: Int = udp?.localPort ?: DatagramSocket(0, loopback).use { it.localPort }

    val pairings = ConcurrentHashMap<String, ByteArray>()
    @Volatile var lastSas: String? = null
    @Volatile var lastError: ErrorCode? = null
    @Volatile var session: Session? = null
    val sessionLatch = CountDownLatch(1)

    class Session(
        val channel: ControlChannel,
        val sessionId: Int,
        val deviceId: ByteArray,
        val keys: SessionKeys,
        val realtime: RealtimeCodec,
    ) {
        @Volatile var udpPeer: SocketAddress? = null
        @Volatile var udpReady = false
        @Volatile var deviceInfo: DeviceInfo? = null
        val pingsAnswered = AtomicInteger()
    }

    init {
        Thread(::acceptLoop, "ref-host-accept").apply { isDaemon = true }.start()
        Thread(::discoveryLoop, "ref-host-discovery").apply { isDaemon = true }.start()
        if (udp != null) Thread(::udpLoop, "ref-host-udp").apply { isDaemon = true }.start()
        timer.scheduleWithFixedDelay({
            val s = session ?: return@scheduleWithFixedDelay
            try {
                s.channel.send(Ping(1, System.nanoTime() / 1000))
            } catch (_: IOException) {
            }
        }, 200, 500, TimeUnit.MILLISECONDS)
    }

    fun sendPointer(x: Float, y: Float) {
        val s = session ?: return
        val msg = PointerMove(x, y, PointerMove.FLAG_VISIBLE)
        val peer = s.udpPeer
        if (s.udpReady && peer != null && udp != null) {
            val pkt = s.realtime.seal(msg)
            udp.send(DatagramPacket(pkt, pkt.size, peer))
        } else {
            s.channel.send(msg)
        }
    }

    private fun acceptLoop() {
        while (!closed) {
            val sock = try {
                server.accept()
            } catch (_: IOException) {
                return
            }
            Thread({
                sock.tcpNoDelay = true
                val ch = ControlChannel(sock)
                try {
                    val s = handshake(ch) ?: run { ch.close(); return@Thread }
                    session = s
                    sessionLatch.countDown()
                    serve(s)
                } catch (_: IOException) {
                    ch.close()
                }
            }, "ref-host-conn").apply { isDaemon = true }.start()
        }
    }

    private fun handshake(ch: ControlChannel): Session? {
        val hello = ch.receive() as? Hello ?: return reject(ch, ErrorCode.BAD_MESSAGE)
        if (hello.version != Protocol.VERSION) return reject(ch, ErrorCode.VERSION_MISMATCH)
        val hostNonce = Crypto.randomBytes(Protocol.NONCE_LENGTH)
        val sessionId = WireReader(Crypto.randomBytes(4)).u32()
        val deviceHex = Hex.encode(hello.deviceId)
        val psk: ByteArray
        when (hello.mode) {
            HelloMode.RESUME -> {
                val known = hello.knownHostId
                if (known.any { it != 0.toByte() } && !known.contentEquals(hostId)) return reject(ch, ErrorCode.UNKNOWN_DEVICE)
                psk = pairings[deviceHex] ?: return reject(ch, ErrorCode.UNKNOWN_DEVICE)
                ch.send(ResumeAccepted(hostId, hostName, hostNonce, sessionId))
            }
            HelloMode.PAIR -> {
                val kp = P256KeyPair.generate()
                ch.send(PairCommit(hostId, hostName, hostNonce, PairingMath.commitment(kp.encodedPublicKey)))
                val phonePub = (ch.receive() as? PairPublicKey ?: return reject(ch, ErrorCode.BAD_MESSAGE)).publicKey
                ch.send(PairReveal(kp.encodedPublicKey))
                val transcript = PairingMath.transcript(hello.deviceId, hostId, hello.nonce, hostNonce, phonePub, kp.encodedPublicKey)
                val sas = PairingMath.sas(transcript)
                lastSas = sas
                val candidate = PairingMath.psk(kp.agree(phonePub), transcript)
                val hostAccepted = sasDecision(hello.deviceName, sas)
                val confirm = ch.receive() as? PairConfirm ?: return reject(ch, ErrorCode.BAD_MESSAGE)
                if (!confirm.accepted) {
                    lastError = ErrorCode.PAIRING_REJECTED
                    return null
                }
                if (!hostAccepted) return reject(ch, ErrorCode.PAIRING_REJECTED)
                if (!Crypto.constantTimeEquals(confirm.mac, PairingMath.phoneConfirmMac(candidate, transcript))) {
                    return reject(ch, ErrorCode.AUTH_FAILED)
                }
                pairings[deviceHex] = candidate
                psk = candidate
                ch.send(PairResult(true, PairingMath.hostConfirmMac(psk, transcript), sessionId))
            }
        }
        val keys = SessionKeys.derive(psk, hello.nonce, hostNonce, hello.deviceId, hostId)
        ch.enableEncryption(keys.controlHostToPhone, Protocol.DIR_HOST_TO_PHONE, keys.controlPhoneToHost, Protocol.DIR_PHONE_TO_HOST, sessionId)
        ch.send(SessionReady)
        val first = try {
            ch.receive()
        } catch (_: AuthenticationException) {
            lastError = ErrorCode.AUTH_FAILED
            return null
        }
        if (first !== SessionReady) return null
        val rt = RealtimeCodec(sessionId, keys.realtimeHostToPhone, Protocol.DIR_HOST_TO_PHONE, keys.realtimePhoneToHost, Protocol.DIR_PHONE_TO_HOST)
        return Session(ch, sessionId, hello.deviceId, keys, rt)
    }

    private fun reject(ch: ControlChannel, code: ErrorCode): Session? {
        lastError = code
        try {
            ch.send(HandshakeError(code, code.name))
        } catch (_: IOException) {
        }
        return null
    }

    private fun serve(s: Session) {
        try {
            while (!closed) {
                when (val m = s.channel.receive()) {
                    is Ping -> {
                        s.channel.send(Pong(m.id, m.timeMicros)); s.pingsAnswered.incrementAndGet()
                    }
                    is Pong -> Unit
                    is DeviceInfo -> s.deviceInfo = m
                    RealtimeReady -> s.udpReady = true
                    RealtimeLost -> s.udpReady = false
                    is Bye -> return
                    else -> Unit
                }
            }
        } catch (_: IOException) {
        } finally {
            if (session === s) session = null
            s.channel.close()
        }
    }

    private fun udpLoop() {
        val sock = udp ?: return
        val buf = ByteArray(Protocol.MAX_DATAGRAM)
        while (!closed) {
            val pkt = DatagramPacket(buf, buf.size)
            try {
                sock.receive(pkt)
            } catch (_: IOException) {
                return
            }
            val s = session ?: continue
            val m = s.realtime.open(pkt.data, pkt.offset, pkt.length) ?: continue
            if (m is RealtimeHello) {
                s.udpPeer = pkt.socketAddress
                val ack = s.realtime.seal(RealtimeHelloAck(m.counter))
                sock.send(DatagramPacket(ack, ack.size, pkt.socketAddress))
            }
        }
    }

    private fun discoveryLoop() {
        val buf = ByteArray(Protocol.MAX_DATAGRAM)
        while (!closed) {
            val pkt = DatagramPacket(buf, buf.size)
            try {
                discovery.receive(pkt)
            } catch (_: IOException) {
                return
            }
            val probe = DiscoveryCodec.decodeProbe(pkt.data, pkt.length) ?: continue
            val reply = DiscoveryCodec.encodeAnnouncement(HostAnnouncement(probe.probeId, hostId, controlPort, realtimePort, hostName))
            discovery.send(DatagramPacket(reply, reply.size, pkt.socketAddress))
        }
    }

    fun endSession() {
        session?.let {
            try {
                it.channel.send(Bye(ByeReason.SHUTDOWN))
            } catch (_: IOException) {
            }
            it.channel.close()
        }
    }

    override fun close() {
        closed = true
        timer.shutdownNow()
        session?.channel?.close()
        server.close()
        udp?.close()
        discovery.close()
    }

    val endpointAddress: InetSocketAddress get() = InetSocketAddress(loopback, controlPort)
}

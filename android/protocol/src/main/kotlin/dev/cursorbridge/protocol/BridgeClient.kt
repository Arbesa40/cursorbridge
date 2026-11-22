package dev.cursorbridge.protocol

import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.PortUnreachableException
import java.net.Socket
import java.net.SocketException
import java.net.SocketTimeoutException
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

class HostEndpoint(
    val address: InetAddress,
    val controlPort: Int = Protocol.CONTROL_PORT,
    val realtimePort: Int = Protocol.REALTIME_PORT,
) {
    override fun toString(): String = "${address.hostAddress}:$controlPort"
}

enum class ConnectionState { IDLE, CONNECTING, HANDSHAKING, CONNECTED, DISCONNECTED }

enum class PointerTransport { NONE, TCP, UDP }

class LinkStats(
    val rttMillis: Double,
    val lastRttMillis: Double,
    val pointerTransport: PointerTransport,
    val pointerRateHz: Double,
)

class SessionEnd(val reason: String, val error: Throwable?, val byeReason: ByeReason?)

// One phone side session with a host over the control and realtime channels
class BridgeClient(
    private val links: LinkFactory,
    private val identity: ClientIdentity,
    private val store: PairedHostStore,
    private val sasConfirmation: SasConfirmation,
    private val listener: Listener,
) : Closeable {
    constructor(
        endpoint: HostEndpoint,
        identity: ClientIdentity,
        store: PairedHostStore,
        sasConfirmation: SasConfirmation,
        listener: Listener,
    ) : this(TcpLinkFactory(endpoint), identity, store, sasConfirmation, listener)

    interface Listener {
        fun onStateChanged(state: ConnectionState)
        fun onSessionEstablished(info: SessionInfo)
        fun onPointer(x: Float, y: Float, flags: Int)
        fun onStats(stats: LinkStats)
        fun onButton(m: PointerButton) {}
        fun onScroll(m: PointerScroll) {}
        fun onKey(m: KeyPress) {}
        fun onText(m: TextInput) {}
        fun onClipboard(kind: ClipKind, data: ByteArray) {}
    }

    @Volatile private var closed = false
    @Volatile private var link: Link? = null
    @Volatile private var lastReceivedMillis = 0L
    @Volatile private var idleExpired = false
    @Volatile private var channel: ControlChannel? = null
    @Volatile private var udp: DatagramSocket? = null
    @Volatile private var realtime: RealtimeCodec? = null
    @Volatile private var udpReady = false
    @Volatile private var lastUdpAckMillis = 0L
    @Volatile private var latestDeviceInfo: DeviceInfo? = null
    @Volatile private var connected = false
    private var used = false

    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "cb-client-timer").apply { isDaemon = true }
    }
    private val rtt = RttEstimator()
    private val pingIds = AtomicInteger(0)
    private val rtHelloCounter = AtomicInteger(0)
    private val pointerCount = AtomicLong(0)
    private val clipReceiver = ClipReceiver()
    private val clipIds = AtomicInteger(0)
    private var lastStatsCount = 0L
    private var lastStatsNanos = System.nanoTime()

    private fun nowMicros(): Long = System.nanoTime() / 1000

    fun updateDeviceInfo(info: DeviceInfo) {
        latestDeviceInfo = info
        if (connected) trySend(info)
    }

    fun runSession(mode: HelloMode, expectedHostId: ByteArray? = null): SessionEnd {
        check(!closed) { "client closed" }
        check(!used) { "BridgeClient is single-use; create a new instance per connection attempt" }
        used = true
        listener.onStateChanged(ConnectionState.CONNECTING)
        try {
            val l = links.open()
            link = l
            if (closed) return SessionEnd("closed locally", null, ByeReason.NORMAL)
            l.setReadTimeout((Protocol.PAIRING_TIMEOUT_MS + 30_000).toInt())
            val ch = ControlChannel(l.input, l.output, l)
            channel = ch
            listener.onStateChanged(ConnectionState.HANDSHAKING)
            val info = ClientHandshake(identity, store, sasConfirmation).run(ch, mode, expectedHostId)
            l.setReadTimeout(Protocol.IDLE_TIMEOUT_MS)
            lastReceivedMillis = System.currentTimeMillis()
            connected = true
            listener.onSessionEstablished(info)
            listener.onStateChanged(ConnectionState.CONNECTED)
            latestDeviceInfo?.let { ch.send(it) }
            l.realtimeAddress?.let { startRealtime(info, it) }
            scheduler.scheduleWithFixedDelay(::tick, 0, Protocol.PING_INTERVAL_MS, TimeUnit.MILLISECONDS)
            return readLoop(ch)
        } catch (e: HandshakeFailedException) {
            throw e
        } catch (e: IOException) {
            if (closed) return SessionEnd("closed locally", null, ByeReason.NORMAL)
            throw e
        } finally {
            teardown()
        }
    }

    private fun readLoop(ch: ControlChannel): SessionEnd {
        while (!closed) {
            val m = try {
                ch.receive()
            } catch (e: SocketTimeoutException) {
                return SessionEnd("host stopped responding", e, ByeReason.IDLE_TIMEOUT)
            } catch (e: EOFException) {
                return SessionEnd("host closed the connection", e, null)
            } catch (e: AuthenticationException) {
                throw e
            } catch (e: IOException) {
                return when {
                    idleExpired -> SessionEnd("host stopped responding", e, ByeReason.IDLE_TIMEOUT)
                    closed -> SessionEnd("closed locally", null, ByeReason.NORMAL)
                    else -> SessionEnd("connection lost", e, null)
                }
            }
            lastReceivedMillis = System.currentTimeMillis()
            when (m) {
                is Ping -> ch.send(Pong(m.id, m.timeMicros))
                is Pong -> {
                    val sample = (nowMicros() - m.echoedTimeMicros) / 1000.0
                    if (sample >= 0) rtt.add(sample)
                }
                is PointerMove -> deliverPointer(m)
                is PointerButton -> listener.onButton(m)
                is PointerScroll -> listener.onScroll(m)
                is KeyPress -> listener.onKey(m)
                is TextInput -> listener.onText(m)
                is ClipOffer, is ClipChunk, is ClipEnd -> clipReceiver.accept(m)?.let { listener.onClipboard(it.kind, it.data) }
                is Bye -> return SessionEnd("host ended the session (${m.reason})", null, m.reason)
                else -> Unit
            }
        }
        return SessionEnd("closed locally", null, ByeReason.NORMAL)
    }

    private fun deliverPointer(m: PointerMove) {
        pointerCount.incrementAndGet()
        listener.onPointer(m.x, m.y, m.flags)
    }

    private fun startRealtime(info: SessionInfo, address: InetSocketAddress) {
        val codec = RealtimeCodec(
            info.sessionId,
            sendKey = info.keys.realtimePhoneToHost, sendLabel = Protocol.DIR_PHONE_TO_HOST,
            recvKey = info.keys.realtimeHostToPhone, recvLabel = Protocol.DIR_HOST_TO_PHONE,
        )
        val sock = try {
            DatagramSocket().apply {
                runCatching { trafficClass = 0x10 }
                connect(address)
            }
        } catch (_: SocketException) {
            return
        }
        realtime = codec
        udp = sock
        Thread({ udpLoop(sock, codec) }, "cb-client-udp").apply { isDaemon = true; priority = Thread.MAX_PRIORITY }.start()
    }

    private fun udpLoop(sock: DatagramSocket, codec: RealtimeCodec) {
        val buf = ByteArray(Protocol.MAX_DATAGRAM)
        val packet = DatagramPacket(buf, buf.size)
        while (!closed && !sock.isClosed) {
            try {
                packet.setData(buf, 0, buf.size)
                sock.receive(packet)
            } catch (_: PortUnreachableException) {
                Thread.sleep(50)
                continue
            } catch (_: IOException) {
                return
            }
            when (val m = codec.open(packet.data, packet.offset, packet.length)) {
                is RealtimeHelloAck -> {
                    lastUdpAckMillis = System.currentTimeMillis()
                    if (!udpReady) {
                        udpReady = true
                        trySend(RealtimeReady)
                    }
                }
                is PointerMove -> {
                    deliverPointer(m)
                }
                else -> Unit
            }
        }
    }

    private fun tick() {
        if (closed || !connected) return
        if (System.currentTimeMillis() - lastReceivedMillis > Protocol.IDLE_TIMEOUT_MS) {
            idleExpired = true
            runCatching { link?.close() }
            return
        }
        try {
            channel?.send(Ping(pingIds.incrementAndGet(), nowMicros()))
            val sock = udp
            val codec = realtime
            if (sock != null && codec != null) {
                try {
                    val pkt = codec.seal(RealtimeHello(rtHelloCounter.incrementAndGet()))
                    sock.send(DatagramPacket(pkt, pkt.size))
                } catch (_: IOException) {
                }
                val silentFor = System.currentTimeMillis() - lastUdpAckMillis
                if (udpReady && silentFor > Protocol.REALTIME_HELLO_INTERVAL_MS * Protocol.REALTIME_MAX_MISSED_ACKS) {
                    udpReady = false
                    channel?.send(RealtimeLost)
                }
            }
            publishStats()
        } catch (_: IOException) {
            close()
        }
    }

    private fun publishStats() {
        val now = System.nanoTime()
        val count = pointerCount.get()
        val seconds = (now - lastStatsNanos) / 1e9
        val rate = if (seconds > 0) (count - lastStatsCount) / seconds else 0.0
        lastStatsCount = count
        lastStatsNanos = now
        val transport = when {
            udpReady -> PointerTransport.UDP
            connected -> PointerTransport.TCP
            else -> PointerTransport.NONE
        }
        listener.onStats(LinkStats(rtt.smoothed, rtt.last, transport, rate))
    }

    fun sendClipboard(kind: ClipKind, data: ByteArray): Boolean {
        val ch = channel ?: return false
        if (!connected || data.size > Protocol.MAX_CLIP_BYTES) return false
        return try {
            for (m in ClipTransfer.messages(clipIds.incrementAndGet(), kind, data)) ch.send(m)
            true
        } catch (_: IOException) {
            close()
            false
        }
    }

    private fun trySend(m: Message) {
        try {
            channel?.send(m)
        } catch (_: IOException) {
            close()
        }
    }

    private fun teardown() {
        connected = false
        udpReady = false
        scheduler.shutdownNow()
        udp?.close()
        channel?.close()
        runCatching { link?.close() }
        listener.onStateChanged(ConnectionState.DISCONNECTED)
    }

    override fun close() {
        if (closed) return
        val wasConnected = connected
        closed = true
        if (wasConnected) {
            try {
                channel?.send(Bye(ByeReason.NORMAL))
            } catch (_: IOException) {
            }
        }
        udp?.close()
        runCatching { link?.close() }
    }
}

// Smoothed round trip time estimate
class RttEstimator {
    @Volatile var smoothed: Double = 0.0
        private set
    @Volatile var last: Double = 0.0
        private set

    @Synchronized
    fun add(sampleMillis: Double) {
        last = sampleMillis
        smoothed = if (smoothed == 0.0) sampleMillis else smoothed + (sampleMillis - smoothed) / 8.0
    }
}

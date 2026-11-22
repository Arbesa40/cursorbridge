package dev.cursorbridge.protocol

import dev.cursorbridge.protocol.testkit.ReferenceHost
import java.net.InetAddress
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import kotlin.system.exitProcess

// Dependency free test runner
object ProtocolTestSuite {
    private val failures = mutableListOf<String>()
    private var passed = 0

    private fun check(cond: Boolean, msg: () -> String) {
        if (!cond) throw AssertionError(msg())
    }

    private fun test(name: String, body: () -> Unit) {
        val start = System.nanoTime()
        try {
            body()
            passed++
            println("  PASS  $name (${(System.nanoTime() - start) / 1_000_000} ms)")
        } catch (t: Throwable) {
            failures += "$name: $t"
            println("  FAIL  $name -> $t")
            t.printStackTrace(System.out)
        }
    }

    private fun waitFor(timeoutMs: Long, what: String, cond: () -> Boolean) {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (!cond()) {
            if (System.currentTimeMillis() > deadline) throw AssertionError("timed out waiting for $what")
            Thread.sleep(10)
        }
    }

    class MemoryStore : PairedHostStore {
        val map = ConcurrentHashMap<String, PairedHost>()
        override fun load(hostId: ByteArray) = map[Hex.encode(hostId)]
        override fun save(host: PairedHost) { map[host.hostIdHex] = host }
        override fun remove(hostId: ByteArray) { map.remove(Hex.encode(hostId)) }
        override fun all() = map.values.toList()
    }

    class RecordingListener : BridgeClient.Listener {
        val states = CopyOnWriteArrayList<ConnectionState>()
        val pointers = CopyOnWriteArrayList<Pair<Float, Float>>()
        val stats = AtomicReference<LinkStats?>()
        val session = AtomicReference<SessionInfo?>()
        override fun onStateChanged(state: ConnectionState) { states += state }
        override fun onSessionEstablished(info: SessionInfo) { session.set(info) }
        override fun onPointer(x: Float, y: Float, flags: Int) { pointers += x to y }
        override fun onStats(stats: LinkStats) { this.stats.set(stats) }
    }

    private class RunningClient(val client: BridgeClient, val listener: RecordingListener, val thread: Thread) {
        val outcome = AtomicReference<Any?>()
    }

    private fun startClient(
        host: ReferenceHost, store: PairedHostStore, mode: HelloMode,
        identity: ClientIdentity = ClientIdentity(ByteArray(16) { 7 }, "Test Phone"),
        sas: SasConfirmation = SasConfirmation { _, _ -> true },
    ): RunningClient {
        val listener = RecordingListener()
        val client = BridgeClient(
            HostEndpoint(InetAddress.getLoopbackAddress(), host.controlPort, host.realtimePort),
            identity, store, sas, listener,
        )
        client.updateDeviceInfo(DeviceInfo(1080, 2400, Rotation.ROTATION_0, 420, "TestModel"))
        lateinit var rc: RunningClient
        val t = Thread {
            try {
                rc.outcome.set(client.runSession(mode))
            } catch (e: Throwable) {
                rc.outcome.set(e)
            }
        }
        rc = RunningClient(client, listener, t)
        t.start()
        return rc
    }

    @JvmStatic
    fun main(args: Array<String>) {
        val phonePub = P256Reference.publicKeyFor(GoldenVectors.PHONE_PRIVATE)
        val hostPub = P256Reference.publicKeyFor(GoldenVectors.HOST_PRIVATE)
        if (args.contains("--print-golden")) {
            println("phone_public = ${phonePub.toHex()}")
            println("host_public = ${hostPub.toHex()}")
            GoldenVectors.compute(phonePub.toHex(), hostPub.toHex()).forEach { (k, v) -> println("$k = $v") }
            return
        }
        println("CursorBridge protocol test suite")

        test("HKDF-SHA256 matches RFC 5869 test case 1") {
            val okm = Crypto.hkdf(
                ByteArray(22) { 0x0b }, Hex.decode("000102030405060708090a0b0c"),
                Hex.decode("f0f1f2f3f4f5f6f7f8f9"), 42,
            )
            check(okm.toHex() == "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865") { okm.toHex() }
        }

        test("every message type round-trips through the codec") {
            val msgs = listOf(
                Hello(1, HelloMode.RESUME, ByteArray(16) { 1 }, ByteArray(16) { 2 }, "Phone", ByteArray(32) { 3 }),
                ResumeAccepted(ByteArray(16) { 4 }, "PC", ByteArray(32) { 5 }, -5),
                PairCommit(ByteArray(16), "PC", ByteArray(32), ByteArray(32) { 9 }),
                PairPublicKey(phonePub), PairReveal(hostPub),
                PairConfirm(true, ByteArray(32) { 1 }), PairResult(false, ByteArray(32), 77),
                HandshakeError(ErrorCode.BUSY, "busy"), SessionReady,
                DeviceInfo(2400, 1080, Rotation.ROTATION_270, 560, "Model"),
                Ping(Int.MAX_VALUE, Long.MAX_VALUE), Pong(-1, 1L), Bye(ByeReason.REPLACED),
                RealtimeHello(3), RealtimeHelloAck(3), RealtimeReady, RealtimeLost,
                PointerMove(-1.5f, 99999.75f, 1),
                PointerButton(MouseButton.RIGHT, true, 10.5f, 20.25f),
                PointerScroll(-1f, 2.5f, 100f, 200f),
                KeyPress(0x41, KeyPress.MOD_CTRL or KeyPress.MOD_SHIFT), TextInput("héllo ✓"),
                ClipOffer(9, ClipKind.PNG, 123456), ClipChunk(9, byteArrayOf(1, 2, 3)), ClipEnd(9, ByteArray(32)),
            )
            for (m in msgs) {
                val bytes = MessageCodec.encode(m)
                val again = MessageCodec.encode(MessageCodec.decode(bytes))
                check(bytes.contentEquals(again)) { "round trip mismatch for ${m::class.simpleName}" }
            }
            val unknown = MessageCodec.decode(byteArrayOf(0x7E, 1, 2))
            check(unknown is UnknownMessage && unknown.type == 0x7E) { "unknown type not preserved" }
        }

        test("clipboard transfers reassemble and reject tampering") {
            val data = ByteArray(Protocol.CLIP_CHUNK_SIZE * 2 + 17) { (it * 31).toByte() }
            val msgs = ClipTransfer.messages(5, ClipKind.PNG, data)
            check(msgs.size == 5) { "expected 5 messages, got ${msgs.size}" }
            val rx = ClipReceiver()
            var done: ClipReceiver.Completed? = null
            for (m in msgs) done = rx.accept(MessageCodec.decode(MessageCodec.encode(m))) ?: done
            check(done != null && done.kind == ClipKind.PNG && done.data.contentEquals(data)) { "reassembly failed" }
            val bad = ClipReceiver()
            bad.accept(msgs.first())
            bad.accept(ClipChunk(5, ByteArray(data.size)))
            check(bad.accept(msgs.last()) == null) { "tampered payload accepted" }
        }

        test("truncated messages are rejected, names are truncated on a code point boundary") {
            val bytes = MessageCodec.encode(Ping(1, 2))
            var threw = false
            try { MessageCodec.decode(bytes, 0, bytes.size - 1) } catch (_: ProtocolException) { threw = true }
            check(threw) { "truncated ping accepted" }
            val long = "é".repeat(200)
            val encoded = WireWriter.truncateUtf8(long, Protocol.MAX_NAME_BYTES)
            check(encoded.size == 256 && String(encoded, Charsets.UTF_8) == "é".repeat(128)) { "bad truncation" }
        }

        test("P-256 ECDH agrees and rejects off-curve points") {
            val a = P256KeyPair.generate()
            val b = P256KeyPair.generate()
            check(a.agree(b.encodedPublicKey).contentEquals(b.agree(a.encodedPublicKey))) { "ECDH mismatch" }
            val bad = b.encodedPublicKey.copyOf().also { it[64] = (it[64].toInt() xor 1).toByte() }
            var threw = false
            try { a.agree(bad) } catch (_: ProtocolException) { threw = true }
            check(threw) { "off-curve point accepted" }
        }

        test("AEAD detects tampering and wrong direction") {
            val key = Crypto.randomBytes(32)
            val ct = AeadCipher(key, Protocol.DIR_HOST_TO_PHONE).seal(1, byteArrayOf(9), byteArrayOf(1, 2, 3))
            check(AeadCipher(key, Protocol.DIR_HOST_TO_PHONE).open(1, byteArrayOf(9), ct).contentEquals(byteArrayOf(1, 2, 3))) { "decrypt" }
            for (variant in listOf<() -> Unit>(
                { AeadCipher(key, Protocol.DIR_PHONE_TO_HOST).open(1, byteArrayOf(9), ct) },
                { AeadCipher(key, Protocol.DIR_HOST_TO_PHONE).open(2, byteArrayOf(9), ct) },
                { AeadCipher(key, Protocol.DIR_HOST_TO_PHONE).open(1, byteArrayOf(8), ct) },
                { AeadCipher(key, Protocol.DIR_HOST_TO_PHONE).open(1, byteArrayOf(9), ct.copyOf().also { it[0] = (it[0] + 1).toByte() }) },
            )) {
                var threw = false
                try { variant() } catch (_: AuthenticationException) { threw = true }
                check(threw) { "forgery accepted" }
            }
        }

        test("realtime codec drops replays, stale packets and foreign sessions") {
            val k1 = Crypto.randomBytes(32); val k2 = Crypto.randomBytes(32)
            val sender = RealtimeCodec(5, k1, Protocol.DIR_HOST_TO_PHONE, k2, Protocol.DIR_PHONE_TO_HOST)
            val receiver = RealtimeCodec(5, k2, Protocol.DIR_PHONE_TO_HOST, k1, Protocol.DIR_HOST_TO_PHONE)
            val p1 = sender.seal(PointerMove(1f, 1f, 1))
            val p2 = sender.seal(PointerMove(2f, 2f, 1))
            check((receiver.open(p2) as PointerMove).x == 2f) { "p2" }
            check(receiver.open(p1) == null) { "stale packet accepted" }
            check(receiver.open(p2) == null) { "replay accepted" }
            val other = RealtimeCodec(6, k2, Protocol.DIR_PHONE_TO_HOST, k1, Protocol.DIR_HOST_TO_PHONE)
            check(other.open(sender.seal(PointerMove(3f, 3f, 1))) == null) { "foreign session accepted" }
        }

        test("golden vectors match the cross-implementation reference") {
            check(phonePub.toHex() == Expected.PHONE_PUBLIC) { "phone public key ${phonePub.toHex()}" }
            check(hostPub.toHex() == Expected.HOST_PUBLIC) { "host public key ${hostPub.toHex()}" }
            val actual = GoldenVectors.compute(Expected.PHONE_PUBLIC, Expected.HOST_PUBLIC)
            check(actual.keys == Expected.VALUES.keys) { "vector set differs: ${actual.keys}" }
            for ((k, v) in Expected.VALUES) check(actual[k] == v) { "$k: expected $v got ${actual[k]}" }
        }

        ReferenceHost().use { host ->
            test("discovery finds the host by unicast probe") {
                val found = DiscoveryClient(host.discoveryPort).discover(listOf(InetAddress.getLoopbackAddress()), timeoutMs = 800)
                check(found.size == 1) { "found ${found.size}" }
                val a = found[0].announcement
                check(a.hostId.contentEquals(host.hostId) && a.controlPort == host.controlPort && a.hostName == host.hostName) { "announcement fields" }
            }
        }

        val phoneStore = MemoryStore()
        val phoneSas = AtomicReference<String>()
        ReferenceHost().use { host ->
            test("first connection pairs with matching SAS, then streams pointer over UDP") {
                val rc = startClient(host, phoneStore, HelloMode.PAIR, sas = SasConfirmation { name, sas ->
                    check(name == host.hostName) { "host name" }; phoneSas.set(sas); true
                })
                check(host.sessionLatch.await(5, TimeUnit.SECONDS)) { "no session" }
                check(phoneSas.get() == host.lastSas && phoneSas.get().length == 6) { "SAS mismatch ${phoneSas.get()} vs ${host.lastSas}" }
                check(phoneStore.load(host.hostId) != null) { "phone did not store pairing" }
                check(host.pairings.size == 1) { "host did not store pairing" }
                val s = host.session!!
                waitFor(2000, "device info") { s.deviceInfo?.widthPx == 1080 }
                waitFor(3000, "UDP realtime ready") { s.udpReady }
                repeat(100) { i -> host.sendPointer(i.toFloat(), i * 2f); Thread.sleep(2) }
                waitFor(2000, "pointer packets") { rc.listener.pointers.size >= 95 }
                check(rc.listener.pointers.last() == 99f to 198f) { "last pointer ${rc.listener.pointers.last()}" }
                waitFor(3000, "rtt + stats") { rc.listener.stats.get()?.let { it.rttMillis > 0 && it.pointerTransport == PointerTransport.UDP } == true }
                rc.client.close()
                rc.thread.join(3000)
                val end = rc.outcome.get()
                check(end is SessionEnd && end.error == null) { "unexpected outcome $end" }
            }

            test("second connection resumes without user interaction") {
                val prompts = AtomicInteger()
                val before = host.session
                val rc = startClient(host, phoneStore, HelloMode.RESUME, sas = SasConfirmation { _, _ -> prompts.incrementAndGet(); true })
                waitFor(3000, "resumed session") { host.session != null && host.session !== before }
                waitFor(2000, "connected state") { ConnectionState.CONNECTED in rc.listener.states }
                check(prompts.get() == 0) { "SAS prompted during resume" }
                check(rc.listener.session.get()?.newlyPaired == false) { "resume flagged as new pairing" }
                host.endSession()
                rc.thread.join(3000)
                val end = rc.outcome.get()
                check(end is SessionEnd && end.byeReason == ByeReason.SHUTDOWN) { "outcome $end" }
            }

            test("stale pairing key is rejected with AUTH_FAILED") {
                val stale = MemoryStore()
                stale.save(PairedHost(host.hostId, host.hostName, Crypto.randomBytes(32)))
                val rc = startClient(host, stale, HelloMode.RESUME)
                rc.thread.join(5000)
                val e = rc.outcome.get()
                check(e is HandshakeFailedException && e.code == ErrorCode.AUTH_FAILED) { "outcome $e" }
            }

            test("resume from an unpaired device yields UNKNOWN_DEVICE") {
                val rc = startClient(host, MemoryStore(), HelloMode.RESUME, identity = ClientIdentity(ByteArray(16) { 42 }, "Stranger"))
                rc.thread.join(5000)
                val e = rc.outcome.get()
                check(e is HandshakeFailedException && e.code == ErrorCode.UNKNOWN_DEVICE) { "outcome $e" }
            }
        }

        ReferenceHost(sasDecision = { _, _ -> false }).use { host ->
            test("host rejecting the SAS aborts pairing and stores nothing") {
                val store = MemoryStore()
                val rc = startClient(host, store, HelloMode.PAIR)
                rc.thread.join(5000)
                val e = rc.outcome.get()
                check(e is HandshakeFailedException && e.code == ErrorCode.PAIRING_REJECTED) { "outcome $e" }
                check(store.all().isEmpty() && host.pairings.isEmpty()) { "pairing persisted after rejection" }
            }
        }

        ReferenceHost().use { host ->
            test("phone rejecting the SAS aborts pairing and stores nothing") {
                val store = MemoryStore()
                val rc = startClient(host, store, HelloMode.PAIR, sas = SasConfirmation { _, _ -> false })
                rc.thread.join(5000)
                val e = rc.outcome.get()
                check(e is HandshakeFailedException && e.code == ErrorCode.PAIRING_REJECTED) { "outcome $e" }
                waitFor(1000, "host notices rejection") { host.lastError == ErrorCode.PAIRING_REJECTED }
                check(store.all().isEmpty() && host.pairings.isEmpty()) { "pairing persisted after rejection" }
            }
        }

        ReferenceHost(enableRealtime = false).use { host ->
            test("without a UDP path pointer data falls back to the TCP control channel") {
                val rc = startClient(host, MemoryStore(), HelloMode.PAIR)
                check(host.sessionLatch.await(5, TimeUnit.SECONDS)) { "no session" }
                Thread.sleep(1500)
                check(!host.session!!.udpReady) { "UDP unexpectedly ready" }
                repeat(50) { i -> host.sendPointer(i.toFloat(), 1f) }
                waitFor(2000, "TCP pointers") { rc.listener.pointers.size == 50 }
                waitFor(2000, "stats show TCP") { rc.listener.stats.get()?.pointerTransport == PointerTransport.TCP }
                rc.client.close()
                rc.thread.join(3000)
            }
        }

        println()
        println("$passed passed, ${failures.size} failed")
        if (failures.isNotEmpty()) {
            failures.forEach { println("  - $it") }
            exitProcess(1)
        }
        exitProcess(0)
    }
}

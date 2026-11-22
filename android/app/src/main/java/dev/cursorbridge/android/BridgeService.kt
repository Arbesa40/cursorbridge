package dev.cursorbridge.android

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import dev.cursorbridge.protocol.BridgeClient
import dev.cursorbridge.protocol.ByeReason
import dev.cursorbridge.protocol.ClipKind
import dev.cursorbridge.protocol.KeyPress
import dev.cursorbridge.protocol.PointerButton
import dev.cursorbridge.protocol.PointerScroll
import dev.cursorbridge.protocol.TextInput
import dev.cursorbridge.protocol.ClientIdentity
import dev.cursorbridge.protocol.ConnectionState
import dev.cursorbridge.protocol.DeviceInfo
import dev.cursorbridge.protocol.ErrorCode
import dev.cursorbridge.protocol.HandshakeFailedException
import dev.cursorbridge.protocol.HelloMode
import dev.cursorbridge.protocol.Hex
import dev.cursorbridge.protocol.HostEndpoint
import dev.cursorbridge.protocol.LinkFactory
import dev.cursorbridge.protocol.LinkStats
import dev.cursorbridge.protocol.TcpLinkFactory
import dev.cursorbridge.protocol.PointerMove
import dev.cursorbridge.protocol.Protocol
import dev.cursorbridge.protocol.SasConfirmation
import dev.cursorbridge.protocol.SessionInfo
import java.net.InetAddress
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException

// Foreground service that keeps the connection to the PC alive
class BridgeService : Service() {
    private lateinit var settings: AppSettings
    private lateinit var store: KeystorePairedHostStore
    private lateinit var displayMonitor: DisplayMonitor

    @Volatile private var worker: Thread? = null
    @Volatile private var client: BridgeClient? = null
    @Volatile private var running = false
    @Volatile private var latestDisplay: DeviceInfo? = null
    @Volatile private var generation = 0
    @Volatile private var promptedThisAttempt = false
    private var wifiLock: WifiManager.WifiLock? = null

    override fun onCreate() {
        super.onCreate()
        current = this
        settings = AppSettings(this)
        store = KeystorePairedHostStore(this)
        createChannels()
        displayMonitor = DisplayMonitor(this) { info ->
            latestDisplay = info
            BridgeRepository.publishDisplay(info)
            client?.updateDeviceInfo(info)
        }
        displayMonitor.start()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_DISCONNECT -> {
                stopConnection()
                settings.lastEndpoint = null
                BridgeRepository.updateState { BridgeUiState(message = "Disconnected") }
                ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_CONNECT -> {
                val address = intent.getStringExtra(EXTRA_ADDRESS)
                if (address != null) {
                    settings.lastEndpoint = SavedEndpoint(
                        address,
                        intent.getIntExtra(EXTRA_CONTROL_PORT, Protocol.CONTROL_PORT),
                        intent.getIntExtra(EXTRA_REALTIME_PORT, Protocol.REALTIME_PORT),
                        intent.getStringExtra(EXTRA_HOST_ID),
                        intent.getBooleanExtra(EXTRA_BLUETOOTH, false),
                    )
                }
            }
        }
        val endpoint = settings.lastEndpoint
        if (endpoint == null) {
            stopSelf()
            return START_NOT_STICKY
        }
        if (!goForeground(if (endpoint.bluetooth) "Connecting over Bluetooth…" else "Connecting to ${endpoint.address}…")) {
            stopSelf()
            return START_NOT_STICKY
        }
        startConnection(endpoint)
        return START_STICKY
    }

    override fun onDestroy() {
        if (current === this) current = null
        setWifiLock(false)
        stopConnection()
        displayMonitor.stop()
        super.onDestroy()
    }

    private fun startConnection(endpoint: SavedEndpoint) {
        stopConnection()
        running = true
        val myGeneration = ++generation
        worker = Thread({ connectionLoop(endpoint, myGeneration) }, "cb-connection").apply { start() }
    }

    private fun stopConnection() {
        running = false
        generation++
        client?.close()
        BridgeRepository.pairingPrompt.value?.decision?.complete(false)
        worker?.interrupt()
        worker = null
    }

    private fun connectionLoop(saved: SavedEndpoint, myGeneration: Int) {
        fun alive() = running && generation == myGeneration
        var expectedHostId: ByteArray? = saved.hostIdHex?.let { Hex.decode(it) }
        var forcePair = false
        var backoffMs = INITIAL_BACKOFF_MS
        var stoppedByProtocol = false
        val identity = ClientIdentity(settings.deviceId, settings.deviceName)

        while (alive()) {
            val links: LinkFactory
            val label: String
            val transport: String
            if (saved.bluetooth) {
                links = BluetoothLinkFactory(this, saved.address)
                label = "Bluetooth"
                transport = "Bluetooth"
            } else {
                val address = try {
                    InetAddress.getByName(saved.address)
                } catch (e: Exception) {
                    report(ConnectionState.DISCONNECTED, "Cannot resolve ${saved.address}")
                    if (!sleepBackoff(backoffMs, ::alive)) break
                    backoffMs = nextBackoff(backoffMs)
                    continue
                }
                val endpoint = HostEndpoint(address, saved.controlPort, saved.realtimePort)
                links = TcpLinkFactory(endpoint)
                label = endpoint.toString()
                transport = if (address.isLoopbackAddress) "USB" else "Wi-Fi"
            }
            val mode = when {
                forcePair -> HelloMode.PAIR
                expectedHostId != null && store.load(expectedHostId) != null -> HelloMode.RESUME
                expectedHostId == null && store.all().isNotEmpty() -> HelloMode.RESUME
                else -> HelloMode.PAIR
            }
            val c = BridgeClient(links, identity, store, sasPrompt, listenerFor(saved, label, transport, ::alive))
            latestDisplay?.let { c.updateDeviceInfo(it) }
            client = c
            if (!alive()) {
                c.close()
                break
            }
            BridgeRepository.updateState { it.copy(endpoint = label, transport = transport, message = null) }
            var retryImmediately = false
            promptedThisAttempt = false
            try {
                val end = c.runSession(mode, if (mode == HelloMode.RESUME) expectedHostId else null)
                forcePair = false
                backoffMs = INITIAL_BACKOFF_MS
                if (alive()) report(ConnectionState.DISCONNECTED, end.reason)
                if (end.byeReason == ByeReason.REPLACED) {
                    stoppedByProtocol = true
                }
            } catch (e: HandshakeFailedException) {
                when {
                    e.code == ErrorCode.UNKNOWN_DEVICE && mode == HelloMode.RESUME -> {
                        forcePair = true
                        retryImmediately = true
                    }
                    e.code == ErrorCode.AUTH_FAILED && mode == HelloMode.RESUME -> {
                        (e.hostId ?: expectedHostId)?.let { store.remove(it) }
                        expectedHostId = e.hostId ?: expectedHostId
                        report(ConnectionState.DISCONNECTED, "Stored pairing is no longer valid; re-pairing.")
                        forcePair = true
                        retryImmediately = true
                    }
                    e.code == ErrorCode.PAIRING_REJECTED || e.code == ErrorCode.PAIRING_TIMEOUT ||
                        e.code == ErrorCode.VERSION_MISMATCH || e.code == ErrorCode.AUTH_FAILED -> {
                        report(ConnectionState.DISCONNECTED, describe(e.code))
                        stoppedByProtocol = true
                    }
                    else -> report(ConnectionState.DISCONNECTED, describe(e.code))
                }
            } catch (e: Exception) {
                if (promptedThisAttempt) {
                    report(ConnectionState.DISCONNECTED, "Pairing was not completed on the PC.")
                    stoppedByProtocol = true
                } else if (alive()) {
                    report(ConnectionState.DISCONNECTED, "Connection failed: ${e.message ?: e.javaClass.simpleName}")
                }
            } finally {
                if (client === c) client = null
            }
            if (stoppedByProtocol || !alive()) break
            if (retryImmediately) continue
            if (!sleepBackoff(backoffMs, ::alive)) break
            backoffMs = nextBackoff(backoffMs)
        }
        if (stoppedByProtocol && generation == myGeneration) {
            running = false
            settings.lastEndpoint = null
            ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
            stopSelf()
        }
    }

    private fun listenerFor(saved: SavedEndpoint, label: String, transport: String, alive: () -> Boolean) = object : BridgeClient.Listener {
        override fun onStateChanged(state: ConnectionState) {
            if (!alive()) return
            BridgeRepository.updateState { it.copy(connection = state) }
            if (state == ConnectionState.CONNECTING) updateNotification("Connecting to $label…")
            if (state == ConnectionState.DISCONNECTED) {
                setWifiLock(false)
                CursorAccessibilityService.instance?.onPointer(0f, 0f, false)
            }
        }

        override fun onSessionEstablished(info: SessionInfo) {
            promptedThisAttempt = false
            settings.lastEndpoint = saved.copy(hostIdHex = Hex.encode(info.hostId))
            setWifiLock(transport == "Wi-Fi")
            BridgeRepository.updateState {
                it.copy(hostName = info.hostName, transport = transport, message = if (info.newlyPaired) "Paired with ${info.hostName}" else null)
            }
            updateNotification("Connected to ${info.hostName} via $transport")
        }

        override fun onPointer(x: Float, y: Float, flags: Int) {
            val visible = (flags and PointerMove.FLAG_VISIBLE) != 0
            BridgeRepository.publishPointer(PointerSample(x, y, visible, System.nanoTime()))
            CursorAccessibilityService.instance?.onPointer(x, y, visible)
        }

        override fun onButton(m: PointerButton) {
            CursorAccessibilityService.instance?.onButton(m)
        }

        override fun onScroll(m: PointerScroll) {
            CursorAccessibilityService.instance?.onScroll(m)
        }

        override fun onKey(m: KeyPress) {
            CursorAccessibilityService.instance?.onKey(m)
        }

        override fun onText(m: TextInput) {
            CursorAccessibilityService.instance?.onText(m.text)
        }

        override fun onClipboard(kind: ClipKind, data: ByteArray) {
            ClipboardBridge.applyFromPc(this@BridgeService, kind, data)
        }

        override fun onStats(stats: LinkStats) {
            BridgeRepository.updateState { it.copy(stats = stats) }
        }
    }

    private val sasPrompt = SasConfirmation { hostName, sas ->
        promptedThisAttempt = true
        val future = CompletableFuture<Boolean>()
        BridgeRepository.setPairingPrompt(PairingPrompt(hostName, sas, future))
        showPairingNotification(hostName)
        try {
            future.get(Protocol.PAIRING_TIMEOUT_MS, TimeUnit.MILLISECONDS)
        } catch (_: TimeoutException) {
            false
        } catch (_: InterruptedException) {
            false
        } finally {
            BridgeRepository.setPairingPrompt(null)
            getSystemService(NotificationManager::class.java).cancel(NOTIFICATION_PAIRING)
        }
    }

    private fun sendClipboardNow(kind: ClipKind, data: ByteArray): Boolean = client?.sendClipboard(kind, data) ?: false

    @Synchronized
    private fun setWifiLock(on: Boolean) {
        if (on) {
            if (wifiLock?.isHeld == true) return
            val wm = applicationContext.getSystemService(WifiManager::class.java) ?: return
            @Suppress("DEPRECATION")
            val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else WifiManager.WIFI_MODE_FULL_HIGH_PERF
            wifiLock = runCatching { wm.createWifiLock(mode, "CursorBridge:link").apply { setReferenceCounted(false); acquire() } }.getOrNull()
        } else {
            runCatching { wifiLock?.takeIf { it.isHeld }?.release() }
            wifiLock = null
        }
    }

    private fun report(state: ConnectionState, message: String) {
        if (state == ConnectionState.DISCONNECTED) CursorAccessibilityService.instance?.onPointer(0f, 0f, false)
        BridgeRepository.updateState { it.copy(connection = state, message = message, stats = null) }
        updateNotification(message)
    }

    private fun describe(code: ErrorCode): String = when (code) {
        ErrorCode.PAIRING_REJECTED -> "Pairing was rejected."
        ErrorCode.PAIRING_TIMEOUT -> "Pairing timed out."
        ErrorCode.VERSION_MISMATCH -> "The PC runs an incompatible CursorBridge version."
        ErrorCode.BUSY -> "The PC is already connected to another device."
        else -> "Handshake failed (${code.name})."
    }

    private fun sleepBackoff(ms: Long, alive: () -> Boolean): Boolean = try {
        Thread.sleep(ms)
        alive()
    } catch (_: InterruptedException) {
        false
    }

    private fun nextBackoff(ms: Long) = (ms * 2).coerceAtMost(MAX_BACKOFF_MS)

    private fun createChannels() {
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(
            NotificationChannel(CHANNEL_STATUS, getString(R.string.channel_status), NotificationManager.IMPORTANCE_LOW),
        )
        nm.createNotificationChannel(
            NotificationChannel(CHANNEL_PAIRING, getString(R.string.channel_pairing), NotificationManager.IMPORTANCE_HIGH),
        )
    }

    private fun openAppIntent(): PendingIntent = PendingIntent.getActivity(
        this, 0,
        Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
        PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
    )

    private fun statusNotification(text: String): Notification {
        val stop = PendingIntent.getService(
            this, 1, Intent(this, BridgeService::class.java).setAction(ACTION_DISCONNECT),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        return NotificationCompat.Builder(this, CHANNEL_STATUS)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(text)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openAppIntent())
            .addAction(0, getString(R.string.notif_send_clipboard), sendClipboardIntent())
            .addAction(0, getString(R.string.notif_stop), stop)
            .build()
    }

    private fun sendClipboardIntent(): PendingIntent = PendingIntent.getActivity(
        this, 3,
        Intent(this, ClipboardProbeActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION)
            .putExtra(ClipboardProbeActivity.EXTRA_EXPLICIT, true),
        PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
    )

    private fun goForeground(text: String): Boolean {
        val type = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE else 0
        return try {
            ServiceCompat.startForeground(this, NOTIFICATION_STATUS, statusNotification(text), type)
            true
        } catch (e: RuntimeException) {
            BridgeRepository.updateState { it.copy(connection = ConnectionState.DISCONNECTED, message = "Open the app to reconnect.") }
            false
        }
    }

    private fun updateNotification(text: String) {
        if (!running) return
        getSystemService(NotificationManager::class.java).notify(NOTIFICATION_STATUS, statusNotification(text))
    }

    private fun showPairingNotification(hostName: String) {
        val n = NotificationCompat.Builder(this, CHANNEL_PAIRING)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(getString(R.string.notif_pairing_title, hostName))
            .setContentText(getString(R.string.notif_pairing_text))
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .setCategory(NotificationCompat.CATEGORY_STATUS)
            .setAutoCancel(true)
            .setContentIntent(openAppIntent())
            .build()
        getSystemService(NotificationManager::class.java).notify(NOTIFICATION_PAIRING, n)
    }

    companion object {
        @Volatile private var current: BridgeService? = null

        fun sendClipboard(kind: ClipKind, data: ByteArray): Boolean = current?.sendClipboardNow(kind, data) ?: false

        const val ACTION_CONNECT = "dev.cursorbridge.android.CONNECT"
        const val ACTION_DISCONNECT = "dev.cursorbridge.android.DISCONNECT"
        const val EXTRA_ADDRESS = "address"
        const val EXTRA_CONTROL_PORT = "control_port"
        const val EXTRA_REALTIME_PORT = "realtime_port"
        const val EXTRA_HOST_ID = "host_id"
        const val EXTRA_BLUETOOTH = "bluetooth"

        private const val CHANNEL_STATUS = "status"
        private const val CHANNEL_PAIRING = "pairing"
        private const val NOTIFICATION_STATUS = 1
        private const val NOTIFICATION_PAIRING = 2
        private const val INITIAL_BACKOFF_MS = 1000L
        private const val MAX_BACKOFF_MS = 10_000L

        fun connect(context: Context, address: String, controlPort: Int, realtimePort: Int, hostIdHex: String?) {
            val intent = Intent(context, BridgeService::class.java)
                .setAction(ACTION_CONNECT)
                .putExtra(EXTRA_ADDRESS, address)
                .putExtra(EXTRA_CONTROL_PORT, controlPort)
                .putExtra(EXTRA_REALTIME_PORT, realtimePort)
                .putExtra(EXTRA_HOST_ID, hostIdHex)
            ContextCompat.startForegroundService(context, intent)
        }

        fun connectBluetooth(context: Context, macAddress: String) {
            val intent = Intent(context, BridgeService::class.java)
                .setAction(ACTION_CONNECT)
                .putExtra(EXTRA_ADDRESS, macAddress)
                .putExtra(EXTRA_BLUETOOTH, true)
            ContextCompat.startForegroundService(context, intent)
        }

        fun disconnect(context: Context) {
            context.startService(Intent(context, BridgeService::class.java).setAction(ACTION_DISCONNECT))
        }
    }
}

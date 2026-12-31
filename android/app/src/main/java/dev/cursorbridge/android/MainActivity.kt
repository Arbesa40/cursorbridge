package dev.cursorbridge.android

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.Typeface
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import com.google.android.material.button.MaterialButton
import com.google.android.material.card.MaterialCardView
import com.google.android.material.materialswitch.MaterialSwitch
import dev.cursorbridge.protocol.ConnectionState
import dev.cursorbridge.protocol.DiscoveredHost
import dev.cursorbridge.protocol.DiscoveryClient
import dev.cursorbridge.protocol.PointerTransport
import dev.cursorbridge.protocol.Protocol
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.Locale

// Single screen with status setup pairing and diagnostics
class MainActivity : AppCompatActivity() {
    private lateinit var statusDot: View
    private lateinit var statusTitle: TextView
    private lateinit var statusDetail: TextView
    private lateinit var statsText: TextView
    private lateinit var connectedActions: View
    private lateinit var setupCard: MaterialCardView
    private lateinit var connectCard: MaterialCardView
    private lateinit var hostsContainer: LinearLayout
    private lateinit var addressInput: EditText
    private lateinit var scanButton: Button
    private lateinit var scanProgress: View
    private lateinit var manualToggle: TextView
    private lateinit var manualSection: View
    private lateinit var testToggle: TextView
    private lateinit var testHelp: View
    private lateinit var pointerView: PointerTestView
    private lateinit var store: KeystorePairedHostStore

    private var pairingDialog: AlertDialog? = null
    private var dialogPrompt: PairingPrompt? = null
    private var scanning = false

    private val notificationPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { }
    private val bluetoothPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) pickBluetoothPc() else Toast.makeText(this, R.string.bt_permission_needed, Toast.LENGTH_LONG).show()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        store = KeystorePairedHostStore(this)

        statusDot = findViewById(R.id.statusDot)
        statusTitle = findViewById(R.id.statusTitle)
        statusDetail = findViewById(R.id.statusDetail)
        statsText = findViewById(R.id.statsText)
        connectedActions = findViewById(R.id.connectedActions)
        setupCard = findViewById(R.id.setupCard)
        connectCard = findViewById(R.id.connectCard)
        hostsContainer = findViewById(R.id.hostsContainer)
        addressInput = findViewById(R.id.addressInput)
        scanButton = findViewById(R.id.scanButton)
        scanProgress = findViewById(R.id.scanProgress)
        manualToggle = findViewById(R.id.manualToggle)
        manualSection = findViewById(R.id.manualSection)
        testToggle = findViewById(R.id.testToggle)
        testHelp = findViewById(R.id.testHelp)
        pointerView = findViewById(R.id.pointerView)

        AppSettings(this).lastEndpoint?.let { addressInput.setText(it.address) }

        scanButton.setOnClickListener { scan() }
        findViewById<Button>(R.id.connectButton).setOnClickListener { connectManual() }
        findViewById<Button>(R.id.disconnectButton).setOnClickListener { BridgeService.disconnect(this) }
        findViewById<Button>(R.id.sendClipboardButton).setOnClickListener { ClipboardBridge.launchProbe(this, explicit = true) }
        findViewById<Button>(R.id.openAccessibilityButton).setOnClickListener { openAccessibilitySettings() }
        findViewById<Button>(R.id.forgetButton).setOnClickListener { confirmForget() }
        manualToggle.setOnClickListener { setManualOpen(manualSection.visibility != View.VISIBLE) }
        testToggle.setOnClickListener { setTestOpen(pointerView.visibility != View.VISIBLE) }
        findViewById<Button>(R.id.usbButton).setOnClickListener {
            Toast.makeText(this, R.string.usb_hint, Toast.LENGTH_LONG).show()
            BridgeService.connect(this, "127.0.0.1", Protocol.CONTROL_PORT, Protocol.REALTIME_PORT, null)
        }
        findViewById<Button>(R.id.bluetoothButton).setOnClickListener { connectBluetooth() }
        bindMouseSettings()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
        }

        if (BridgeRepository.display.value == null) {
            BridgeRepository.publishDisplay(DisplayMonitor(this) { }.current())
        }

        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    BridgeRepository.state.combine(BridgeRepository.accessibilityRunning) { s, a -> s to a }
                        .collect { (s, a) -> render(s, a) }
                }
                launch { BridgeRepository.display.collect { pointerView.setDisplay(it) } }
                launch {
                    BridgeRepository.pointer.collect { p ->
                        if (p != null && pointerView.visibility == View.VISIBLE) pointerView.addSample(p.x, p.y)
                    }
                }
                launch { BridgeRepository.pairingPrompt.collect(::showPairing) }
            }
        }
    }

    private fun render(s: BridgeUiState, accessibilityOn: Boolean) {
        val connected = s.connection == ConnectionState.CONNECTED
        val (dotColor, title) = when (s.connection) {
            ConnectionState.IDLE -> GREY to getString(R.string.status_idle)
            ConnectionState.CONNECTING -> AMBER to getString(R.string.status_connecting, s.endpoint ?: "PC")
            ConnectionState.HANDSHAKING -> AMBER to getString(R.string.status_handshaking)
            ConnectionState.CONNECTED -> GREEN to (
                if (s.transport != null) getString(R.string.status_connected_via, s.hostName ?: "PC", s.transport)
                else getString(R.string.status_connected, s.hostName ?: s.endpoint ?: "PC")
                )
            ConnectionState.DISCONNECTED -> GREY to getString(R.string.status_disconnected)
        }
        statusDot.background.mutate().setTint(dotColor)
        statusTitle.text = title
        statusDetail.text = when {
            connected && s.message != null -> s.message
            connected && accessibilityOn -> getString(R.string.detail_connected_ready)
            connected -> getString(R.string.detail_connected_setup)
            s.message != null -> s.message
            s.connection == ConnectionState.IDLE -> getString(R.string.detail_idle)
            else -> getString(R.string.detail_retrying)
        }

        val st = s.stats
        if (connected && st != null) {
            val latency = if (st.rttMillis > 0) String.format(Locale.ROOT, "%.0f ms", st.rttMillis) else "…"
            val link = getString(if (st.pointerTransport == PointerTransport.UDP) R.string.link_fast else R.string.link_reliable)
            statsText.text = getString(R.string.stats_format, latency, link)
            statsText.visibility = View.VISIBLE
        } else {
            statsText.visibility = View.GONE
        }

        val busy = s.connection == ConnectionState.CONNECTING || s.connection == ConnectionState.HANDSHAKING
        connectedActions.visibility = if (connected || busy) View.VISIBLE else View.GONE
        findViewById<View>(R.id.sendClipboardButton).isEnabled = connected
        setupCard.visibility = if (accessibilityOn) View.GONE else View.VISIBLE
        connectCard.visibility = if (connected || busy) View.GONE else View.VISIBLE
    }

    private fun setManualOpen(open: Boolean) {
        manualSection.visibility = if (open) View.VISIBLE else View.GONE
        manualToggle.setText(if (open) R.string.manual_toggle_open else R.string.manual_toggle_closed)
    }

    private fun setTestOpen(open: Boolean) {
        pointerView.visibility = if (open) View.VISIBLE else View.GONE
        testHelp.visibility = pointerView.visibility
        testToggle.setText(if (open) R.string.test_toggle_open else R.string.test_toggle_closed)
    }

    private fun showPairing(prompt: PairingPrompt?) {
        if (prompt === dialogPrompt) return
        pairingDialog?.dismiss()
        pairingDialog = null
        dialogPrompt = prompt
        if (prompt == null) return
        val pad = (24 * resources.displayMetrics.density).toInt()
        val body = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad / 2, pad, 0)
            addView(TextView(this@MainActivity).apply { setText(R.string.pair_message) })
            addView(TextView(this@MainActivity).apply {
                text = prompt.formattedSas
                textSize = 40f
                typeface = Typeface.MONOSPACE
                gravity = Gravity.CENTER
                letterSpacing = 0.08f
                setPadding(0, pad / 2, 0, pad / 2)
            })
            addView(TextView(this@MainActivity).apply { setText(R.string.pair_footer) })
        }
        pairingDialog = AlertDialog.Builder(this)
            .setTitle(getString(R.string.pair_title, prompt.hostName))
            .setView(body)
            .setCancelable(false)
            .setPositiveButton(R.string.pair_confirm) { _, _ -> prompt.decision.complete(true) }
            .setNegativeButton(R.string.pair_reject) { _, _ -> prompt.decision.complete(false) }
            .show()
    }

    private fun scan() {
        if (scanning) return
        scanning = true
        scanButton.isEnabled = false
        scanButton.setText(R.string.scanning)
        scanProgress.visibility = View.VISIBLE
        lifecycleScope.launch {
            val hosts = withContext(Dispatchers.IO) {
                runCatching { DiscoveryClient().discover(NetworkTargets.discoveryTargets(this@MainActivity)) }
                    .getOrDefault(emptyList())
            }
            scanning = false
            scanButton.isEnabled = true
            scanButton.setText(R.string.scan)
            scanProgress.visibility = View.GONE
            showHosts(hosts)
        }
    }

    private fun showHosts(hosts: List<DiscoveredHost>) {
        hostsContainer.removeAllViews()
        if (hosts.isEmpty()) {
            hostsContainer.addView(TextView(this).apply { setText(R.string.no_hosts) })
            setManualOpen(true)
            return
        }
        for (h in hosts) {
            val a = h.announcement
            val paired = store.load(a.hostId) != null
            val address = h.address.hostAddress ?: continue
            val button = MaterialButton(this, null, com.google.android.material.R.attr.materialButtonOutlinedStyle).apply {
                text = "${a.hostName}  ·  $address\n${getString(if (paired) R.string.host_paired else R.string.host_new)}"
                isAllCaps = false
                textAlignment = View.TEXT_ALIGNMENT_VIEW_START
                setOnClickListener { BridgeService.connect(this@MainActivity, address, a.controlPort, a.realtimePort, h.hostIdHex) }
            }
            hostsContainer.addView(button)
        }
    }

    private fun connectManual() {
        val address = addressInput.text.toString().trim()
        if (address.isEmpty() || address.any { it.isWhitespace() }) {
            Toast.makeText(this, R.string.invalid_address, Toast.LENGTH_SHORT).show()
            return
        }
        BridgeService.connect(this, address, Protocol.CONTROL_PORT, Protocol.REALTIME_PORT, null)
    }

    private fun connectBluetooth() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED
        ) {
            bluetoothPermission.launch(Manifest.permission.BLUETOOTH_CONNECT)
            return
        }
        pickBluetoothPc()
    }

    @android.annotation.SuppressLint("MissingPermission")
    private fun pickBluetoothPc() {
        val devices = BluetoothLinkFactory.pairedComputers(this)
        if (devices.isEmpty()) {
            AlertDialog.Builder(this)
                .setTitle(R.string.bt_none_title)
                .setMessage(R.string.bt_none_body)
                .setPositiveButton(R.string.bt_open_settings) { _, _ ->
                    runCatching { startActivity(Intent(Settings.ACTION_BLUETOOTH_SETTINGS)) }
                }
                .setNegativeButton(R.string.cancel, null)
                .show()
            return
        }
        val names = devices.map { d -> runCatching { d.name }.getOrNull() ?: d.address }.toTypedArray()
        AlertDialog.Builder(this)
            .setTitle(R.string.bt_pick_title)
            .setItems(names) { _, which -> BridgeService.connectBluetooth(this, devices[which].address) }
            .setNegativeButton(R.string.cancel, null)
            .show()
    }

    private fun openAccessibilitySettings() {
        runCatching { startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)) }
    }

    // The accessibility service reads these each time, so changes apply at once
    private fun bindMouseSettings() {
        val mouse = MouseSettings(this)
        fun bind(id: Int, get: () -> Boolean, set: (Boolean) -> Unit) {
            findViewById<MaterialSwitch>(id).apply {
                isChecked = get()
                setOnCheckedChangeListener { _, on -> set(on) }
            }
        }
        bind(R.id.wheelPagesSwitch, { mouse.wheelTurnsPages }) { mouse.wheelTurnsPages = it }
        bind(R.id.dragSelectSwitch, { mouse.dragSelectsText }) { mouse.dragSelectsText = it }
        bind(R.id.flingSwitch, { mouse.touchpadFling }) { mouse.touchpadFling = it }
        bind(R.id.autoHideSwitch, { mouse.autoHideCursor }) { mouse.autoHideCursor = it }
    }

    private fun confirmForget() {
        AlertDialog.Builder(this)
            .setTitle(R.string.forget_confirm_title)
            .setMessage(R.string.forget_confirm_body)
            .setPositiveButton(R.string.forget_confirm_yes) { _, _ ->
                BridgeService.disconnect(this)
                store.clear()
                Toast.makeText(this, R.string.forgot_all, Toast.LENGTH_SHORT).show()
            }
            .setNegativeButton(R.string.cancel, null)
            .show()
    }

    override fun onDestroy() {
        pairingDialog?.dismiss()
        super.onDestroy()
    }

    private companion object {
        val GREEN = Color.WHITE
        val AMBER = Color.rgb(0x9A, 0x9A, 0x9A)
        val GREY = Color.rgb(0x40, 0x40, 0x40)
    }
}

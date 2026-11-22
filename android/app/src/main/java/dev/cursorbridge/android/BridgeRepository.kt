package dev.cursorbridge.android

import dev.cursorbridge.protocol.ConnectionState
import dev.cursorbridge.protocol.DeviceInfo
import dev.cursorbridge.protocol.LinkStats
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import java.util.concurrent.CompletableFuture

data class BridgeUiState(
    val connection: ConnectionState = ConnectionState.IDLE,
    val endpoint: String? = null,
    val hostName: String? = null,
    val transport: String? = null,
    val stats: LinkStats? = null,
    val message: String? = null,
)

data class PointerSample(val x: Float, val y: Float, val visible: Boolean, val timestampNanos: Long)

// Pending pairing code comparison shown to the user
class PairingPrompt(val hostName: String, val sas: String, val decision: CompletableFuture<Boolean>) {
    val formattedSas: String get() = if (sas.length == 6) sas.substring(0, 3) + " " + sas.substring(3) else sas
}

// Process wide state shared by the service and the main screen
object BridgeRepository {
    private val _state = MutableStateFlow(BridgeUiState())
    val state: StateFlow<BridgeUiState> = _state.asStateFlow()

    private val _pointer = MutableStateFlow<PointerSample?>(null)
    val pointer: StateFlow<PointerSample?> = _pointer.asStateFlow()

    private val _pairingPrompt = MutableStateFlow<PairingPrompt?>(null)
    val pairingPrompt: StateFlow<PairingPrompt?> = _pairingPrompt.asStateFlow()

    private val _display = MutableStateFlow<DeviceInfo?>(null)
    val display: StateFlow<DeviceInfo?> = _display.asStateFlow()

    private val _accessibilityRunning = MutableStateFlow(false)
    val accessibilityRunning: StateFlow<Boolean> = _accessibilityRunning.asStateFlow()

    fun setAccessibilityRunning(running: Boolean) {
        _accessibilityRunning.value = running
    }

    fun updateState(transform: (BridgeUiState) -> BridgeUiState) = _state.update(transform)

    fun publishPointer(sample: PointerSample) {
        _pointer.value = sample
    }

    fun publishDisplay(info: DeviceInfo) {
        _display.value = info
    }

    fun setPairingPrompt(prompt: PairingPrompt?) {
        _pairingPrompt.value = prompt
    }
}

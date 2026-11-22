package dev.cursorbridge.android

import android.annotation.SuppressLint
import android.bluetooth.BluetoothClass
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.content.Context
import dev.cursorbridge.protocol.Link
import dev.cursorbridge.protocol.LinkFactory
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.util.UUID

// Bluetooth RFCOMM link to the CursorBridge service on the PC
class BluetoothLinkFactory(private val context: Context, private val address: String) : LinkFactory {
    @SuppressLint("MissingPermission")
    override fun open(): Link {
        val adapter = context.getSystemService(BluetoothManager::class.java)?.adapter
            ?: throw IOException("This phone has no Bluetooth.")
        if (!adapter.isEnabled) throw IOException("Bluetooth is turned off.")
        val device = try {
            adapter.getRemoteDevice(address)
        } catch (e: IllegalArgumentException) {
            throw IOException("Invalid Bluetooth address.", e)
        }
        runCatching { adapter.cancelDiscovery() }
        val socket = try {
            device.createRfcommSocketToServiceRecord(SERVICE_UUID)
        } catch (e: SecurityException) {
            throw IOException("Allow CursorBridge to use nearby devices (Bluetooth) in its app settings.", e)
        }
        try {
            socket.connect()
        } catch (e: IOException) {
            runCatching { socket.close() }
            throw IOException("Could not reach the PC over Bluetooth. Is CursorBridge running on it with Bluetooth on?", e)
        }
        val name = runCatching { device.name }.getOrNull() ?: address
        return object : Link {
            override val input: InputStream = socket.inputStream
            override val output: OutputStream = socket.outputStream
            override val realtimeAddress: InetSocketAddress? = null
            override val description: String = "Bluetooth · $name"
            override fun close() {
                socket.close()
            }
        }
    }

    companion object {
        val SERVICE_UUID: UUID = UUID.fromString("a7f3c1e2-5b84-4d1f-9c6e-3e2b9d0f4a15")

        @SuppressLint("MissingPermission")
        fun pairedComputers(context: Context): List<BluetoothDevice> {
            val adapter = context.getSystemService(BluetoothManager::class.java)?.adapter ?: return emptyList()
            val bonded = runCatching { adapter.bondedDevices.toList() }.getOrDefault(emptyList())
            val computers = bonded.filter { d ->
                runCatching { d.bluetoothClass?.majorDeviceClass == BluetoothClass.Device.Major.COMPUTER }.getOrDefault(false)
            }
            return computers.ifEmpty { bonded }
        }
    }
}

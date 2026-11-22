package dev.cursorbridge.android

import android.content.Context
import android.hardware.display.DisplayManager
import android.net.ConnectivityManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.DisplayMetrics
import android.view.Display
import dev.cursorbridge.protocol.DeviceInfo
import dev.cursorbridge.protocol.Rotation
import java.net.Inet4Address
import java.net.InetAddress

// Reports the display size in its current rotation and notifies on change
class DisplayMonitor(context: Context, private val onChange: (DeviceInfo) -> Unit) : DisplayManager.DisplayListener {
    private val displayManager = context.getSystemService(DisplayManager::class.java)
    private val handler = Handler(Looper.getMainLooper())
    private var last: DeviceInfo? = null

    fun current(): DeviceInfo {
        val display = displayManager.getDisplay(Display.DEFAULT_DISPLAY)
        val metrics = DisplayMetrics()
        @Suppress("DEPRECATION")
        display.getRealMetrics(metrics)
        return DeviceInfo(
            widthPx = metrics.widthPixels,
            heightPx = metrics.heightPixels,
            rotation = Rotation.fromCode(display.rotation),
            densityDpi = metrics.densityDpi,
            model = "${Build.MANUFACTURER} ${Build.MODEL}",
        )
    }

    fun start() {
        displayManager.registerDisplayListener(this, handler)
        emitIfChanged()
    }

    fun stop() {
        displayManager.unregisterDisplayListener(this)
    }

    private fun emitIfChanged() {
        val info = current()
        if (!info.sameGeometry(last)) {
            last = info
            onChange(info)
        }
    }

    override fun onDisplayChanged(displayId: Int) {
        if (displayId == Display.DEFAULT_DISPLAY) emitIfChanged()
    }

    override fun onDisplayAdded(displayId: Int) = Unit

    override fun onDisplayRemoved(displayId: Int) = Unit
}

object NetworkTargets {
    fun discoveryTargets(context: Context): List<InetAddress> {
        val targets = LinkedHashSet<InetAddress>()
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val props = cm.activeNetwork?.let { cm.getLinkProperties(it) }
        props?.linkAddresses?.forEach { la ->
            val addr = la.address
            if (addr is Inet4Address && !addr.isLoopbackAddress && la.prefixLength in 1..31) {
                val ip = addr.address
                val value = ((ip[0].toInt() and 0xFF) shl 24) or ((ip[1].toInt() and 0xFF) shl 16) or
                    ((ip[2].toInt() and 0xFF) shl 8) or (ip[3].toInt() and 0xFF)
                val mask = -1 shl (32 - la.prefixLength)
                val bcast = value or mask.inv()
                targets += InetAddress.getByAddress(
                    byteArrayOf((bcast ushr 24).toByte(), (bcast ushr 16).toByte(), (bcast ushr 8).toByte(), bcast.toByte()),
                )
            }
        }
        targets += InetAddress.getByName("255.255.255.255")
        return targets.toList()
    }
}

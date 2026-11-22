package dev.cursorbridge.android

import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.widget.Toast
import androidx.core.content.FileProvider
import dev.cursorbridge.protocol.ClipKind
import dev.cursorbridge.protocol.Protocol
import java.io.ByteArrayOutputStream
import java.io.File
import java.security.MessageDigest

// Phone side of clipboard sharing
object ClipboardBridge {
    private const val MAX_IMAGE_SIDE = 4096
    private val main = Handler(Looper.getMainLooper())
    private var lastHash: ByteArray? = null
    @Volatile private var lastAppliedAt = 0L
    @Volatile private var lastProbeAt = 0L

    @Synchronized
    private fun remember(data: ByteArray): Boolean {
        val h = MessageDigest.getInstance("SHA-256").digest(data)
        val last = lastHash
        if (last != null && MessageDigest.isEqual(last, h)) return false
        lastHash = h
        return true
    }

    fun applyFromPc(context: Context, kind: ClipKind, data: ByteArray) {
        if (!remember(data)) return
        lastAppliedAt = android.os.SystemClock.uptimeMillis()
        val app = context.applicationContext
        val clip = try {
            when (kind) {
                ClipKind.TEXT -> ClipData.newPlainText("From PC", String(data, Charsets.UTF_8))
                ClipKind.PNG -> {
                    val file = writeImage(app, data)
                    val uri = FileProvider.getUriForFile(app, "${app.packageName}.files", file)
                    ClipData.newUri(app.contentResolver, "Image from PC", uri)
                }
            }
        } catch (e: Exception) {
            return
        }
        main.post {
            runCatching { app.getSystemService(ClipboardManager::class.java).setPrimaryClip(clip) }
            BridgeRepository.updateState { it.copy(message = if (kind == ClipKind.TEXT) "Copied text from the PC" else "Copied an image from the PC") }
        }
    }

    private fun writeImage(context: Context, data: ByteArray): File {
        val dir = File(context.cacheDir, "clipboard").apply { mkdirs() }
        dir.listFiles()?.forEach { it.delete() }
        return File(dir, "pc-${System.currentTimeMillis()}.png").apply { writeBytes(data) }
    }

    fun scheduleProbe(context: Context, delayMs: Long = PROBE_DELAY_MS) {
        val now = android.os.SystemClock.uptimeMillis()
        if (now - lastAppliedAt < OWN_WRITE_QUIET_MS) return
        if (now - lastProbeAt < PROBE_DEBOUNCE_MS) return
        if (BridgeRepository.state.value.connection != dev.cursorbridge.protocol.ConnectionState.CONNECTED) return
        lastProbeAt = now
        val app = context.applicationContext
        main.postDelayed({ launchProbe(app, explicit = false) }, delayMs)
    }

    private const val PROBE_DELAY_MS = 650L
    private const val PROBE_DEBOUNCE_MS = 900L
    private const val OWN_WRITE_QUIET_MS = 2_500L

    fun launchProbe(context: Context, explicit: Boolean) {
        val intent = Intent(context, ClipboardProbeActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION or Intent.FLAG_ACTIVITY_EXCLUDE_FROM_RECENTS)
            .putExtra(ClipboardProbeActivity.EXTRA_EXPLICIT, explicit)
        runCatching { context.startActivity(intent) }
    }

    fun sendToPc(context: Context, clip: ClipData?, explicit: Boolean) {
        val payload = clip?.let { toPayload(context, it) }
        val result: String? = if (payload == null) {
            if (explicit) "The phone's clipboard is empty." else null
        } else {
            val (kind, data) = payload
            when {
                data.size > Protocol.MAX_CLIP_BYTES -> "That item is too large to send (over 16 MB)."
                isLast(data) -> if (explicit) "The PC already has this clipboard." else null
                BridgeService.sendClipboard(kind, data) -> {
                    remember(data)
                    if (kind == ClipKind.TEXT) "Clipboard sent to the PC" else "Image sent to the PC"
                }
                else -> if (explicit) "Not connected to the PC." else null
            }
        }
        if (result != null) {
            main.post {
                Toast.makeText(context, result, Toast.LENGTH_SHORT).show()
                BridgeRepository.updateState { it.copy(message = result) }
            }
        }
    }

    @Synchronized
    private fun isLast(data: ByteArray): Boolean {
        val last = lastHash ?: return false
        return MessageDigest.isEqual(last, MessageDigest.getInstance("SHA-256").digest(data))
    }

    private fun toPayload(context: Context, clip: ClipData): Pair<ClipKind, ByteArray>? {
        if (clip.itemCount == 0) return null
        val item = clip.getItemAt(0)
        val uri = item.uri
        if (uri != null) {
            val type = runCatching { context.contentResolver.getType(uri) }.getOrNull()
            if (type != null && type.startsWith("image/")) {
                return readImage(context, uri)?.let { ClipKind.PNG to it }
            }
        }
        val text = item.text?.toString() ?: item.coerceToText(context)?.toString()
        if (text.isNullOrEmpty()) return null
        return ClipKind.TEXT to text.toByteArray(Charsets.UTF_8)
    }

    private fun readImage(context: Context, uri: Uri): ByteArray? {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        val probe = context.contentResolver.openInputStream(uri) ?: return null
        probe.use { BitmapFactory.decodeStream(it, null, bounds) }
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
        var sample = 1
        while (bounds.outWidth / sample > MAX_IMAGE_SIDE || bounds.outHeight / sample > MAX_IMAGE_SIDE) sample *= 2
        repeat(4) {
            val opts = BitmapFactory.Options().apply { inSampleSize = sample }
            val bmp = context.contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it, null, opts) } ?: return null
            val out = ByteArrayOutputStream()
            bmp.compress(Bitmap.CompressFormat.PNG, 100, out)
            bmp.recycle()
            if (out.size() <= Protocol.MAX_CLIP_BYTES) return out.toByteArray()
            sample *= 2
        }
        return null
    }
}

// Invisible activity that reads the clipboard while it has focus
class ClipboardProbeActivity : Activity() {
    private var done = false
    private val timeout = Handler(Looper.getMainLooper())

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        @Suppress("DEPRECATION")
        overridePendingTransition(0, 0)
        timeout.postDelayed({ if (!done) finishQuietly() }, 2000)
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus || done) return
        done = true
        val clip = runCatching { getSystemService(ClipboardManager::class.java).primaryClip }.getOrNull()
        val explicit = intent.getBooleanExtra(EXTRA_EXPLICIT, false)
        val app = applicationContext
        Thread({ ClipboardBridge.sendToPc(app, clip, explicit) }, "cb-clip-send").start()
        finishQuietly()
    }

    private fun finishQuietly() {
        done = true
        timeout.removeCallbacksAndMessages(null)
        finish()
        @Suppress("DEPRECATION")
        overridePendingTransition(0, 0)
    }

    companion object {
        const val EXTRA_EXPLICIT = "explicit"
    }
}

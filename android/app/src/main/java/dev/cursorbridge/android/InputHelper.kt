package dev.cursorbridge.android

import android.content.ClipData
import android.content.ClipDescription
import android.net.LocalServerSocket
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.view.InputDevice
import android.view.InputEvent
import android.view.KeyCharacterMap
import android.view.KeyEvent
import android.view.MotionEvent
import dev.cursorbridge.protocol.KeyPress
import java.io.BufferedInputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.lang.reflect.Method
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit
import kotlin.math.hypot

// Direct mode injector started by the PC over adb as the shell user
object InputHelper {
    private const val MSG_MOVE = 1
    private const val MSG_BUTTON = 2
    private const val MSG_SCROLL = 3
    private const val MSG_KEY = 4
    private const val MSG_TEXT = 5
    private const val MSG_PING = 6
    private const val MSG_UNMAPPED_TEXT = 0x81
    private const val MSG_CLIPBOARD_TEXT = 0x82
    private const val MAX_CLIP_BYTES = 16 * 1024 * 1024

    @JvmStatic
    fun main(args: Array<String>) {
        val name = args.firstOrNull()
        if (name == null) {
            println("ERROR usage: InputHelper <socket-name>")
            return
        }
        runCatching { Looper.prepareMainLooper() }
        val injector = try {
            Injector()
        } catch (t: Throwable) {
            println("ERROR cannot inject input: $t")
            System.out.flush()
            return
        }
        val server = try {
            LocalServerSocket(name)
        } catch (e: IOException) {
            println("ERROR cannot open socket: $e")
            System.out.flush()
            return
        }
        println("READY")
        System.out.flush()
        val socket = server.accept()
        server.close()
        val input = DataInputStream(BufferedInputStream(socket.inputStream, 8 * 1024))
        val output = DataOutputStream(socket.outputStream)
        val clipboard = runCatching {
            ClipboardWatcher { text ->
                val bytes = text.toByteArray(Charsets.UTF_8)
                if (bytes.size <= MAX_CLIP_BYTES) {
                    synchronized(output) {
                        output.writeByte(MSG_CLIPBOARD_TEXT)
                        output.writeInt(bytes.size)
                        output.write(bytes)
                        output.flush()
                    }
                }
            }
        }.getOrNull()
        clipboard?.start()
        try {
            while (true) {
                when (input.readUnsignedByte()) {
                    MSG_MOVE -> injector.move(input.readFloat(), input.readFloat())
                    MSG_BUTTON -> {
                        val button = input.readUnsignedByte()
                        val down = input.readUnsignedByte() != 0
                        injector.button(button, down, input.readFloat(), input.readFloat())
                    }
                    MSG_SCROLL -> {
                        val dx = input.readFloat()
                        val dy = input.readFloat()
                        injector.scroll(dx, dy, input.readFloat(), input.readFloat())
                    }
                    MSG_KEY -> {
                        val vk = input.readUnsignedShort()
                        injector.key(vk, input.readUnsignedByte())
                    }
                    MSG_TEXT -> {
                        val bytes = ByteArray(input.readUnsignedShort())
                        input.readFully(bytes)
                        val unmapped = injector.text(String(bytes, Charsets.UTF_8))
                        if (unmapped.isNotEmpty()) {
                            val u = unmapped.toByteArray(Charsets.UTF_8)
                            synchronized(output) {
                                output.writeByte(MSG_UNMAPPED_TEXT)
                                output.writeShort(u.size)
                                output.write(u)
                                output.flush()
                            }
                        }
                    }
                    MSG_PING -> Unit
                    else -> return
                }
            }
        } catch (_: IOException) {
        } finally {
            clipboard?.stop()
            injector.releaseAll()
            runCatching { socket.close() }
        }
    }
}

// Builds and injects mouse and keyboard events through the hidden InputManager API
private class Injector {
    private val target: Any
    private val injectMethod: Method
    private val setActionButton: Method? =
        runCatching { MotionEvent::class.java.getMethod("setActionButton", Int::class.javaPrimitiveType) }.getOrNull()
    private val charMap: KeyCharacterMap = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD)
    private val props = arrayOf(MotionEvent.PointerProperties().apply {
        id = 0
        toolType = MotionEvent.TOOL_TYPE_MOUSE
    })
    private val coords = arrayOf(MotionEvent.PointerCoords())
    private var buttons = 0
    private var downTime = 0L
    private var lastX = 0f
    private var lastY = 0f

    private val scheduler = Executors.newSingleThreadScheduledExecutor { r -> Thread(r, "cb-click").apply { isDaemon = true } }
    private var pendingLeft = false
    private var pendingX = 0f
    private var pendingY = 0f
    private var pendingCommit: ScheduledFuture<*>? = null

    init {
        var t: Any? = null
        var m: Method? = null
        try {
            val c = Class.forName("android.hardware.input.InputManagerGlobal")
            t = c.getMethod("getInstance").invoke(null)
            m = c.getMethod("injectInputEvent", InputEvent::class.java, Int::class.javaPrimitiveType)
        } catch (_: Exception) {
        }
        if (t == null || m == null) {
            val c = Class.forName("android.hardware.input.InputManager")
            val getInstance = c.getDeclaredMethod("getInstance")
            getInstance.isAccessible = true
            t = getInstance.invoke(null)
            m = c.getMethod("injectInputEvent", InputEvent::class.java, Int::class.javaPrimitiveType)
        }
        target = t ?: throw IllegalStateException("no InputManager")
        injectMethod = m ?: throw IllegalStateException("no injectInputEvent")
    }

    private fun inject(e: InputEvent): Boolean = try {
        injectMethod.invoke(target, e, INJECT_ASYNC) as? Boolean ?: false
    } catch (_: Exception) {
        false
    }

    private fun motion(action: Int, x: Float, y: Float, actionButton: Int = 0, vscroll: Float = 0f, hscroll: Float = 0f) {
        val now = SystemClock.uptimeMillis()
        val c = coords[0]
        c.clear()
        c.x = x
        c.y = y
        c.pressure = if (buttons != 0) 1f else 0f
        c.size = 1f
        if (action == MotionEvent.ACTION_SCROLL) {
            c.setAxisValue(MotionEvent.AXIS_VSCROLL, vscroll)
            c.setAxisValue(MotionEvent.AXIS_HSCROLL, hscroll)
        }
        val e = MotionEvent.obtain(
            if (buttons != 0 || action == MotionEvent.ACTION_UP) downTime else now, now, action, 1, props, coords,
            0, buttons, 1f, 1f, 0, 0, InputDevice.SOURCE_MOUSE, 0,
        )
        if (actionButton != 0) runCatching { setActionButton?.invoke(e, actionButton) }
        inject(e)
        e.recycle()
    }

    @Synchronized
    fun move(x: Float, y: Float) {
        if (pendingLeft) {
            if (hypot(x - pendingX, y - pendingY) <= CLICK_SLOP_PX) {
                lastX = x
                lastY = y
                return
            }
            commitPendingLeft()
        }
        lastX = x
        lastY = y
        motion(if (buttons != 0) MotionEvent.ACTION_MOVE else MotionEvent.ACTION_HOVER_MOVE, x, y)
    }

    @Synchronized
    fun button(code: Int, down: Boolean, x: Float, y: Float) {
        if (code == 0 && down && buttons == 0 && !pendingLeft) {
            pendingLeft = true
            pendingX = x
            pendingY = y
            lastX = x
            lastY = y
            pendingCommit = scheduler.schedule(Runnable { synchronized(this) { commitPendingLeft() } }, CLICK_DECIDE_MS, TimeUnit.MILLISECONDS)
            return
        }
        if (code == 0 && !down && pendingLeft) {
            pendingLeft = false
            pendingCommit?.cancel(false)
            press(0, true, pendingX, pendingY)
            press(0, false, pendingX, pendingY)
            return
        }
        if (pendingLeft) commitPendingLeft()
        press(code, down, x, y)
    }

    private fun commitPendingLeft() {
        if (!pendingLeft) return
        pendingLeft = false
        pendingCommit?.cancel(false)
        press(0, true, pendingX, pendingY)
        if (lastX != pendingX || lastY != pendingY) motion(MotionEvent.ACTION_MOVE, lastX, lastY)
    }

    private fun press(code: Int, down: Boolean, x: Float, y: Float) {
        lastX = x
        lastY = y
        when (code) {
            1 -> {
                if (down) keyPress(KeyEvent.KEYCODE_BACK, 0)
                return
            }
            2 -> {
                if (down) keyPress(KeyEvent.KEYCODE_HOME, 0)
                return
            }
            3 -> {
                if (down) keyPress(KeyEvent.KEYCODE_BACK, 0)
                return
            }
            4 -> {
                if (down) keyPress(KeyEvent.KEYCODE_FORWARD, 0)
                return
            }
        }
        val b = when (code) {
            0 -> MotionEvent.BUTTON_PRIMARY
            1 -> MotionEvent.BUTTON_SECONDARY
            2 -> MotionEvent.BUTTON_TERTIARY
            else -> return
        }
        if (down) {
            if ((buttons and b) != 0) return
            if (buttons == 0) {
                downTime = SystemClock.uptimeMillis()
                buttons = b
                motion(MotionEvent.ACTION_DOWN, x, y)
            } else {
                buttons = buttons or b
            }
            motion(MotionEvent.ACTION_BUTTON_PRESS, x, y, actionButton = b)
        } else {
            if ((buttons and b) == 0) return
            buttons = buttons and b.inv()
            motion(MotionEvent.ACTION_BUTTON_RELEASE, x, y, actionButton = b)
            if (buttons == 0) {
                motion(MotionEvent.ACTION_UP, x, y)
                motion(MotionEvent.ACTION_HOVER_MOVE, x, y)
            }
        }
    }

    @Synchronized
    fun scroll(dx: Float, dy: Float, x: Float, y: Float) {
        if (pendingLeft) commitPendingLeft()
        lastX = x
        lastY = y
        motion(MotionEvent.ACTION_SCROLL, x, y, vscroll = dy, hscroll = dx)
    }

    @Synchronized
    fun key(windowsVk: Int, modifiers: Int) {
        val code = KeyMapper.toAndroid(windowsVk) ?: return
        keyPress(code, KeyMapper.metaState(KeyPress(windowsVk, modifiers)))
    }

    private fun keyPress(code: Int, meta: Int) {
        val now = SystemClock.uptimeMillis()
        for (action in intArrayOf(KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP)) {
            inject(KeyEvent(now, now, action, code, 0, meta, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD))
        }
    }

    @Synchronized
    fun text(text: String): String {
        val unmapped = StringBuilder()
        for (ch in text) {
            val events = charMap.getEvents(charArrayOf(ch))
            if (events == null) {
                unmapped.append(ch)
                continue
            }
            for (e in events) {
                e.source = InputDevice.SOURCE_KEYBOARD
                inject(e)
            }
        }
        return unmapped.toString()
    }

    @Synchronized
    fun releaseAll() {
        pendingLeft = false
        pendingCommit?.cancel(false)
        scheduler.shutdownNow()
        if (buttons == 0) return
        for (b in intArrayOf(MotionEvent.BUTTON_PRIMARY, MotionEvent.BUTTON_SECONDARY, MotionEvent.BUTTON_TERTIARY)) {
            if ((buttons and b) != 0) {
                buttons = buttons and b.inv()
                motion(MotionEvent.ACTION_BUTTON_RELEASE, lastX, lastY, actionButton = b)
            }
        }
        motion(MotionEvent.ACTION_UP, lastX, lastY)
    }

    private companion object {
        const val INJECT_ASYNC = 0
        const val CLICK_DECIDE_MS = 250L
        const val CLICK_SLOP_PX = 12f
    }
}

// Watches the clipboard as the shell user and reports new text
private class ClipboardWatcher(private val onText: (String) -> Unit) {
    private val service: Any
    private val getDescription: java.lang.reflect.Method
    private val getClip: java.lang.reflect.Method
    @Volatile private var running = true

    init {
        val binder = Class.forName("android.os.ServiceManager")
            .getMethod("getService", String::class.java).invoke(null, "clipboard") as IBinder
        service = Class.forName("android.content.IClipboard\$Stub")
            .getMethod("asInterface", IBinder::class.java).invoke(null, binder)
            ?: throw IllegalStateException("no clipboard service")
        getDescription = service.javaClass.methods.first { it.name == "getPrimaryClipDescription" }
        getClip = service.javaClass.methods.first { it.name == "getPrimaryClip" }
    }

    private fun args(m: java.lang.reflect.Method): Array<Any?> {
        var strings = 0
        return m.parameterTypes.map { t ->
            when (t) {
                String::class.java -> if (strings++ == 0) "com.android.shell" else null
                Int::class.javaPrimitiveType -> 0
                else -> null
            }
        }.toTypedArray()
    }

    fun start() {
        Thread({ loop() }, "cb-clipboard").apply { isDaemon = true }.start()
    }

    fun stop() {
        running = false
    }

    private fun loop() {
        var last = Long.MIN_VALUE
        while (running) {
            try {
                Thread.sleep(POLL_MS)
            } catch (_: InterruptedException) {
                return
            }
            val description = try {
                getDescription.invoke(service, *args(getDescription)) as? ClipDescription
            } catch (_: Exception) {
                null
            } ?: continue
            val stamp = description.timestamp
            if (last == Long.MIN_VALUE) {
                last = stamp
                continue
            }
            if (stamp == last) continue
            last = stamp
            if (!description.hasMimeType("text/*")) continue
            val clip = try {
                getClip.invoke(service, *args(getClip)) as? ClipData
            } catch (_: Exception) {
                null
            } ?: continue
            val text = if (clip.itemCount > 0) clip.getItemAt(0).text?.toString() else null
            if (!text.isNullOrEmpty()) runCatching { onText(text) }
        }
    }

    private companion object {
        const val POLL_MS = 400L
    }
}

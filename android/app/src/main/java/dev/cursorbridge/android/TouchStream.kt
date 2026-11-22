package dev.cursorbridge.android

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.graphics.Path
import android.os.Handler

// One synthetic finger that follows a moving target live
class TouchStream(private val service: AccessibilityService, private val handler: Handler) {
    private var active = false
    private var lifting = false
    private var stillBeforeLift = false
    private var lastMoved = false
    private var inFlight = false
    private var current: GestureDescription.StrokeDescription? = null
    private var lastX = 0f
    private var lastY = 0f
    private var targetX = 0f
    private var targetY = 0f
    private var queuedDown: FloatArray? = null
    private var generation = 0
    private var holdMs = HOLD_MS

    val isActive: Boolean get() = active

    val isHeld: Boolean get() = active && !lifting

    fun down(x: Float, y: Float, hold: Long = HOLD_MS) {
        if (active) {
            queuedDown = floatArrayOf(x, y, hold.toFloat())
            return
        }
        start(x, y, hold)
    }

    fun moveTo(x: Float, y: Float) {
        if (!active || lifting) return
        targetX = x
        targetY = y
        if (!inFlight) step()
    }

    fun up(still: Boolean = false) {
        if (!active || lifting) return
        lifting = true
        stillBeforeLift = still
        if (!inFlight) step()
    }

    fun tap(x: Float, y: Float) {
        down(x, y)
        if (queuedDown == null) up()
        else queuedTapUp = true
    }

    private var queuedTapUp = false

    fun cancel() {
        val prev = current
        generation++
        if (active && prev != null && prev.willContinue()) {
            runCatching {
                val end = prev.continueStroke(Path().apply { moveTo(lastX, lastY); lineTo(lastX, lastY) }, 0, 1, false)
                service.dispatchGesture(GestureDescription.Builder().addStroke(end).build(), null, handler)
            }
        }
        active = false
        lifting = false
        inFlight = false
        current = null
        queuedDown = null
        queuedTapUp = false
    }

    private fun start(x: Float, y: Float, hold: Long = HOLD_MS) {
        holdMs = hold.coerceAtLeast(MIN_SEGMENT_MS)
        active = true
        lifting = false
        stillBeforeLift = false
        lastMoved = false
        lastX = x
        lastY = y
        targetX = x
        targetY = y
        val first = GestureDescription.StrokeDescription(Path().apply { moveTo(x, y) }, 0, holdMs, true)
        dispatch(first, final = false)
    }

    private fun step() {
        val prev = current ?: return finish()
        val moved = targetX != lastX || targetY != lastY
        val path = Path().apply {
            moveTo(lastX, lastY)
            lineTo(targetX, targetY)
        }
        val duration: Long
        val final: Boolean
        when {
            !lifting -> {
                duration = if (moved) MOVE_MS else holdMs
                final = false
            }
            moved -> {
                duration = MOVE_MS
                final = !stillBeforeLift
            }
            stillBeforeLift && lastMoved -> {
                duration = LIFT_PAUSE_MS
                final = false
                stillBeforeLift = false
            }
            else -> {
                duration = LIFT_MS
                final = true
            }
        }
        val next = try {
            prev.continueStroke(path, 0, duration, !final)
        } catch (e: RuntimeException) {
            return finish()
        }
        lastX = targetX
        lastY = targetY
        lastMoved = moved
        dispatch(next, final)
    }

    private fun dispatch(stroke: GestureDescription.StrokeDescription, final: Boolean) {
        val gen = generation
        current = stroke
        inFlight = true
        val callback = object : AccessibilityService.GestureResultCallback() {
            override fun onCompleted(gestureDescription: GestureDescription?) {
                if (gen != generation) return
                inFlight = false
                if (final) finish() else step()
            }

            override fun onCancelled(gestureDescription: GestureDescription?) {
                if (gen != generation) return
                inFlight = false
                finish()
            }
        }
        val ok = try {
            service.dispatchGesture(GestureDescription.Builder().addStroke(stroke).build(), callback, handler)
        } catch (e: RuntimeException) {
            false
        }
        if (!ok) {
            inFlight = false
            finish()
        }
    }

    private fun finish() {
        active = false
        lifting = false
        current = null
        val q = queuedDown
        queuedDown = null
        if (q != null) {
            start(q[0], q[1], q.getOrElse(2) { HOLD_MS.toFloat() }.toLong())
            if (queuedTapUp) {
                queuedTapUp = false
                up()
            }
        }
    }

    private companion object {
        const val MOVE_MS = 16L
        const val HOLD_MS = 40L
        const val LIFT_PAUSE_MS = 70L
        const val LIFT_MS = 8L
        const val MIN_SEGMENT_MS = 8L
    }
}

package dev.cursorbridge.android

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.PointF
import android.graphics.Rect
import android.graphics.RectF
import android.media.AudioManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.Choreographer
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewConfiguration
import android.view.WindowManager
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import android.view.accessibility.AccessibilityWindowInfo
import android.widget.FrameLayout
import androidx.annotation.RequiresApi
import dev.cursorbridge.protocol.KeyPress
import dev.cursorbridge.protocol.MouseButton
import dev.cursorbridge.protocol.PointerButton
import dev.cursorbridge.protocol.PointerScroll
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sign

// Draws the PC cursor and turns mouse and keyboard input into touches and typing
class CursorAccessibilityService : AccessibilityService() {
    private val main = Handler(Looper.getMainLooper())
    private var overlay: FrameLayout? = null
    private var cursor: CursorView? = null
    private val origin = IntArray(2)
    private lateinit var settings: MouseSettings
    private lateinit var finger: TouchStream
    private var touchSlop = 16f
    private var launcherPackages: Set<String> = emptySet()
    private var launchersCheckedAt = 0L

    private val movePending = AtomicBoolean(false)
    @Volatile private var latestX = 0f
    @Volatile private var latestY = 0f
    @Volatile private var latestVisible = false

    private enum class LeftMode {
        TOUCH,
        EDIT_TEXT,
    }

    private var leftHeld = false
    private var leftMode = LeftMode.TOUCH
    private var downX = 0f
    private var downY = 0f
    private var downAt = 0L
    private var dragging = false
    private var textNode: AccessibilityNodeInfo? = null
    private var charBoxes: Array<RectF?>? = null
    private var selAnchor = 0
    private var selFocus = -1
    private var touchPending = false

    private enum class ScrollMode { NONE, STREAM, PAGES }
    private var scrollMode = ScrollMode.NONE
    private var scrollStarted = false
    private var scrollOriginX = 0f
    private var scrollOriginY = 0f
    private var scrollOffX = 0f
    private var scrollOffY = 0f
    private var scrollVertical = true
    private var pagesByTouchpad = false
    private var pageTurnedThisSwipe = false
    private var scrollCursorX = 0f
    private var scrollCursorY = 0f
    private val scrollArea = RectF()
    private var pendX = 0f
    private var pendY = 0f
    private var debtX = 0f
    private var debtY = 0f
    private var precise = false
    private var coasting = false
    private var lastInputAt = 0L
    private var burstStartAt = 0L
    private var lastFrameNanos = 0L
    private var lastFingerMoveAt = 0L
    private var scrollFramePosted = false
    private class ScrollSample(val t: Long, val dx: Float, val dy: Float)
    private val samples = ArrayDeque<ScrollSample>()
    private var pageTarget: AccessibilityNodeInfo? = null
    private var pageAccumulator = 0f
    private var lastPageAt = 0L

    override fun onServiceConnected() {
        super.onServiceConnected()
        settings = MouseSettings(this)
        finger = TouchStream(this, main)
        touchSlop = ViewConfiguration.get(this).scaledTouchSlop.toFloat()
        launcherPackages = findLaunchers()
        instance = this
        createOverlay()
        BridgeRepository.setAccessibilityRunning(true)
    }

    override fun onUnbind(intent: Intent?): Boolean {
        teardown()
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        teardown()
        super.onDestroy()
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        val e = event ?: return
        when (e.eventType) {
            AccessibilityEvent.TYPE_VIEW_CLICKED -> {
                val label = (e.text.joinToString(" ").ifBlank { e.contentDescription?.toString().orEmpty() }).trim()
                if (label.equals(getString(android.R.string.copy), ignoreCase = true) ||
                    label.equals(getString(android.R.string.cut), ignoreCase = true) ||
                    label.equals("Copy", ignoreCase = true) || label.equals("Cut", ignoreCase = true)
                ) {
                    ClipboardBridge.scheduleProbe(this)
                }
            }
            AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED -> {
                val cls = e.className?.toString().orEmpty()
                if (e.packageName?.toString() == "com.android.systemui" && cls.contains("clipboard", ignoreCase = true)) {
                    ClipboardBridge.scheduleProbe(this)
                }
            }
        }
    }

    override fun onInterrupt() = Unit

    private fun teardown() {
        if (instance === this) instance = null
        if (::finger.isInitialized) finger.cancel()
        BridgeRepository.setAccessibilityRunning(false)
        overlay?.let { v -> runCatching { getSystemService(WindowManager::class.java).removeView(v) } }
        overlay = null
        cursor = null
    }

    private fun createOverlay() {
        if (overlay != null) return
        val wm = getSystemService(WindowManager::class.java)
        val lp = WindowManager.LayoutParams(
            WindowManager.LayoutParams.MATCH_PARENT,
            WindowManager.LayoutParams.MATCH_PARENT,
            WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
            WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE or WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
                WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS or WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,
            PixelFormat.TRANSLUCENT,
        ).apply {
            gravity = Gravity.TOP or Gravity.START
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS
                fitInsetsTypes = 0
            } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            }
            title = "CursorBridge cursor"
        }
        val frame = FrameLayout(this)
        val c = CursorView(this).apply { visibility = View.INVISIBLE }
        frame.addView(c, FrameLayout.LayoutParams(c.sizePx, c.heightPx))
        try {
            wm.addView(frame, lp)
            overlay = frame
            cursor = c
        } catch (e: RuntimeException) {
            BridgeRepository.updateState { it.copy(message = "Could not show the cursor: ${e.message}") }
        }
    }

    fun onPointer(x: Float, y: Float, visible: Boolean) {
        latestX = x
        latestY = y
        latestVisible = visible
        if (movePending.compareAndSet(false, true)) main.post(applyMove)
    }

    private val applyMove = Runnable {
        movePending.set(false)
        val c = cursor ?: return@Runnable
        val x = clampX(latestX)
        val y = clampY(latestY)
        main.removeCallbacks(autoHide)
        if (!latestVisible) {
            c.visibility = View.INVISIBLE
            releaseEverything()
            return@Runnable
        }
        overlay?.getLocationOnScreen(origin)
        c.translationX = x - origin[0] - c.hotspotX
        c.translationY = y - origin[1] - c.hotspotY
        c.visibility = View.VISIBLE
        if (settings.autoHideCursor) main.postDelayed(autoHide, AUTO_HIDE_MS)

        if (leftHeld) leftMove(x, y)
    }

    private val autoHide = Runnable { if (!leftHeld) cursor?.visibility = View.INVISIBLE }

    fun onButton(m: PointerButton) {
        main.post { handleButton(m) }
    }

    private fun handleButton(m: PointerButton) {
        val x = clampX(m.x)
        val y = clampY(m.y)
        when (m.button) {
            MouseButton.LEFT -> if (m.down) leftDown(x, y) else leftUp(x, y)
            MouseButton.RIGHT -> if (m.down) rightClick(x, y)
            MouseButton.MIDDLE -> if (m.down) performGlobalAction(GLOBAL_ACTION_HOME)
            MouseButton.BACK -> if (m.down) performGlobalAction(GLOBAL_ACTION_BACK)
            MouseButton.FORWARD -> Unit
        }
    }

    // Right click opens the text menu on a field and goes Back elsewhere
    private fun rightClick(x: Float, y: Float) {
        if (leftHeld) return
        val field = textFieldAt(x, y)
        if (field == null) {
            performGlobalAction(GLOBAL_ACTION_BACK)
            return
        }
        endScroll()
        if (field.isFocused) {
            showTextMenu(x, y)
        } else {
            oneShotTap(x, y)
            main.postDelayed({ showTextMenu(x, y) }, TEXT_FOCUS_SETTLE_MS)
        }
    }

    private fun showTextMenu(x: Float, y: Float) {
        if (leftHeld) return
        val node = focusedEditable() ?: textFieldAt(x, y)
        val longClickable = node != null && runCatching {
            node.isLongClickable || node.actionList.any { it.id == AccessibilityNodeInfo.ACTION_LONG_CLICK }
        }.getOrDefault(false)
        val done = longClickable && runCatching { node!!.performAction(AccessibilityNodeInfo.ACTION_LONG_CLICK) }.getOrDefault(false)
        if (!done) longPressGesture(x, y)
    }

    private fun longPressGesture(x: Float, y: Float) {
        val hold = ViewConfiguration.getLongPressTimeout().toLong() + TEXT_MENU_EXTRA_MS
        finger.down(x, y)
        main.postDelayed({ if (finger.isHeld && !leftHeld) finger.up() }, hold)
    }

    private fun textFieldAt(x: Float, y: Float): AccessibilityNodeInfo? {
        val root = rootAt(x, y) ?: return null
        val px = x.toInt()
        val py = y.toInt()
        val r = Rect()
        var best: AccessibilityNodeInfo? = null
        var bestArea = Long.MAX_VALUE
        val stack = ArrayDeque<AccessibilityNodeInfo>()
        stack.addLast(root)
        var visited = 0
        while (stack.isNotEmpty() && visited < MAX_FIELD_SEARCH) {
            val n = stack.removeLast()
            visited++
            n.getBoundsInScreen(r)
            if (!r.contains(px, py)) continue
            val cls = n.className?.toString().orEmpty()
            if (n.isVisibleToUser && (n.isEditable || cls.endsWith("EditText"))) {
                val area = r.width().toLong() * r.height()
                if (area < bestArea) {
                    best = n
                    bestArea = area
                }
            }
            for (i in 0 until n.childCount) runCatching { n.getChild(i) }.getOrNull()?.let { stack.addLast(it) }
        }
        return best
    }

    private fun leftDown(x: Float, y: Float) {
        endScroll()
        leftHeld = true
        dragging = false
        downX = x
        downY = y
        downAt = SystemClock.uptimeMillis()
        charBoxes = null
        selFocus = -1
        textNode = if (settings.dragSelectsText) editableAt(x, y) else null
        leftMode = if (textNode != null) LeftMode.EDIT_TEXT else LeftMode.TOUCH
        if (leftMode == LeftMode.TOUCH) {
            touchPending = true
            main.postDelayed(startTouch, TOUCH_DECIDE_MS)
        }
    }

    private val startTouch = Runnable {
        if (!touchPending) return@Runnable
        touchPending = false
        finger.down(downX, downY)
        finger.moveTo(clampX(latestX), clampY(latestY))
    }

    private fun oneShotTap(x: Float, y: Float) {
        if (finger.isActive) {
            finger.tap(x, y)
            return
        }
        val stroke = GestureDescription.StrokeDescription(Path().apply { moveTo(x, y) }, 0, TAP_MS)
        runCatching { dispatchGesture(GestureDescription.Builder().addStroke(stroke).build(), null, null) }
    }

    private fun leftMove(x: Float, y: Float) {
        if (leftMode == LeftMode.TOUCH) {
            if (touchPending) {
                if (hypot(x - downX, y - downY) <= touchSlop) return
                main.removeCallbacks(startTouch)
                startTouch.run()
            }
            finger.moveTo(x, y)
            return
        }
        if (!dragging && hypot(x - downX, y - downY) > touchSlop * TEXT_DRAG_SLOP_FACTOR) {
            dragging = true
            startSelection()
        }
        if (dragging) selectTo(x, y)
    }

    private fun startSelection() {
        val node = textNode
        val boxes = node?.let { characterBoxes(it) }
        val anchor = boxes?.let { indexAt(it, downX, downY) }
        if (node == null || boxes == null || anchor == null) {
            leftMode = LeftMode.TOUCH
            finger.down(downX, downY)
            return
        }
        charBoxes = boxes
        selAnchor = anchor
        node.performAction(AccessibilityNodeInfo.ACTION_FOCUS)
        setSelection(node, anchor, anchor)
    }

    private fun selectTo(x: Float, y: Float) {
        if (leftMode == LeftMode.TOUCH) {
            finger.moveTo(x, y)
            return
        }
        val node = textNode ?: return
        val boxes = charBoxes ?: return
        val focus = indexAt(boxes, x, y) ?: return
        if (focus == selFocus) return
        selFocus = focus
        setSelection(node, minOf(selAnchor, focus), maxOf(selAnchor, focus))
    }

    private fun leftUp(x: Float, y: Float) {
        leftHeld = false
        when {
            leftMode == LeftMode.TOUCH && touchPending -> {
                touchPending = false
                main.removeCallbacks(startTouch)
                oneShotTap(downX, downY)
            }
            leftMode == LeftMode.TOUCH -> {
                finger.moveTo(x, y)
                finger.up()
            }
            dragging -> selectTo(x, y)
            SystemClock.uptimeMillis() - downAt >= LONG_CLICK_MS -> longPress(downX, downY)
            else -> finger.tap(downX, downY)
        }
        textNode = null
        charBoxes = null
    }

    private fun longPress(x: Float, y: Float) {
        if (finger.isActive) return
        val stroke = GestureDescription.StrokeDescription(Path().apply { moveTo(x, y) }, 0, LONG_PRESS_MS)
        runCatching { dispatchGesture(GestureDescription.Builder().addStroke(stroke).build(), null, null) }
    }

    private fun editableAt(x: Float, y: Float): AccessibilityNodeInfo? {
        val root = rootAt(x, y) ?: return null
        return nodesAt(root, x, y).lastOrNull { it.isEditable }
    }

    private fun characterBoxes(node: AccessibilityNodeInfo): Array<RectF?>? {
        val key = AccessibilityNodeInfo.EXTRA_DATA_TEXT_CHARACTER_LOCATION_KEY
        if (node.isShowingHintText) return emptyArray()
        val length = minOf(node.text?.length ?: 0, MAX_SELECT_CHARS)
        if (length == 0) return emptyArray()
        if (!node.availableExtraData.contains(key)) return null
        val args = Bundle().apply {
            putInt(AccessibilityNodeInfo.EXTRA_DATA_TEXT_CHARACTER_LOCATION_ARG_START_INDEX, 0)
            putInt(AccessibilityNodeInfo.EXTRA_DATA_TEXT_CHARACTER_LOCATION_ARG_LENGTH, length)
        }
        if (!node.refreshWithExtraData(key, args)) return null
        @Suppress("DEPRECATION")
        val raw = node.extras.getParcelableArray(key) ?: return null
        return Array(raw.size) { raw[it] as? RectF }
    }

    private fun indexAt(boxes: Array<RectF?>, x: Float, y: Float): Int? {
        if (boxes.isEmpty()) return 0
        var best = -1
        var bestScore = Float.MAX_VALUE
        for (i in boxes.indices) {
            val r = boxes[i] ?: continue
            val dy = when {
                y < r.top -> r.top - y
                y > r.bottom -> y - r.bottom
                else -> 0f
            }
            val dx = when {
                x < r.left -> r.left - x
                x > r.right -> x - r.right
                else -> 0f
            }
            val score = dy * 10_000f + dx
            if (score < bestScore) {
                bestScore = score
                best = i
            }
        }
        if (best < 0) return null
        val r = boxes[best]!!
        return if (x > r.centerX()) best + 1 else best
    }

    private fun releaseEverything() {
        if (leftHeld) {
            leftHeld = false
            touchPending = false
            main.removeCallbacks(startTouch)
            if (finger.isActive) finger.up()
            textNode = null
            charBoxes = null
        }
        endScroll()
    }

    fun onScroll(m: PointerScroll) {
        main.post { handleScroll(m) }
    }

    private fun handleScroll(m: PointerScroll) {
        if (leftHeld) return
        val x = clampX(m.x)
        val y = clampY(m.y)
        if (scrollMode == ScrollMode.NONE) {
            val touchpad = isFractional(m.dx) || isFractional(m.dy)
            val wantsPager = settings.wheelTurnsPages && (touchpad || (m.dy != 0f && abs(m.dy) >= abs(m.dx)))
            var pager = if (wantsPager) pagerAt(x, y) else null
            if (pager != null && touchpad && abs(m.dy) > abs(m.dx) &&
                !isLauncher(rootAt(x, y))
            ) pager = null
            if (pager != null) {
                scrollMode = ScrollMode.PAGES
                pagesByTouchpad = touchpad
                pageTurnedThisSwipe = false
                pageTarget = pager.node
                pageAccumulator = 0f
            } else {
                beginStream(x, y, vertical = abs(m.dy) >= abs(m.dx))
            }
        }
        if (scrollMode == ScrollMode.PAGES) {
            main.removeCallbacks(scrollIdle)
            main.postDelayed(scrollIdle, if (pagesByTouchpad) TOUCHPAD_SWIPE_GAP_MS else SCROLL_IDLE_MS)
            if (pagesByTouchpad) touchpadPageSwipe(m.dx, m.dy, y) else pageScroll(m.dy)
            return
        }
        streamInput(m.dx, m.dy)
    }

    private fun beginStream(x: Float, y: Float, vertical: Boolean) {
        scrollMode = ScrollMode.STREAM
        scrollStarted = false
        scrollVertical = vertical
        scrollCursorX = x
        scrollCursorY = y
        pendX = 0f
        pendY = 0f
        debtX = 0f
        debtY = 0f
        precise = false
        coasting = false
        samples.clear()
        burstStartAt = SystemClock.uptimeMillis()
        lastFrameNanos = 0L
        computeScrollArea(x, y, vertical)
    }

    // Wheel and touchpad deltas become eased finger movement
    private fun streamInput(dx: Float, dy: Float) {
        val now = SystemClock.uptimeMillis()
        val h = screenSize().second
        val notch = NOTCH_FRACTION * h * settings.scrollSpeed
        val fx = -dx * notch
        val fy = dy * notch
        if (isFractional(dx) || isFractional(dy)) precise = true
        val (rx, dbx) = payDebt(fx, debtX)
        val (ry, dby) = payDebt(fy, debtY)
        debtX = dbx
        debtY = dby
        pendX += rx
        pendY += ry
        samples.addLast(ScrollSample(now, fx, fy))
        while (samples.size > 1 && now - samples.first().t > SAMPLE_KEEP_MS) samples.removeFirst()
        lastInputAt = now
        scheduleScrollFrame()
    }

    private fun isFractional(v: Float): Boolean = v != 0f && abs(v - Math.round(v)) > 0.001f

    private fun payDebt(d: Float, debt: Float): Pair<Float, Float> = when {
        debt == 0f || d == 0f -> d to debt
        sign(d) != sign(debt) -> d to 0f
        abs(d) >= abs(debt) -> (d - debt) to 0f
        else -> 0f to (debt - d)
    }

    private fun touchpadVelocity(): Pair<Float, Float> {
        if (samples.isEmpty()) return 0f to 0f
        val window = min(VELOCITY_WINDOW_MS, lastInputAt - burstStartAt + FRAME_MS.toLong()).coerceAtLeast(FRAME_MS.toLong())
        var sx = 0f
        var sy = 0f
        for (s in samples) {
            if (lastInputAt - s.t < window) {
                sx += s.dx
                sy += s.dy
            }
        }
        return sx / window to sy / window
    }

    private fun scheduleScrollFrame() {
        if (scrollFramePosted) return
        scrollFramePosted = true
        Choreographer.getInstance().postFrameCallback(scrollFrame)
    }

    private val scrollFrame = Choreographer.FrameCallback { t ->
        scrollFramePosted = false
        scrollTick(t)
    }

    private fun scrollTick(frameNanos: Long) {
        if (scrollMode != ScrollMode.STREAM) return
        val dt = if (lastFrameNanos == 0L) FRAME_MS else ((frameNanos - lastFrameNanos) / 1_000_000f).coerceIn(1f, 50f)
        lastFrameNanos = frameNanos
        val now = SystemClock.uptimeMillis()
        val idle = now - lastInputAt

        if (scrollStarted && !finger.isHeld) scrollStarted = false
        if (!scrollStarted) {
            val nothingLeft = abs(pendX) < 0.5f && abs(pendY) < 0.5f
            if (nothingLeft && idle > idleLimit()) return endStream(liftFinger = false)
            if (finger.isActive || nothingLeft) return scheduleScrollFrame()
            grip()
        }

        val ease = 1f - Math.pow((1f - if (precise) PRECISE_EASE else WHEEL_EASE).toDouble(), (dt / FRAME_MS).toDouble()).toFloat()
        var stepX = if (abs(pendX) < 0.5f) pendX else pendX * ease
        var stepY = if (abs(pendY) < 0.5f) pendY else pendY * ease
        pendX -= stepX
        pendY -= stepY

        val settled = abs(pendX) < 1f && abs(pendY) < 1f
        val (vx, vy) = if (precise) touchpadVelocity() else (0f to 0f)
        val fast = precise && settings.touchpadFling && hypot(vx, vy) * 1000f >= flingMinPxPerSec()
        var flingNow = false
        if (fast && settled) {
            if (idle > FLING_DECIDE_MS) flingNow = coasting
            val cx = vx * dt
            val cy = vy * dt
            stepX += cx
            stepY += cy
            debtX += cx
            debtY += cy
            coasting = true
        } else {
            coasting = false
        }

        if (abs(stepX) + abs(stepY) > 0.3f) lastFingerMoveAt = now
        if (now - lastFingerMoveAt > STILL_LIFT_MS) {
            finger.up(still = true)
            scrollStarted = false
            return scheduleScrollFrame()
        }

        scrollOffX += stepX
        scrollOffY += stepY
        val tx = scrollOriginX + scrollOffX
        val ty = scrollOriginY + scrollOffY
        val a = scrollArea
        if (tx < a.left || tx > a.right || ty < a.top || ty > a.bottom) {
            val cx = tx.coerceIn(a.left, a.right)
            val cy = ty.coerceIn(a.top, a.bottom)
            finger.moveTo(cx, cy)
            if (coasting) {
                finger.up()
                return endStream(liftFinger = false)
            }
            pendX += tx - cx
            pendY += ty - cy
            finger.up(still = true)
            scrollStarted = false
            return scheduleScrollFrame()
        }
        finger.moveTo(tx, ty)

        if (flingNow) {
            finger.up()
            return endStream(liftFinger = false)
        }
        if (settled && !coasting && idle > idleLimit()) return endStream(liftFinger = true)
        scheduleScrollFrame()
    }

    private fun idleLimit(): Long = if (precise) PRECISE_IDLE_MS else WHEEL_IDLE_MS

    private fun flingMinPxPerSec(): Float = FLING_MIN_SCREENS_PER_SEC * screenSize().second

    private fun grip() {
        val a = scrollArea
        val dirX = sign(if (pendX != 0f) pendX else samples.lastOrNull()?.dx ?: 0f)
        val dirY = sign(if (pendY != 0f) pendY else samples.lastOrNull()?.dy ?: 0f)
        val gx = a.width() * GRIP_INSET
        val gy = a.height() * GRIP_INSET
        val (_, h) = screenSize()
        val topLimit = max(a.top + gy, h * GRIP_MIN)
        val bottomLimit = min(a.bottom - gy, h * GRIP_MAX)
        val cursorX = scrollCursorX.coerceIn(a.left + gx, a.right - gx)
        val cursorY = scrollCursorY.coerceIn(min(topLimit, bottomLimit), max(topLimit, bottomLimit))
        if (scrollVertical) {
            scrollOriginX = cursorX
            scrollOriginY = when {
                dirY > 0 -> topLimit
                dirY < 0 -> bottomLimit
                else -> cursorY
            }
        } else {
            scrollOriginY = cursorY
            val (w, _) = screenSize()
            val leftLimit = max(a.left + gx, w * SIDE_GRIP_MIN)
            val rightLimit = min(a.right - gx, w * (1f - SIDE_GRIP_MIN))
            scrollOriginX = when {
                dirX > 0 -> leftLimit
                dirX < 0 -> rightLimit
                else -> cursorX.coerceIn(min(leftLimit, rightLimit), max(leftLimit, rightLimit))
            }
        }
        scrollOffX = if (!scrollVertical && dirX != 0f) dirX * touchSlop * 1.2f else 0f
        scrollOffY = if (scrollVertical && dirY != 0f) dirY * touchSlop * 1.2f else 0f
        finger.down(scrollOriginX, scrollOriginY, hold = FRAME_MS.toLong())
        lastFingerMoveAt = SystemClock.uptimeMillis()
        scrollStarted = true
    }

    private fun computeScrollArea(x: Float, y: Float, vertical: Boolean) {
        val (w, h) = screenSize()
        val screen = RectF(w * EDGE_MIN, h * EDGE_MIN, w * EDGE_MAX, h * EDGE_MAX)
        scrollArea.set(screen)
        val root = rootAt(x, y) ?: return
        val r = Rect()
        val upDown = setOf(
            AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_UP.id,
            AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_DOWN.id,
        )
        val leftRight = setOf(
            AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_LEFT.id,
            AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_RIGHT.id,
        )
        for (n in nodesAt(root, x, y).asReversed()) {
            if (!n.isScrollable) continue
            val ids = runCatching { n.actionList.map { it.id }.toSet() }.getOrDefault(emptySet())
            n.getBoundsInScreen(r)
            val big = if (vertical) r.height() >= h * MIN_AREA_FRACTION else r.width() >= w * MIN_AREA_FRACTION
            val along = if (vertical) ids.any { it in upDown } else ids.any { it in leftRight }
            val across = if (vertical) ids.any { it in leftRight } && ids.none { it in upDown } else ids.any { it in upDown } && ids.none { it in leftRight }
            if (across || !(along || big)) continue
            val area = RectF(r)
            if (area.intersect(screen) && (if (vertical) area.height() else area.width()) >= (if (vertical) h else w) * MIN_AREA_FRACTION) {
                scrollArea.set(area)
            }
            return
        }
    }

    private fun endStream(liftFinger: Boolean) {
        if (liftFinger && scrollStarted && finger.isHeld) finger.up(still = true)
        if (scrollFramePosted) {
            Choreographer.getInstance().removeFrameCallback(scrollFrame)
            scrollFramePosted = false
        }
        scrollMode = ScrollMode.NONE
        scrollStarted = false
        coasting = false
        pendX = 0f
        pendY = 0f
        debtX = 0f
        debtY = 0f
        samples.clear()
        lastFrameNanos = 0L
    }

    // One touchpad flick on a pager turns exactly one page
    private fun touchpadPageSwipe(dx: Float, dy: Float, y: Float) {
        if (pageTurnedThisSwipe) return
        pageAccumulator += dx - dy
        if (abs(pageAccumulator) < TOUCHPAD_PAGE_THRESHOLD) return
        pageTurnedThisSwipe = true
        val now = SystemClock.uptimeMillis()
        if (now - lastPageAt < PAGE_SETTLE_MS) return
        lastPageAt = now
        val forward = pageAccumulator > 0
        val node = pageTarget
        val action = if (forward) AccessibilityNodeInfo.ACTION_SCROLL_FORWARD else AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD
        val supported = node != null && runCatching { node.actionList.any { it.id == action } }.getOrDefault(false)
        if (supported && runCatching { node!!.performAction(action) }.getOrDefault(false)) return
        pageSwipe(forward, y)
    }

    private fun pageSwipe(forward: Boolean, y: Float) {
        if (finger.isActive) return
        val (w, h) = screenSize()
        val sy = y.coerceIn(h * 0.25f, h * 0.75f)
        val from = if (forward) w * 0.75f else w * 0.25f
        val to = if (forward) w * 0.25f else w * 0.75f
        val stroke = GestureDescription.StrokeDescription(Path().apply { moveTo(from, sy); lineTo(to, sy) }, 0, PAGE_SWIPE_MS)
        runCatching { dispatchGesture(GestureDescription.Builder().addStroke(stroke).build(), null, null) }
    }

    private fun pageScroll(dy: Float) {
        pageAccumulator += dy
        val now = SystemClock.uptimeMillis()
        if (abs(pageAccumulator) < 1f || now - lastPageAt < PAGE_INTERVAL_MS) return
        val forward = pageAccumulator < 0
        pageAccumulator = 0f
        lastPageAt = now
        val node = pageTarget
        val ok = node != null && runCatching {
            node.performAction(
                if (forward) AccessibilityNodeInfo.ACTION_SCROLL_FORWARD else AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD,
            )
        }.getOrDefault(false)
        if (!ok) pageFlick(forward)
    }

    private fun pageFlick(forward: Boolean) {
        if (finger.isActive) return
        val (w, h) = screenSize()
        val y = h * 0.5f
        val from = if (forward) w * 0.8f else w * 0.2f
        val to = if (forward) w * 0.2f else w * 0.8f
        val stroke = GestureDescription.StrokeDescription(Path().apply { moveTo(from, y); lineTo(to, y) }, 0, 140)
        runCatching { dispatchGesture(GestureDescription.Builder().addStroke(stroke).build(), null, null) }
    }

    private val scrollIdle = Runnable { endScroll() }

    private fun endScroll() {
        main.removeCallbacks(scrollIdle)
        if (scrollMode == ScrollMode.STREAM) endStream(liftFinger = true)
        scrollMode = ScrollMode.NONE
        scrollStarted = false
        pageTarget = null
        pagesByTouchpad = false
        pageTurnedThisSwipe = false
    }

    private class PageTarget(val node: AccessibilityNodeInfo?)

    // Needs the home intent query in the manifest on Android 11 and newer
    private fun findLaunchers(): Set<String> = runCatching {
        val home = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_HOME)
        val all = packageManager.queryIntentActivities(home, PackageManager.MATCH_ALL).map { it.activityInfo.packageName }
        val default = packageManager.resolveActivity(home, PackageManager.MATCH_DEFAULT_ONLY)?.activityInfo?.packageName
        (all + listOfNotNull(default)).filter { it != "android" }.toSet()
    }.getOrDefault(emptySet())

    private fun isLauncher(root: AccessibilityNodeInfo?): Boolean {
        val pkg = root?.packageName?.toString() ?: return false
        if (pkg in launcherPackages) return true
        val now = SystemClock.uptimeMillis()
        if (now - launchersCheckedAt < LAUNCHER_RECHECK_MS) return false
        launchersCheckedAt = now
        launcherPackages = findLaunchers()
        return pkg in launcherPackages
    }

    private fun pagerAt(x: Float, y: Float): PageTarget? {
        val root = rootAt(x, y) ?: return null
        val chain = nodesAt(root, x, y)
        var undecided: AccessibilityNodeInfo? = null
        for (n in chain.asReversed()) {
            if (!n.isScrollable) continue
            val ids = n.actionList.map { it.id }.toSet()
            val vertical = AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_UP.id in ids ||
                AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_DOWN.id in ids ||
                n.collectionInfo?.let { it.rowCount > 1 && it.columnCount <= 1 } == true
            val cls = n.className?.toString().orEmpty()
            val horizontal = AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_LEFT.id in ids ||
                AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_RIGHT.id in ids ||
                n.collectionInfo?.let { it.rowCount <= 1 && it.columnCount > 1 } == true ||
                cls.contains("Pager") || cls.contains("PagedView") || cls.contains("Workspace")
            if (horizontal && !vertical) return PageTarget(n)
            if (vertical) return null
            if (undecided == null) undecided = n
        }
        return if (isLauncher(root)) PageTarget(undecided) else null
    }

    private fun rootAt(x: Float, y: Float): AccessibilityNodeInfo? {
        val r = Rect()
        val list = runCatching { windows }.getOrNull().orEmpty()
        for (w in list.sortedByDescending { it.layer }) {
            if (w.type == AccessibilityWindowInfo.TYPE_ACCESSIBILITY_OVERLAY) continue
            w.getBoundsInScreen(r)
            if (r.contains(x.toInt(), y.toInt())) {
                val root = runCatching { w.root }.getOrNull()
                if (root != null) return root
            }
        }
        return rootInActiveWindow
    }

    private fun nodesAt(root: AccessibilityNodeInfo, x: Float, y: Float): List<AccessibilityNodeInfo> {
        val chain = arrayListOf(root)
        val r = Rect()
        val px = x.toInt()
        val py = y.toInt()
        var node = root
        repeat(MAX_DEPTH) {
            var next: AccessibilityNodeInfo? = null
            for (i in node.childCount - 1 downTo 0) {
                val c = runCatching { node.getChild(i) }.getOrNull() ?: continue
                if (!c.isVisibleToUser) continue
                c.getBoundsInScreen(r)
                if (r.contains(px, py)) {
                    next = c
                    break
                }
            }
            val n = next ?: return chain
            chain += n
            node = n
        }
        return chain
    }

    private fun screenSize(): Pair<Float, Float> {
        val d = BridgeRepository.display.value
        if (d != null && d.widthPx > 0) return d.widthPx.toFloat() to d.heightPx.toFloat()
        val m = resources.displayMetrics
        return m.widthPixels.toFloat() to m.heightPixels.toFloat()
    }

    private fun clampX(x: Float): Float = x.coerceIn(0f, screenSize().first - 1f)

    private fun clampY(y: Float): Float = y.coerceIn(0f, screenSize().second - 1f)

    fun onText(text: String) {
        main.post { typeText(text) }
    }

    fun onKey(k: KeyPress) {
        main.post { handleKey(k) }
    }

    private fun typeText(text: String) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && Api33.commit(this, text)) return
        val node = focusedEditable() ?: return
        replaceSelection(node, text, 0, 0)
    }

    private fun handleKey(k: KeyPress) {
        val vk = k.virtualKey
        val noMods = !k.ctrl && !k.alt && !k.meta

        when {
            vk == KeyMapper.VK_ESCAPE && noMods -> { performGlobalAction(GLOBAL_ACTION_BACK); return }
            vk == KeyMapper.VK_BROWSER_BACK -> { performGlobalAction(GLOBAL_ACTION_BACK); return }
            vk == KeyMapper.VK_BROWSER_HOME -> { performGlobalAction(GLOBAL_ACTION_HOME); return }
            vk == KeyMapper.VK_TAB && k.alt -> { performGlobalAction(GLOBAL_ACTION_RECENTS); return }
            k.meta && vk == 'D'.code -> { performGlobalAction(GLOBAL_ACTION_HOME); return }
            k.meta && vk == 'N'.code -> { performGlobalAction(GLOBAL_ACTION_NOTIFICATIONS); return }
            k.meta && vk == KeyMapper.VK_TAB -> { performGlobalAction(GLOBAL_ACTION_RECENTS); return }
        }

        if (k.ctrl && !k.alt && !k.meta) {
            val action = when (vk) {
                'A'.code -> android.R.id.selectAll
                'C'.code -> android.R.id.copy
                'X'.code -> android.R.id.cut
                'V'.code -> android.R.id.paste
                else -> 0
            }
            if (action != 0) {
                contextAction(action)
                if (action == android.R.id.copy || action == android.R.id.cut) {
                    ClipboardBridge.scheduleProbe(this)
                }
                return
            }
        }

        val keyCode = KeyMapper.toAndroid(vk) ?: return
        if (KeyMapper.isMediaOrVolume(keyCode)) {
            val audio = getSystemService(AudioManager::class.java)
            val now = SystemClock.uptimeMillis()
            audio.dispatchMediaKeyEvent(KeyEvent(now, now, KeyEvent.ACTION_DOWN, keyCode, 0))
            audio.dispatchMediaKeyEvent(KeyEvent(now, now, KeyEvent.ACTION_UP, keyCode, 0))
            return
        }
        val meta = KeyMapper.metaState(k)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && Api33.sendKey(this, keyCode, meta)) return
        fallbackKey(keyCode)
    }

    private fun contextAction(id: Int) {
        val node = focusedEditable()
        val emptySelection = node == null || node.textSelectionStart < 0 || node.textSelectionStart == node.textSelectionEnd
        if ((id == android.R.id.copy || id == android.R.id.cut) && emptySelection && clickMenuButton(id)) return
        if (node != null) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && Api33.contextMenu(this, id)) return
            val done = when (id) {
                android.R.id.copy -> node.performAction(AccessibilityNodeInfo.ACTION_COPY)
                android.R.id.cut -> node.performAction(AccessibilityNodeInfo.ACTION_CUT)
                android.R.id.paste -> node.performAction(AccessibilityNodeInfo.ACTION_PASTE)
                android.R.id.selectAll -> {
                    setSelection(node, 0, currentText(node).length)
                    true
                }
                else -> false
            }
            if (done) return
        }
        if (clickMenuButton(id)) return
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) Api33.contextMenu(this, id)
    }

    private fun clickMenuButton(id: Int): Boolean {
        val labels = when (id) {
            android.R.id.copy -> listOf(getString(android.R.string.copy), "Copy", "Copy text", "Copy message")
            android.R.id.cut -> listOf(getString(android.R.string.cut), "Cut")
            android.R.id.paste -> listOf(getString(android.R.string.paste), "Paste")
            android.R.id.selectAll -> listOf(getString(android.R.string.selectAll), "Select all")
            else -> return false
        }.distinct()
        val list = runCatching { windows }.getOrNull().orEmpty()
        for (w in list.sortedByDescending { it.layer }) {
            if (w.type == AccessibilityWindowInfo.TYPE_ACCESSIBILITY_OVERLAY) continue
            val root = runCatching { w.root }.getOrNull() ?: continue
            for (label in labels) {
                val hits = runCatching { root.findAccessibilityNodeInfosByText(label) }.getOrNull().orEmpty()
                for (n in hits) {
                    val text = (n.text ?: n.contentDescription)?.toString()?.trim() ?: continue
                    if (!text.equals(label, ignoreCase = true) || !n.isVisibleToUser) continue
                    var target: AccessibilityNodeInfo? = n
                    while (target != null && !target.isClickable) target = target.parent
                    if (target?.performAction(AccessibilityNodeInfo.ACTION_CLICK) == true) return true
                }
            }
        }
        return false
    }

    private fun fallbackKey(keyCode: Int) {
        val node = focusedEditable() ?: return
        val text = currentText(node)
        val (s, e) = selection(node, text)
        when (keyCode) {
            KeyEvent.KEYCODE_DEL -> replaceSelection(node, "", 1, 0)
            KeyEvent.KEYCODE_FORWARD_DEL -> replaceSelection(node, "", 0, 1)
            KeyEvent.KEYCODE_ENTER -> if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                node.performAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_IME_ENTER.id)
            } else {
                replaceSelection(node, "\n", 0, 0)
            }
            KeyEvent.KEYCODE_TAB -> replaceSelection(node, "\t", 0, 0)
            KeyEvent.KEYCODE_SPACE -> replaceSelection(node, " ", 0, 0)
            KeyEvent.KEYCODE_DPAD_LEFT -> {
                val p = if (s == e) max(0, s - 1) else s
                setSelection(node, p, p)
            }
            KeyEvent.KEYCODE_DPAD_RIGHT -> {
                val p = if (s == e) min(text.length, e + 1) else e
                setSelection(node, p, p)
            }
            KeyEvent.KEYCODE_MOVE_HOME -> setSelection(node, 0, 0)
            KeyEvent.KEYCODE_MOVE_END -> setSelection(node, text.length, text.length)
        }
    }

    private fun focusedEditable(): AccessibilityNodeInfo? =
        rootInActiveWindow?.findFocus(AccessibilityNodeInfo.FOCUS_INPUT)?.takeIf { it.isEditable }

    private fun currentText(n: AccessibilityNodeInfo): String = if (n.isShowingHintText) "" else n.text?.toString() ?: ""

    private fun selection(n: AccessibilityNodeInfo, text: String): Pair<Int, Int> {
        var s = n.textSelectionStart
        var e = n.textSelectionEnd
        if (s < 0 || e < 0 || s > text.length || e > text.length) {
            s = text.length
            e = text.length
        }
        return min(s, e) to max(s, e)
    }

    private fun replaceSelection(n: AccessibilityNodeInfo, insert: String, deleteBefore: Int, deleteAfter: Int) {
        val text = currentText(n)
        var (start, end) = selection(n, text)
        if (start == end) {
            start = max(0, start - deleteBefore)
            end = min(text.length, end + deleteAfter)
        }
        val updated = text.substring(0, start) + insert + text.substring(end)
        n.performAction(
            AccessibilityNodeInfo.ACTION_SET_TEXT,
            Bundle().apply { putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, updated) },
        )
        val caret = start + insert.length
        setSelection(n, caret, caret)
    }

    private fun setSelection(n: AccessibilityNodeInfo, start: Int, end: Int) {
        n.performAction(
            AccessibilityNodeInfo.ACTION_SET_SELECTION,
            Bundle().apply {
                putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, start)
                putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, end)
            },
        )
    }

    @RequiresApi(Build.VERSION_CODES.TIRAMISU)
    private object Api33 {
        fun commit(s: AccessibilityService, text: String): Boolean {
            val ic = s.inputMethod?.currentInputConnection ?: return false
            ic.commitText(text, 1, null)
            return true
        }

        fun sendKey(s: AccessibilityService, keyCode: Int, meta: Int): Boolean {
            val ic = s.inputMethod?.currentInputConnection ?: return false
            val now = SystemClock.uptimeMillis()
            ic.sendKeyEvent(KeyEvent(now, now, KeyEvent.ACTION_DOWN, keyCode, 0, meta))
            ic.sendKeyEvent(KeyEvent(now, now, KeyEvent.ACTION_UP, keyCode, 0, meta))
            return true
        }

        fun contextMenu(s: AccessibilityService, id: Int): Boolean {
            val ic = s.inputMethod?.currentInputConnection ?: return false
            ic.performContextMenuAction(id)
            return true
        }
    }

    companion object {
        @Volatile var instance: CursorAccessibilityService? = null
            private set

        private const val LONG_PRESS_MS = 650L
        private const val TAP_MS = 40L
        private const val TOUCH_DECIDE_MS = 80L
        private const val LONG_CLICK_MS = 500L
        private const val TEXT_DRAG_SLOP_FACTOR = 2.5f
        private const val MAX_SELECT_CHARS = 5_000
        private const val AUTO_HIDE_MS = 3_000L
        private const val SCROLL_IDLE_MS = 160L
        private const val WHEEL_IDLE_MS = 110L
        private const val PRECISE_IDLE_MS = 90L
        private const val FLING_DECIDE_MS = 40L
        private const val FLING_MIN_SCREENS_PER_SEC = 0.8f
        private const val VELOCITY_WINDOW_MS = 64L
        private const val SAMPLE_KEEP_MS = 150L
        private const val FRAME_MS = 16.67f
        private const val WHEEL_EASE = 0.24f
        private const val PRECISE_EASE = 0.6f
        private const val GRIP_INSET = 0.06f
        private const val GRIP_MIN = 0.12f
        private const val GRIP_MAX = 0.88f
        private const val SIDE_GRIP_MIN = 0.16f
        private const val MIN_AREA_FRACTION = 0.3f
        private const val TOUCHPAD_PAGE_THRESHOLD = 0.35f
        private const val TOUCHPAD_SWIPE_GAP_MS = 180L
        private const val PAGE_SWIPE_MS = 160L
        private const val PAGE_SETTLE_MS = 450L
        private const val STILL_LIFT_MS = 220L
        private const val LAUNCHER_RECHECK_MS = 10_000L
        private const val TEXT_MENU_EXTRA_MS = 250L
        private const val TEXT_FOCUS_SETTLE_MS = 300L
        private const val MAX_FIELD_SEARCH = 3_000
        private const val PAGE_INTERVAL_MS = 350L
        private const val NOTCH_FRACTION = 0.065f
        private const val EDGE_MIN = 0.04f
        private const val EDGE_MAX = 0.96f
        private const val MAX_DEPTH = 40
    }
}

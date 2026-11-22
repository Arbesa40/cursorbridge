package dev.cursorbridge.android

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.util.AttributeSet
import android.view.View
import dev.cursorbridge.protocol.DeviceInfo

// Diagnostic view that draws the remote pointer position
class PointerTestView @JvmOverloads constructor(
    context: Context, attrs: AttributeSet? = null,
) : View(context, attrs) {
    private val frame = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE; strokeWidth = 2f; color = Color.rgb(0x26, 0x26, 0x26)
    }
    private val dot = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.WHITE }
    private val trail = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.WHITE }
    private val label = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.GRAY; textSize = 12f * resources.displayMetrics.scaledDensity
    }

    private var display: DeviceInfo? = null
    private val xs = FloatArray(TRAIL)
    private val ys = FloatArray(TRAIL)
    private var count = 0
    private var head = 0
    private val rect = RectF()

    fun setDisplay(info: DeviceInfo?) {
        display = info
        invalidate()
    }

    fun addSample(x: Float, y: Float) {
        xs[head] = x
        ys[head] = y
        head = (head + 1) % TRAIL
        if (count < TRAIL) count++
        postInvalidateOnAnimation()
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val info = display ?: return
        if (info.widthPx <= 0 || info.heightPx <= 0) return
        val pad = 8f * resources.displayMetrics.density
        val availW = width - 2 * pad
        val availH = height - 2 * pad - label.textSize * 1.5f
        val scale = minOf(availW / info.widthPx, availH / info.heightPx)
        val w = info.widthPx * scale
        val h = info.heightPx * scale
        rect.set((width - w) / 2f, pad, (width + w) / 2f, pad + h)
        canvas.drawRect(rect, frame)
        canvas.drawText(
            "${info.widthPx}×${info.heightPx} px · rotation ${info.rotation.code * 90}° · ${info.densityDpi} dpi",
            rect.left, rect.bottom + label.textSize * 1.3f, label,
        )
        val radius = 6f * resources.displayMetrics.density
        for (i in 0 until count) {
            val idx = (head - 1 - i + TRAIL) % TRAIL
            val px = rect.left + xs[idx].coerceIn(0f, info.widthPx.toFloat()) * scale
            val py = rect.top + ys[idx].coerceIn(0f, info.heightPx.toFloat()) * scale
            if (i == 0) {
                canvas.drawCircle(px, py, radius, dot)
            } else {
                trail.alpha = (160 * (1f - i.toFloat() / TRAIL)).toInt()
                canvas.drawCircle(px, py, radius * 0.5f, trail)
            }
        }
    }

    private companion object {
        const val TRAIL = 24
    }
}

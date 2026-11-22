package dev.cursorbridge.android

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.view.View

// Arrow pointer drawn in the accessibility overlay
class CursorView(context: Context) : View(context) {
    private val density = resources.displayMetrics.density
    private val pad = 2f * density
    val hotspotX: Float get() = pad
    val hotspotY: Float get() = pad

    private val arrow = Path().apply {
        val s = density
        moveTo(0f, 0f)
        lineTo(0f, 17f * s)
        lineTo(4.2f * s, 13f * s)
        lineTo(7.2f * s, 19.5f * s)
        lineTo(9.8f * s, 18.3f * s)
        lineTo(6.9f * s, 12f * s)
        lineTo(12.5f * s, 12f * s)
        close()
        offset(pad, pad)
    }
    private val fill = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.WHITE; style = Paint.Style.FILL }
    private val outline = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.BLACK; style = Paint.Style.STROKE; strokeWidth = 1.4f * density; strokeJoin = Paint.Join.ROUND
    }

    val sizePx: Int get() = (16f * density + 2 * pad).toInt() + 1
    val heightPx: Int get() = (22f * density + 2 * pad).toInt() + 1

    override fun onDraw(canvas: Canvas) {
        canvas.drawPath(arrow, fill)
        canvas.drawPath(arrow, outline)
    }
}

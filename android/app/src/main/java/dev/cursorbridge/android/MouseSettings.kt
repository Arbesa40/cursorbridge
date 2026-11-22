package dev.cursorbridge.android

import android.content.Context

// Mouse behaviour preferences for Basic mode
class MouseSettings(context: Context) {
    private val prefs = context.applicationContext.getSharedPreferences("mouse", Context.MODE_PRIVATE)

    var wheelTurnsPages: Boolean
        get() = prefs.getBoolean("wheel_pages", true)
        set(v) = prefs.edit().putBoolean("wheel_pages", v).apply()

    var scrollSpeed: Float
        get() = prefs.getFloat("scroll_speed", 1f)
        set(v) = prefs.edit().putFloat("scroll_speed", v).apply()

    var dragSelectsText: Boolean
        get() = prefs.getBoolean("drag_selects_text", true)
        set(v) = prefs.edit().putBoolean("drag_selects_text", v).apply()

    var touchpadFling: Boolean
        get() = prefs.getBoolean("touchpad_fling", true)
        set(v) = prefs.edit().putBoolean("touchpad_fling", v).apply()

    var autoHideCursor: Boolean
        get() = prefs.getBoolean("auto_hide", true)
        set(v) = prefs.edit().putBoolean("auto_hide", v).apply()
}

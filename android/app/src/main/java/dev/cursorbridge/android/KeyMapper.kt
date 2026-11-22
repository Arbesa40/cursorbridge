package dev.cursorbridge.android

import android.view.KeyEvent
import dev.cursorbridge.protocol.KeyPress

// Maps Windows virtual key codes to Android key codes
object KeyMapper {
    const val VK_BACK = 0x08
    const val VK_TAB = 0x09
    const val VK_RETURN = 0x0D
    const val VK_ESCAPE = 0x1B
    const val VK_SPACE = 0x20
    const val VK_BROWSER_BACK = 0xA6
    const val VK_BROWSER_HOME = 0xAC

    fun toAndroid(vk: Int): Int? = when (vk) {
        VK_BACK -> KeyEvent.KEYCODE_DEL
        VK_TAB -> KeyEvent.KEYCODE_TAB
        VK_RETURN -> KeyEvent.KEYCODE_ENTER
        VK_ESCAPE -> KeyEvent.KEYCODE_ESCAPE
        VK_SPACE -> KeyEvent.KEYCODE_SPACE
        0x21 -> KeyEvent.KEYCODE_PAGE_UP
        0x22 -> KeyEvent.KEYCODE_PAGE_DOWN
        0x23 -> KeyEvent.KEYCODE_MOVE_END
        0x24 -> KeyEvent.KEYCODE_MOVE_HOME
        0x25 -> KeyEvent.KEYCODE_DPAD_LEFT
        0x26 -> KeyEvent.KEYCODE_DPAD_UP
        0x27 -> KeyEvent.KEYCODE_DPAD_RIGHT
        0x28 -> KeyEvent.KEYCODE_DPAD_DOWN
        0x2D -> KeyEvent.KEYCODE_INSERT
        0x2E -> KeyEvent.KEYCODE_FORWARD_DEL
        in 0x30..0x39 -> KeyEvent.KEYCODE_0 + (vk - 0x30)
        in 0x41..0x5A -> KeyEvent.KEYCODE_A + (vk - 0x41)
        0x5D -> KeyEvent.KEYCODE_MENU
        in 0x60..0x69 -> KeyEvent.KEYCODE_NUMPAD_0 + (vk - 0x60)
        in 0x70..0x7B -> KeyEvent.KEYCODE_F1 + (vk - 0x70)
        0xAD -> KeyEvent.KEYCODE_VOLUME_MUTE
        0xAE -> KeyEvent.KEYCODE_VOLUME_DOWN
        0xAF -> KeyEvent.KEYCODE_VOLUME_UP
        0xB0 -> KeyEvent.KEYCODE_MEDIA_NEXT
        0xB1 -> KeyEvent.KEYCODE_MEDIA_PREVIOUS
        0xB2 -> KeyEvent.KEYCODE_MEDIA_STOP
        0xB3 -> KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE
        else -> null
    }

    fun isMediaOrVolume(keyCode: Int): Boolean = when (keyCode) {
        KeyEvent.KEYCODE_VOLUME_MUTE, KeyEvent.KEYCODE_VOLUME_DOWN, KeyEvent.KEYCODE_VOLUME_UP,
        KeyEvent.KEYCODE_MEDIA_NEXT, KeyEvent.KEYCODE_MEDIA_PREVIOUS, KeyEvent.KEYCODE_MEDIA_STOP,
        KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE -> true
        else -> false
    }

    fun metaState(k: KeyPress): Int {
        var meta = 0
        if (k.shift) meta = meta or KeyEvent.META_SHIFT_ON or KeyEvent.META_SHIFT_LEFT_ON
        if (k.ctrl) meta = meta or KeyEvent.META_CTRL_ON or KeyEvent.META_CTRL_LEFT_ON
        if (k.alt) meta = meta or KeyEvent.META_ALT_ON or KeyEvent.META_ALT_LEFT_ON
        if (k.meta) meta = meta or KeyEvent.META_META_ON or KeyEvent.META_META_LEFT_ON
        return meta
    }
}

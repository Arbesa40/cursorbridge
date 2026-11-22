# Direct mode entry point started by the PC over adb
-keep class dev.cursorbridge.android.InputHelper { public static void main(java.lang.String[]); }
-keep class dev.cursorbridge.android.KeyMapper { *; }

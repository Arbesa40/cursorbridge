# CursorBridge

Use an Android phone as an extra screen for a Windows PC: move the mouse off the edge of the PC screen onto
the phone, click, drag, scroll and type there with the PC's mouse/touchpad and keyboard, and share the
clipboard (text and images) both ways. Connect over **Wi-Fi, USB or Bluetooth**. No root required.

* **Architecture, OS mechanisms, and roadmap:** [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)
* **Wire protocol (normative):** [`docs/PROTOCOL.md`](docs/PROTOCOL.md)

**Status (v0.4):** Phases 1–5 done, plus the desktop app (tray, auto-start, standalone exe), Direct mode (real
mouse and keyboard through adb), USB auto-forwarding and a Bluetooth fallback. Installer and release signing are next.

## Build and run

### PC (Windows 10 1809+, .NET SDK 8 or newer)
```powershell
cd windows
dotnet run --project src\CursorBridge.Host -c Release            # desktop window + tray icon
dotnet run --project src\CursorBridge.Host -c Release -- --console  # text interface instead
```
For a standalone `CursorBridgeHost.exe` you can copy anywhere, run `windows\publish.bat` (output in `windows\dist\`).

### Phone (Android 8.0+)
```powershell
cd android
.\gradlew.bat :app:installDebug
```
or open `android/` in Android Studio and press **Run**.

## First use

1. **Start CursorBridge on the PC.** A window opens and an icon appears in the notification area. Closing the
   window keeps it running in the tray; *Settings → Start CursorBridge when I sign in* makes that automatic.
2. **Connect the phone** (one of):
   * **Wi-Fi** — tap **Find my PC**, then your PC. First time only: PC window → *Settings → Allow CursorBridge
     through Windows Firewall*, and set your Wi-Fi network to *Private*.
   * **USB** — enable USB debugging on the phone and plug it in. The PC app sets up the cable link by itself
     (needs Android platform-tools/adb on the PC). Tap **Connect over USB**.
   * **Bluetooth** — pair the phone and PC in Bluetooth settings once, then tap **Bluetooth** and pick the PC.
     Works without Wi-Fi or a cable, with a bit more latency.
3. **Pair.** Both screens show a 6-digit code. If they match, confirm on both. Later connections are automatic.
4. **Allow control.** In the app tap **Open Accessibility settings** and turn on *CursorBridge mouse & keyboard*
   (if Android says it's restricted: App info → ⋮ → *Allow restricted settings*).
5. **Cross over.** Move the mouse off the edge shown in the PC app's **Layout** tab (default: right edge of the
   rightmost monitor). Move back across the edge to return. **Scroll Lock** or **Ctrl+Alt+Esc** always brings it back.

## Using the phone with the PC's mouse and keyboard

### Direct mode (recommended)
When the phone is reachable through **adb** — USB debugging on and the cable plugged in, or Wireless debugging
paired with `adb pair` / `adb connect` — the PC starts a small helper on the phone (the way scrcpy does) and sends
**real mouse and keyboard events**. Android then behaves exactly as with a mouse and keyboard plugged into the
phone: click = instant tap, hold = long-press, click-and-drag over text = highlight, and every keyboard shortcut
the phone supports. Right click and scrolling are handled by the app as in Basic mode below. The PC window shows *Mouse mode: Direct* when it is on; it can be switched off on the Status tab.

### Basic mode (no adb)
Over plain Wi-Fi or Bluetooth without adb, input goes through the accessibility service as simulated touches:
press/release = finger down/up, drag = drag, wheel and touchpad = smooth finger scrolling (a touchpad flick turns
one page on the home screen), right click = the Paste / AutoFill menu on a text field and Back elsewhere,
middle click = Home, side button = Back. Dragging inside a text field selects the characters you drag over.

**Clipboard:** copy on the PC → paste on the phone. On the phone, Ctrl+C from the PC keyboard sends the copy
to the PC automatically; for things copied by touch, tap **Send clipboard** (app or notification).

## The PC app
* **Status** — connection (Wi-Fi/USB/Bluetooth), latency, where the mouse is, sharing switches, test cursor.
* **Layout** — click a monitor and choose the side the phone sits on; set the cursor speed on the phone.
* **Phones** — paired phones, forget, allow/block new pairings.
* **Settings** — start with Windows, firewall setup, settings folder.
* **Log** — what happened, for troubleshooting.

Console mode (`--console`) offers the same through commands: `s` status · `y` layout · `edge …` · `monitor <n>` ·
`speed <x>` · `m` mouse on/off · `clip on|off` · `p` phones · `f <n|all>` · `pairing on|off` · `t` test · `q` quit.

## Known limits
* Ctrl+Alt+Del and Win+L can't be intercepted by any app.
* While an app running as administrator has focus, Windows hides input from CursorBridge unless it also runs as
  administrator.
* Bluetooth needs the PC's Bluetooth on and the devices paired at the system level; it has no fast UDP path.
* Typing on Android 8–12 edits the focused field directly; a few apps with custom editors ignore it.

## Tests
* PC: `dotnet test` in `windows/` (downloads xUnit from nuget.org the first time).
* Phone protocol: `./gradlew :protocol:protocolTests` in `android/`.

# CursorBridge — Architecture & Roadmap

CursorBridge makes an Android phone behave like an extra monitor for a Windows PC: the PC's mouse slides
off a configured screen edge onto the phone, the PC keyboard types into the phone, and the clipboard
(text and images) stays in sync both ways. Nothing on the phone needs root.

---

## 1. System overview

```
┌──────────────────────────── Windows host (.NET 8) ────────────────────────────┐
│  WPF tray app + arrangement UI (Phase 2)                                       │
│  ┌─────────────────┐  ┌──────────────────┐  ┌──────────────────────────────┐  │
│  │ Input capture   │  │ Layout engine    │  │ Clipboard monitor             │  │
│  │ LL hooks +      │→ │ edge detection,  │  │ AddClipboardFormatListener    │  │
│  │ Raw Input       │  │ proportional map │  │ CF_UNICODETEXT / PNG / DIBV5  │  │
│  └─────────────────┘  └────────┬─────────┘  └──────────────┬───────────────┘  │
│                    CursorBridge.Core: HostServer / HostSession  (Phase 1 ✔)    │
│                    CursorBridge.Protocol: codec · crypto · framing (Phase 1 ✔) │
└───────────────┬───────────────────────┬──────────────────────┬────────────────┘
       TCP 48651 control (AES-256-GCM)   UDP 48652 realtime    UDP 48650 discovery
       + TCP bulk channel for clipboard (Phase 5)  (pointer, latest-wins)
┌───────────────┴───────────────────────┴──────────────────────┴────────────────┐
│                    :protocol (pure Kotlin/JVM, Phase 1 ✔)                      │
│  BridgeService (foreground, connectedDevice)  (Phase 1 ✔)                      │
│  ┌──────────────────────┐ ┌───────────────────────┐ ┌───────────────────────┐ │
│  │ AccessibilityService │ │ Text input            │ │ Clipboard bridge      │ │
│  │ overlay cursor +     │ │ A11y InputMethod (13+)│ │ write: background OK  │ │
│  │ dispatchGesture      │ │ / IME fallback (8–12) │ │ read: IME / focus     │ │
│  └──────────────────────┘ └───────────────────────┘ └───────────────────────┘ │
└──────────────────────────────── Android app (Kotlin) ─────────────────────────┘
```

**Who owns what.** The host owns all geometry. It knows every monitor rectangle, the phone's display
size and rotation, and the user's arrangement, so it decides when the cursor crosses an edge and sends
the phone *absolute* positions in phone pixels. The phone only draws and injects. Return-to-PC detection
also happens on the host, because the host sees the raw deltas and knows where the phone's outer edges
are. With a single authority there is no cross-device state to reconcile.

---

## 2. Technology choices

### Windows host — C# / .NET 8 (WPF UI from Phase 2)

| Concern | Choice | Why |
|---|---|---|
| Language/runtime | C# 12, .NET 8 LTS | First-class P/Invoke for Win32 hooks, Raw Input and the clipboard; `AesGcm`, `HKDF` and `ECDiffieHellman` built in, so no native crypto dependency; ships as a self-contained single-file exe or MSIX. |
| UI | WPF | Mature drag-and-drop canvas for the monitor arrangement; per-monitor DPI v2 support; runs in the tray. |
| Networking | `TcpListener`/`UdpClient`, async | Async I/O without a thread per socket; `PeriodicTimer` for pacing. |
| Secrets at rest | DPAPI (`ProtectedData`, CurrentUser) | Pairing keys can only be decrypted by this Windows account on this PC. |

**Input capture (Phase 2).**
* `SetWindowsHookEx(WH_MOUSE_LL / WH_KEYBOARD_LL)` runs on a dedicated thread with its own message loop.
  The hook sees every event first and **suppresses** it by returning a non-zero value, so while control
  is on the phone, Windows apps never receive the clicks or keystrokes. The callback must return within
  the `LowLevelHooksTimeout` budget (~300 ms+), so it only enqueues work and never touches the network.
* `RegisterRawInputDevices(RIDEV_INPUTSINK)` supplies true relative motion ("mickeys") that is unaffected
  by screen edges or `ClipCursor`. While captured, the real cursor is clipped to a 1×1 rectangle at the
  exit point and replaced by a transparent cursor (`SetSystemCursor`, restored with
  `SystemParametersInfo(SPI_SETCURSORS)`). A crash guard and a watchdog always restore it.
* Pointer feel: deltas pass through the user's Windows pointer-speed setting (`SPI_GETMOUSESPEED`) and an
  "Enhance pointer precision" approximation, then scale by phone DPI ÷ monitor DPI. A cursor crossing
  onto the phone then moves at the same physical speed.
* Known OS limits, shown in the UI: Ctrl+Alt+Del and Win+L can never be intercepted. Because of UIPI,
  while an elevated window has focus, the hooks see nothing unless the host also runs elevated (an
  optional "run as administrator" toggle).
* Geometry uses `EnumDisplayMonitors`/`GetMonitorInfo` in a per-monitor-DPI-aware process (manifest
  `PerMonitorV2`), so every rectangle is in physical pixels.

**Clipboard (Phase 5).** A message-only window registers `AddClipboardFormatListener` and receives
`WM_CLIPBOARDUPDATE`. It reads `CF_UNICODETEXT`, the registered `PNG` format (preferred for screenshots)
and `CF_DIBV5`/`CF_DIB`, and writes the same set back so that every target app finds a format it accepts.

### Android — Kotlin, minSdk 26, targetSdk 35

| Concern | Mechanism (all unrooted, all public APIs) |
|---|---|
| **Cursor rendering** | An `AccessibilityService` adds a full-screen `TYPE_ACCESSIBILITY_OVERLAY` window with `FLAG_NOT_TOUCHABLE \| FLAG_NOT_FOCUSABLE \| FLAG_LAYOUT_NO_LIMITS`. A small cursor view inside it moves by `translationX/Y`, which runs on the RenderThread and avoids per-frame `updateViewLayout`. Accessibility overlays need no `SYSTEM_ALERT_WINDOW`, draw above apps and the status bar, and count as trusted for the Android 12+ untrusted-touch rules, so real touches still pass through. |
| Why not the native pointer? | Android shows its built-in pointer only for a real HID mouse. Creating a virtual input device (`uinput`) needs root. `BluetoothHidDevice` makes the phone a peripheral, which is the wrong direction. An overlay is the only correct unrooted option. |
| **Click / drag / scroll** | `AccessibilityService.dispatchGesture(GestureDescription)`. Left button down→up becomes a tap. Down→move→up becomes one continuous stroke built with `StrokeDescription.continueStroke(…, willContinue = true)` (API 26), so drags and long-presses track the mouse live. The wheel becomes short, low-velocity swipes centred on the cursor, so it does not trigger a fling. |
| Right / middle click | `performGlobalAction(GLOBAL_ACTION_BACK)` / `GLOBAL_ACTION_HOME` (remappable: recents, notifications). |
| **Keyboard** | Android 13+: the accessibility service declares `FLAG_INPUT_METHOD_EDITOR` and types through `AccessibilityService.getInputMethod().currentInputConnection` (`commitText`, `sendKeyEvent`), with no keyboard switch needed. Android 8–12: a bundled `InputMethodService` ("CursorBridge Keyboard"); on Android 11–12 the accessibility service switches to it automatically with `SoftKeyboardController.switchToInputMethod()` while the cursor is on the phone and switches back afterwards. Last resort: `ACTION_SET_TEXT` on the focused node. |
| **Clipboard write** (PC→phone) | `ClipboardManager.setPrimaryClip` works from the background. Images are written as PNG to the cache and exposed through a `FileProvider` `content://` URI (`ClipData.newUri`, MIME `image/png`), so receiving apps get temporary read access through the clip itself. |
| **Clipboard read** (phone→PC) | Android 10+ lets only the focused app or the **default IME** read the clipboard. Three paths, combined: (1) when the CursorBridge keyboard is the default IME, an `OnPrimaryClipChangedListener` syncs automatically; (2) when the user copies with the PC keyboard (Ctrl+C/X goes through us), the service opens a transparent, zero-UI `ClipboardProbeActivity` that reads the clipboard while focused and finishes at once — background-activity-start rules allow this because the app has a system-bound `AccessibilityService`; (3) a Quick Settings tile and notification action send copies made by touch. |
| Background survival | Foreground service type `connectedDevice` (Android 14 prerequisites are met by `CHANGE_WIFI_STATE`/`CHANGE_WIFI_MULTICAST_STATE`). The accessibility service, once enabled, is system-bound and survives Doze. |
| Secrets at rest | PSKs sealed with AES-GCM under a non-exportable Android Keystore key (hardware-backed where available); excluded from backup. |
| Rotation | `DisplayManager.DisplayListener` re-sends `DEVICE_INFO`, and the host recomputes the virtual monitor rectangle (Phase 1 already sends the updates). |

### Transport & discovery

* **Three logical channels** keep large transfers from ever stalling the cursor:
  1. *Control* — TCP with `TCP_NODELAY`, encrypted frames: handshake, buttons, keys, pings, geometry.
     Ordered and reliable, which clicks and keystrokes need.
  2. *Realtime* — UDP: pointer positions only. They are absolute, so a lost or reordered datagram is
     simply superseded by the next one ("latest wins"). This removes the head-of-line stalls that make
     TCP cursors stutter on Wi-Fi.
  3. *Bulk* (Phase 5) — a second, authenticated TCP connection for clipboard payloads in 64 KiB chunks,
     so a 10 MB screenshot cannot delay a keystroke.
* **Fallback**: if UDP never proves itself (an authenticated hello/ack round trip), or stops for 3 s,
  pointer data moves onto the control channel automatically.
* **USB**: `adb reverse tcp:48651 tcp:48651`, then the phone connects to `127.0.0.1`. adb only forwards
  TCP, so the pointer uses the TCP fallback, which is fine on a jitter-free cable.
* **Discovery**: the phone sends a UDP probe to each directed subnet broadcast and to 255.255.255.255,
  and hosts answer by unicast. mDNS is a possible later addition, but it needs Bonjour or
  `DnsServiceRegister` on Windows and adds nothing for a single LAN.

### Security model

The link carries keystrokes (passwords) and clipboard contents, and a phone that accepts injected input
is fully controllable, so the link is authenticated and encrypted from the first session.

* **Pairing**: P-256 ECDH with a **commit-then-reveal short authentication string**, as in Bluetooth
  Numeric Comparison and ZRTP. The host commits to `SHA-256(pubH)` before it sees the phone's key, and the
  phone sends its key before it sees the host's, so a man in the middle cannot grind keys to match codes.
  The users compare one 6-digit code; an active attacker succeeds with probability 10⁻⁶ per attempt, and
  every attempt raises a visible prompt on both screens.
* **Sessions**: `HKDF(PSK, nonces)` produces four independent AES-256-GCM keys (control and realtime ×
  both directions). Nonces are `direction ‖ counter`. UDP sequence numbers must strictly increase, which
  blocks replay. Key confirmation comes from the first encrypted frame on each side.
* **Abuse limits**: at most 4 unauthenticated handshakes at a time, one active phone, pairing can be
  switched off on the host, and pairing secrets are encrypted at rest on both sides.

---

## 3. Edge-transition geometry (implemented in Phase 2)

All rectangles live in one **layout space** measured in Windows physical pixels. Monitor `Mi` has the
rectangle Windows reports. The phone rectangle `A` is placed by the user against one edge of one monitor
with an offset. Its size is the phone's pixel size times `s = dpiWindowsMonitor / dpiPhone × userScale`,
so a centimetre is roughly a centimetre on both screens.

*Shared edge.* For a phone to the right of monitor `M`, the crossing segment is
`[max(M.top, A.top), min(M.bottom, A.bottom)]` on the line `x = M.right`. Crossings outside the segment
behave like a normal screen edge.

*Entering.* The cursor leaves `M` at `(M.right, yW)`, so the layout point is `(A.left, yW)` and the phone
coordinate is

```
xA = 0
yA = (yW − A.top) / A.height × H_phone         # proportional along the shared edge
```

*Moving on the phone.* `(xA, yA) += gain × rawDelta`, with `gain = W_phone / A.width` scaled by pointer
speed and clamped to the phone rectangle on every side except the shared edge.

*Returning.* When `xA < 0`: `yW = A.top + yA / H_phone × A.height`, clamped into the shared segment. The
host then calls `SetCursorPos(M.right − 1, yW)`, releases the hooks, and the cursor reappears exactly
where it re-enters. Top, bottom and left placements are the same with the axes swapped.

*Rotation.* On a `DEVICE_INFO` change, `A`'s width and height swap. The anchored edge and the centre of
`A` along it stay fixed, and an in-flight cursor is re-mapped proportionally.

---

## 4. Latency budget (target: < 25 ms motion-to-photon on 5 GHz Wi-Fi)

| Stage | Budget |
|---|---|
| Hook / Raw Input → send (coalesced to ≤ 250 Hz) | < 1 ms |
| Encrypt + UDP send | < 0.1 ms |
| Wi-Fi one-way | 2–10 ms |
| Phone decrypt → post to RenderThread | < 1 ms |
| Next vsync (60–120 Hz) | 8–16 ms |

Phase 1 already measures RTT on both ends and the received pointer rate on the phone.

---

## 5. Roadmap

| Phase | Scope | Exit criteria |
|---|---|---|
| **1 — Foundation** ✔ | Wire protocol spec; Kotlin protocol core; .NET protocol library; SAS pairing; encrypted control channel; UDP realtime with TCP fallback; discovery; reconnect/backoff; DPAPI and Keystore secret storage; Android foreground service and diagnostics UI; host console with a test pattern; cross-language golden vectors; loopback test suites. | Phone discovers PC, pairs with matching codes, resumes silently, shows RTT, and draws the host's 125 Hz test circle via UDP (via TCP over USB). |
| **2 — Windows capture & layout** ✔ | WPF tray app; monitor arrangement canvas (drag the phone to any edge, alignment offset, scale); layout engine (above) with unit tests; LL hooks + Raw Input; cursor hide/restore with crash guard; edge enter/exit; hotkey to force-release; persisted layout. | Mouse moves off the chosen edge, Windows stops reacting, the phone test view tracks it, and the cursor returns at the matching point. |
| **3 — Android cursor & gestures** ✔ | AccessibilityService with onboarding (enable flow, Play-policy disclosure); overlay cursor; `BUTTON`/`SCROLL` messages; tap/drag (`continueStroke`)/long-press/scroll/back/home; rotation re-layout; cursor auto-hide. | Full touch-equivalent control of any app from the PC mouse at ≥ 60 Hz. |
| **4 — Keyboard** ✔ | `KEY`/`TEXT` messages; VK + scancode → Android `KeyEvent` mapping (modifiers, IME composition for non-Latin layouts); A11y InputMethod (13+), IME fallback with auto-switch (11–12); shortcut passthrough (Ctrl+A/C/V/Z, arrows, Enter, Esc). | Type in any text field; shortcuts work; Windows receives no keystrokes while captured. |
| **5 — Clipboard** ✔ | Bulk channel (authenticated attach, chunking, back-pressure, 25 MB cap, cancel); text + PNG/JPEG both ways; FileProvider images; the three Android read paths; echo prevention (origin tag + SHA-256 of normalised content + Windows sequence numbers). | Copy text or screenshots on either side and paste on the other; no ping-pong. |
| **6 — Hardening & release** | Auto-start, MSIX installer with firewall rules, signed APK/AAB; battery and Doze tuning; elevated-window (UIPI) mode; multi-monitor/DPI matrix testing; latency instrumentation; crash-safe cursor restore; localisation. | Release candidate. |

### Implementation notes (v0.2–v0.3) — where the build differs from the plan above

| Area | Plan | What the build does | Why / next step |
|---|---|---|---|
| Host UI | WPF tray app with drag-and-drop arrangement | v0.3: WinForms window + tray (Status, Layout with clickable monitor diagram, Phones, Settings, Log), pairing dialog, Start-with-Windows (HKCU Run), firewall button; `--console` keeps the text UI. `HostApp` holds all logic for both. | WinForms ships with the Windows desktop runtime: no extra packages. |
| Crossing segment | Physical-size phone rectangle along the edge, with offset | The **whole** monitor edge crosses and maps proportionally to the phone edge; motion still uses physical gain (phone dpi ÷ monitor dpi × speed) | Easier to hit, nothing to configure. Offset/partial edge can return with the WPF canvas. |
| Relative motion | Raw Input mickeys + ClipCursor | Hidden cursor parked mid-monitor; each low-level-hook move is a delta that Windows has already accelerated, then suppressed | Matches the user's Windows pointer feel with one mechanism. |
| Drag | Live `continueStroke` chain | v0.3: as planned — `TouchStream` keeps one synthetic finger down for the whole press, dispatching 16 ms move / 40 ms hold segments from the exact previous end point | Taps, long-press, drag-and-drop and flings behave like a finger. |
| Wheel / touchpad | Short low-velocity swipes | v0.3: one held finger per scroll burst follows each (fractional) wheel delta, pre-moved by touch slop, lifted after a pause (no fling) when scrolling stops; on paged screens (horizontal pagers, home screen) each notch performs `ACTION_SCROLL_FORWARD/BACKWARD` or a page flick | Smooth touchpad scrolling; matches Android's mouse behaviour. |
| Buttons | Fixed Back/Home | v0.3: user-mapped actions per button, optionally different on "empty space" (no clickable/editable/checkable node under the cursor) | Customisable. |
| Crossing | — | v0.3: cursor hidden synchronously before parking; parked just inside the crossed edge (not mid-screen); 250 ms re-entry cooldown | No visible jump or bounce at the edge. |
| Transports | Wi-Fi, USB | v0.3: adds host-side `adb reverse` automation and a Bluetooth RFCOMM fallback (Winsock AF_BTH + SDP on Windows, `createRfcommSocketToServiceRecord` on Android) via a transport-neutral `Link` | Works without Wi-Fi; Bluetooth adds latency. |
| Latency | — | v0.3: Wi-Fi low-latency lock on the phone while connected (power-save off), IPTOS_LOWDELAY on sockets, moves coalesced to one per frame | Removes most Wi-Fi jitter. |
| Native input | Overlay + `dispatchGesture` only | v0.4 **Direct mode**: when the phone is reachable over adb (USB or Wireless debugging) the PC starts `InputHelper` with `app_process` as the shell user and injects real `SOURCE_MOUSE` (hover, buttons, `ACTION_SCROLL`) and keyboard events via the hidden `InputManager(Global).injectInputEvent`, through `adb forward` to a single-use abstract socket with a random name. The app still draws the cursor overlay; gestures are the fallback ("Basic mode"). Custom per-button actions were removed. | Exactly native mouse/keyboard behaviour (taps, long-press, drag-select, context clicks, wheel) without root. |
| Keyboard 8–12 | Bundled IME with auto-switch | `ACTION_SET_TEXT` / selection editing of the focused node (13+ uses the accessibility input method as planned) | No keyboard switching needed; bundled IME remains optional. |
| Clipboard transport | Separate bulk TCP channel | 48 KiB chunks on the control channel (PROTOCOL.md §6.3), 16 MiB cap, SHA-256 echo suppression | Same messages will move to a bulk channel later. |
| PNG on Windows | System imaging | Built-in minimal PNG ⇄ DIB codec (`Png.cs`) | No NuGet dependency. |
| Scrolling (v0.5) | Short swipes per notch | One synthetic finger moved once per display frame (Choreographer): wheel notches eased over ~150 ms; touchpad deltas followed closely with velocity coasting between deltas; lifting off the touchpad mid-flick releases the finger while moving (fling), slowing first lifts it still; the finger grips at the far side of the scrolling container to minimise re-grips. Touchpad over the home screen / a horizontal pager: one flick (≥ 0.35 notch, any direction on the home screen, sideways elsewhere) plays one clean 160 ms half-width finger swipe = exactly one page; the rest of that flick is ignored until a 180 ms pause, so pages never stop half-way. The wheel still turns one page per notch. Direct mode routes scrolling to the app too. | Finger-like smoothness; native wheel events jump a whole notch in most apps. Flick can be turned off (`MouseSettings.touchpadFling`). |
| Right click (v0.5) | Back | On an editable field (searched through the whole window under the cursor): tap it first if it isn't focused, wait 300 ms, then `ACTION_LONG_CLICK` on the focused field (TextView shows its insertion menu: Paste / AutoFill / Select all — works in Chrome's address bar and WhatsApp), falling back to a synthetic long-press; elsewhere Back. In Direct mode right clicks go to the app for this decision. | Same menu as long-pressing with a finger. |
| Layout canvas (v0.5) | — | The phone is drawn upright (its reported width × height) on every side, including above and below a monitor. | Matches how the phone is held. |


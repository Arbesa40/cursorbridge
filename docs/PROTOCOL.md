# CursorBridge Wire Protocol — v1.2

Normative specification. Implementations: `android/protocol` (Kotlin) and `windows/src/CursorBridge.Protocol`
(C#). Both are pinned to this document by the shared golden vectors
(`GoldenVectors.kt`/`Expected.kt` ↔ `GoldenVectorTests.cs`).

## 1. Conventions

* All integers are **big-endian**. `u8/u16/u32/u64` are unsigned on the wire (implementations may hold
  them in signed types of the same width). `f32` is IEEE-754 binary32.
* `bool` = `u8`, where 0 is false and any other value is true.
* `str` = `u16 length ‖ UTF-8 bytes`, length ≤ 256. Senders truncate on a code-point boundary.
* `id` = 16 random bytes. `nonce` = 32 random bytes. `pub` = 65-byte SEC1 uncompressed P-256 point.
* Labels below are ASCII strings hashed as raw bytes, without a terminator.
* Decoders **ignore trailing bytes** after the known fields, so minor revisions may append fields.
  Unknown message types are ignored.

| Port | Transport | Purpose |
|---|---|---|
| 48650 | UDP | Discovery (plaintext) |
| 48651 | TCP | Control channel |
| 48652 | UDP | Realtime channel |
| SDP UUID `a7f3c1e2-5b84-4d1f-9c6e-3e2b9d0f4a15` | Bluetooth RFCOMM | Control channel (v1.2) |

**Transports (v1.2).** The control channel (§3–§6) runs unchanged over any reliable byte stream: TCP on the
LAN, TCP through `adb reverse` over USB (the host sees it from loopback), or a Bluetooth RFCOMM socket to
the service the host publishes under the UUID above. The UDP realtime channel (§7) exists only for IP
links; on USB and Bluetooth, POINTER_MOVE stays on the control channel. Phones without a read timeout on
their transport close the link after 6 s without any frame (the host pings every second).

## 2. Discovery (UDP 48650, plaintext — carries no secrets)

```
PROBE    = "CBRG" ‖ version u16 ‖ 0x01 ‖ probeId u32
ANNOUNCE = "CBRG" ‖ version u16 ‖ 0x02 ‖ probeId u32 ‖ hostId id ‖ controlPort u16 ‖ realtimePort u16 ‖ hostName str
```
The phone sends PROBE to every directed subnet broadcast address and to 255.255.255.255 (three rounds
over 1.5 s). Hosts reply by unicast to the probe's source. Phones accept only replies whose `probeId`
matches. A discovery result is a hint, never trusted: authentication happens in the handshake.

## 3. Control channel framing (TCP 48651)

```
frame = length u32 ‖ body[length]        1 ≤ length ≤ 1 MiB
```
Until encryption is enabled, `body = message`. After it is enabled (§5):
```
body  = AES-256-GCM(key_dir, nonce = dirLabel u32 ‖ counter u64, aad = sessionId u32, plaintext = message) ‖ tag[16]
```
`counter` starts at 0 for each direction and increments by one per frame, so it is implicit and never
sent. `dirLabel` is `0x48325020` ("H2P ") for host→phone and `0x50324820` ("P2H ") for phone→host. Any
tag failure is fatal for the connection.

`message = type u8 ‖ fields`.

## 4. Handshake (plaintext)

| Type | Name | Dir | Fields |
|---|---|---|---|
| 0x01 | HELLO | P→H | version u16, mode u8 (1 = PAIR, 2 = RESUME), deviceId id, knownHostId id (zeros = any), deviceName str, nonceP nonce |
| 0x02 | RESUME_ACCEPTED | H→P | hostId id, hostName str, nonceH nonce, sessionId u32 |
| 0x03 | PAIR_COMMIT | H→P | hostId id, hostName str, nonceH nonce, commitment[32] |
| 0x04 | PAIR_PUBLIC_KEY | P→H | pubP |
| 0x05 | PAIR_REVEAL | H→P | pubH |
| 0x06 | PAIR_CONFIRM | P→H | accepted bool, mac[32] (zeros if rejected) |
| 0x07 | PAIR_RESULT | H→P | accepted bool, mac[32], sessionId u32 |
| 0x0F | HANDSHAKE_ERROR | either | code u16, text str |

Error codes: 1 VERSION_MISMATCH, 2 UNKNOWN_DEVICE, 3 PAIRING_REJECTED, 4 PAIRING_TIMEOUT, 5 BAD_MESSAGE,
6 BUSY, 7 AUTH_FAILED, 8 INTERNAL.

### 4.1 Resume
`HELLO(mode = RESUME)`. The host rejects with UNKNOWN_DEVICE if `knownHostId` is non-zero and not its
own id, or if it holds no PSK for `deviceId`. Otherwise it sends `RESUME_ACCEPTED`. The phone looks up the
PSK for `hostId`; if it has none, it sends UNKNOWN_DEVICE and aborts. Both sides continue at §5.

### 4.2 Pairing (commit-then-reveal SAS)
```
H: generate (skH, pubH);  send PAIR_COMMIT(hostId, hostName, nonceH, commitment = SHA256("cursorbridge/v1/commit" ‖ pubH))
P: generate (skP, pubP);  send PAIR_PUBLIC_KEY(pubP)
H: send PAIR_REVEAL(pubH)
P: verify commitment (constant time) — mismatch ⇒ AUTH_FAILED
both:
  Z   = ECDH(sk, peerPub)                                   # 32-byte X coordinate
  T   = SHA256("cursorbridge/v1/pair" ‖ deviceId ‖ hostId ‖ nonceP ‖ nonceH ‖ pubP ‖ pubH)
  SAS = (u32(SHA256("cursorbridge/v1/sas" ‖ T)[0..4]) mod 1 000 000) as 6 decimal digits
  PSK = HKDF-SHA256(ikm = Z, salt = T, info = "cursorbridge/v1/psk", L = 32)
Both users compare SAS.
P: send PAIR_CONFIRM(accepted, HMAC-SHA256(PSK, "cursorbridge/v1/phone-confirm" ‖ T))
H: wait for both the local user's decision and PAIR_CONFIRM (any order, 120 s total);
   if the host user rejects ⇒ HANDSHAKE_ERROR(PAIRING_REJECTED); if the phone rejects ⇒ close;
   verify the phone MAC ⇒ else AUTH_FAILED;
   send PAIR_RESULT(true, HMAC-SHA256(PSK, "cursorbridge/v1/host-confirm" ‖ T), sessionId)
P: verify the host MAC ⇒ else AUTH_FAILED; persist PSK.
```
Peers must reject public keys that are not valid points on P-256. The host persists the PSK only after
§5 succeeds.

## 5. Session establishment
```
OKM = HKDF-SHA256(ikm = PSK, salt = nonceP ‖ nonceH, info = "cursorbridge/v1/session" ‖ deviceId ‖ hostId, L = 128)
k_ctrl_h2p = OKM[0:32]   k_ctrl_p2h = OKM[32:64]   k_rt_h2p = OKM[64:96]   k_rt_p2h = OKM[96:128]
```
Both sides enable encryption and **each sends SESSION_READY as its first encrypted frame**, then
requires SESSION_READY as the first frame it receives. A tag failure here means the peer does not hold
the PSK (AUTH_FAILED). A phone that sees AUTH_FAILED while resuming deletes its stale PSK and re-pairs.

## 6. Session messages (encrypted control channel)

| Type | Name | Dir | Fields |
|---|---|---|---|
| 0x10 | SESSION_READY | both | — |
| 0x11 | DEVICE_INFO | P→H | widthPx u32, heightPx u32, rotation u8 (Surface.ROTATION_*), densityDpi u16, model str |
| 0x12 | PING | both | id u32, senderTimeMicros u64 (sender's monotonic clock) |
| 0x13 | PONG | both | id u32, echoedTimeMicros u64 |
| 0x14 | BYE | both | reason u16 (0 normal, 1 shutdown, 2 replaced, 3 idle, 4 protocol error) |
| 0x23 | REALTIME_READY | P→H | — (UDP verified; host may switch pointer data to UDP) |
| 0x25 | REALTIME_LOST | P→H | — (no UDP ack for 3 s; host must fall back to TCP) |
| 0x30 | POINTER_MOVE | H→P | x f32, y f32 (phone pixels, current rotation), flags u8 (bit 0 = visible) |

* `DEVICE_INFO` is sent right after SESSION_READY and again on every geometry change.
* Each side sends PING every 1 s. A peer that receives nothing for 6 s closes the connection.
* POINTER_MOVE travels on UDP when REALTIME_READY is in effect, otherwise on this channel.
* A reconnect from the same `deviceId` replaces the existing session (the old one receives `BYE(replaced)`).
  A different device gets BUSY.

### 6.1 Pointer input (v1.1)

| Type | Name | Dir | Fields |
|---|---|---|---|
| 0x31 | POINTER_BUTTON | H→P | button u8 (0 left, 1 right, 2 middle, 3 back, 4 forward — v1.2), down bool, x f32, y f32 |
| 0x32 | POINTER_SCROLL | H→P | dx f32, dy f32 (wheel notches; dy > 0 = wheel forward), x f32, y f32 |

Both always travel on the control channel, so they are never lost or reordered. They carry the cursor
position so a click lands where the cursor was even if the latest UDP POINTER_MOVE is late. When the
cursor leaves the phone, the host sends `POINTER_MOVE(flags = 0)` (invisible) **on the control channel**.

### 6.2 Keyboard (v1.1)

| Type | Name | Dir | Fields |
|---|---|---|---|
| 0x40 | KEY | H→P | virtualKey u16 (Windows VK code), modifiers u8 (bit 0 Shift, 1 Ctrl, 2 Alt, 3 Win) |
| 0x41 | TEXT | H→P | text str |

The host converts printable keystrokes through the active Windows keyboard layout and sends the
resulting characters as TEXT (so any layout, dead keys and AltGr work). Everything else (Enter, Backspace,
Tab, Esc, arrows, Home/End, Delete, F-keys, and any key with Ctrl, Alt or Win held) is sent as KEY.
KEY means one press; Windows auto-repeat produces repeated KEYs.

### 6.3 Clipboard (v1.1, both directions)

| Type | Name | Dir | Fields |
|---|---|---|---|
| 0x50 | CLIP_OFFER | both | id u32, kind u8 (1 text UTF-8, 2 PNG image), totalBytes u32 |
| 0x51 | CLIP_CHUNK | both | id u32, data blob |
| 0x52 | CLIP_END | both | id u32, sha256[32] of the whole payload |

`blob` = `u32 length ‖ bytes`. Chunks are at most 48 KiB, so keystrokes and clicks interleave between
them. Payloads are capped at 16 MiB. A receiver keeps one transfer at a time (a new OFFER discards an
unfinished one) and drops a payload whose hash does not match. Each side ignores a payload identical to
the one it last sent or received, which prevents clipboard ping-pong.

> v1.1 carries clipboard data on the control channel. The separate bulk TCP channel described in
> ARCHITECTURE.md remains a later optimisation; the message format will not change.

## 7. Realtime channel (UDP 48652)
```
packet = sessionId u32 ‖ seq u64 ‖ AES-256-GCM(k_rt_dir, nonce = dirLabel ‖ seq, aad = sessionId ‖ seq, message) ‖ tag[16]
```
`seq` starts at 1 per direction and increases by one per packet. Receivers drop packets with a foreign
`sessionId`, with `seq ≤` the highest seq accepted so far, or with a failed tag.

| Type | Name | Dir | Fields |
|---|---|---|---|
| 0x21 | REALTIME_HELLO | P→H | counter u32 — sent every 1 s; also tells the host the phone's UDP address |
| 0x22 | REALTIME_HELLO_ACK | H→P | counter u32 |
| 0x30 | POINTER_MOVE | H→P | as above |

The phone sends REALTIME_READY on the control channel after its first ack, and REALTIME_LOST after 3 s
without one.

## 8. Reserved ranges (later phases)

| Range | Purpose |
|---|---|
| 0x33–0x3F | Cursor shape, extra buttons |
| 0x42–0x4F | Key up / IME composition |
| 0x53–0x5F | Bulk-channel attach, more clipboard formats |
| 0x60–0x6F | Layout/config sync |

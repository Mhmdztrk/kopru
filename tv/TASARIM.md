# Köprü ve Google TV — tasarım (2026-11-08)

The user's TV is a **Google TV**. Goal: control it from the phone app and the PC app, and view its screen through a separate
TV APK ("Köprü TV"). The TV is on the same home network (LAN only for now; no internet path to the TV in this version).
Netflix-like protected video shows black in the screen view: this is expected, never try to bypass it.

There are three parts and two independent channels:

| Part | Folder | Package / project | Version |
|---|---|---|---|
| TV app "Köprü TV" | `Köprü/tv` (separate Gradle project) | `app.kopru.tv` (code package `com.muhammed.kopru.tv`) | 1.3, versionCode 4 |
| Phone app | `Köprü/android` (`:app`) | `app.kopru` (code package `com.muhammed.kopru`) | 4.28, versionCode 33 |
| PC app | `Köprü/pc` | `Kopru.csproj` | 4.27.0 |

1. **Kumanda (remote keys)** — Google's own *Android TV Remote protocol v2*, spoken directly by the phone and the PC to the
   TV. Needs nothing installed on the TV. Gives: keys, power, volume, text typing, launching app links, current app,
   volume level, on/off state.
2. **TV ekranı (screen view)** — the Köprü TV app on the TV shares the TV screen with the same "KSC3" stream the PC uses.

UI text and code comments are Turkish, plain language (same style as the existing code). Never print tokens.

---

## 1. Android TV Remote protocol v2 (phone + PC both implement a client)

Reference: `tronikos/androidtvremote2` (copies in the session scratchpad `atvproto/`: `polo.proto`, `remotemessage.proto`,
`pairing.py`, `remote.py`, `base.py`).

**Discovery:** DNS-SD service `_androidtvremote2._tcp` (port 6466). Service instance name = TV's friendly name.
Always also allow typing the TV's IP address by hand.

**Client certificate:** each controller generates ONE RSA-2048 key + self-signed certificate (CN e.g. `Kopru`) once and
keeps it forever (the TV trusts this certificate after pairing; a new certificate means pairing again).
- Phone: software RSA key (`KeyPairGenerator.getInstance("RSA")`, 2048) + `SelfSignedCertificate.create(...)`
  (copy `tv/app/src/main/java/com/muhammed/kopru/tv/SelfSignedCertificate.kt` into the phone package), stored in a
  PKCS12 file in `filesDir` with a fixed internal password; `KeyManagerFactory` from that KeyStore. Do NOT use AndroidKeyStore.
- PC: `CertificateRequest` RSA-2048 → `CreateSelfSigned` → export PFX → save in the data dir → load with
  `X509KeyStorageFlags.PersistKeySet | UserKeySet`. Use `LocalCertificateSelectionCallback` returning it unconditionally.
- Server certificate of the TV: self-signed, accept any (no pinning possible before pairing); keep it for the secret.

**Framing:** every message = varint length + protobuf bytes, both directions, over TLS.

**Pairing (port 6467):** messages are `OuterMessage` with `protocol_version = 2` (field 1, varint) and `status = 200`
(field 2, varint) plus one payload field:
1. send `pairing_request` (field 10) {service_name(1) = "atvremote", client_name(2) = "Köprü (<device name>)"}
2. receive `pairing_request_ack` (11) → send `options` (20) {input_encodings(1) = [Encoding{type(1)=3 HEX, symbol_length(2)=6}], preferred_role(3)=1 INPUT}
3. receive `options` (20) → send `configuration` (30) {encoding(1) = Encoding{3, 6}, client_role(2) = 1}
4. receive `configuration_ack` (31) → **the TV now shows a 6-character hex code**; ask the user for it.
5. secret = SHA-256( clientModulus ‖ clientExponent ‖ serverModulus ‖ serverExponent ‖ hexToBytes(code[2..6]) ).
   Integers are minimal unsigned big-endian (strip Java `BigInteger.toByteArray()`'s leading 0x00 sign byte).
   If `secret[0] != hex(code[0..2])` the code was mistyped: say so without sending.
6. send `secret` (40) {secret(1) = bytes} → receive `secret_ack` (41) = paired. Any status ≠ 200 = failure.

**Remote (port 6466):** messages are `RemoteMessage`.
- TV sends `remote_configure` (1) {code1(1)=features, device_info(2)} → reply `remote_configure` {code1 = 615 & features,
  device_info = {unknown1(3)=1, unknown2(4)="1", package_name(5)="atvremote", app_version(6)="1.0.0"}}.
  615 = PING 1 | KEY 2 | IME 4 | POWER 32 | VOLUME 64 | APP_LINK 512.
- TV sends `remote_set_active` (2) → reply `remote_set_active` {active(1) = same features value}.
- TV sends `remote_start` (40) {started(1) bool} → ready; `started` = TV is on (screen on).
- TV sends `remote_ping_request` (8) {val1(1)} every ~5 s → MUST reply `remote_ping_response` (9) {val1(1) = same}.
- `remote_ime_key_inject` (20) {app_info(1){counter(1), app_package(12)}, text_field_status(2){counter_field(1)}} →
  current app package + IME counters. `remote_ime_show_request` (22) {remote_text_field_status(2){counter_field(1)}}.
  `remote_ime_batch_edit` (21) {ime_counter(1), field_counter(2)} (use as fallback counters, see remote.py).
- `remote_set_volume_level` (50) {volume_max(6), volume_level(7), volume_muted(8)}.
- Key: `remote_key_inject` (10) {key_code(1) = Android KeyEvent code, direction(2) = 3 SHORT (1 START_LONG, 2 END_LONG)}.
- Text: `remote_ime_batch_edit` (21) {ime_counter(1), field_counter(2), edit_info(3) = [{insert(1)=1,
  text_field_status(2) = RemoteImeObject{start(1)=len, end(2)=len, value(3)=text}}]}.
- App link: `remote_app_link_launch_request` (90) {app_link(1) = string}.
- Connection loss / TV off: reconnect quietly with backoff while the TV screen of the app is open. If the remote socket
  is refused because the TV forgot us (TLS error / closed right after handshake), offer pairing again.

Key codes (Android): UP 19, DOWN 20, LEFT 21, RIGHT 22, OK/CENTER 23, BACK 4, HOME 3, VOL+ 24, VOL− 25, MUTE 164,
POWER 26, PLAY/PAUSE 85, NEXT 87, PREVIOUS 88, REWIND 89, FAST_FORWARD 90, MENU 82, SETTINGS 176, DEL 67, ENTER 66,
CHANNEL_UP 166, CHANNEL_DOWN 167, TV_INPUT 178, GUIDE 172, INFO 165. Do not send SEARCH 84 (starts a voice session).

App links worth offering as shortcuts: YouTube `https://www.youtube.com`, Netflix `https://www.netflix.com/title`.

---

## 2. Köprü TV app ↔ controllers

**Address:** the TV's IP (from remote discovery / saved TV) and fixed **TCP port 8775**, TLS. The TV app uses an EC
self-signed certificate (`SelfSignedCertificate`). Controllers pin its fingerprint after pairing: SHA-256 of the DER
certificate, first 16 bytes, base64url without padding (exactly like `PinnedTrustManager` in `Connection.kt`).
No client certificate on this channel.

**Hello** (same layout as the PC's `LinkProtocol`): ASCII kind (4 bytes) + int32 LE + u8 token length + token bytes.

**Network rules (Köprü TV 1.3):** only other devices on the home network may connect. Connections from loopback, from
one of the TV's own addresses (another app on the TV, a tunnel) or from a non-local address (anything outside
10/8, 172.16/12, 192.168/16, 169.254/16, fe80::/10, fc00::/7) are closed before the hello is read. At most 16
connections in total and 4 per source address. A connection that has not finished its hello within 10 s (for `TAP2`:
also the reveal) is closed by a timer, not only by the read timeout.

**Pairing — kind `TAP2` (Köprü TV 1.3, phone/PC 4.33):** the authoritative description, values and test vectors are in
`docs/eslesme.md`. In short: hello token field = commit (SHA-256 of the client's nonce, 64 lowercase hex), then
u8 length + UTF-8 name. TV → `[6][u8 n][nonceS]`, or `[5]` busy, or `[7]` pairing closed. Client → `[u8 n][nonceC]`;
the TV closes if the commit does not match, otherwise shows name, source IP and the number
`sayı(fpTV, "", nonceC, nonceS)` and answers `[1][u8 n][token]` (İzin ver) or `[4]` (Reddet / 2 minutes).
- `TAP2` is accepted only while Köprü TV's main screen is in front or within 2 minutes after `koprutv://pair`; else `[7]`.
- One request at a time; after a shown request ends no request is accepted for 3 s; a rejected (or timed-out) source
  address is refused for 60 s (all `[5]`).
- Approval panel: Reddet focused; İzin ver disabled for the first 2 s; both buttons ignore touch events (only remote
  keys work), so a paired controller cannot approve with injected taps; a click only answers the request on screen.
  The text says the device wants to watch and control the TV; a warning shows if the name equals a paired device's.
- Name cleaning: drop Unicode Cc/Cf/Zl/Zp, collapse spaces, max 40 characters, empty → "Adsız cihaz".
- `TPAR` (6-digit code on screen) and `TAPR` (client-chosen nonce) were removed in 1.3; older phones/PCs (before 4.33)
  cannot pair with Köprü TV 1.3. Already paired devices keep working.

**Sessions:** every open `TSCR`/`TPTR`/`TCMD` connection is registered under its token. "Kaldır" on the TV closes them
at once; `TSCR` and `TPTR` also re-check the token at least every 2 s. While a `TPTR` (control) or streaming `TSCR`
(watch) session is open, the TV shows "<ad> bu televizyonu yönetiyor" / "<ad> bu televizyonun ekranını izliyor" in
a small corner label (accessibility overlay of `PointerService`); when that service is off, a new viewer is
announced once with a Toast.

**Pointer ("telefondan fare") — kind `TPTR` (Köprü TV 1.2, phone 4.32):** int32 = 1, token = the saved token.
Köprü TV draws a cursor and taps through its accessibility service `PointerService` (the user enables it once in the
TV's Accessibility settings; `koprutv://pointer` opens that screen). The TV first writes one status byte:
`1` ready, `2` accessibility service off, `3` unknown token (after 2 and 3 it closes). Köprü TV 1.1 closes without a
byte. Then the client writes `[type u8][payload]`, numbers little endian, no replies:
- 0 keepalive (client sends one every 20 s when idle; the TV drops a connection silent for 60 s)
- 1 move: i16 dx, i16 dy in quarter-dp units (TV px = units / 4 × TV density × 2)
- 2 click at the cursor, 3 long press at the cursor, 5 global back
- 4 scroll: i16 dx, i16 dy notches in finger direction (content follows the finger); one notch swipes 1/6 of the
  TV screen's short side from the cursor
- 7 tap at: u16 x, u16 y, 0..65535 across the whole TV screen (used when tapping the screen view)
The TV reads with a 2 s timeout to re-check the token; 60 s without any byte still closes the connection.
The cursor appears at the centre on first use and hides after 4 s without commands. If the service is turned off the
TV closes the connection; the client reconnects and sees `2`.

**Commands — kind `TCMD` (Köprü TV 1.2, phone 4.32):** int32 = 1, token = the saved token. The client writes one
command line, Köprü TV answers one JSON line and closes (`{"error": "...", "unknown": true}` for an unknown token,
`{"error": "..."}` on failure). Köprü TV 1.1 closes without answering.
- `apps` → `{"ok":true, "apps":[{"package","name","wide","image"}], "canOpen"}`: launcher apps (leanback first),
  `image` = base64 PNG (banner 240×135 when `wide`, else icon 96×96).
- `open <package>` → starts the app; only allowed while the accessibility service is on (Android blocks background
  starts otherwise). Clients prefer `koprutv://app/<package>` through the remote, which always works.
- `info` → name, model, android, address, uptime (ms), storageFree/Total, memoryFree/Total, width/height (panel),
  app (Köprü TV version), pointer, sharing.
- `volume` / `volume <n>` → `{"level","max","muted","fixed"}` of the media stream (set with the TV's own volume UI).
- `action <recents|notifications|quick-settings|power|screenshot>` → accessibility global action (needs the service).

More app links: `koprutv://app/<package>` opens an app, `koprutv://settings/<wifi|bluetooth|sound|display|apps|storage|date|accessibility|all>`
opens a settings screen (falls back to the main Settings).

**Screen — kind `TSCR`:** int32 = 3 (stream version), token = the saved token. Bad or unknown token → TV closes the
socket without a reply (client says "Eşleşme geçersiz, Köprü TV ile yeniden eşleşin").
Good token → TV writes `KSC3`, then KSC3 messages `[type u8][len i32 LE][payload]`, exactly as the PC's
`ScreenStream.cs`:
- 1 SIZE: u16 w, h. 2 FRAME: u16 count; per part u16 x, y, w, h, i32 len, JPEG (JPEG size may be smaller than the rect;
  the client scales it in). 4 KEEPALIVE (empty) every 2 s when nothing changed.
- 3 DISABLED: screen sharing is not running on the TV (the user has not given the capture permission yet, or the TV
  restarted). The TV closes after sending it. The client keeps retrying every 2 s (existing `ScreenFeed` behaviour)
  and shows "TV'de ekran paylaşımı izni bekleniyor".
- No cursor (5/6) and no screens (7) messages.
- Client → TV: 1 = ack (one per FRAME shown), 2 + u16 x, y, w, h = view (TV may ignore), 3 + u8 = screen (ignored).

**App links handled by Köprü TV** (sent by controllers through the remote protocol's app-link message):
- `koprutv://open` — start the Köprü TV background service (server on 8775) and close immediately, no UI change.
- `koprutv://share` — show Android's screen-capture permission dialog on the TV (at most once per 30 s from links;
  the button on Köprü TV's own screen is not limited); after "Start now" sharing runs in the
  background and the TV returns to what it showed before. Controllers send this automatically once per screen-view
  session when they get DISABLED, and tell the user: "TV'de izin penceresi açıldı. Kumandadan 'Şimdi başlat'ı seçip
  Tamam'a basın." (the remote pad stays usable meanwhile).
- `koprutv://pair` — open Köprü TV's main screen and accept `TAP2` requests for the next 2 minutes.

**Controller screen-view flow:**
1. Not paired with Köprü TV → show "Köprü TV ile eşleş" → send `koprutv://pair`, then `TAP2` (number on both screens).
2. Connect `TSCR`. Connection refused / timeout → send `koprutv://open`, retry after 3 s; still failing → "Köprü TV bu
   televizyonda kurulu değil ya da kapalı."
3. DISABLED → send `koprutv://share` once, show the hint above, keep retrying.

---

## 3. Rules for every part

- Do not install anything, do not start emulators, do not connect to any real TV (no pairing attempts, no keys).
  Only build and run offline checks (unit tests, a local loopback test against your own code).
- Do not touch `dist/`, do not bump versions other than your own part's (listed above).
- Phone and PC keep all existing features working; TV support is additive.

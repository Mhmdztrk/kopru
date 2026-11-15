# Köprü — Google Play beyanları

Play Console'da doldurulacak beyanların metinleri. İnceleyiciler İngilizce metni daha hızlı değerlendirir, o yüzden
formlara İngilizce kısımları yapıştır. Her beyan bir **video bağlantısı** ister: özelliği baştan sona gösteren kısa bir
ekran kaydı (YouTube'a "liste dışı" yüklenebilir).

Paket adı: `app.kopru` · Uygulama adı: Köprü: Telefon ve Bilgisayar

---

## 1. SMS ve arama kaydı izinleri (Permissions declaration form)

Play Console → Uygulama içeriği → **Hassas izinler: SMS ve arama kaydı**.

- **İzinler:** `READ_SMS`, `SEND_SMS`, `READ_CALL_LOG`
- **Temel işlev (core functionality):** *Cross-device synchronization or transfer of SMS or calls*
- **Varsayılan SMS/telefon uygulaması mı?** Hayır.

**Açıklama (İngilizce, forma yapıştır):**

> Köprü is a companion app that connects the user's Android phone to their own Windows PC (the Köprü desktop app,
> paired once with a QR code). Syncing texts and calls between the phone and the PC is one of its core features:
>
> - READ_SMS: when the user turns on "Read and send SMS from the computer", the app reads SMS conversations (sender,
>   text, date) and sends them only to the user's paired PC, so the user can read their messages on the computer.
> - SEND_SMS: replies the user writes on the PC are sent as SMS from the phone.
> - READ_CALL_LOG: when the user turns on "Show incoming calls on the computer", the app shows the incoming caller's
>   number on the paired PC. On Android 9+ the incoming number is only delivered with READ_CALL_LOG. The app does not
>   read or upload the call history.
>
> These features are off by default. Before each permission request the app shows an in-app disclosure explaining what
> is read and where it goes, and the permission is only requested after the user accepts. Data is transferred directly
> to the user's own paired computer over an encrypted (TLS) connection. It is never sent to the developer or any third
> party, there is no account, no analytics and no ads. The user can turn each feature off at any time and wipe the
> copies on the computer with one button.

**Videoda gösterilecekler:** Ayarlar → "Arama, SMS ve rehber" → SMS anahtarını aç → açıklama penceresi → Kabul ediyorum
→ Android izni → bilgisayarda SMS'lerin görünmesi → bilgisayardan SMS gönderme → telefonda gönderilen SMS. Aynısını
gelen arama için (telefon çalınca bilgisayarda görünmesi).

---

## 2. Erişilebilirlik API'si (Accessibility API declaration)

Play Console → Uygulama içeriği → **Erişilebilirlik API'si**.

- **Erişilebilirlik aracı mı (isAccessibilityTool)?** Hayır.

**Açıklama (İngilizce):**

> The accessibility service "Köprü: computer mouse and keyboard" lets the user control this phone with their own PC's
> mouse and keyboard (like a software KVM). When the PC's mouse moves past the screen edge, the app draws a pointer on
> the phone and performs taps and swipes with dispatchGesture, uses the global Back/Home actions, and types the user's
> keystrokes into the focused text field (ACTION_SET_TEXT).
>
> The service does not listen to accessibility events, does not read, store or transmit screen content, and only looks
> at the focused editable field to append what the user types. It is off by default; before opening the system
> accessibility settings the app shows an in-app disclosure explaining exactly this and asks for consent.

**Videoda:** Ayarlar → "Bilgisayarın faresi ve klavyesiyle kullan" → açıklama penceresi → Kabul ediyorum → Android
erişilebilirlik ayarı → bilgisayarın faresiyle telefona geçip dokunma ve yazı yazma.

---

## 3. Ön plan hizmetleri (Foreground service declaration)

Play Console → Uygulama içeriği → **Ön plan hizmetleri**. Her tür için:

| Tür | Hizmet | Açıklama (İngilizce) |
|---|---|---|
| microphone | MicService | Streams the phone's microphone to the user's PC while the user uses the phone as a PC microphone; must continue with the screen off. Started by the user; a notification with Stop is shown. |
| camera | CameraService | Streams the phone camera to the user's PC as a webcam during a video call; must continue while the user uses other apps. Started by the user; a notification with Stop is shown. |
| mediaPlayback | SpeakerService | Plays the PC's audio on the phone while the user listens with the screen off. Started by the user. |
| connectedDevice | CompanionService | Keeps the connection to the user's paired PC (notifications, clipboard, calls, file requests) while the user has "Stay connected" on. |
| dataSync | FileTransferService | Sends/receives files between the phone and the user's PC; a progress notification is shown and the transfer must not stop when the user leaves the app. |

---

## 4. Veri güvenliği (Data safety)

Veriler geliştiriciye gitmiyor, sadece kullanıcının kendi bilgisayarına şifreli gidiyor. Google telefondan çıkan veriyi
"toplanan" saydığı için güvenli işaretleme:

- **Toplanıyor mu?** Evet. **Paylaşılıyor mu (üçüncü taraf)?** Hayır.
- **Toplanan türler:** Ses kayıtları · Fotoğraf ve video · Dosyalar ve belgeler · Kişiler · SMS ve MMS · Arama kaydı ·
  Uygulama etkileşimleri yok · Diğer: bildirim içerikleri.
- **Her biri için:** Amaç "Uygulama işlevi" · İsteğe bağlı (kullanıcı açar) · Aktarımda şifreli · Kullanıcı silme
  isteyebilir (bilgisayardaki kopyaları silme düğmesi).
- **Reklam, analiz, hesap:** Yok.

---

## 5. Gizlilik politikası

Zorunlu. Metin hazır: `play/gizlilik.html` (Türkçe ve İngilizce, tek sayfa). Sarı işaretli iki yeri doldur
(geliştirici adı, iletişim e-postası), sonra internette herkesin açabileceği bir adrese koy ve o adresi Play Console'da
"Gizlilik politikası" alanına yaz. Aynı adres her iki uygulama (Köprü ve Köprü TV) için kullanılabilir.

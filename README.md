<p align="center"><img src="logo.png" width="112" alt="Köprü logosu"></p>

<h1 align="center">Köprü</h1>

<p align="center">Android telefonu Windows bilgisayara ve Google TV'ye bağlar: mikrofon, kamera, kumanda, ekran ve dosya paylaşımı.</p>

---

## Neler yapar

- **Mikrofon:** Telefon bilgisayarın mikrofonu olur (bas-konuş, bildirim panelinden tek dokunuş).
- **Web kamerası:** Telefon kamerası bilgisayarda kamera olarak görünür (1080p, flaş, fotoğraf).
- **Ses:** Bilgisayarın sesi telefondan dinlenir.
- **Kumanda:** Dokunmatik yüzey, klavye, sunum kumandası, ses ve ışık ayarları, bilgisayarı uzaktan açma.
- **Ekran:** Bilgisayar ekranı telefonda görülür ve yönetilir. Yakınlaştırılan yer netleşir, birden çok ekran seçilebilir.
- **Dosya ve pano:** Dosya gönderme (kalan süreyle), telefondaki bir klasörü bilgisayara açma, pano eşitleme.
- **Bildirimler, arama ve SMS:** Telefon bildirimleri, gelen aramalar ve SMS'ler bilgisayarda (isteğe bağlı, kapalı başlar).
- **Bilgisayarlar arası:** Ağdaki Köprü'leri bulma, fareyi kenardan diğer bilgisayara geçirme, sürükle bırak dosya.
- **Google TV:** Televizyonu telefondan ve bilgisayardan kumanda etme; Köprü TV ile televizyon ekranını görme.

Bağlantı Wi-Fi, USB, Bluetooth ya da internet (kullanıcının kendi tüneli) üzerinden kurulur. Cihazlar QR kod ya da
eşleşme koduyla bir kez eşleşir, bağlantılar TLS ile şifrelidir. Hesap, reklam ve takip yok; veriler sadece eşleşmiş
cihazlar arasında gider.

## Ekran görüntüleri

<p align="center">
  <img src="docs/ekranlar/bilgisayar-mikrofon.png" width="32%" alt="Windows programı: Mikrofon sayfası">
  <img src="docs/ekranlar/bilgisayar-telefon.png" width="32%" alt="Windows programı: Telefon sayfası">
  <img src="docs/ekranlar/bilgisayar-bilgisayarlar.png" width="32%" alt="Windows programı: Bilgisayarlar arası fare ve klavye geçişi">
</p>

### In English

Köprü ("bridge" in Turkish) connects an Android phone to a Windows PC and a Google TV: the phone becomes the PC's
microphone and webcam, a touchpad and keyboard, a remote for the PC and the TV, a second screen viewer, and a file and
clipboard bridge. It works over Wi-Fi, USB, Bluetooth or the user's own internet tunnel. Devices pair once (QR code or
an on-screen approval with a matching six-digit number); all connections are TLS-encrypted and pinned. No accounts,
no ads, no tracking: data only travels between your own paired devices. The UI is in Turkish.

## Klasörler

| Klasör | İçerik | Teknoloji |
|---|---|---|
| [`pc/`](pc) | Windows programı | .NET 10, WPF, DXGI ekran yakalama, WIC JPEG |
| [`android/`](android) | Telefon uygulaması (`app.kopru`) | Kotlin, Android 8.0+ (hedef Android 16) |
| [`tv/`](tv) | Köprü TV, Google TV uygulaması (`app.kopru.tv`) | Kotlin, Android TV 8.0+ |
| [`play/`](play) | Google Play beyanları ve gizlilik politikası | Markdown, HTML |

Televizyon tarafının tasarımı ve iletişim biçimi: [`tv/TASARIM.md`](tv/TASARIM.md).

## Derleme

**Windows programı** (.NET 10 SDK):

```bash
cd pc
dotnet publish -c Release -o ../dist/pc
```

Çıkan `Kopru.exe` tek dosyadır; çalıştığı bilgisayarda .NET 10 Masaüstü Çalışma Zamanı gerekir.

**Telefon ve TV uygulaması** (JDK 17+, Android SDK 36):

```bash
cd android
./gradlew :app:assembleRelease   # APK: app/build/outputs/apk/release
./gradlew :app:bundlePlay        # Google Play paketi (.aab): app/build/outputs/bundle/play
```

```bash
cd tv
./gradlew assembleRelease
./gradlew bundlePlay
```

`assembleRelease` hata ayıklama anahtarıyla imzalar (telefondaki sürümün üstüne kurulabilsin diye). `bundlePlay`,
Google Play yükleme anahtarını `imza/imza.properties` dosyasından okur. Bu klasör depoda yoktur, ayrıca yedeklenir.

## Bağlantı noktaları

| Port | Kullanım |
|---|---|
| 8765 | Bilgisayardaki sunucu (web ve eşleşme) |
| 8766 | Telefon ve bilgisayarlar arası TLS bağlantıları |
| 8767 | İnternet tüneli için yerel giriş (sadece 127.0.0.1) |
| 8768 (UDP) | Ağdaki Köprü'leri bulma (bilgisayarlar arası) |
| 8769 (UDP) | Telefonun bilgisayarı ağda bulması |
| 8775 | Köprü TV (televizyonda) |
| 6466, 6467 | Google TV'nin kendi kumanda hizmeti |

## Depoda olmayanlar

- `dist/`: dağıtılan exe, APK ve aab dosyaları.
- `imza/`: Google Play yükleme anahtarı ve şifresi.
- Derleme klasörleri (`bin`, `obj`, `build`, `.gradle`).

İmza klasörü olmadan da derlenir: `assembleRelease` hata ayıklama anahtarını kullanır, sadece `bundlePlay` imza ister.

## Güvenlik

Güvenlik açıklarını herkese açık issue yerine gizli bildirin: [`SECURITY.md`](SECURITY.md).

## Lisans

Kod [Apache Lisansı 2.0](LICENSE) ile açıktır (Copyright 2026 Muhammed Enes Öztürk). Kullanılan kütüphaneler ve
atıflar [`NOTICE`](NOTICE) dosyasındadır.

"Köprü" adı, Köprü ve Köprü TV logoları ve uygulama simgeleri bu lisansın kapsamında değildir: değiştirilmiş ya da
yeniden dağıtılan sürümler başka bir ad ve simgeyle yayınlanmalıdır.

*The code is licensed under the [Apache License 2.0](LICENSE). The "Köprü" name and logos are not covered by the
license; modified or redistributed versions must use a different name and icon.*

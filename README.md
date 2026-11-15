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
| 8768 (UDP) | Ağdaki Köprü'leri bulma |
| 8775 | Köprü TV (televizyonda) |
| 6466, 6467 | Google TV'nin kendi kumanda hizmeti |

## Depoda olmayanlar

- `dist/`: dağıtılan exe, APK ve aab dosyaları.
- `imza/`: Google Play yükleme anahtarı ve şifresi.
- Derleme klasörleri (`bin`, `obj`, `build`, `.gradle`).

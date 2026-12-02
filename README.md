<p align="center"><img src="logo.png" width="112" alt="Köprü logosu"></p>

<h1 align="center">Köprü</h1>

<p align="center">Android telefonu Windows bilgisayara ve Google TV'ye bağlar: mikrofon, kamera, kumanda, ekran ve dosya paylaşımı.</p>

<p align="center"><b>Türkçe</b> | <a href="README.en.md">English</a></p>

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
- **Google TV:** Televizyonu telefondan ve bilgisayardan kumanda gibi, hatta fare gibi yönetme; Köprü TV ile
  televizyon ekranını görme.

Bağlantı Wi-Fi, USB, Bluetooth ya da internet (kullanıcının kendi tüneli) üzerinden kurulur. Cihazlar bir kez eşleşir:
QR kodla ya da iki ekranda aynı görünen altı haneli sayıyı onaylayarak. Bağlantılar TLS ile şifrelidir ve eşleşmede
alınan sertifikaya sabitlenir. Hesap, reklam ve takip yok; veriler sadece eşleşmiş cihazlar arasında gider.

## Ekran görüntüleri

**Telefon:** Bağlantı, Mikrofon, Kumanda ve Paylaş sekmeleri

<p align="center">
  <img src="docs/ekranlar/telefon-baglanti.png" width="23%" alt="Telefon: Bağlantı sekmesi, bilgisayara bağlı">
  <img src="docs/ekranlar/telefon-mikrofon.png" width="23%" alt="Telefon: Mikrofon sekmesi">
  <img src="docs/ekranlar/telefon-kumanda.png" width="23%" alt="Telefon: Kumanda sekmesi">
  <img src="docs/ekranlar/telefon-paylas.png" width="23%" alt="Telefon: Paylaş sekmesi">
</p>

**Windows programı:** Mikrofon, Telefon ve bilgisayarlar arası fare geçişi

<p align="center">
  <img src="docs/ekranlar/bilgisayar-mikrofon.png" width="32%" alt="Windows programı: Mikrofon sayfası">
  <img src="docs/ekranlar/bilgisayar-telefon.png" width="32%" alt="Windows programı: Telefon sayfası">
  <img src="docs/ekranlar/bilgisayar-bilgisayarlar.png" width="32%" alt="Windows programı: Bilgisayarlar arası fare ve klavye geçişi">
</p>

## İndirme

En son sürüm [Releases](https://github.com/Mhmdztrk/kopru/releases/latest) sayfasında:

| Dosya | Nereye | Gerekenler |
|---|---|---|
| `Kopru-<sürüm>.exe` | Windows bilgisayar | Windows 10/11, [.NET 10 Masaüstü Çalışma Zamanı](https://dotnet.microsoft.com/download/dotnet/10.0) |
| `Kopru-<sürüm>.apk` | Android telefon | Android 8.0 ve üstü |
| `KopruTV-<sürüm>.apk` | Google TV / Android TV (isteğe bağlı) | Televizyon ekranını görmek ve fareyle yönetmek için |

Dosyalar henüz kod imzası taşımıyor: Windows SmartScreen ve Android onay sorabilir.

## Klasörler

| Klasör | İçerik | Teknoloji |
|---|---|---|
| [`pc/`](pc) | Windows programı | .NET 10, WPF, DXGI ekran yakalama, WIC JPEG |
| [`android/`](android) | Telefon uygulaması (`app.kopru`) | Kotlin, Android 8.0+ (hedef Android 16) |
| [`tv/`](tv) | Köprü TV, Google TV uygulaması (`app.kopru.tv`) | Kotlin, Android TV 8.0+ |
| [`play/`](play) | Google Play beyanları ve gizlilik politikası | Markdown, HTML |
| [`docs/`](docs) | Ağ üzerinden eşleşme protokolü, ekran görüntüleri | Markdown |

Televizyon tarafının tasarımı ve iletişim biçimi: [`tv/TASARIM.md`](tv/TASARIM.md). Ağ üzerinden eşleşme:
[`docs/eslesme.md`](docs/eslesme.md).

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

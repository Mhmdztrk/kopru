# Güvenlik / Security

Köprü bir telefonun bilgisayarı ve televizyonu yönetmesine izin verir (fare, klavye, ekran, dosya, isteğe bağlı SMS ve
bildirimler). Bu yüzden güvenlik açıkları ciddiye alınır.

## Açık bildirme

Lütfen güvenlik açıklarını **herkese açık issue olarak açmayın**. GitHub'da bu deponun **Security** sekmesinden
**Report a vulnerability** ile gizli olarak bildirin. Şunları yazarsanız işimiz kolaylaşır:

- Etkilenen bölüm (Windows programı, telefon uygulaması, Köprü TV) ve sürüm
- Açığı yeniden üretme adımları
- Olası etkisi

Bildirim alındıktan sonra birkaç gün içinde dönüş yapılır; düzeltme yayınlanınca bildiren kişi (isterse) anılır.

## Reporting a vulnerability

Please **do not open a public issue** for security problems. Use **Security → Report a vulnerability** on this
repository to report privately. Include the affected part (Windows program, phone app, Köprü TV), the version,
steps to reproduce and the possible impact.

## Güvenlik modeli kısaca / Security model in short

- Telefon ile bilgisayar arasındaki bağlantılar TLS ile şifrelidir; telefon bilgisayarın sertifikasını eşleşmede
  alınan parmak iziyle doğrular. Google TV kumandasında da televizyonun sertifikası sabitlenir.
- Eşleşme QR kodla ya da ağ üzerinden, iki ekranda karşılaştırılan altı haneli sayıyla yapılır. Sayı, önce taahhüt
  edilip sonra açılan rastgele değerlerden ve sertifika parmak izinden hesaplanır; araya giren bir cihaz iki tarafa aynı
  sayıyı gösteremez. Ayrıntı: [`docs/eslesme.md`](docs/eslesme.md). Onay pencerelerinde "Reddet" varsayılandır.
- Her bilgisayar kendi anahtarını alır ve sadece bilgisayarlar arası bağlantıları açabilir; "Kaldır" anahtarı siler.
  "Tüm eşleşmeleri sıfırla" bütün anahtarları yeniler. Bluetooth'la bağlanan her cihaz bilgisayarda bir kez onaylanır.
- Telefonda arama, SMS, rehber, bildirim, klasör ve uzaktan kontrol izinleri bilgisayar başınadır ve yeni bilgisayarda
  kapalı başlar. Köprü TV sadece ev ağından bağlantı kabul eder; kontrol ya da izleme sırasında ekranda bunu gösterir.
- İnternetten erişim kullanıcının kendi tünel adresiyle ve sadece açıkken çalışır.
- Connections are TLS-encrypted and pinned. Network pairing uses a commit-then-reveal six-digit comparison code bound
  to the server certificate (see `docs/eslesme.md`). Each paired PC has its own revocable token; phone permissions are
  per computer and off by default; Köprü TV only accepts local-network connections.

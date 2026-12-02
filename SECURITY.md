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
  alınan parmak iziyle doğrular. Eşleşme QR kodla ya da bilgisayarda onaylanan, iki ekranda aynı görünen altı haneli
  sayıyla yapılır.
- Uzaktan kontrol, ekran, dosya, SMS ve bildirim paylaşımı kullanıcı açana kadar kapalıdır.
- İnternetten erişim kullanıcının kendi tünel adresiyle ve sadece açıkken çalışır.
- Connections are TLS-encrypted and pinned to the certificate fingerprint exchanged during pairing. Remote control,
  screen, file, SMS and notification sharing are off until the user turns them on.

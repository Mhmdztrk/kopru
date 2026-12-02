# Kod okutmadan eşleşme (sürüm 2)

Telefonun bilgisayarla (`TPH2`), Köprü'lerin birbiriyle (`TPR2`) ve telefonun/bilgisayarın Köprü TV ile (`TAP2`)
ağ üzerinden, kod okutmadan eşleşmesi. Eski biçim (`TPHN`, `TPRQ`, `TAPR`, `TPAR`) kaldırıldı: istemci kendi seçtiği
rastgele değerle sayıyı önceden hesaplayıp araya girebiliyordu.

## Neden böyle

İki ekranda görünen altı haneli sayı, aradaki bir cihazın iki tarafa da aynı sayıyı göstermesini engellemelidir.
Bunun için istemci kendi rastgele değerini **önce taahhüt eder** (özetini yollar), sunucu kendi rastgele değerini
**ondan sonra** yollar, istemci değerini **en son açar**. Araya giren cihaz bir tarafın değerini görmeden diğer tarafa
bağlanmak zorunda kalır; aynı sayıyı tutturma olasılığı milyonda birdir. Sayı her iki tarafın gördüğü sertifika
parmak izini de içerir: araya giren cihazın sertifikası sayıyı değiştirir.

Kullanıcı sayıyı **iki ekranda da** karşılaştırır: sunucuda (bilgisayar/TV) "İzin ver", istemcide (telefon/bilgisayar)
"Sayılar aynı". İstemci, kullanıcı "Sayılar aynı" demeden gelen eşleşmeyi kaydetmez.

## Değerler

- `nonceC`, `nonceS`: 16 rastgele bayt (güvenli rastgele üretici), URL'ye uygun Base64, dolgusuz → 22 karakter.
  Alıcı kontrol eder: 16–64 karakter, sadece `A-Z a-z 0-9 - _`.
- `commit` = SHA-256( UTF-8(`nonceC`) ), küçük harf onaltılık → 64 karakter.
- `fpServer`: sunucunun TLS sertifikasının kısa parmak izi (DER'in SHA-256'sının ilk 16 baytı, URL Base64, dolgusuz).
  Sunucu kendi parmak izini, istemci bağlantıda gördüğü sertifikanınkini kullanır.
- `fpClient`: bilgisayarlar arası eşleşmede isteyen bilgisayarın parmak izi; telefon ve Köprü TV istemcilerinde boş dize.
- **Sayı** = SHA-256( UTF-8( `fpServer` + "|" + `fpClient` + "|" + `nonceC` + "|" + `nonceS` ) ) özetinin ilk 4 baytı
  little-endian işaretsiz 32 bit sayı olarak okunur, `% 1000000` alınır, `"### ###"` biçiminde yazılır
  (üç hane, boşluk, üç hane; baştaki sıfırlar korunur).

### Test değerleri (her uygulama bunlarla birim testi yapmalı)

```
fpServer = "Yl3Ohl44CAAmoQOiCQkpFA"
fpClient = "_HizLimeZhaS-9zAvlRzOA"   (sadece bilgisayarlar arası örnekte)
nonceC   = "q5n2bWm9V0xT3rKfYc8pLA"
nonceS   = "Z7uJ1eR4sG0hW2dQ6vN8kB"

commit(nonceC)                         = 89cd5e5925e36ec434c6875f3d338614113921ab50aba7f17b8f9fec37582c46
sayı(fpServer, "",       nonceC, nonceS) = "928 206"
sayı(fpServer, fpClient, nonceC, nonceS) = "327 095"
```

## Ortak kurallar

- Yalnızca ev ağından: internet tünelinden gelen istekler reddedilir. Köprü TV ve bilgisayar, kaynak adresi geri
  döngü (127.0.0.0/8, ::1) ya da yerel olmayan (özel ağ, bağlantı-yerel, fc00::/7 dışı) bağlantılardan gelen eşleşme
  isteklerini kabul etmez.
- Sunucuda aynı anda tek istek beklenir; ikincisine "meşgul" denir. Bir istek reddedilince aynı kaynak adres 60 saniye
  boyunca yeni istek gönderemez. Bir istek cevaplandıktan sonra 3 saniye hiçbir istek kabul edilmez.
- İsteğin ilk satırı/baytları 10 saniyede gelmezse bağlantı kapanır. Kullanıcıya sorulan istek 2 dakikada cevaplanmazsa
  reddedilmiş sayılır. İstemci bağlantıyı kapatırsa sunucudaki soru hemen kapanır.
- Ad: kontrol, biçim ve satır/paragraf ayırıcı karakterler (Unicode Cc, Cf, Zl, Zp) atılır, boşluklar teke indirilir,
  en çok 40 karaktere kısaltılır; boş kalırsa "Adsız cihaz".
- Onay penceresi/paneli: varsayılan ve odaktaki düğme **Reddet**; "İzin ver" ilk 2 saniye pasiftir; pencere klavye
  odağını çalmaz; isteğin kaynak IP adresi de gösterilir; ad eşleşmiş bir cihazın adıyla aynıysa uyarı yazılır.
  Köprü TV'de onay düğmeleri sadece kumandanın tuşlarıyla çalışır (dokunma olaylarını yok sayar), böylece eşleşmiş
  bir cihaz uzaktan dokunarak kendine onay veremez.
- İstemci (telefon/bilgisayar) sayıyı sunucunun değerini aldıktan hemen sonra gösterir ve "Sayılar aynı" / "Vazgeç"
  sorar. Vazgeçilirse bağlantıyı kapatır. Sunucudan eşleşme gelse bile kullanıcı "Sayılar aynı" demeden kaydetmez.
- Sunucu eski sürümse (yeni türü tanımayıp bağlantıyı cevapsız kapatırsa) istemci eski yönteme **geçmez**;
  "Karşı taraftaki Köprü güncel değil, güncelleyin" der.

## TPH2: telefon → bilgisayar (TLS 8766, satır tabanlı)

Selam: tür `TPH2`, sayı `1`, anahtar boş. Satırlar UTF-8, `\n` ile biter; `<b64>` standart Base64.

```
T → B   req <b64 telefon adı> <commit>
B → T   nonce <nonceS>                 (ya da: err <b64 neden>  → bağlantı kapanır)
T → B   reveal <nonceC>
B       SHA-256(nonceC) == commit değilse kapatır. Sayıyı gösterip sorar.
B → T   ok <b64 eşleşme bağlantısı>    (kabul)   ya da   err <b64 neden>   (ret, süre doldu)
```

Eşleşme bağlantısı QR kodundakiyle aynı biçimdedir (`kopru://pair?host=..&port=..&t=..&fp=..&n=..[&r=..]`).
Telefon, bağlantıdaki `fp`'nin TLS'te gördüğü parmak iziyle aynı olduğunu kontrol eder; adresi ulaştığı adres olarak
saklar.

## TPR2: bilgisayar → bilgisayar (TLS 8766, satır tabanlı)

Selam: tür `TPR2`, sayı `1`, anahtar boş.

```
A → B   req <b64 A'nın adı> <fpA> <commit>
B → A   nonce <nonceS>                 (ya da err)
A → B   reveal <nonceC>
B       commit doğrulanır; sayı(fpB, fpA, nonceC, nonceS) gösterilir; A'da da aynı sayı (fpB'yi TLS'ten görerek) gösterilir.
B → A   ok                              (B'de kabul edildi)   ya da   err <b64>
A       kullanıcı A'da "Sayılar aynı" derse:
A → B   code <b64 A'nın B için eşleşme kodu>
B → A   ok <b64 B'nin A için eşleşme kodu>
```

Eşleşme kodları, karşı bilgisayara özel üretilen anahtarı taşır (her bilgisayara ayrı anahtar; bkz. bilgisayar
programındaki `ComputerPeers`). `code` içindeki parmak izi `fpA` ile aynı olmalıdır.

## TAP2: telefon/bilgisayar → Köprü TV (TLS 8775, ikili)

Selam: tür `TAP2`, sayı `1`, anahtar alanı = `commit` (64 ASCII karakter). Ardından `[u8 uzunluk][UTF-8 ad]`.

```
TV → İ  [6][u8 n][nonceS]       değer gönderildi
        [5]                     meşgul (başka istek bekliyor ya da az önce cevaplandı / reddedilen adres beklemede)
        [7]                     eşleşme kapalı: Köprü TV'nin ana ekranı açık değil (bkz. aşağısı)
İ → TV  [u8 n][nonceC]
TV      commit doğrulanmazsa kapatır; paneli sayıyla gösterir.
TV → İ  [1][u8 n][anahtar]      kabul   |   [4]   ret ya da süre doldu
```

Köprü TV, `TAP2` isteğini sadece ana ekranı açıkken ya da `koprutv://pair` bağlantısından sonraki 2 dakika içinde
kabul eder. İstemci önce kumanda bağlantısından `koprutv://pair` açtırır. `TPAR` (ekrandaki kodla eşleşme) kaldırıldı.

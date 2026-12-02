using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

// Televizyondaki Köprü TV uygulamasıyla bağlantı (bkz. tv/TASARIM.md, 2. bölüm). Köprü TV televizyonun ekranını
// bilgisayardaki ekran akışıyla aynı biçimde (KSC3) gönderir. Bir kez eşleşilir (TAP2, bkz. docs/eslesme.md): iki
// ekranda aynı sayı görünür, televizyonda kumandayla, burada "Sayılar aynı" ile onaylanır; karşılığında bir anahtar
// alınır ve televizyonun sertifikasının parmak izi saklanır. Sonraki bağlantılarda sertifika bu parmak iziyle doğrulanır.
static class KopruTv
{
    public const int Port = 8775;
    public const string OpenLink = "koprutv://open";
    public const string ShareLink = "koprutv://share";
    public const string PairLink = "koprutv://pair";
    const string ScreenKind = "TSCR";
    const string ApproveKind = "TAP2";
    const int ApproveVersion = 1;
    const byte PairOk = 1;
    const byte PairRejected = 4;
    const byte PairBusy = 5;
    const byte PairNonce = 6;
    const byte PairClosed = 7;
    const string PointerKind = "TPTR";
    const int PointerVersion = 1;
    const byte PointerReady = 1;
    const byte PointerDisabled = 2;
    const byte PointerUnknown = 3;
    public const string PointerLink = "koprutv://pointer";
    static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(5);

    public sealed record Paired(string Token, string Fingerprint);

    public const string OutdatedMessage = "Köprü TV güncel değil, televizyonda güncelleyin.";

    // Kod yazmadan eşleşme (TAP2): Köprü TV ekranında sayıyla "İzin ver / Reddet" çıkar. Sıra: bu bilgisayar kendi
    // rastgele değerinin özetini yollar, Köprü TV kendi değerini gönderir, bu bilgisayar kendi değerini açar; iki
    // ekrandaki sayı televizyonun sertifikasından ve iki değerden hesaplanır. showNumber o sayıyla çağrılır. confirmed:
    // kullanıcı burada "Sayılar aynı" deyince true olur; Köprü TV kabul etse de o demeden eşleşme kaydedilmez.
    // Unreachable: Köprü TV'ye hiç bağlanılamadı (henüz açılıyor olabilir).
    public static async Task<(Paired? Result, string? Error, bool Unreachable)> RequestApprovalAsync(
        string host, Action<string> showNumber, Task<bool> confirmed, CancellationToken cancel)
    {
        string? fingerprint = null;
        var clientNonce = PairCode.NewNonce();
        var answered = false;
        try
        {
            await using var stream = await ConnectAsync(host, certificate =>
            {
                fingerprint = Pairing.Fingerprint(certificate);
                return true;
            }, cancel);
            if (fingerprint == null)
                return (null, "Köprü TV'nin kimliği okunamadı. Yeniden deneyin.", false);

            await stream.WriteAsync(Hello(ApproveKind, ApproveVersion, PairCode.Commit(clientNonce)), cancel);
            await stream.WriteAsync(Short(Encoding.UTF8.GetBytes(PairCode.CleanName(Environment.MachineName))), cancel);
            await stream.FlushAsync(cancel);

            // Eski Köprü TV bu isteği tanımaz, cevap vermeden kapatır.
            var status = new byte[1];
            if (await stream.ReadAsync(status, cancel) == 0)
                return (null, OutdatedMessage, false);
            answered = true;
            switch (status[0])
            {
                case PairNonce:
                    break;
                case PairBusy:
                    return (null, "Köprü TV başka bir isteği bekliyor ya da az önce bir istek reddedildi. Biraz sonra yeniden deneyin.", false);
                case PairClosed:
                    return (null, "Köprü TV'de eşleşme kapalı. Televizyonda Köprü TV'yi açın, ana ekranı açıkken yeniden deneyin.", false);
                default:
                    return (null, "Köprü TV beklenmeyen bir yanıt verdi. Uygulamayı güncelleyip yeniden deneyin.", false);
            }

            var serverNonce = Encoding.ASCII.GetString(await ReadShortAsync(stream, cancel));
            if (!PairCode.IsNonce(serverNonce))
                return (null, "Köprü TV beklenmeyen bir yanıt verdi. Uygulamayı güncelleyip yeniden deneyin.", false);
            await stream.WriteAsync(Short(Encoding.ASCII.GetBytes(clientNonce)), cancel);
            await stream.FlushAsync(cancel);
            showNumber(PairCode.Number(fingerprint, "", clientNonce, serverNonce));

            if (await stream.ReadAsync(status, cancel) == 0)
                return (null, "Köprü TV bağlantıyı kapattı. Yeniden deneyin.", false);
            switch (status[0])
            {
                case PairOk:
                    var token = Encoding.ASCII.GetString(await ReadShortAsync(stream, cancel));
                    if (!await confirmed.WaitAsync(cancel))
                        return (null, "İptal edildi.", false);
                    return (new Paired(token, fingerprint), null, false);
                case PairRejected:
                    return (null, "İstek televizyonda reddedildi ya da süresi doldu.", false);
                default:
                    return (null, "Köprü TV beklenmeyen bir yanıt verdi. Uygulamayı güncelleyip yeniden deneyin.", false);
            }
        }
        catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            return (null, "Köprü TV'ye ulaşılamadı. Televizyonda Köprü TV kurulu ve açık mı?", true);
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e) || e is AuthenticationException)
        {
            if (cancel.IsCancellationRequested)
                throw;
            return (null, answered ? "Köprü TV ile bağlantı koptu. Yeniden deneyin." : OutdatedMessage, false);
        }
    }

    // [u8 uzunluk][baytlar]
    static byte[] Short(byte[] bytes) => [(byte)Math.Min(bytes.Length, byte.MaxValue), .. bytes.AsSpan(0, Math.Min(bytes.Length, byte.MaxValue))];

    static async Task<byte[]> ReadShortAsync(Stream stream, CancellationToken cancel)
    {
        var length = new byte[1];
        await stream.ReadExactlyAsync(length, cancel);
        var bytes = new byte[length[0]];
        await stream.ReadExactlyAsync(bytes, cancel);
        return bytes;
    }

    // Fare (TPTR, Köprü TV 1.2): bağlanır ve Köprü TV'nin durumunu okur. Hazırsa komut yazılacak bağlantı döner,
    // değilse kullanıcıya gösterilecek açıklama. Biçim tv/TASARIM.md'de.
    public static async Task<(SslStream? Link, string? Error, bool Disabled)> OpenPointerAsync(
        string host, string token, string fingerprint, CancellationToken cancel)
    {
        var stream = await OpenAsync(host, PointerKind, PointerVersion, token, fingerprint, cancel);
        try
        {
            var status = new byte[1];
            if (await stream.ReadAsync(status, cancel) == 0)
                return Fail("Televizyondaki Köprü TV fareyi bilmiyor. Köprü TV'nin yeni sürümünü (1.2) kurun.");
            return status[0] switch
            {
                PointerReady => (stream, null, false),
                PointerDisabled => Fail("Televizyonda Köprü TV'nin fare izni kapalı. Televizyonda Ayarlar > Erişilebilirlik'ten \"Köprü TV: telefondan fare\"yi açın.", disabled: true),
                PointerUnknown => Fail("Köprü TV bu bilgisayarı tanımadı. Yeniden eşleşin."),
                _ => Fail("Köprü TV beklenmeyen bir yanıt verdi."),
            };
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }

        (SslStream?, string?, bool) Fail(string error, bool disabled = false)
        {
            stream.Dispose();
            return (null, error, disabled);
        }
    }

    // Fare komutları: [tür][yük], sayılar little endian.
    public static byte[] PointerTap(double x, double y)
    {
        var message = new byte[5];
        message[0] = 7;
        BitConverter.TryWriteBytes(message.AsSpan(1), (ushort)Math.Round(Math.Clamp(x, 0, 1) * ushort.MaxValue));
        BitConverter.TryWriteBytes(message.AsSpan(3), (ushort)Math.Round(Math.Clamp(y, 0, 1) * ushort.MaxValue));
        return message;
    }

    // Çentikler parmak yönünde: pozitif y içeriği aşağı çeker (tekerleği yukarı çevirmek gibi).
    public static byte[] PointerScroll(int dx, int dy)
    {
        var message = new byte[5];
        message[0] = 4;
        BitConverter.TryWriteBytes(message.AsSpan(1), (short)Math.Clamp(dx, short.MinValue, short.MaxValue));
        BitConverter.TryWriteBytes(message.AsSpan(3), (short)Math.Clamp(dy, short.MinValue, short.MaxValue));
        return message;
    }

    public static readonly byte[] PointerBack = [5];
    public static readonly byte[] PointerKeepAlive = [0];

    // Ekran akışı: TLS kurulur, sertifika saklanan parmak iziyle doğrulanır, selam gider. Akışı okumak çağıranın işi.
    // Parmak izi tutmazsa AuthenticationException atılır.
    public static Task<SslStream> OpenScreenAsync(string host, string token, string fingerprint, CancellationToken cancel) =>
        OpenAsync(host, ScreenKind, ScreenStream.Version, token, fingerprint, cancel);

    // Eşleşilmiş Köprü TV'ye anahtarla açılan bağlantılar (ekran, fare): sertifika saklanan parmak iziyle doğrulanır.
    static async Task<SslStream> OpenAsync(string host, string kind, int version, string token, string fingerprint, CancellationToken cancel)
    {
        var stream = await ConnectAsync(host, certificate => Pairing.Fingerprint(certificate) == fingerprint, cancel);
        try
        {
            await stream.WriteAsync(Hello(kind, version, token), cancel);
            await stream.FlushAsync(cancel);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    static async Task<SslStream> ConnectAsync(string host, Func<X509Certificate2, bool> trust, CancellationToken cancel)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(ConnectLimit);
            await client.ConnectAsync(host, Port, limit.Token);
            var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate != null && trust(X509CertificateLoader.LoadCertificate(certificate.GetRawCertData())),
            }, limit.Token);
            return stream;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // Selam bilgisayardaki bağlantılarla aynı: tür (4 bayt), sayı (4 bayt), anahtar uzunluğu (1 bayt), anahtar.
    static byte[] Hello(string kind, int number, string token)
    {
        var tokenBytes = Encoding.ASCII.GetBytes(token);
        var hello = new byte[9 + tokenBytes.Length];
        Encoding.ASCII.GetBytes(kind, hello);
        BitConverter.TryWriteBytes(hello.AsSpan(4), number);
        hello[8] = (byte)tokenBytes.Length;
        tokenBytes.CopyTo(hello, 9);
        return hello;
    }
}

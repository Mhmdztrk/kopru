using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

// Televizyondaki Köprü TV uygulamasıyla bağlantı (bkz. tv/TASARIM.md, 2. bölüm). Köprü TV televizyonun ekranını
// bilgisayardaki ekran akışıyla aynı biçimde (KSC3) gönderir. Bir kez eşleşilir: Köprü TV ekranındaki 6 haneli kod
// girilir, karşılığında bir anahtar alınır ve televizyonun sertifikasının parmak izi saklanır. Sonraki bağlantılarda
// sertifika bu parmak iziyle doğrulanır.
static class KopruTv
{
    public const int Port = 8775;
    public const string OpenLink = "koprutv://open";
    public const string ShareLink = "koprutv://share";
    public const string PairLink = "koprutv://pair";
    const string PairKind = "TPAR";
    const string ScreenKind = "TSCR";
    const int PairVersion = 1;
    const byte PairOk = 1;
    const byte PairWrongCode = 2;
    const byte PairLocked = 3;
    const byte PairRejected = 4;
    const byte PairBusy = 5;
    const string ApproveKind = "TAPR";
    static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(5);

    public sealed record Paired(string Token, string Fingerprint);

    // Başarılıysa anahtar ve parmak izi, değilse kullanıcıya gösterilecek açıklama döner.
    public static async Task<(Paired? Result, string? Error)> PairAsync(string host, string code, CancellationToken cancel)
    {
        code = code.Trim();
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
            return (null, "Kod 6 rakamdan oluşur. Televizyonda Köprü TV'nin ekranındaki kodu yazın.");
        string? fingerprint = null;
        try
        {
            await using var stream = await ConnectAsync(host, certificate =>
            {
                fingerprint = Pairing.Fingerprint(certificate);
                return true;
            }, cancel);
            await stream.WriteAsync(Hello(PairKind, PairVersion, code), cancel);
            var name = Encoding.UTF8.GetBytes(Environment.MachineName);
            if (name.Length > 64)
                name = name[..64];
            await stream.WriteAsync(new[] { (byte)name.Length }.Concat(name).ToArray(), cancel);
            await stream.FlushAsync(cancel);

            var status = new byte[1];
            await stream.ReadExactlyAsync(status, cancel);
            switch (status[0])
            {
                case PairOk:
                    var length = new byte[1];
                    await stream.ReadExactlyAsync(length, cancel);
                    var token = new byte[length[0]];
                    await stream.ReadExactlyAsync(token, cancel);
                    return fingerprint == null
                        ? (null, "Köprü TV'nin kimliği okunamadı. Yeniden deneyin.")
                        : (new Paired(Encoding.ASCII.GetString(token), fingerprint), null);
                case PairWrongCode:
                    return (null, "Kod yanlış. Televizyonda Köprü TV'nin ekranındaki 6 haneli kodu yazın.");
                case PairLocked:
                    return (null, "Çok fazla yanlış deneme oldu, televizyonda yeni bir kod çıktı. Onu yazın.");
                default:
                    return (null, "Köprü TV beklenmeyen bir yanıt verdi. Uygulamayı güncelleyip yeniden deneyin.");
            }
        }
        catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            return (null, "Köprü TV'ye ulaşılamadı. Televizyonda Köprü TV kurulu ve açık mı?");
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e) || e is AuthenticationException)
        {
            if (cancel.IsCancellationRequested)
                throw;
            return (null, "Köprü TV ile bağlantı koptu. Yeniden deneyin.");
        }
    }

    // Kod yazmadan eşleşme: Köprü TV ekranında "İzin ver / Reddet" çıkar. Bağlantı kurulunca showCode, iki ekranda
    // görünmesi gereken sayıyla çağrılır (televizyonun sertifikasından ve bu isteğin rastgele değerinden hesaplanır).
    // Outdated: televizyondaki Köprü TV bunu bilmiyor (1.0), kodla eşleşilmeli.
    public static async Task<(Paired? Result, string? Error, bool Outdated)> RequestApprovalAsync(
        string host, Action<string> showCode, CancellationToken cancel)
    {
        string? fingerprint = null;
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        try
        {
            await using var stream = await ConnectAsync(host, certificate =>
            {
                fingerprint = Pairing.Fingerprint(certificate);
                return true;
            }, cancel);
            if (fingerprint == null)
                return (null, "Köprü TV'nin kimliği okunamadı. Yeniden deneyin.", false);
            showCode(ComputerPeers.VerificationCode(fingerprint, nonce));

            await stream.WriteAsync(Hello(ApproveKind, PairVersion, nonce), cancel);
            var name = Encoding.UTF8.GetBytes(Environment.MachineName);
            if (name.Length > 64)
                name = name[..64];
            await stream.WriteAsync(new[] { (byte)name.Length }.Concat(name).ToArray(), cancel);
            await stream.FlushAsync(cancel);

            var status = new byte[1];
            if (await stream.ReadAsync(status, cancel) == 0)
                return (null, null, true);
            switch (status[0])
            {
                case PairOk:
                    var length = new byte[1];
                    await stream.ReadExactlyAsync(length, cancel);
                    var token = new byte[length[0]];
                    await stream.ReadExactlyAsync(token, cancel);
                    return (new Paired(Encoding.ASCII.GetString(token), fingerprint), null, false);
                case PairRejected:
                    return (null, "İstek televizyonda reddedildi ya da süre doldu.", false);
                case PairBusy:
                    return (null, "Köprü TV başka bir isteği bekliyor. Biraz sonra yeniden deneyin.", false);
                default:
                    return (null, "Köprü TV beklenmeyen bir yanıt verdi. Uygulamayı güncelleyip yeniden deneyin.", false);
            }
        }
        catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            return (null, "Köprü TV'ye ulaşılamadı. Televizyonda Köprü TV kurulu ve açık mı?", false);
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e) || e is AuthenticationException)
        {
            if (cancel.IsCancellationRequested)
                throw;
            return (null, "Köprü TV ile bağlantı koptu. Yeniden deneyin.", false);
        }
    }

    // Ekran akışı: TLS kurulur, sertifika saklanan parmak iziyle doğrulanır, selam gider. Akışı okumak çağıranın işi.
    // Parmak izi tutmazsa AuthenticationException atılır.
    public static async Task<SslStream> OpenScreenAsync(string host, string token, string fingerprint, CancellationToken cancel)
    {
        var stream = await ConnectAsync(host, certificate => Pairing.Fingerprint(certificate) == fingerprint, cancel);
        try
        {
            await stream.WriteAsync(Hello(ScreenKind, ScreenStream.Version, token), cancel);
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

using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Google TV'nin kendi kumanda yöntemi ("Android TV Remote" 2. sürüm, bkz. tv/TASARIM.md). Televizyona hiçbir şey kurmak
// gerekmez: bilgisayar televizyonla bir kez eşleşir (TV'de çıkan kod girilir), sonra tuş, ses, yazı ve uygulama açma
// komutları gider; televizyon da açık mı, hangi uygulama açık, ses kaç, bunları bildirir.

// Bu bilgisayarın televizyona gösterdiği kimlik. Televizyon eşleşince bu sertifikaya güvenir; kaybolursa yeniden
// eşleşmek gerekir. Bu yüzden bir kez üretilip saklanır.
static class TvIdentity
{
    static readonly Lock Gate = new();
    static X509Certificate2? _certificate;

    public static X509Certificate2 Certificate
    {
        get
        {
            lock (Gate)
                return _certificate ??= LoadOrCreate();
        }
    }

    static X509Certificate2 LoadOrCreate()
    {
        var path = Path.Combine(AppSettings.DataDirectory, "tv-kumanda.pfx");
        if (File.Exists(path))
        {
            try
            {
                return X509CertificateLoader.LoadPkcs12FromFile(path, null);
            }
            catch (CryptographicException)
            {
                // Bozuksa yenisi üretilir; televizyonla yeniden eşleşmek gerekir.
            }
        }

        // Televizyon eşleşme kodunu RSA anahtarının sayılarından hesaplar, bu yüzden RSA olmalı.
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Kopru", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.Now;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(30));
        var pfx = created.Export(X509ContentType.Pfx);
        Directory.CreateDirectory(AppSettings.DataDirectory);
        File.WriteAllBytes(path, pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }
}

static class TvTls
{
    static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(5);

    // Televizyonun sertifikası kendi imzalı: eşleşmeden önce doğrulanacak bir şey yok, kabul edilir. Eşleşme kodu
    // iki tarafın sertifikasından hesaplandığı için araya giren biri eşleşmeyi tamamlayamaz.
    public static async Task<(TcpClient Client, SslStream Stream, X509Certificate2 Server)> ConnectAsync(
        string host, int port, CancellationToken cancel)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(ConnectLimit);
            await client.ConnectAsync(host, port, limit.Token);
            var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            var identity = TvIdentity.Certificate;
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                ClientCertificates = [identity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, limit.Token);
            var server = stream.RemoteCertificate is { } remote
                ? X509CertificateLoader.LoadCertificate(remote.GetRawCertData())
                : throw new AuthenticationException("Televizyon sertifika göndermedi");
            return (client, stream, server);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

// Eşleşme: TV'ye istek gider, TV ekranında 6 haneli (0-9, A-F) bir kod çıkar, kullanıcı kodu yazınca biter.
sealed class TvPairing : IDisposable
{
    public const int Port = 6467;
    const int StatusOk = 200;
    const int StatusBadSecret = 402;
    const int HexEncoding = 3;
    const int CodeLength = 6;
    const int InputRole = 1;
    static readonly TimeSpan ReplyLimit = TimeSpan.FromSeconds(10);

    public enum Result { Paired, Mistyped, Rejected }

    readonly TcpClient _client;
    readonly SslStream _stream;
    readonly X509Certificate2 _server;

    TvPairing(TcpClient client, SslStream stream, X509Certificate2 server)
    {
        _client = client;
        _stream = stream;
        _server = server;
    }

    public static string ClientName => $"Köprü ({Environment.MachineName})";

    // Eşleşilen televizyonun kumanda sertifikası: eşleşme bitince saklanır, kumanda sonra sadece ona bağlanır.
    public string ServerFingerprint => Pairing.Fingerprint(_server);

    // TV kodu ekranında gösterene kadar sürer. Dönünce kod TV'de görünüyordur.
    public static async Task<TvPairing> StartAsync(string host, CancellationToken cancel)
    {
        var (client, stream, server) = await TvTls.ConnectAsync(host, Port, cancel);
        var pairing = new TvPairing(client, stream, server);
        try
        {
            await pairing.SendAsync(Outer().Message(10, new ProtoWriter().Text(1, "atvremote").Text(2, ClientName)), cancel);
            while (true)
            {
                var reply = await pairing.ReceiveAsync(cancel);
                if (reply.Number(2) != StatusOk)
                    throw new IOException("Televizyon eşleşmeyi kabul etmedi");
                if (reply.Has(11))
                    await pairing.SendAsync(Outer().Message(20, new ProtoWriter()
                        .Message(1, Encoding())
                        .Number(3, InputRole)), cancel);
                else if (reply.Has(20))
                    await pairing.SendAsync(Outer().Message(30, new ProtoWriter()
                        .Message(1, Encoding())
                        .Number(2, InputRole)), cancel);
                else if (reply.Has(31))
                    return pairing;
                else
                    throw new InvalidDataException("Beklenmeyen yanıt");
            }
        }
        catch
        {
            pairing.Dispose();
            throw;
        }
    }

    // Mistyped: kod TV'ye gitmeden yanlış yazıldığı anlaşıldı, aynı oturumda yeniden denenebilir.
    // Rejected: TV kodu kabul etmedi; eşleşme baştan başlatılmalı.
    public async Task<Result> FinishAsync(string code, CancellationToken cancel)
    {
        if (Secret(TvIdentity.Certificate, _server, code) is not { } secret)
            return Result.Mistyped;
        await SendAsync(Outer().Message(40, new ProtoWriter().Bytes(1, secret)), cancel);
        // Yanlış kodda TV 402 (StatusBadSecret) döner ve oturumu kapatır.
        var reply = await ReceiveAsync(cancel);
        return reply.Number(2) == StatusOk && reply.Has(41) ? Result.Paired : Result.Rejected;
    }

    // Eşleşme sırrı: SHA-256(bizim modülüs, üs, TV'nin modülüs, üs, kodun son 4 hanesi). Kodun ilk 2 hanesi özetin ilk
    // baytıdır; tutmuyorsa kod yanlış yazılmıştır.
    public static byte[]? Secret(X509Certificate2 client, X509Certificate2 server, string code)
    {
        code = code.Trim().ToUpperInvariant();
        if (code.Length != CodeLength || !code.All(Uri.IsHexDigit))
            return null;
        using var clientKey = client.GetRSAPublicKey();
        using var serverKey = server.GetRSAPublicKey();
        if (clientKey == null || serverKey == null)
            return null;
        var ours = clientKey.ExportParameters(false);
        var theirs = serverKey.ExportParameters(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Minimal(ours.Modulus));
        hash.AppendData(Minimal(ours.Exponent));
        hash.AppendData(Minimal(theirs.Modulus));
        hash.AppendData(Minimal(theirs.Exponent));
        hash.AppendData(Convert.FromHexString(code[2..]));
        var secret = hash.GetHashAndReset();
        return secret[0] == Convert.ToByte(code[..2], 16) ? secret : null;
    }

    // Sayı baştaki sıfırlar olmadan, büyük uçlu (Python'daki int.to_bytes ile aynı).
    static byte[] Minimal(byte[]? value)
    {
        if (value == null)
            return [];
        var start = 0;
        while (start < value.Length - 1 && value[start] == 0)
            start++;
        return value[start..];
    }

    static ProtoWriter Outer() => new ProtoWriter().Number(1, 2).Number(2, StatusOk);

    static ProtoWriter Encoding() => new ProtoWriter().Number(1, HexEncoding).Number(2, CodeLength);

    async Task SendAsync(ProtoWriter message, CancellationToken cancel)
    {
        await _stream.WriteAsync(ProtoWriter.Framed(message.ToArray()), cancel);
        await _stream.FlushAsync(cancel);
    }

    async Task<ProtoMessage> ReceiveAsync(CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(ReplyLimit);
        return await ProtoMessage.ReadAsync(_stream, limit.Token);
    }

    public void Dispose()
    {
        _stream.Dispose();
        _client.Dispose();
        _server.Dispose();
    }
}

// IdentityChanged: adresteki cihazın sertifikası eşleşilen televizyonunki değil; yeniden eşleşmeden bağlanılmaz.
enum TvLink { Connecting, Ready, Unreachable, NeedsPairing, IdentityChanged }

// Kumandanın o anki durumu. Değişince yenisi oluşturulur.
sealed record TvStatus(TvLink Link, bool IsOn, string App, int Volume, int VolumeMax, bool Muted);

// Televizyonla açık kumanda bağlantısı. Kopunca kendiliğinden yeniden bağlanır; televizyon bu bilgisayarı tanımıyorsa
// eşleşme bekler (Resume ile devam eder).
// Televizyonun sertifikası saklanan parmak iziyle karşılaştırılır: adres başka bir cihaza geçtiyse (modem aynı adresi
// başkasına verdi ya da ağdaki bir cihaz televizyon gibi davranıyor) tuş ve yazı ona gitmez. Parmak izi eşleşmede
// saklanır; eski kayıtlarda ilk başarılı bağlantıda (televizyon bu bilgisayarı tanıyıp konuşunca) saklanır.
sealed class TvRemote : IDisposable
{
    public const int Port = 6466;
    public const int Short = 3;
    public const int StartLong = 1;
    public const int EndLong = 2;

    // Ping, tuş, yazı, güç, ses, uygulama bağlantısı. Sesli arama yok.
    const long Features = 1 | 2 | 4 | 32 | 64 | 512;
    static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LastRetry = TimeSpan.FromSeconds(10);

    readonly string _host;
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _writing = new(1, 1);
    TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    SslStream? _stream;
    long _active = Features;
    long _imeCounter;
    long _fieldCounter;
    bool _hasImeCounter;
    bool _hasFieldCounter;

    volatile string? _pinned;

    public TvRemote(string host, string? fingerprint)
    {
        _host = host;
        _pinned = fingerprint;
    }

    // Eski kayıtta parmak izi yoktu, ilk başarılı bağlantıda öğrenildi: pencere kaydeder.
    public event Action<string>? Pinned;

    // Yeniden eşleşince yeni televizyonun parmak izi verilir, sonra Resume çağrılır.
    public void Pin(string fingerprint) => _pinned = fingerprint;

    public TvStatus Status { get; private set; } = new(TvLink.Connecting, false, "", 0, 0, false);

    public event Action? Changed;

    public bool IsReady => Status.Link == TvLink.Ready;

    public void Start() => _ = Task.Run(RunAsync);

    // Eşleşme bitti: bekleyen bağlantı yeniden denenir.
    public void Resume() => _resume.TrySetResult();

    public void SendKey(int code, int direction = Short) =>
        _ = SendAsync(new ProtoWriter().Message(10, new ProtoWriter().Number(1, code).Number(2, direction)));

    // Yazı TV'de odaktaki alana eklenir (TV'nin klavyesi açıkken).
    public void SendText(string text)
    {
        if (text.Length == 0)
            return;
        var edit = new ProtoWriter()
            .Number(1, 1)
            .Message(2, new ProtoWriter().Number(1, text.Length).Number(2, text.Length).Text(3, text));
        _ = SendAsync(new ProtoWriter().Message(21, new ProtoWriter()
            .Number(1, _imeCounter)
            .Number(2, _fieldCounter)
            .Message(3, edit)));
    }

    // Uygulama ya da sayfa açar (ör. https://www.youtube.com veya koprutv://share).
    public Task<bool> LaunchAsync(string link) =>
        SendAsync(new ProtoWriter().Message(90, new ProtoWriter().Text(1, link)));

    async Task RunAsync()
    {
        var delay = FirstRetry;
        var silentCloses = 0;
        while (!_stop.IsCancellationRequested)
        {
            var heard = false;
            var identityChanged = false;
            try
            {
                var (client, stream, server) = await TvTls.ConnectAsync(_host, Port, _stop.Token);
                using (client)
                using (stream)
                using (server)
                {
                    var fingerprint = Pairing.Fingerprint(server);
                    if (_pinned is { } pinned && pinned != fingerprint)
                        identityChanged = true;
                    else
                    {
                        _stream = stream;
                        while (true)
                        {
                            var message = await ProtoMessage.ReadAsync(stream, _stop.Token);
                            if (!heard && _pinned == null)
                            {
                                _pinned = fingerprint;
                                Pinned?.Invoke(fingerprint);
                            }
                            heard = true;
                            silentCloses = 0;
                            delay = FirstRetry;
                            await HandleAsync(message);
                        }
                    }
                }
                if (identityChanged)
                {
                    await WaitForPairingAsync(TvLink.IdentityChanged);
                    continue;
                }
            }
            catch (AuthenticationException) when (!_stop.IsCancellationRequested)
            {
                await WaitForPairingAsync();
                continue;
            }
            catch (Exception e) when (LinkProtocol.IsDisconnect(e) || e is InvalidDataException)
            {
                if (_stop.IsCancellationRequested)
                    return;
                // Eşleşmiş bir bilgisayara televizyon önce ayarlarını gönderir. Hiçbir şey göndermeden iki kez
                // kapatıyorsa bu bilgisayarı tanımıyordur (TLS 1.3'te ret el sıkışmadan sonra gelir).
                if (!heard && e is not SocketException && e is not OperationCanceledException && ++silentCloses >= 2)
                {
                    silentCloses = 0;
                    await WaitForPairingAsync();
                    continue;
                }
            }
            catch (Exception e) when (!_stop.IsCancellationRequested)
            {
                // Beklenmeyen hata (ör. kimlik dosyası yazılamadı): kaydedilir, bağlantı yeniden denenir.
                ErrorLog.Write(e);
            }
            finally
            {
                _stream = null;
            }

            Update(Status with { Link = heard ? TvLink.Connecting : TvLink.Unreachable });
            try
            {
                await Task.Delay(delay, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, LastRetry.Ticks));
        }
    }

    async Task WaitForPairingAsync(TvLink state = TvLink.NeedsPairing)
    {
        _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Update(Status with { Link = state });
        try
        {
            await _resume.Task.WaitAsync(_stop.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        Update(Status with { Link = TvLink.Connecting });
    }

    async Task HandleAsync(ProtoMessage message)
    {
        if (message.Message(1) is { } configure)
        {
            _active = Features & configure.Number(1);
            await SendAsync(new ProtoWriter().Message(1, new ProtoWriter()
                .Number(1, _active)
                .Message(2, new ProtoWriter()
                    .Number(3, 1)
                    .Text(4, "1")
                    .Text(5, "atvremote")
                    .Text(6, "1.0.0"))));
        }
        else if (message.Has(2))
        {
            await SendAsync(new ProtoWriter().Message(2, new ProtoWriter().Number(1, _active)));
        }
        else if (message.Message(8) is { } ping)
        {
            await SendAsync(new ProtoWriter().Message(9, new ProtoWriter().Number(1, ping.Number(1))));
        }
        else if (message.Message(40) is { } start)
        {
            Update(Status with { Link = TvLink.Ready, IsOn = start.Number(1) != 0 });
        }
        else if (message.Message(20) is { } inject)
        {
            var app = inject.Message(1);
            _imeCounter = app?.Number(1) ?? 0;
            _fieldCounter = inject.Message(2)?.Number(1) ?? 0;
            _hasImeCounter = _imeCounter != 0;
            _hasFieldCounter = _fieldCounter != 0;
            if (app?.Text(12) is { Length: > 0 } package)
                Update(Status with { App = package });
        }
        else if (message.Message(22) is { } show)
        {
            if (show.Message(2) is { } field)
            {
                _fieldCounter = field.Number(1);
                _hasFieldCounter = true;
            }
        }
        else if (message.Message(21) is { } edit)
        {
            if (!_hasImeCounter)
                _imeCounter = edit.Number(1);
            if (!_hasFieldCounter)
                _fieldCounter = edit.Number(2);
        }
        else if (message.Message(50) is { } volume)
        {
            Update(Status with
            {
                Volume = (int)volume.Number(7),
                VolumeMax = (int)volume.Number(6),
                Muted = volume.Number(8) != 0,
            });
        }
    }

    // Bağlı değilse komut düşer (false): kumanda tuşu bağlantı yokken basılmış sayılmaz.
    async Task<bool> SendAsync(ProtoWriter message)
    {
        if (_stream is not { } stream)
            return false;
        await _writing.WaitAsync();
        try
        {
            await stream.WriteAsync(ProtoWriter.Framed(message.ToArray()), _stop.Token);
            await stream.FlushAsync(_stop.Token);
            return true;
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Okuma tarafı fark eder ve yeniden bağlanır.
            return false;
        }
        finally
        {
            _writing.Release();
        }
    }

    void Update(TvStatus status)
    {
        if (status == Status)
            return;
        Status = status;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _resume.TrySetCanceled();
        _stream?.Dispose();
    }
}

// Android tuş kodları (kumandanın gönderdiği).
static class TvKeys
{
    public const int Home = 3;
    public const int Back = 4;
    public const int Up = 19;
    public const int Down = 20;
    public const int Left = 21;
    public const int Right = 22;
    public const int Center = 23;
    public const int VolumeUp = 24;
    public const int VolumeDown = 25;
    public const int Power = 26;
    public const int Delete = 67;
    public const int Menu = 82;
    public const int PlayPause = 85;
    public const int Next = 87;
    public const int Previous = 88;
    public const int Rewind = 89;
    public const int FastForward = 90;
    public const int Mute = 164;
    public const int Settings = 176;
    public const int Input = 178;
}

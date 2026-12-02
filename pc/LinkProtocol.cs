using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

// Telefondaki uygulamanın Bluetooth, Wi-Fi ve USB'de kullandığı ortak akış biçimi.
// Açılış: 4 bayt tür ("TMC2" mikrofon, "TVID" görüntü, "TCTL" kontrol, "TSPK" bilgisayar sesi),
// 4 bayt örnekleme hızı, 1 bayt anahtar uzunluğu, anahtar.
// Ses akışı iki yönlü çerçevelerden oluşur: [1 bayt tür][2 bayt uzunluk][içerik]. Sayılar little endian.
static class LinkProtocol
{
    public const string AudioStream = "TMC2";
    public const string VideoStream = "TVID";
    public const string ControlStream = "TCTL";
    public const string SpeakerStream = "TSPK";
    public const string CompanionStream = "TCMP";
    public const string FileStream = "TFIL";
    public const string ScreenStream = "TSCR";
    public const string PeerStream = "TPCM";

    // Diğer bilgisayardan kontrol, ekran ve ses: telefonunkilerle aynı biçim, ama bilgisayarlar için verilen izinlerle.
    public const string PeerControlStream = "TPCC";
    public const string PeerScreenStream = "TPSC";
    public const string PeerSpeakerStream = "TPSP";

    // Ağda bulunan bilgisayardan eşleşme isteği (bkz. docs/eslesme.md). Anahtarsız gelir: isteyen henüz anahtarı bilmiyor.
    public const string PairRequestStream = "TPR2";

    // Ağda bulunan telefondan eşleşme isteği (bkz. PhonePairing). O da anahtarsız gelir.
    public const string PhonePairStream = "TPH2";

    // Telefonun anahtarıyla açılabilen akışlar. Bilgisayarlar bunları kendilerine verilen anahtarla açamaz.
    public static bool IsPhoneKind(string kind) =>
        kind is AudioStream or VideoStream or ControlStream or SpeakerStream or CompanionStream or FileStream or ScreenStream;

    // Eşleşmiş bilgisayarların kendi anahtarlarıyla açtığı akışlar (dosya alışverişi telefonunkiyle aynı türdür).
    public static bool IsPeerKind(string kind) =>
        kind is PeerStream or PeerControlStream or PeerScreenStream or PeerSpeakerStream or FileStream;

    const byte AudioFrame = 1;
    const byte MuteFrame = 2;

    public readonly record struct Hello(string Kind, int SampleRate, byte[] Token);

    public static async Task<Hello> ReadHelloAsync(Stream input, CancellationToken cancel)
    {
        var header = new byte[9];
        await input.ReadExactlyAsync(header, cancel);
        var token = new byte[header[8]];
        await input.ReadExactlyAsync(token, cancel);
        return new Hello(Encoding.ASCII.GetString(header, 0, 4), BitConverter.ToInt32(header, 4), token);
    }

    public static async Task RunAudioAsync(
        Stream input, Stream output, int sampleRate, AudioLink link,
        AudioSink sink, VoiceSettings voice, CancellationToken cancel)
    {
        if (sampleRate is < 8000 or > 192000)
            return;

        var session = Guid.NewGuid().ToString();
        using var writeLock = new SemaphoreSlim(1);

        async Task SendMuteAsync(bool muted)
        {
            await writeLock.WaitAsync(CancellationToken.None);
            try
            {
                await output.WriteAsync(new byte[] { MuteFrame, 1, 0, muted ? (byte)1 : (byte)0 });
                await output.FlushAsync();
            }
            catch (Exception e) when (IsDisconnect(e))
            {
                // Telefon gitmiş; okuma döngüsü de bunu görüp kapanacak.
            }
            finally
            {
                writeLock.Release();
            }
        }

        void OnMuteChanged(bool muted) => _ = SendMuteAsync(muted);

        voice.MuteChanged += OnMuteChanged;
        try
        {
            await SendMuteAsync(voice.Muted);

            var header = new byte[3];
            var payload = new byte[ushort.MaxValue];
            while (true)
            {
                await input.ReadExactlyAsync(header, cancel);
                var length = header[1] | header[2] << 8;
                await input.ReadExactlyAsync(payload.AsMemory(0, length), cancel);

                if (header[0] == AudioFrame)
                    sink.Feed(session, sampleRate, payload.AsSpan(0, length), link);
                else if (header[0] == MuteFrame && length > 0)
                    voice.SetMuted(payload[0] != 0);
            }
        }
        finally
        {
            voice.MuteChanged -= OnMuteChanged;
            sink.End(session);
        }
    }

    public static bool IsDisconnect(Exception e) =>
        e is IOException or EndOfStreamException or COMException or SocketException or WebSocketException
            or ObjectDisposedException or OperationCanceledException;
}

// Wi-Fi ve USB bağlantılarını kabul eder. Hepsi TLS'li ve gizli anahtarla korunur. Telefonun anahtarı sadece telefonun
// akışlarını açar; eşleşmiş her bilgisayarın kendi anahtarı vardır ve sadece bilgisayarlar arası akışları açar.
sealed class LinkServer(
    IPAddress host, int port, X509Certificate2 certificate, Func<byte[]> phoneToken,
    AudioSink sink, VoiceSettings voice, CameraFeed camera, PcControl control,
    CompanionHub companion, FileBridge files, ComputerPeers peers, PhonePairing phonePairing,
    Permissions permissions) : IDisposable
{
    static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(10);

    // Aynı anda açık bağlantı sınırı: ağdaki bir cihaz binlerce bağlantı açıp programı yoramasın. Telefon tek başına
    // 8-10 bağlantı açabildiği (ses, görüntü, kontrol, ekran, dosyalar) için adres başına sınır biraz geniş tutulur.
    const int MaxConnections = 64;
    const int MaxPerAddress = 16;

    // İnternet tünelinden gelenler tek kaynak sayılır.
    static readonly IPAddress TunnelSource = IPAddress.IPv6None;

    readonly TcpListener _listener = new(host, port);
    readonly CancellationTokenSource _stop = new();
    readonly Lock _gate = new();
    readonly Dictionary<IPAddress, int> _perAddress = [];
    int _open;
    CancellationTokenSource _phoneCut = new();

    public void Start()
    {
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    // Telefonun anahtarı değişti: eski anahtarla açılmış bağlantılar hemen kesilir.
    public void CutPhone() => Interlocked.Exchange(ref _phoneCut, new CancellationTokenSource()).Cancel();

    async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var address = Source(((IPEndPoint)client.Client.RemoteEndPoint!).Address);
                if (!TryOpen(address))
                {
                    client.Dispose();
                    continue;
                }
                _ = HandleAsync(client, address);
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Dinleyici kapatıldı.
        }
    }

    static IPAddress Source(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    bool TryOpen(IPAddress address)
    {
        lock (_gate)
        {
            var count = _perAddress.GetValueOrDefault(address);
            if (_open >= MaxConnections || count >= MaxPerAddress)
                return false;
            _open++;
            _perAddress[address] = count + 1;
            return true;
        }
    }

    void Close(IPAddress address)
    {
        lock (_gate)
        {
            _open--;
            if (_perAddress.GetValueOrDefault(address) <= 1)
                _perAddress.Remove(address);
            else
                _perAddress[address]--;
        }
    }

    async Task HandleAsync(TcpClient client, IPAddress address)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;

                // USB'de bağlantı adb üzerinden gelir, bu yüzden adresi yerel görünür.
                var link = IPAddress.IsLoopback(address) ? AudioLink.Usb : AudioLink.WiFi;
                await ServeAsync(client.GetStream(), link, address);
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e) || e is AuthenticationException)
        {
            // Bağlantı koptu ya da karşı taraf geçerli bir TLS istemcisi değil.
        }
        finally
        {
            Close(address);
        }
    }

    // İnternetten gelen bağlantı. TLS ve anahtar WebSocket'in içinde kaldığı için aradaki tünel içeriği göremez.
    public async Task ServeTunnelAsync(Stream transport)
    {
        if (!TryOpen(TunnelSource))
            return;
        try
        {
            await ServeAsync(transport, AudioLink.Internet, TunnelSource);
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e) || e is AuthenticationException)
        {
            // Bağlantı koptu ya da karşı taraf geçerli bir TLS istemcisi değil.
        }
        finally
        {
            Close(TunnelSource);
        }
    }

    async Task ServeAsync(Stream transport, AudioLink link, IPAddress address)
    {
        await using var stream = new SslStream(transport);

        LinkProtocol.Hello hello;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            limit.CancelAfter(HandshakeLimit);
            var options = new SslServerAuthenticationOptions { ServerCertificate = certificate };
            await stream.AuthenticateAsServerAsync(options, limit.Token);
            hello = await LinkProtocol.ReadHelloAsync(stream, limit.Token);
        }

        // Anahtarsız tek istek: bu bağlantı sadece eşleşme isteği iletebilir, kullanıcı onaylamadıkça hiçbir şey vermez.
        // Sadece ev ağından: internet tünelinden ve USB'den (geri döngü) gelmez.
        if (hello.Kind is LinkProtocol.PairRequestStream or LinkProtocol.PhonePairStream)
        {
            if (link == AudioLink.Internet || !PairCode.IsHomeNetwork(address))
                return;
            if (hello.Kind == LinkProtocol.PairRequestStream)
                await peers.RunPairRequestAsync(stream, address, _stop.Token);
            else
                await phonePairing.RunAsync(stream, address, _stop.Token);
            return;
        }

        var phone = phoneToken();
        if (LinkProtocol.IsPhoneKind(hello.Kind) && CryptographicOperations.FixedTimeEquals(hello.Token, phone))
        {
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _phoneCut.Token);
            // Kesilince bekleyen okuma da hemen biter.
            using var closing = cut.Token.Register(stream.Dispose);
            await ServePhoneAsync(stream, hello, link, cut.Token);
            return;
        }

        if (!LinkProtocol.IsPeerKind(hello.Kind))
            return;
        if (peers.FindByToken(hello.Token) is { } peer)
        {
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            using var tracked = peers.Track(peer.Fingerprint, cut);
            using var closing = cut.Token.Register(stream.Dispose);
            await ServePeerAsync(stream, hello, peer, link, cut.Token);
        }
        else if (hello.Kind == LinkProtocol.PeerStream && peers.IsInvite(hello.Token))
        {
            await peers.RunAsync(stream, null, hello.Token, _stop.Token);
        }
        else if (hello.Kind == LinkProtocol.PeerStream && CryptographicOperations.FixedTimeEquals(hello.Token, phone))
        {
            await ComputerPeers.RefuseOutdatedAsync(stream, _stop.Token);
        }
    }

    async Task ServePhoneAsync(SslStream stream, LinkProtocol.Hello hello, AudioLink link, CancellationToken cancel)
    {
        var internet = link == AudioLink.Internet;
        if (hello.Kind == LinkProtocol.AudioStream)
            await LinkProtocol.RunAudioAsync(stream, stream, hello.SampleRate, link, sink, voice, cancel);
        else if (hello.Kind == LinkProtocol.VideoStream)
            await camera.RunAsync(stream, internet, cancel);
        else if (hello.Kind == LinkProtocol.ControlStream)
            await ControlProtocol.RunAsync(stream, stream, control, cancel);
        else if (hello.Kind == LinkProtocol.SpeakerStream)
            await SpeakerFeed.RunAsync(stream, stream, hello.SampleRate, cancel);
        else if (hello.Kind == LinkProtocol.CompanionStream)
            await companion.RunAsync(stream, stream, link, cancel);
        else if (hello.Kind == LinkProtocol.FileStream)
            await files.RunAsync(stream, fromPeer: false, cancel);
        else if (hello.Kind == LinkProtocol.ScreenStream && hello.SampleRate >= ScreenStream.FirstVersion)
            await ScreenStream.RunAsync(stream, hello.SampleRate, () => permissions.ScreenSharing, internet, cancel);
        else if (hello.Kind == LinkProtocol.ScreenStream)
            await ScreenShare.RunAsync(stream, () => permissions.ScreenSharing, internet, cancel);
    }

    async Task ServePeerAsync(SslStream stream, LinkProtocol.Hello hello, PeerComputer peer, AudioLink link, CancellationToken cancel)
    {
        if (hello.Kind == LinkProtocol.PeerStream)
            await peers.RunAsync(stream, peer, null, cancel);
        else if (hello.Kind == LinkProtocol.FileStream)
            await files.RunAsync(stream, fromPeer: true, cancel);
        else if (hello.Kind == LinkProtocol.PeerControlStream)
            await ControlProtocol.RunAsync(stream, stream, control, cancel, _peerAccess);
        else if (hello.Kind == LinkProtocol.PeerScreenStream)
            await peers.WatchScreenAsync(stream, peer, hello.SampleRate, link == AudioLink.Internet, cancel);
        else if (hello.Kind == LinkProtocol.PeerSpeakerStream)
            await peers.ListenAsync(stream, peer, hello.SampleRate, cancel);
    }

    readonly PeerAccess _peerAccess = new(() => permissions.PeerManage, () => permissions.PeerInput);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}

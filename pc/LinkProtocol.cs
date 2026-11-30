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

    // Ağda bulunan bilgisayardan eşleşme isteği. Anahtarsız gelir: isteyen henüz anahtarı bilmiyor.
    public const string PairRequestStream = "TPRQ";

    // Ağda bulunan telefondan eşleşme isteği (bkz. PhonePairing). O da anahtarsız gelir.
    public const string PhonePairStream = "TPHN";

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

// Wi-Fi ve USB bağlantılarını kabul eder. Hepsi TLS'li ve gizli anahtarla korunur.
sealed class LinkServer(
    IPAddress host, int port, X509Certificate2 certificate, byte[] token,
    AudioSink sink, VoiceSettings voice, CameraFeed camera, PcControl control,
    CompanionHub companion, FileBridge files, ComputerPeers peers, PhonePairing phonePairing,
    Permissions permissions) : IDisposable
{
    static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(10);

    readonly TcpListener _listener = new(host, port);
    readonly CancellationTokenSource _stop = new();

    public void Start()
    {
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = HandleAsync(client);
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Dinleyici kapatıldı.
        }
    }

    async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;

                // USB'de bağlantı adb üzerinden gelir, bu yüzden adresi yerel görünür.
                var link = IPAddress.IsLoopback(((IPEndPoint)client.Client.RemoteEndPoint!).Address)
                    ? AudioLink.Usb
                    : AudioLink.WiFi;

                await ServeAsync(client.GetStream(), link);
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e) || e is AuthenticationException)
        {
            // Bağlantı koptu ya da karşı taraf geçerli bir TLS istemcisi değil.
        }
    }

    // İnternetten gelen bağlantı. TLS ve anahtar WebSocket'in içinde kaldığı için aradaki tünel içeriği göremez.
    public async Task ServeTunnelAsync(Stream transport)
    {
        try
        {
            await ServeAsync(transport, AudioLink.Internet);
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e) || e is AuthenticationException)
        {
            // Bağlantı koptu ya da karşı taraf geçerli bir TLS istemcisi değil.
        }
    }

    async Task ServeAsync(Stream transport, AudioLink link)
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
        // İnternetten gelmez; arama yalnızca ev ağında görünür.
        if (hello.Kind == LinkProtocol.PairRequestStream)
        {
            if (link != AudioLink.Internet)
                await peers.RunPairRequestAsync(stream, _stop.Token);
            return;
        }
        if (hello.Kind == LinkProtocol.PhonePairStream)
        {
            if (link != AudioLink.Internet)
                await phonePairing.RunAsync(stream, _stop.Token);
            return;
        }

        if (!CryptographicOperations.FixedTimeEquals(hello.Token, token))
            return;

        if (hello.Kind == LinkProtocol.AudioStream)
            await LinkProtocol.RunAudioAsync(stream, stream, hello.SampleRate, link, sink, voice, _stop.Token);
        else if (hello.Kind == LinkProtocol.VideoStream)
            await camera.RunAsync(stream, link == AudioLink.Internet, _stop.Token);
        else if (hello.Kind == LinkProtocol.ControlStream)
            await ControlProtocol.RunAsync(stream, stream, control, _stop.Token);
        else if (hello.Kind == LinkProtocol.SpeakerStream)
            await SpeakerFeed.RunAsync(stream, stream, hello.SampleRate, _stop.Token);
        else if (hello.Kind == LinkProtocol.CompanionStream)
            await companion.RunAsync(stream, stream, link, _stop.Token);
        else if (hello.Kind == LinkProtocol.FileStream)
            await files.RunAsync(stream, _stop.Token);
        else if (hello.Kind == LinkProtocol.ScreenStream && hello.SampleRate >= ScreenStream.FirstVersion)
            await ScreenStream.RunAsync(stream, hello.SampleRate, () => permissions.ScreenSharing, link == AudioLink.Internet, _stop.Token);
        else if (hello.Kind == LinkProtocol.ScreenStream)
            await ScreenShare.RunAsync(stream, () => permissions.ScreenSharing, link == AudioLink.Internet, _stop.Token);
        else if (hello.Kind == LinkProtocol.PeerStream)
            await peers.RunAsync(stream, _stop.Token);
        else if (hello.Kind == LinkProtocol.PeerControlStream)
            await ControlProtocol.RunAsync(stream, stream, control, _stop.Token, _peerAccess);
        else if (hello.Kind == LinkProtocol.PeerScreenStream)
            await peers.WatchScreenAsync(stream, hello.SampleRate, link == AudioLink.Internet, _stop.Token);
        else if (hello.Kind == LinkProtocol.PeerSpeakerStream)
            await peers.ListenAsync(stream, hello.SampleRate, _stop.Token);
    }

    readonly PeerAccess _peerAccess = new(() => permissions.PeerManage, () => permissions.PeerInput);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}

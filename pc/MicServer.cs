using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Telefonun bağlandığı yollar: Wi-Fi sayfası (HTTPS), uygulama için TLS bağlantısı, Bluetooth ve internet tüneli.
sealed class MicServer
{
    const int MaxChunkBytes = 64 * 1024;
    const string TunnelPath = "/kopru";

    // Cloudflare boşta kalan bağlantıyı yaklaşık 100 saniyede kapatıyor.
    static readonly TimeSpan TunnelKeepAlive = TimeSpan.FromSeconds(25);
    static readonly TimeSpan TunnelCheckLimit = TimeSpan.FromSeconds(8);

    readonly IPAddress _host;
    readonly int _port;
    readonly X509Certificate2 _certificate;
    readonly Timer _idleCheck;
    readonly BluetoothServer _bluetooth;
    readonly LinkServer _link;
    readonly PhoneLocator _locator;
    readonly string _tokenPath = Path.Combine(AppSettings.DataDirectory, "anahtar.txt");
    readonly string _fingerprint;
    readonly string _machine;
    readonly IPAddress _lanAddress;
    readonly IPAddress _shownAddress;
    // Telefonun anahtarı: "Tüm eşleşmeleri sıfırla" ile değişebilir, bu yüzden her istekte buradan okunur.
    volatile string _token;
    volatile byte[] _tokenBytes;
    WebApplication? _web;
    WebApplication? _tunnelWeb;
    CancellationTokenSource _tunnelCut = new();

    public MicServer(
        IPAddress host, int port, string? deviceName, string? wavPath, VoiceSettings voice,
        PcControl control, Permissions permissions, bool micBluetooth = true, bool dryRun = false)
    {
        _host = host;
        _port = port;
        Voice = voice;
        Control = control;
        Permissions = permissions;
        Companion = new CompanionHub(permissions);
        ComputerNotifications = new ComputerNotifications(permissions, Companion);
        control.Notifications = ComputerNotifications;
        control.RemoteAccessRequested = open =>
        {
            RemoteAccess = open;
            RemoteAccessChanged?.Invoke(open);
        };
        Files = new FileBridge(permissions, Companion);
        UsesFile = wavPath != null;

        Directory.CreateDirectory(AppSettings.DataDirectory);

        _lanAddress = Pairing.FindLanAddress();
        _token = Pairing.LoadOrCreateToken(AppSettings.DataDirectory);
        _tokenBytes = Encoding.UTF8.GetBytes(_token);
        _certificate = Pairing.LoadOrCreateCertificate(AppSettings.DataDirectory, _lanAddress);

        // Parmak izi uygulamanın sertifikayı doğrulamasını sağlar; tarayıcı bu değeri yok sayar.
        _fingerprint = Pairing.Fingerprint(_certificate);
        _shownAddress = host.Equals(IPAddress.Any) ? _lanAddress : host;
        // Telefonda birden fazla bilgisayar olabilir: ad listede görünür.
        _machine = Uri.EscapeDataString(Environment.MachineName);
        // Telefon ve bilgisayar istekleri aynı sırayı bekler: aynı anda tek onay penceresi açılır.
        var pairGate = new PairGate();
        Peers = new ComputerPeers(permissions, _shownAddress.ToString(), port, _fingerprint, pairGate, dryRun)
        {
            OfferFile = Files.Offer,
        };
        // Telefon, bilgisayarın adresi değişince onu ağda bununla bulur (bkz. Android'deki LanFinder).
        _locator = new PhoneLocator(_fingerprint, Environment.MachineName, port);
        PhonePairing = new PhonePairing(_fingerprint, () => _locator.Visible, () => PairingLink, pairGate);
        Discovery = new PeerDiscovery(Peers.OwnFingerprint, Peers.OwnName, port);
        // Eşleşmiş bilgisayarın adresi değiştiyse aramada görülen yeni adresi kaydedilir; yeniden eklemek gerekmez.
        Discovery.Changed += () => Peers.UpdateAddresses(Discovery.Found);
        Files.UploadTarget = Peers.UploadTarget;

        Sink = new AudioSink(deviceName, wavPath, voice);
        Camera = new CameraFeed(voice);
        Camera.Start();
        Usb = new UsbBridge(port + 1);
        _idleCheck = new Timer(_ => Sink.StopIfIdle(), null, 1000, 1000);
        _bluetooth = new BluetoothServer(Sink, voice, control, Companion, micBluetooth, () => _tokenBytes);
        _link = new LinkServer(
            host, port + 1, _certificate, () => _tokenBytes, Sink, voice, Camera, control, Companion, Files, Peers, PhonePairing,
            permissions);
    }

    public PhonePairing PhonePairing { get; }

    // Bluetooth ile ilk kez bağlanan cihaz için bu bilgisayarda sorulur (bkz. BluetoothServer).
    public BluetoothServer Bluetooth => _bluetooth;

    // "Tüm eşleşmeleri sıfırla": telefonun anahtarı yenilenir (QR ve eşleşme bağlantısı değişir, eski anahtarla açık
    // bağlantılar kesilir), eşleşmiş bilgisayarlar ve anahtarları silinir. Herkes yeniden eşleşmelidir.
    public void ResetPairings()
    {
        var token = Pairing.NewToken();
        Pairing.SaveToken(_tokenPath, token);
        _token = token;
        _tokenBytes = Encoding.UTF8.GetBytes(token);
        _link.CutPhone();
        Peers.RemoveAll();
    }

    // Ağdaki telefonların aramasında bu bilgisayar görünsün mü (kod okutmadan eşleşmek için).
    public bool PhoneVisible
    {
        get => _locator.Visible;
        set => _locator.Visible = value;
    }

    public Permissions Permissions { get; }
    public CompanionHub Companion { get; }
    public ComputerNotifications ComputerNotifications { get; }
    public FileBridge Files { get; }
    public ComputerPeers Peers { get; }
    public PeerDiscovery Discovery { get; }

    public AudioSink Sink { get; }
    public VoiceSettings Voice { get; }
    public PcControl Control { get; }
    public CameraFeed Camera { get; }
    public UsbBridge Usb { get; }
    public bool UsesFile { get; }
    public string Url => $"https://{_shownAddress}:{_port}/?t={_token}&fp={_fingerprint}&n={_machine}" + RemoteQuery;
    public string PairingLink => $"kopru://pair?host={_lanAddress}&port={_port}&t={_token}&fp={_fingerprint}&n={_machine}" + RemoteQuery;
    public int TunnelPort => _port + 2;
    public string? WifiError { get; private set; }
    public string? BluetoothError { get; private set; }
    public string? TunnelError { get; private set; }

    // Telefon internetten bağlantıyı açtı ya da kapattı: pencere ayarı kaydeder.
    public event Action<bool>? RemoteAccessChanged;

    public string? RemoteHost
    {
        get => Control.RemoteHost;
        set
        {
            Control.RemoteHost = value;
            if (value == null)
                CutTunnel();
        }
    }

    // Bilgisayarın internete açık olup olmadığı. Kapatılınca açık internet bağlantıları da hemen kesilir.
    public bool RemoteAccess
    {
        get => Control.RemoteAccess;
        set
        {
            Control.RemoteAccess = value;
            if (!value)
                CutTunnel();
        }
    }

    void CutTunnel() => Interlocked.Exchange(ref _tunnelCut, new CancellationTokenSource()).Cancel();

    string RemoteQuery => RemoteHost == null ? "" : $"&r={Uri.EscapeDataString(RemoteHost)}";

    // "https://ornek.com/" yazılsa da sadece alan adı saklanır. Geçersizse null döner.
    public static string? ParseRemoteHost(string text)
    {
        var value = text.Trim();
        if (!value.Contains("://"))
            value = "https://" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns
            ? uri.IdnHost
            : null;
    }

    // Tünel adresine bu bilgisayardan bağlanmayı dener: adres ve tünel ayarı doğruysa bağlantı geri buraya gelir.
    public async Task<bool> CheckTunnelAsync()
    {
        if (RemoteHost is not { } host)
            return false;

        try
        {
            using var limit = new CancellationTokenSource(TunnelCheckLimit);
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri($"wss://{host}{TunnelPath}"), limit.Token);
            return true;
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or UriFormatException)
        {
            return false;
        }
    }

    // Biri çalışmazsa öteki etkilenmez: hata ilgili bölümde gösterilir.
    public Task StartAsync() => Task.Run(async () =>
    {
        ComputerNotifications.Start();

        try
        {
            _web = BuildWebApp();
            await _web.StartAsync();
            _link.Start();
        }
        catch (Exception e) when (e is IOException or SocketException)
        {
            WifiError = $"{_port} ya da {_port + 1} portu kullanımda.";
        }
        WifiError ??= _locator.Error;

        try
        {
            _tunnelWeb = BuildTunnelApp();
            await _tunnelWeb.StartAsync();
        }
        catch (Exception e) when (e is IOException or SocketException)
        {
            TunnelError = $"{TunnelPort} portu kullanımda.";
        }

        try
        {
            await _bluetooth.StartAsync();
        }
        catch (Exception e)
        {
            BluetoothError = e.Message.Trim();
        }
    });

    public async Task StopAsync()
    {
        await _idleCheck.DisposeAsync();
        Discovery.Dispose();
        _locator.Dispose();
        ComputerNotifications.Dispose();
        Usb.Dispose();
        _bluetooth.Dispose();
        _link.Dispose();
        if (_tunnelWeb != null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _tunnelWeb.StopAsync(timeout.Token);
        }
        if (_web != null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _web.StopAsync(timeout.Token);
        }
        Camera.Dispose();
        Sink.Dispose();
        _certificate.Dispose();
    }

    WebApplication BuildWebApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(_host, _port, listen => listen.UseHttps(_certificate)));

        var app = builder.Build();

        app.Use((context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return next();
        });
        app.UseWebSockets();

        var page = Resource("index.html");
        var worklet = Resource("worklet.js");
        app.MapGet("/", () => Results.Bytes(page, "text/html; charset=utf-8"));
        app.MapGet("/worklet.js", () => Results.Bytes(worklet, "text/javascript"));
        app.MapGet("/ping", (HttpContext context) =>
            Authorized(context) ? Results.NoContent() : Results.Unauthorized());
        app.MapPost("/mute", (HttpContext context) =>
        {
            if (!Authorized(context))
                return Results.Unauthorized();
            Voice.SetMuted(context.Request.Query["v"] == "1");
            return Results.NoContent();
        });

        const string JsonType = "application/json; charset=utf-8";
        app.MapGet("/control/list", (HttpContext context) =>
            Authorized(context) ? Results.Text(Control.ListJson(), JsonType) : Results.Unauthorized());
        app.MapGet("/control/status", async (HttpContext context) =>
            Authorized(context) ? Results.Text(await Control.StatusJson(), JsonType) : Results.Unauthorized());
        app.MapPost("/control/run", (HttpContext context) =>
            Authorized(context)
                ? Results.Text(Control.RunJson(context.Request.Query["action"].ToString()), JsonType)
                : Results.Unauthorized());

        app.Map("/ws", HandleWebSocket);
        app.MapPost("/audio", (Delegate)HandleAudioPost);
        return app;
    }

    // Cloudflare tünelinin ulaştığı tek yer: sadece bu bilgisayardan erişilir ve başka sayfa sunmaz.
    // Şifresiz olması sorun değil, telefonla TLS WebSocket'in içinde kurulur.
    WebApplication BuildTunnelApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, TunnelPort));

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TunnelKeepAlive });
        app.Map(TunnelPath, HandleTunnel);
        return app;
    }

    async Task HandleTunnel(HttpContext context)
    {
        // Kapalıyken dışarıdan bakan için burada hiçbir şey yoktur.
        if (!RemoteAccess || RemoteHost == null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var cut = _tunnelCut.Token.Register(context.Abort);
        // Tam bu sırada kapatıldıysa kayıt yeni jetona düşmüş olabilir.
        if (!RemoteAccess || RemoteHost == null)
        {
            context.Abort();
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: false);
        await _link.ServeTunnelAsync(stream);
    }

    async Task HandleWebSocket(HttpContext context)
    {
        if (!Authorized(context))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (SampleRate(context) is not { } rate || !context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var sendLock = new SemaphoreSlim(1);
        var session = Guid.NewGuid().ToString();
        var buffer = new byte[MaxChunkBytes];

        async Task SendMuteAsync(bool muted)
        {
            await sendLock.WaitAsync(CancellationToken.None);
            try
            {
                var text = Encoding.ASCII.GetBytes(muted ? "mute:1" : "mute:0");
                await socket.SendAsync(text, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException)
            {
                // Sayfa kapanmış; okuma döngüsü de bunu görüp kapanacak.
            }
            finally
            {
                sendLock.Release();
            }
        }

        void OnMuteChanged(bool muted) => _ = SendMuteAsync(muted);

        Voice.MuteChanged += OnMuteChanged;
        try
        {
            await SendMuteAsync(Voice.Muted);

            while (true)
            {
                var length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(length), context.RequestAborted);
                    length += result.Count;
                } while (!result.EndOfMessage && length < buffer.Length);

                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                if (!result.EndOfMessage)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, null, CancellationToken.None);
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                    Sink.Feed(session, rate, buffer.AsSpan(0, length), AudioLink.WiFi);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
            // Telefon bağlantıyı aniden kesti; aşağıda oturum kapanıyor.
        }
        finally
        {
            Voice.MuteChanged -= OnMuteChanged;
            Sink.End(session);
        }
    }

    // WebSocket'in çalışmadığı tarayıcılar (kendi imzalı sertifikada iOS Safari gibi) için yedek yol.
    async Task<IResult> HandleAudioPost(HttpContext context)
    {
        if (!Authorized(context))
            return Results.Unauthorized();

        var session = context.Request.Query["sid"].ToString();
        if (SampleRate(context) is not { } rate || session.Length is 0 or > 64)
            return Results.BadRequest();

        context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = MaxChunkBytes;
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);

        Sink.Feed(session, rate, body.GetBuffer().AsSpan(0, (int)body.Length), AudioLink.WiFi);
        context.Response.Headers["X-Muted"] = Voice.Muted ? "1" : "0";
        return Results.NoContent();
    }

    bool Authorized(HttpContext context) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(context.Request.Query["t"].ToString()), _tokenBytes);

    static int? SampleRate(HttpContext context) =>
        int.TryParse(context.Request.Query["rate"], out var rate) && rate is >= 8000 and <= 192000 ? rate : null;

    static byte[] Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/" + name)!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}

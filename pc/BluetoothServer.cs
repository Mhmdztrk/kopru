using System.IO;
using System.Security.Cryptography;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;

// Bluetooth ile ilk kez bağlanan cihaz: Name cihazın Windows'taki adı, Address Bluetooth adresi.
record BluetoothRequest(string Name, string Address);

// Telefondaki uygulamanın bağlandığı Bluetooth (RFCOMM) servisleri.
// Windows'un eşleştirmesi sadece eşleşmiş cihazın bağlanmasına izin verir ve bağlantıyı şifreler. Ama Windows'ta
// eşleşmiş her cihaz (kulaklık, başka bir telefon) Köprü'ye bağlanabilsin istenmez: bir cihaz ilk bağlandığında bu
// bilgisayarda sorulur, izin verilen adresler ayarlarda tutulur.
// Kontrol ayrı serviste: aynı telefondan aynı kanala ikinci bağlantı açılamaz, mikrofon da akıyor olabilir.
sealed class BluetoothServer(
    AudioSink sink, VoiceSettings voice, PcControl control, CompanionHub companion, bool micEnabled, Func<byte[]> phoneToken) : IDisposable
{
    // Android tarafındaki Connection.kt ile aynı olmalı.
    static readonly Guid MicServiceId = new("5f0e2c1a-7b3d-4e58-9a61-3c2d8f4b1e77");
    static readonly Guid ControlServiceId = new("7c1d9e42-3a6f-4b8d-8e15-9f2a6c0d4b31");
    static readonly Guid SpeakerServiceId = new("a2e6f0b7-58c4-4d19-b3a7-6e1f8c2d9047");
    static readonly Guid CompanionServiceId = new("c4a1d7e2-96b3-4f0a-8d52-1e7b3f6a0c58");

    static readonly TimeSpan AskLimit = TimeSpan.FromMinutes(2);

    // Reddedilen cihaz bir süre yeniden sorulmaz: telefon birkaç saniyede bir yeniden bağlanmayı dener.
    const long RefusedWaitMs = 5 * 60_000;

    readonly List<(RfcommServiceProvider Provider, StreamSocketListener Listener)> _services = [];
    readonly Lock _gate = new();
    readonly Dictionary<string, Task<bool>> _asking = [];
    readonly Dictionary<string, long> _refused = [];
    readonly List<(string Address, StreamSocket Socket)> _open = [];
    HashSet<string> _allowed = [];

    // İzin verilmemiş bir cihaz bağlanmak istiyor: kullanıcıya sorulur, izin verilirse true döner. 2 dakikada
    // cevaplanmazsa jeton iptal edilir, soru da kapanmalı. Atanmamışsa (pencere yok) yeni cihaz kabul edilmez.
    public Func<BluetoothRequest, CancellationToken, Task<bool>>? Asked { get; set; }

    // Ayarlarda izin verilmiş adresler. Listeden çıkarılan cihazın açık bağlantıları kesilir.
    public void SetAllowed(IEnumerable<string> addresses)
    {
        var allowed = addresses.Select(Normalized).ToHashSet();
        List<StreamSocket> cut;
        lock (_gate)
        {
            _allowed = allowed;
            cut = _open.Where(entry => !allowed.Contains(entry.Address)).Select(entry => entry.Socket).ToList();
        }
        foreach (var socket in cut)
            socket.Dispose();
    }

    public async Task StartAsync()
    {
        if (micEnabled)
        {
            await StartServiceAsync(MicServiceId, HandleMicAsync);
            await StartServiceAsync(SpeakerServiceId, HandleSpeakerAsync);
            await StartServiceAsync(CompanionServiceId, (input, output) => companion.RunAsync(input, output, AudioLink.Bluetooth, CancellationToken.None));
        }
        await StartServiceAsync(ControlServiceId, HandleControlAsync);
    }

    async Task StartServiceAsync(Guid id, Func<Stream, Stream, Task> handler)
    {
        var provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(id));
        var listener = new StreamSocketListener();
        listener.ConnectionReceived += (sender, e) => _ = HandleAsync(e.Socket, handler);
        await listener.BindServiceNameAsync(
            provider.ServiceId.AsString(), SocketProtectionLevel.BluetoothEncryptionWithAuthentication);
        provider.StartAdvertising(listener, radioDiscoverable: false);
        _services.Add((provider, listener));
    }

    async Task HandleAsync(StreamSocket socket, Func<Stream, Stream, Task> handler)
    {
        var address = Normalized(socket.Information.RemoteAddress?.RawName ?? "");
        var entry = (address, socket);
        try
        {
            using (socket)
            {
                if (address.Length == 0 || !await AllowedAsync(address, socket))
                    return;
                lock (_gate)
                    _open.Add(entry);
                await using var input = socket.InputStream.AsStreamForRead(0);
                await using var output = socket.OutputStream.AsStreamForWrite(0);
                await handler(input, output);
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Telefon bağlantıyı kesti.
        }
        finally
        {
            lock (_gate)
                _open.Remove(entry);
        }
    }

    // Telefon aynı anda birkaç servise bağlanır: hepsi aynı soruyu bekler, tek pencere açılır.
    async Task<bool> AllowedAsync(string address, StreamSocket socket)
    {
        Task<bool> pending;
        lock (_gate)
        {
            if (_allowed.Contains(address))
                return true;
            if (_refused.TryGetValue(address, out var until) && until > Environment.TickCount64)
                return false;
            if (_asking.TryGetValue(address, out var asking))
                pending = asking;
            else
                _asking[address] = pending = AskAsync(address, socket);
        }

        var allowed = await pending;
        lock (_gate)
        {
            if (_asking.GetValueOrDefault(address) == pending)
                _asking.Remove(address);
            if (allowed)
                _allowed.Add(address);
            else
                _refused[address] = Environment.TickCount64 + RefusedWaitMs;
        }
        return allowed;
    }

    async Task<bool> AskAsync(string address, StreamSocket socket)
    {
        if (Asked is not { } ask)
            return false;
        string? name = null;
        try
        {
            using var device = await BluetoothDevice.FromHostNameAsync(socket.Information.RemoteHostName);
            name = device?.Name;
        }
        catch (Exception e) when (e is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // Adı okunamadı; adresle sorulur.
        }
        using var limit = new CancellationTokenSource(AskLimit);
        return await ask(new BluetoothRequest(PairCode.CleanName(name), address), limit.Token);
    }

    // "(00:11:22:AA:BB:CC)" gibi gelir; karşılaştırmak için tek biçime çevrilir.
    static string Normalized(string address) => address.Trim('(', ')', ' ').ToUpperInvariant();

    // Telefon Bluetooth'ta anahtar göndermez (güvenliği Windows'un eşleştirmesi sağlar). Gönderirse telefonun anahtarı olmalı.
    bool TokenAccepted(LinkProtocol.Hello hello) =>
        hello.Token.Length == 0 || CryptographicOperations.FixedTimeEquals(hello.Token, phoneToken());

    async Task HandleMicAsync(Stream input, Stream output)
    {
        var hello = await LinkProtocol.ReadHelloAsync(input, CancellationToken.None);
        if (hello.Kind == LinkProtocol.AudioStream && TokenAccepted(hello))
        {
            await LinkProtocol.RunAudioAsync(
                input, output, hello.SampleRate, AudioLink.Bluetooth, sink, voice, CancellationToken.None);
        }
    }

    async Task HandleSpeakerAsync(Stream input, Stream output)
    {
        var hello = await LinkProtocol.ReadHelloAsync(input, CancellationToken.None);
        if (hello.Kind == LinkProtocol.SpeakerStream && TokenAccepted(hello))
            await SpeakerFeed.RunAsync(input, output, hello.SampleRate, CancellationToken.None);
    }

    Task HandleControlAsync(Stream input, Stream output) =>
        ControlProtocol.RunAsync(input, output, control, CancellationToken.None);

    public void Dispose()
    {
        foreach (var (provider, listener) in _services)
        {
            provider.StopAdvertising();
            listener.Dispose();
        }
        _services.Clear();
    }
}

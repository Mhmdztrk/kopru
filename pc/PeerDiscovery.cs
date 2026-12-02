using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

// Ağda Köprü'sü açık bir bilgisayar. Adres, duyurunun geldiği adrestir.
record FoundComputer(string Fingerprint, string Name, string Host, int Port);

// Ağdaki diğer Köprü'leri bulma. Arama açıkken bilgisayar iki saniyede bir kendini ev ağına duyurur ve duyuranları
// listeler; iki bilgisayarda da arama açıksa birbirlerini görürler. Duyuruda anahtar yoktur, sadece ad, parmak izi ve port:
// listede görünmek bağlanmaya yetmez, karşı tarafın isteği onaylaması gerekir.
sealed class PeerDiscovery(string ownFingerprint, string ownName, int port) : IDisposable
{
    // Bütün bilgisayarlarda aynı olmalı; programın portundan bağımsızdır.
    public const int UdpPort = 8768;
    const string Magic = "KOPRU-ARA 1 ";
    const int MaxPacket = 1024;

    // Ağdaki bir cihaz binlerce sahte duyuruyla listeyi şişiremesin.
    const int MaxFound = 64;

    // Windows, ulaşılamayan bir adrese giden UDP paketinden sonra gelen ilk okumayı hatayla bitirir; bu ayar onu kapatır.
    const int IgnoreConnectionReset = -1744830452;

    const long ExpiryMs = 7000;
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    readonly Lock _gate = new();
    readonly Dictionary<string, (FoundComputer Computer, long Seen)> _found = [];
    UdpClient? _socket;
    CancellationTokenSource? _stop;
    Timer? _timer;

    public event Action? Changed;

    public string? Error { get; private set; }

    public bool Enabled
    {
        get
        {
            lock (_gate)
                return _socket != null;
        }
    }

    public List<FoundComputer> Found
    {
        get
        {
            lock (_gate)
                return _found.Values.Select(entry => entry.Computer).OrderBy(c => c.Name, StringComparer.CurrentCulture).ToList();
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (enabled == (_socket != null))
                return;
            if (enabled)
                Start();
            else
                Stop();
        }
        Changed?.Invoke();
    }

    void Start()
    {
        UdpClient socket;
        try
        {
            socket = new UdpClient(AddressFamily.InterNetwork);
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Client.IOControl(IgnoreConnectionReset, [0, 0, 0, 0], null);
            socket.EnableBroadcast = true;
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, UdpPort));
        }
        catch (SocketException e)
        {
            Error = $"Arama başlatılamadı: {e.Message}";
            return;
        }

        Error = null;
        _socket = socket;
        _stop = new CancellationTokenSource();
        _ = ListenAsync(socket, _stop.Token);
        _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, Interval);
    }

    void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        _socket?.Dispose();
        _socket = null;
        _found.Clear();
    }

    void Tick()
    {
        UdpClient? socket;
        var expired = false;
        lock (_gate)
        {
            socket = _socket;
            var now = Environment.TickCount64;
            foreach (var old in _found.Where(entry => now - entry.Value.Seen > ExpiryMs).Select(entry => entry.Key).ToList())
                expired |= _found.Remove(old);
        }

        if (socket != null)
            Announce(socket);
        if (expired)
            Changed?.Invoke();
    }

    void Announce(UdpClient socket)
    {
        var packet = Encoding.UTF8.GetBytes(Magic + JsonSerializer.Serialize(new { fp = ownFingerprint, name = ownName, port }));
        foreach (var target in BroadcastAddresses())
        {
            try
            {
                socket.Send(packet, packet.Length, new IPEndPoint(target, UdpPort));
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // Bağdaştırıcı o an kapalı ya da arama kapatıldı; bir sonraki duyuruda yeniden denenir.
            }
        }
    }

    // Genel yayın tek bağdaştırıcıdan çıkar: her ağın kendi yayın adresine de gönderilir (Wi-Fi ve kablo birlikte olabilir).
    static List<IPAddress> BroadcastAddresses()
    {
        var addresses = new List<IPAddress> { IPAddress.Broadcast };
        try
        {
            var unicasts = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask != null);
            foreach (var unicast in unicasts)
            {
                var address = unicast.Address.GetAddressBytes();
                var mask = unicast.IPv4Mask.GetAddressBytes();
                for (var i = 0; i < address.Length; i++)
                    address[i] = (byte)(address[i] | ~mask[i]);
                var broadcast = new IPAddress(address);
                if (!addresses.Contains(broadcast))
                    addresses.Add(broadcast);
            }
        }
        catch (NetworkInformationException)
        {
            // Bağdaştırıcılar okunamadı; genel yayın yine de gider.
        }
        return addresses;
    }

    async Task ListenAsync(UdpClient socket, CancellationToken cancel)
    {
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(cancel);
                if (Parse(result.Buffer, result.RemoteEndPoint) is { } computer && computer.Fingerprint != ownFingerprint)
                    Seen(computer);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Arama kapatıldı.
        }
    }

    void Seen(FoundComputer computer)
    {
        bool changed;
        lock (_gate)
        {
            if (_socket == null || !_found.ContainsKey(computer.Fingerprint) && _found.Count >= MaxFound)
                return;
            // Birden fazla bağdaştırıcıdan (Wi-Fi ve kablo, sanal ağ) aynı duyuru birkaç adresten gelebilir:
            // ilk duyulan adres kalır, liste her duyuruda değişip durmaz.
            if (_found.TryGetValue(computer.Fingerprint, out var known) && known.Computer.Host != computer.Host)
                computer = computer with { Host = known.Computer.Host };
            changed = known.Computer != computer;
            _found[computer.Fingerprint] = (computer, Environment.TickCount64);
        }
        if (changed)
            Changed?.Invoke();
    }

    static FoundComputer? Parse(byte[] packet, IPEndPoint from)
    {
        if (packet.Length > MaxPacket)
            return null;
        var text = Encoding.UTF8.GetString(packet);
        if (!text.StartsWith(Magic, StringComparison.Ordinal))
            return null;

        try
        {
            var root = JsonDocument.Parse(text[Magic.Length..]).RootElement;
            var fingerprint = root.GetProperty("fp").GetString() ?? "";
            // Ad listede gösterilir: görünmeyen karakterleri atılır, kısaltılır.
            var name = PairCode.CleanName(root.GetProperty("name").GetString());
            var port = root.GetProperty("port").GetInt32();
            var valid = PairCode.IsFingerprint(fingerprint) && port is > 0 and < 65535;
            return valid ? new FoundComputer(fingerprint, name, from.Address.ToString(), port) : null;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
            Stop();
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

// Telefonun bu bilgisayarı ev ağında bulması. İki soru var:
// - "KOPRU-BUL 1 <parmak izi>": eşleşmiş telefon, bilgisayarın adresi (DHCP) değişince sorar. Bu bilgisayarın parmak
//   iziyse hep cevap verilir; parmak izini bilmeyene cevap verilmez.
// - "KOPRU-BUL 1 *": telefon ağdaki bilgisayarları arıyor (kod okutmadan eşleşmek için). Sadece "ağda görünür ol"
//   açıkken cevap verilir. Görünmek bağlanmaya yetmez: istek bu bilgisayarda onaylanmalı (bkz. PhonePairing).
// Telefon adresi cevabın geldiği yerden öğrenir; cevaba körü körüne güvenmez, bağlanırken sertifikayı parmak iziyle doğrular.
// Bilgisayarlar arası aramadan (PeerDiscovery) ayrıdır.
sealed class PhoneLocator : IDisposable
{
    // Android'deki LanFinder ile aynı olmalı.
    public const int UdpPort = 8769;
    const string Query = "KOPRU-BUL 1 ";
    const string Anyone = "*";
    const string Answer = "KOPRU-BURADA 1 ";
    const int MaxPacket = 256;

    // Aynı adrese saniyede en çok bu kadar cevap: sahte kaynak adresli sorularla bu bilgisayar başka bir cihaza paket
    // yağdıramasın. Telefon saniyede birkaç kez sorar, bu ona yeter.
    const int MaxAnswersPerSecond = 4;
    const int MaxTrackedSources = 256;

    // Windows, ulaşılamayan bir adrese giden UDP paketinden sonra gelen ilk okumayı hatayla bitirir; bu ayar onu kapatır.
    const int IgnoreConnectionReset = -1744830452;

    readonly UdpClient? _socket;
    readonly CancellationTokenSource _stop = new();
    readonly byte[] _answer;
    readonly string _fingerprint;
    readonly Dictionary<IPAddress, (long Second, int Count)> _answered = [];

    public PhoneLocator(string fingerprint, string name, int port)
    {
        _fingerprint = fingerprint;
        _answer = Encoding.UTF8.GetBytes(Answer + JsonSerializer.Serialize(new { fp = fingerprint, port, name }));
        try
        {
            var socket = new UdpClient(AddressFamily.InterNetwork);
            socket.Client.IOControl(IgnoreConnectionReset, [0, 0, 0, 0], null);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, UdpPort));
            _socket = socket;
        }
        catch (SocketException e)
        {
            Error = $"{UdpPort} portu kullanımda, telefon bu bilgisayarı ağda bulamaz: {e.Message}";
            return;
        }
        _ = ListenAsync(_socket, _stop.Token);
    }

    public string? Error { get; }

    // Ağdaki telefonların aramasında görünmek. Ayarlardan açılıp kapanır.
    public volatile bool Visible;

    async Task ListenAsync(UdpClient socket, CancellationToken cancel)
    {
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(cancel);
                if (!ShouldAnswer(result.Buffer) || !MayAnswer(result.RemoteEndPoint.Address))
                    continue;
                try
                {
                    await socket.SendAsync(_answer, result.RemoteEndPoint, cancel);
                }
                catch (SocketException)
                {
                    // Soran o an ulaşılamıyor; telefon yeniden sorar.
                }
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Kapatıldı.
        }
    }

    bool ShouldAnswer(byte[] packet)
    {
        if (packet.Length > MaxPacket)
            return false;
        var text = Encoding.UTF8.GetString(packet);
        if (!text.StartsWith(Query, StringComparison.Ordinal))
            return false;
        var asked = text.AsSpan(Query.Length).Trim();
        return asked.SequenceEqual(_fingerprint) || Visible && asked.SequenceEqual(Anyone);
    }

    // Sorular tek döngüden okunur, kilit gerekmez.
    bool MayAnswer(IPAddress source)
    {
        var second = Environment.TickCount64 / 1000;
        if (_answered.Count >= MaxTrackedSources)
        {
            foreach (var old in _answered.Where(entry => entry.Value.Second != second).Select(entry => entry.Key).ToList())
                _answered.Remove(old);
            if (_answered.Count >= MaxTrackedSources)
                return false;
        }
        var (last, count) = _answered.GetValueOrDefault(source);
        if (last != second)
            count = 0;
        if (count >= MaxAnswersPerSecond)
            return false;
        _answered[source] = (second, count + 1);
        return true;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _socket?.Dispose();
        _stop.Dispose();
    }
}

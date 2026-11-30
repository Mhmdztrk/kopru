using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

// Eşleşmiş telefonun bu bilgisayarı ev ağında bulması. Bilgisayarın adresi (DHCP) değişince telefon eski adrese
// bağlanamaz; o zaman ağa "parmak izi şu olan Köprü nerede?" diye sorar, bu bilgisayar kendi parmak iziyse cevap verir.
// Telefon yeni adresi cevabın geldiği yerden öğrenir. Parmak izini bilmeyen soranlara cevap verilmez: bilgisayar ağda
// kendini tanıtmaz. Cevaba güvenmek de gerekmez: telefon bağlanırken sertifikayı yine parmak iziyle doğrular.
// Bilgisayarlar arası aramadan (PeerDiscovery) ayrıdır ve hep açıktır; o ayar kapalıyken de telefon bilgisayarı bulur.
sealed class PhoneLocator : IDisposable
{
    // Android'deki LanFinder ile aynı olmalı.
    public const int UdpPort = 8769;
    const string Query = "KOPRU-BUL 1 ";
    const string Answer = "KOPRU-BURADA 1 ";
    const int MaxPacket = 256;

    // Windows, ulaşılamayan bir adrese giden UDP paketinden sonra gelen ilk okumayı hatayla bitirir; bu ayar onu kapatır.
    const int IgnoreConnectionReset = -1744830452;

    readonly UdpClient? _socket;
    readonly CancellationTokenSource _stop = new();
    readonly byte[] _answer;
    readonly string _fingerprint;

    public PhoneLocator(string fingerprint, int port)
    {
        _fingerprint = fingerprint;
        _answer = Encoding.UTF8.GetBytes(Answer + JsonSerializer.Serialize(new { fp = fingerprint, port }));
        try
        {
            var socket = new UdpClient(AddressFamily.InterNetwork);
            socket.Client.IOControl(IgnoreConnectionReset, [0, 0, 0, 0], null);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, UdpPort));
            _socket = socket;
        }
        catch (SocketException e)
        {
            Error = $"{UdpPort} portu kullanımda, telefon adres değişince bilgisayarı bulamaz: {e.Message}";
            return;
        }
        _ = ListenAsync(_socket, _stop.Token);
    }

    public string? Error { get; }

    async Task ListenAsync(UdpClient socket, CancellationToken cancel)
    {
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(cancel);
                if (!IsQueryForMe(result.Buffer))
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

    bool IsQueryForMe(byte[] packet)
    {
        if (packet.Length > MaxPacket)
            return false;
        var text = Encoding.UTF8.GetString(packet);
        return text.StartsWith(Query, StringComparison.Ordinal)
            && text.AsSpan(Query.Length).Trim().SequenceEqual(_fingerprint);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _socket?.Dispose();
        _stop.Dispose();
    }
}

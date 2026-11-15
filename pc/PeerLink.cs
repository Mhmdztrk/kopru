using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

// Diğer bilgisayara açık tutulan kontrol bağlantısı: fare geçişi, ekran penceresi ve yönetim penceresi bunu kullanır.
// Satırlar telefonun kontrol bağlantısındakilerle aynıdır, karşıda ise bilgisayarlar için verilen izinler geçerlidir.
// İstekler sırayla yanıtlanır; girdi satırları ("!" ile başlar) yanıt beklemez. Art arda gelen fare konumlarından
// sadece sonuncusu gönderilir, böylece ağ yavaşlasa da hareket birikip gecikmez.
sealed class PeerLink : IDisposable
{
    static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(10);

    readonly SslStream _stream;
    readonly Lock _gate = new();
    readonly LinkedList<string> _outbox = new();
    readonly Queue<TaskCompletionSource<string?>> _pending = new();
    readonly SemaphoreSlim _signal = new(0);
    readonly CancellationTokenSource _closed = new();
    bool _closing;

    PeerLink(PeerComputer peer, SslStream stream)
    {
        Peer = peer;
        _stream = stream;
        _ = ReadLoopAsync();
        _ = WriteLoopAsync();
    }

    public PeerComputer Peer { get; }

    public bool IsOpen
    {
        get
        {
            lock (_gate)
                return !_closing;
        }
    }

    public event Action? Closed;

    public static async Task<(PeerLink? Link, string? Failure)> ConnectAsync(PeerComputer peer)
    {
        try
        {
            return (new PeerLink(peer, await ComputerPeers.OpenAsync(peer, LinkProtocol.PeerControlStream)), null);
        }
        catch (Exception e) when (ComputerPeers.IsLinkFailure(e))
        {
            return (null, ComputerPeers.UnreachableMessage);
        }
    }

    public void Send(string line)
    {
        lock (_gate)
        {
            if (_closing)
                return;
            // Birden çok ekranlı bilgisayara "!vabs" gider; eskiden sadece "!abs" birleştiriliyordu, saniyede yüzlerce
            // konum kuyrukta birikip fare geride kalıyordu.
            if (MovePrefix(line) is { } move && _outbox.Last is { } last && last.Value.StartsWith(move, StringComparison.Ordinal))
            {
                last.Value = line;
                return;
            }
            _outbox.AddLast(line);
        }
        _signal.Release();
    }

    static string? MovePrefix(string line) =>
        line.StartsWith("!vabs ", StringComparison.Ordinal) ? "!vabs "
        : line.StartsWith("!abs ", StringComparison.Ordinal) ? "!abs "
        : null;

    // Yanıt gelmezse bağlantı kapatılır: sonraki yanıtlar sıradan kayıp yanlış isteğe gitmesin.
    public async Task<JsonElement?> RequestAsync(string line)
    {
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_closing)
                return null;
            _pending.Enqueue(reply);
            _outbox.AddLast(line);
        }
        _signal.Release();

        string? text;
        try
        {
            text = await reply.Task.WaitAsync(RequestLimit);
        }
        catch (TimeoutException)
        {
            Close();
            return null;
        }

        if (text == null)
            return null;
        try
        {
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    async Task WriteLoopAsync()
    {
        var batch = new StringBuilder();
        try
        {
            while (true)
            {
                await _signal.WaitAsync(_closed.Token);
                batch.Clear();
                lock (_gate)
                {
                    foreach (var line in _outbox)
                        batch.Append(line).Append('\n');
                    _outbox.Clear();
                }
                if (batch.Length == 0)
                    continue;
                await _stream.WriteAsync(Encoding.UTF8.GetBytes(batch.ToString()), _closed.Token);
                await _stream.FlushAsync(_closed.Token);
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Bağlantı koptu ya da kapatıldı.
        }
        Close();
    }

    async Task ReadLoopAsync()
    {
        try
        {
            var lines = new LineBuffer(_stream);
            while (await lines.ReadLineAsync(LineReader.LargeLimit, _closed.Token) is { } line)
            {
                TaskCompletionSource<string?>? waiting;
                lock (_gate)
                    _pending.TryDequeue(out waiting);
                waiting?.TrySetResult(line);
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Bağlantı koptu ya da kapatıldı.
        }
        Close();
    }

    public void Close()
    {
        List<TaskCompletionSource<string?>> waiting;
        lock (_gate)
        {
            if (_closing)
                return;
            _closing = true;
            waiting = [.. _pending];
            _pending.Clear();
            _outbox.Clear();
        }

        _closed.Cancel();
        foreach (var reply in waiting)
            reply.TrySetResult(null);
        _stream.Dispose();
        Closed?.Invoke();
    }

    public void Dispose() => Close();
}

// Kapalı bilgisayarı ağdan açma (Wake-on-LAN). Bilgisayarın BIOS'unda ve ağ kartında açık olmalı.
static class WakeOnLan
{
    public static bool Send(string mac)
    {
        if (mac.Length != 12 || !mac.All(char.IsAsciiHexDigit))
            return false;

        var address = Convert.FromHexString(mac);
        var packet = new byte[6 + 16 * 6];
        for (var i = 0; i < 6; i++)
            packet[i] = 0xFF;
        for (var i = 0; i < 16; i++)
            address.CopyTo(packet, 6 + i * 6);

        using var socket = new UdpClient { EnableBroadcast = true };
        var sent = false;
        foreach (var port in new[] { 9, 7 })
        {
            try
            {
                socket.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, port));
                sent = true;
            }
            catch (SocketException)
            {
                // Ağ yoksa gönderilemez; öbür portla denenir.
            }
        }
        return sent;
    }
}

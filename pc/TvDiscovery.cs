using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Windows.Devices.Enumeration;

// Ağdaki televizyonu bulur. Google TV kendini "_androidtvremote2._tcp" adıyla duyurur; Windows'un kendi ağ duyurusu
// dinleyicisi (DNS-SD) kullanılır, güvenlik duvarına yeni kural gerekmez. Duyuru gelmezse aynı ağdaki adreslerde
// kumanda portu (6466) açık olan cihazlar da aranır. Hiçbiri bulunmazsa kullanıcı adresi elle yazar.
sealed record TvFound(string Name, string Host);

static class TvDiscovery
{
    const string Query =
        "System.Devices.AepService.ProtocolId:={4526e8c1-8aac-4153-9b16-55e86ada0e54} AND " +
        "System.Devices.Dnssd.Domain:=\"local\" AND System.Devices.Dnssd.ServiceName:=\"_androidtvremote2._tcp\"";
    const string InstanceProperty = "System.Devices.Dnssd.InstanceName";
    const string AddressProperty = "System.Devices.IpAddress";
    static readonly TimeSpan ListenTime = TimeSpan.FromSeconds(4);
    static readonly TimeSpan ProbeLimit = TimeSpan.FromMilliseconds(1500);

    public static async Task<List<TvFound>> FindAsync(CancellationToken cancel)
    {
        var found = new ConcurrentDictionary<string, TvFound>();
        await Task.WhenAll(ListenAsync(found, cancel), ScanAsync(found, cancel));
        return [.. found.Values.OrderBy(tv => tv.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    static async Task ListenAsync(ConcurrentDictionary<string, TvFound> found, CancellationToken cancel)
    {
        DeviceWatcher watcher;
        try
        {
            watcher = DeviceInformation.CreateWatcher(Query, [InstanceProperty, AddressProperty], DeviceInformationKind.AssociationEndpointService);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or ArgumentException or UnauthorizedAccessException)
        {
            return;
        }

        void Add(IReadOnlyDictionary<string, object> properties)
        {
            var name = properties.TryGetValue(InstanceProperty, out var instance) ? instance as string : null;
            if (!properties.TryGetValue(AddressProperty, out var value))
                return;
            var addresses = value switch
            {
                string[] list => list,
                string single => [single],
                _ => [],
            };
            var address = addresses.FirstOrDefault(text => IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork);
            if (address != null)
                found[address] = new TvFound(string.IsNullOrWhiteSpace(name) ? $"Televizyon ({address})" : PairCode.CleanName(name), address);
        }

        watcher.Added += (_, info) => Add(info.Properties);
        watcher.Updated += (_, update) => Add(update.Properties);
        try
        {
            watcher.Start();
            await Task.Delay(ListenTime, cancel);
        }
        catch (Exception e) when (e is OperationCanceledException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // Durduruldu ya da Windows'un dinleyicisi çalışmıyor: tarama yine sonuç verebilir.
        }
        finally
        {
            try
            {
                if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    watcher.Stop();
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
            }
        }
    }

    // Bu bilgisayarın bağlı olduğu yerel ağlarda (en çok 254 adres) kumanda portu açık cihazlar.
    static async Task ScanAsync(ConcurrentDictionary<string, TvFound> found, CancellationToken cancel)
    {
        var hosts = new HashSet<string>();
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            foreach (var unicast in network.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || !IsPrivate(unicast.Address))
                    continue;
                var bytes = unicast.Address.GetAddressBytes();
                for (var last = 1; last < 255; last++)
                    if (last != bytes[3])
                        hosts.Add($"{bytes[0]}.{bytes[1]}.{bytes[2]}.{last}");
            }
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        await Task.WhenAll(hosts.Select(async host =>
        {
            if (found.ContainsKey(host) || !await IsOpenAsync(host, TvRemote.Port, cancel))
                return;
            found.TryAdd(host, new TvFound(await CastNameAsync(http, host, cancel) is { } cast ? PairCode.CleanName(cast) : $"Televizyon ({host})", host));
        }));
    }

    static async Task<bool> IsOpenAsync(string host, int port, CancellationToken cancel)
    {
        using var client = new TcpClient();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(ProbeLimit);
        try
        {
            await client.ConnectAsync(host, port, limit.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    // Google TV'lerde yayın (Cast) servisi televizyonun adını verir.
    static async Task<string?> CastNameAsync(HttpClient http, string host, CancellationToken cancel)
    {
        try
        {
            using var reply = await http.GetAsync($"http://{host}:8008/setup/eureka_info?params=name", cancel);
            if (!reply.IsSuccessStatusCode)
                return null;
            using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(cancel));
            return json.RootElement.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } text ? text : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }
}

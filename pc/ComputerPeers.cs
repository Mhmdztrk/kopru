using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Web;

// Bu programın kurulu olduğu başka bir bilgisayar. Parmak izi kimliğidir, adresi değişebilir.
// Token: oraya bağlanırken gösterilen, onun bu bilgisayara verdiği anahtar. IssuedToken: bu bilgisayarın ona verdiği
// anahtar; o buraya bağlanınca bununla tanınır. Her bilgisayara ayrı anahtar verilir, telefonun anahtarı verilmez.
// 4.33'ten önceki eşleşmelerde IssuedToken yoktur (iki bilgisayar telefonun anahtarını paylaşıyordu): yeniden
// eşleşmeleri gerekir.
record PeerComputer(string Fingerprint, string Name, string Host, int Port, string Token, string? IssuedToken = null)
{
    [JsonIgnore]
    public bool Outdated => string.IsNullOrEmpty(IssuedToken);

    // Kod, telefonun da kullandığı eşleşme bağlantısı biçimindedir. Güncellenmemiş bilgisayarların kodları eski adla başlar.
    public static PeerComputer? Parse(string code)
    {
        if (!Uri.TryCreate(code.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("kopru" or "telefonmikrofon"))
            return null;

        var query = HttpUtility.ParseQueryString(uri.Query);
        var host = query["host"];
        var token = query["t"];
        var fingerprint = query["fp"];
        if (string.IsNullOrEmpty(host) || !Pairing.IsToken(token) || !PairCode.IsFingerprint(fingerprint))
            return null;
        if (!int.TryParse(query["port"], out var port) || port is <= 0 or > 65534)
            return null;

        var name = query["n"];
        return new PeerComputer(fingerprint!, PairCode.CleanName(string.IsNullOrWhiteSpace(name) ? host : name), host, port, token!);
    }
}

record PeerMessage(string Peer, bool Mine, string Text, DateTime Time);

// Diğer bilgisayarın paylaştığı klasördeki bir öğe. Modified: Unix milisaniye.
record RemoteItem(string Name, bool Folder, long Size, long Modified);

// Ağda eşleşmek isteyen bilgisayar. Code iki ekranda da görünen sayıdır, Address isteğin geldiği ağ adresi.
record PairRequest(string Name, string Fingerprint, string Code, string Address);

// Bu bilgisayarın ekranını izleyen ya da sesini dinleyen diğer bilgisayarlar. Kesilince bağlantıları hemen kapanır.
sealed class PeerGuests
{
    readonly Lock _gate = new();
    readonly List<(string Label, CancellationTokenSource Cut)> _guests = [];

    public event Action? Changed;

    public List<string> Labels
    {
        get
        {
            lock (_gate)
                return _guests.Select(g => g.Label).Distinct().ToList();
        }
    }

    public IDisposable Enter(string label, CancellationTokenSource cut)
    {
        var entry = (label, cut);
        lock (_gate)
            _guests.Add(entry);
        Changed?.Invoke();
        return new Leave(() =>
        {
            lock (_gate)
                _guests.Remove(entry);
            Changed?.Invoke();
        });
    }

    public void CutAll()
    {
        List<CancellationTokenSource> cuts;
        lock (_gate)
            cuts = _guests.Select(g => g.Cut).ToList();
        foreach (var cut in cuts)
        {
            try
            {
                cut.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Bağlantı bu arada kendiliğinden kapanmış.
            }
        }
    }

    sealed class Leave(Action leave) : IDisposable
    {
        int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
                leave();
        }
    }
}

// İki bilgisayar arası iletişim: yazılı mesaj, pano ve dosya. Bağlantı TLS'li, sertifika parmak iziyle doğrulanır.
// Her bilgisayar buraya kendisine verilen anahtarla bağlanır ve kim olduğu bu anahtardan anlaşılır; mesajda yazdığı
// kimliğe bakılmaz. Akış: "intro <kod>", ardından "msg <metin>", "clip <metin>" ya da "ping". Değerler base64, yanıt her
// satıra "ok" ya da "err <neden>".
// Kodla eklemede bir bilgisayar buradaki kodu (davet anahtarıyla) kullanıp kendini tanıtır, böylece iki taraf da
// birbirini listede görür; davet anahtarı tek kullanımlıktır.
sealed class ComputerPeers(Permissions permissions, string host, int port, string fingerprint, PairGate gate, bool dryRun)
{
    const int MaxMessages = 1000;
    const int FileBufferBytes = 256 * 1024;
    const string DisabledMessage = "Karşı bilgisayarda bu özellik kapalı. Orada Bilgisayarlar bölümünden izin verin.";
    public const string UnreachableMessage = "Bilgisayara ulaşılamadı. Programı açık mı, aynı ağda mı, güvenlik duvarı izin veriyor mu?";

    static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(6);

    readonly Lock _gate = new();
    readonly string _peersPath = Path.Combine(AppSettings.DataDirectory, "bilgisayarlar.json");
    readonly string _messagesPath = Path.Combine(AppSettings.DataDirectory, "mesajlar.json");
    readonly List<PeerComputer> _peers = LoadList<PeerComputer>(Path.Combine(AppSettings.DataDirectory, "bilgisayarlar.json"));
    readonly List<PeerMessage> _messages = LoadList<PeerMessage>(Path.Combine(AppSettings.DataDirectory, "mesajlar.json"));
    readonly Dictionary<string, uint> _sentSequence = [];
    readonly string _invitePath = Path.Combine(AppSettings.DataDirectory, "davet.txt");
    readonly Dictionary<string, List<CancellationTokenSource>> _open = [];
    string _invite = Pairing.LoadOrCreateToken(AppSettings.DataDirectory, "davet.txt");
    int _version;
    volatile uint _syncedSequence;
    ClipboardContent? _dryRunClipboard;

    // Kodla eklemek için gösterilen kod. İçindeki davet anahtarı tek bir bilgisayarı eklemeye yarar, kullanılınca
    // yenisi çıkar; telefonun anahtarı bu koda konmaz.
    public string OwnCode
    {
        get
        {
            lock (_gate)
                return CodeFor(_invite);
        }
    }

    public string OwnFingerprint => fingerprint;

    public string OwnName { get; } = PairCode.CleanName(Environment.MachineName);

    // Karşı bilgisayara verilen kod: onun için üretilen anahtarı taşır.
    string CodeFor(string token) =>
        $"kopru://pair?host={host}&port={port}&t={token}&fp={fingerprint}&n={Uri.EscapeDataString(OwnName)}";

    public const string OutdatedMessage =
        "Bu bilgisayarla eşleşme eski yöntemle yapılmış; güvenlik güncellemesinden sonra çalışmıyor. Bilgisayarı listeden " +
        "silip yeniden ekleyin (öbür bilgisayarda da Köprü 4.33 ya da sonrası olmalı).";

    // Ekranı izleyen bilgisayarlar: pencere bir uyarı gösterir, kullanıcı tek tıkla keser.
    public PeerGuests Guests { get; } = new();

    // Panodaki dosyayı karşıya önerir ve kimliğini döndürür; dosya, dosya alışverişi bağlantısından alınır.
    // Karşının isteyeceği dosya: (yol, panel başlığı, grup) → kimlik.
    public Func<string, string, string?, string>? OfferFile { get; set; }

    // Diğer bilgisayarlara açılan klasörler (sadece okunur). Kullanıcı Bilgisayarlar bölümünden ekler.
    public Func<IReadOnlyList<SharedFolder>>? SharedFolders { get; set; }

    // Diğer bilgisayarda değiştirilen fare geçişi düzeni (JSON). Arayüz kendi düzenine uygular.
    public event Action<PeerComputer, string>? LayoutReceived;

    // Ağdaki bir bilgisayar eşleşmek istiyor. Arayüz kullanıcıya sorar, kabul edilirse true döner.
    // İsteyen vazgeçerse ya da bağlantı koparsa jeton iptal edilir, soru da kapanmalı.
    public Func<PairRequest, CancellationToken, Task<bool>>? PairRequested { get; set; }

    public event Action<PeerComputer, string>? MessageReceived;

    // Bu bilgisayarın kısayolları: karşı bilgisayar, burada izin açıkken listeleyip çalıştırabilir.
    public Func<IReadOnlyList<ShortcutEntry>>? Shortcuts { get; set; }

    const string CommandsDisabledMessage = "Karşı bilgisayar kısayollarının buradan çalıştırılmasına izin vermiyor. Orada Bilgisayarlar bölümünden açılabilir.";

    // Karşı bilgisayarın kısayolları: sadece kimlik ve ad gelir, hedef yolu gelmez.
    public async Task<(List<(string Id, string Label)>? Shortcuts, string? Failure)> ShortcutsOfAsync(PeerComputer peer)
    {
        var (failure, payload) = await QueryAsync(peer, "shortcuts", "");
        if (failure != null || payload == null)
            return (null, failure ?? "Yanıt alınamadı.");
        var list = JsonDocument.Parse(payload).RootElement.EnumerateArray()
            .Select(item => (item.GetProperty("id").GetString() ?? "", item.GetProperty("label").GetString() ?? ""))
            .ToList();
        return (list, null);
    }

    public async Task<string?> RunShortcutAsync(PeerComputer peer, string id, string label)
    {
        var failure = await ExchangeAsync(peer, "run", id);
        if (failure == null)
            Record(new PeerMessage(peer.Fingerprint, true, $"Kısayol çalıştırıldı: {label}", DateTime.Now));
        return failure;
    }

    public int Version
    {
        get
        {
            lock (_gate)
                return _version;
        }
    }

    public List<PeerComputer> Computers
    {
        get
        {
            lock (_gate)
                return [.. _peers];
        }
    }

    public List<PeerMessage> MessagesWith(string fingerprint)
    {
        lock (_gate)
            return _messages.Where(message => message.Peer == fingerprint).ToList();
    }

    // Karşı bilgisayarın koduyla (içinde onun davet anahtarı) ekler: ona yeni bir anahtar üretilir, kendini bu anahtarı
    // taşıyan kodla tanıtır. Karşı taraf davet anahtarını harcar ve bu bilgisayara ayrı bir anahtar verir ("ok <kod>");
    // 4.33'ten önceki sürüm sadece "ok" der, o zaman koddaki anahtar kullanılır. Başarısızsa nedeni döner.
    public async Task<string?> AddAsync(PeerComputer peer)
    {
        var issued = Pairing.NewToken();
        try
        {
            await using var link = await OpenAsync(peer, LinkProtocol.PeerStream);
            using var limit = new CancellationTokenSource(ConnectLimit);
            await WriteLineAsync(link, $"intro {Encoded(CodeFor(issued))}", limit.Token);
            var reply = await LineReader.ReadAsync(link, LineReader.SmallLimit * 8, limit.Token);
            var token = peer.Token;
            if (reply?.StartsWith("ok ", StringComparison.Ordinal) == true
                && LineReader.DecodeText(reply[3..]) is { } code
                && PeerComputer.Parse(code) is { } given
                && given.Fingerprint == peer.Fingerprint)
                token = given.Token;
            else if (reply != "ok")
                return Reason(reply);

            Remember(peer with { Token = token, IssuedToken = issued });
            return null;
        }
        catch (Exception e) when (IsLinkFailure(e))
        {
            return UnreachableMessage;
        }
    }

    // Bilgisayar, verilen anahtarı ve yazışmalarıyla silinir; buraya açık bağlantıları hemen kesilir.
    public void Remove(string fingerprint)
    {
        lock (_gate)
        {
            _peers.RemoveAll(peer => peer.Fingerprint == fingerprint);
            _messages.RemoveAll(message => message.Peer == fingerprint);
            _version++;
            SaveList(_peersPath, _peers);
            SaveList(_messagesPath, _messages);
        }
        Cut(fingerprint);
    }

    // "Tüm eşleşmeleri sıfırla": bütün bilgisayarlar ve anahtarları silinir, kodla ekleme için yeni davet anahtarı üretilir.
    public void RemoveAll()
    {
        List<string> removed;
        lock (_gate)
        {
            removed = _peers.Select(peer => peer.Fingerprint).ToList();
            _peers.Clear();
            _messages.Clear();
            _invite = Pairing.NewToken();
            Pairing.SaveToken(_invitePath, _invite);
            _version++;
            SaveList(_peersPath, _peers);
            SaveList(_messagesPath, _messages);
        }
        foreach (var fingerprint in removed)
            Cut(fingerprint);
    }

    // Buraya bağlanan bilgisayar, gösterdiği anahtardan tanınır. Anahtar kimseninki değilse null döner.
    public PeerComputer? FindByToken(byte[] token)
    {
        lock (_gate)
        {
            foreach (var peer in _peers)
            {
                if (peer.IssuedToken is { Length: > 0 } issued && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(issued), token))
                    return peer;
            }
            return null;
        }
    }

    // Kodla eklemede gelen bağlantı buradaki davet anahtarını gösterir.
    public bool IsInvite(byte[] token)
    {
        lock (_gate)
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(_invite), token);
    }

    // Eşleşmiş bilgisayarın buraya açtığı bağlantı: bilgisayar silinince kesilsin diye kaydedilir.
    public IDisposable Track(string fingerprint, CancellationTokenSource cut)
    {
        bool removed;
        lock (_gate)
        {
            if (!_open.TryGetValue(fingerprint, out var list))
                _open[fingerprint] = list = [];
            list.Add(cut);
            removed = !_peers.Any(peer => peer.Fingerprint == fingerprint);
        }
        // Tam bu arada silindiyse bağlantı hiç başlamasın.
        if (removed)
            cut.Cancel();
        return new Untrack(() =>
        {
            lock (_gate)
            {
                if (_open.TryGetValue(fingerprint, out var list) && list.Remove(cut) && list.Count == 0)
                    _open.Remove(fingerprint);
            }
        });
    }

    void Cut(string fingerprint)
    {
        List<CancellationTokenSource> cuts;
        lock (_gate)
        {
            if (!_open.Remove(fingerprint, out var list))
                return;
            cuts = list;
        }
        foreach (var cut in cuts)
        {
            try
            {
                cut.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Bağlantı bu arada kendiliğinden kapanmış.
            }
        }
    }

    sealed class Untrack(Action leave) : IDisposable
    {
        int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
                leave();
        }
    }

    public async Task<bool> IsReachableAsync(PeerComputer peer) => await ExchangeAsync(peer, "ping", "") == null;

    public async Task<string?> SendMessageAsync(PeerComputer peer, string text)
    {
        var failure = await ExchangeAsync(peer, "msg", text);
        if (failure == null)
            Record(new PeerMessage(peer.Fingerprint, true, text, DateTime.Now));
        return failure;
    }

    public async Task<string?> SendClipboardAsync(PeerComputer peer, string text)
    {
        var failure = await ExchangeAsync(peer, "clip", text);
        if (failure == null)
            Record(new PeerMessage(peer.Fingerprint, true, "Pano gönderildi.", DateTime.Now));
        return failure;
    }

    public async Task<string?> SendFileAsync(PeerComputer peer, string path)
    {
        var (_, failure) = await TransferFileAsync(peer, path);
        if (failure == null)
            Record(new PeerMessage(peer.Fingerprint, true, $"Dosya gönderildi: {Path.GetFileName(path)}", DateTime.Now));
        return failure;
    }

    // Dosyayı karşının İndirilenler klasörüne yollar ve orada kaydedildiği yolu döndürür. relative verilirse
    // ("Klasör/alt/dosya.txt") dosya o alt klasörlerin içine kaydedilir.
    // shareTarget verilirse dosya karşının paylaştığı klasöre gider ({"share": kimlik, "path": göreli yol}).
    // batch: birlikte gönderilen dosyaların panel satırı; verilmezse dosya kendi satırını açar ve kapatır.
    public static async Task<(string? RemotePath, string? Failure)> TransferFileAsync(
        PeerComputer peer, string path, string? relative = null, string? shareTarget = null, TransferRow? batch = null)
    {
        var name = Path.GetFileName(path);
        var size = LengthOf(path);
        var row = batch ?? Transfers.Begin($"{peer.Name} bilgisayarına gönderiliyor", name, outgoing: true, size);
        row.NextFile(relative ?? name, size);
        var result = await PushFileAsync(peer, path, relative, shareTarget, row);
        if (batch == null)
            row.FileDone(result.Failure);
        return result;
    }

    static async Task<(string? RemotePath, string? Failure)> PushFileAsync(PeerComputer peer, string path, string? relative, string? shareTarget, TransferRow row)
    {
        if (peer.Outdated)
            return (null, OutdatedMessage);
        try
        {
            await using var link = await OpenAsync(peer, LinkProtocol.FileStream);
            await using var file = File.OpenRead(path);
            var header = shareTarget != null
                ? $"putshare {Encoded(shareTarget)} {file.Length}\n"
                : relative == null
                    ? $"put {Encoded(Path.GetFileName(path))} {file.Length}\n"
                    : $"putpath {Encoded(relative)} {file.Length}\n";

            await link.WriteAsync(Encoding.UTF8.GetBytes(header));
            var buffer = new byte[FileBufferBytes];
            int read;
            while ((read = await file.ReadAsync(buffer)) > 0)
            {
                await link.WriteAsync(buffer.AsMemory(0, read));
                row.Add(read);
            }
            await link.FlushAsync();

            var reply = await LineReader.ReadAsync(link, LineReader.SmallLimit * 8, CancellationToken.None);
            if (reply?.StartsWith("ok", StringComparison.Ordinal) != true)
                return (null, Reason(reply));
            return (reply.Length > 3 ? LineReader.DecodeText(reply[3..]) : null, null);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, $"{Path.GetFileName(path)} okunamadı.");
        }
        catch (IOException) when (!File.Exists(path) || IsLocked(path))
        {
            return (null, $"{Path.GetFileName(path)} okunamadı; başka bir programda açık olabilir.");
        }
        catch (Exception e) when (IsLinkFailure(e))
        {
            return (null, UnreachableMessage);
        }
    }

    static long LengthOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    static string FolderName(string path) =>
        Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name ? name : "Klasör";

    // Gönderilecek her şey önceden sayılır: panel toplam boyu, yüzdeyi ve kalan süreyi baştan bilsin.
    // Folder false ise öğe tek dosyadır, göreli yolu yoktur.
    static async Task<List<(string Top, bool Folder, List<(string File, string Relative)> Files)>> PlanAsync(IEnumerable<string> paths) =>
        await Task.Run(() =>
        {
            var plan = new List<(string Top, bool Folder, List<(string File, string Relative)> Files)>();
            foreach (var path in paths)
            {
                if (File.Exists(path))
                    plan.Add((path, false, [(path, Path.GetFileName(path))]));
                else if (Directory.Exists(path))
                    plan.Add((path, true, [.. FilesIn(path, FolderName(path))]));
            }
            return plan;
        });

    static TransferRow? BeginBatch(string title, List<(string Top, bool Folder, List<(string File, string Relative)> Files)> plan, bool outgoing)
    {
        var files = plan.SelectMany(item => item.Files).ToList();
        if (files.Count == 0)
            return null;
        var label = plan.Count == 1 ? (plan[0].Folder ? FolderName(plan[0].Top) : Path.GetFileName(plan[0].Top)) : $"{files.Count} dosya";
        return Transfers.Begin(title, label, outgoing, files.Sum(file => LengthOf(file.File)), files.Count);
    }

    static bool IsLocked(string path)
    {
        try
        {
            using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    // Dosyaları ve klasörleri (alt klasörleriyle) karşının İndirilenler klasörüne gönderir. Dönen yollar karşıda en
    // üstteki öğelerin yollarıdır: fare geçerken oradaki panoya bunlar konur.
    public static async Task<(List<string> Remote, int Files, string? Failure)> SendItemsAsync(
        PeerComputer peer, IEnumerable<string> paths, IProgress<string>? progress = null)
    {
        var plan = await PlanAsync(paths);
        var batch = BeginBatch($"{peer.Name} bilgisayarına gönderiliyor", plan, outgoing: true);
        var remote = new List<string>();
        var count = 0;
        foreach (var item in plan)
        {
            string? top = null;
            foreach (var (file, relative) in item.Files)
            {
                progress?.Report(item.Folder ? $"{relative} gönderiliyor… ({count + 1}. dosya)" : $"{relative} gönderiliyor…");
                var (saved, failure) = await TransferFileAsync(peer, file, item.Folder ? relative : null, batch: batch);
                batch?.FileDone(failure);
                if (saved == null)
                {
                    batch?.Finish(failure);
                    return (remote, count, failure);
                }
                if (item.Folder)
                    top ??= TopLevel(saved, relative);
                else
                    remote.Add(saved);
                count++;
            }
            if (top != null)
                remote.Add(top);
        }
        return (remote, count, null);
    }

    // Karşının paylaştığı klasörler.
    // Writable: içine dosya atılabilir. Eski sürüm bunu bildirmez, atılamaz sayılır.
    public async Task<(List<(string Id, string Name, bool Writable)>? Shares, string? Failure)> SharesOfAsync(PeerComputer peer)
    {
        var (failure, payload) = await QueryAsync(peer, "shares", "");
        if (failure != null || payload == null)
            return (null, failure ?? "Yanıt alınamadı.");
        var shares = JsonDocument.Parse(payload).RootElement.EnumerateArray()
            .Select(s => (
                s.GetProperty("id").GetString() ?? "",
                s.GetProperty("name").GetString() ?? "",
                s.TryGetProperty("writable", out var writable) && writable.GetBoolean()))
            .ToList();
        return (shares, null);
    }

    public const string ShareWriteDisabledMessage =
        "Karşı bilgisayar bu klasöre dosya atılmasına izin vermiyor. Orada Bilgisayarlar bölümünde, paylaşılan klasörün " +
        "altındaki \"Diğer bilgisayarlar buraya dosya atabilsin\" kutusunu işaretleyin.";

    // Dosya ve klasörleri (alt klasörleriyle) karşının paylaştığı klasöre, içinde folder alt klasörüne atar.
    public static async Task<(int Files, string? Failure)> UploadAsync(
        PeerComputer peer, string share, string folder, IEnumerable<string> paths, IProgress<string>? progress = null)
    {
        var plan = await PlanAsync(paths);
        var batch = BeginBatch($"{peer.Name} bilgisayarına, paylaşılan klasöre gönderiliyor", plan, outgoing: true);
        var count = 0;
        foreach (var (file, relative) in plan.SelectMany(item => item.Files))
        {
            progress?.Report($"{relative} gönderiliyor… ({count + 1}. dosya)");
            var target = folder.Length == 0 ? relative : $"{folder}/{relative}";
            var (saved, failure) = await TransferFileAsync(peer, file, relative, JsonSerializer.Serialize(new { share, path = target }), batch);
            batch?.FileDone(failure);
            if (saved == null)
            {
                batch?.Finish(failure);
                return (count, failure);
            }
            count++;
        }
        return (count, null);
    }

    // Diğer bilgisayarın paylaşılan klasöre attığı dosyanın buradaki yeri. İstek: {"share": kimlik, "path": "alt/dosya.txt"}.
    // Klasör "dosya atılabilsin" işaretli değilse ya da yolda bir bağlantı (junction) varsa reddedilir; adlar
    // temizlenir, klasörün dışına çıkılamaz. Aynı adda dosya varsa üzerine yazılmaz, adına sayı eklenir.
    public (string? Target, string Failure) UploadTarget(string json)
    {
        try
        {
            var root = JsonDocument.Parse(json).RootElement;
            var id = root.GetProperty("share").GetString();
            var relative = root.GetProperty("path").GetString() ?? "";
            if (Shares().FirstOrDefault(s => s.Id == id) is not { } share)
                return (null, "Bu klasör artık paylaşılmıyor.");
            if (!share.Writable)
                return (null, ShareWriteDisabledMessage);

            var parts = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(FileBridge.SafeName).ToList();
            if (parts.Count == 0)
                return (null, "Geçersiz istek.");
            var current = Path.GetFullPath(share.Path);
            if (Elevation.Guards(current))
                return (null, Elevation.GuardedMessage);
            foreach (var part in parts[..^1])
            {
                current = Path.Combine(current, part);
                if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return (null, "Bu klasöre dosya atılamıyor.");
            }
            Directory.CreateDirectory(current);
            return (SaveFolder.UniquePath(current, parts[^1]), "");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, "Paylaşılan klasöre yazılamadı.");
        }
    }

    // Paylaşılan klasörün içindeki bir klasör.
    public async Task<(List<RemoteItem>? Items, string? Failure)> BrowseAsync(PeerComputer peer, string share, string path)
    {
        var (failure, payload) = await QueryAsync(peer, "browse", JsonSerializer.Serialize(new { share, path }));
        if (failure != null || payload == null)
            return (null, failure ?? "Yanıt alınamadı.");
        var items = JsonDocument.Parse(payload).RootElement.GetProperty("items").EnumerateArray()
            .Select(i => new RemoteItem(
                i.GetProperty("name").GetString() ?? "",
                i.GetProperty("folder").GetBoolean(),
                i.GetProperty("size").GetInt64(),
                i.GetProperty("modified").GetInt64()))
            .ToList();
        return (items, null);
    }

    // Paylaşılan klasördeki dosya ya da klasörü (alt klasörleriyle) buradaki İndirilenler klasörüne indirir.
    // Dönen yol indirilen öğenin buradaki yoludur.
    public async Task<(string? Saved, int Files, string? Failure)> FetchAsync(PeerComputer peer, string share, string path, IProgress<string>? progress = null)
    {
        var (failure, payload) = await QueryAsync(peer, "fetch", JsonSerializer.Serialize(new { share, path }));
        if (failure != null || payload == null)
            return (null, 0, failure ?? "Yanıt alınamadı.");

        var files = JsonDocument.Parse(payload).RootElement.GetProperty("files").EnumerateArray()
            .Select(f => (Id: f.GetProperty("id").GetString() ?? "", Path: f.GetProperty("path").GetString() ?? "", Size: f.GetProperty("size").GetInt64()))
            .ToList();
        if (files.Sum(f => f.Size) >= SaveFolder.FreeSpace(Folders.Downloads.Prepare()))
            return (null, 0, "Bu bilgisayarda yeterli yer yok.");

        string? top = null;
        var count = 0;
        var batch = files.Count == 0 ? null : Transfers.Begin(
            $"{peer.Name} bilgisayarından alınıyor",
            files.Count == 1 ? Path.GetFileName(files[0].Path) : path.Length > 0 ? Path.GetFileName(path) : $"{files.Count} dosya",
            outgoing: false, files.Sum(f => f.Size), files.Count);
        foreach (var file in files)
        {
            progress?.Report($"{file.Path} indiriliyor… ({count + 1}/{files.Count})");
            var (saved, error) = await DownloadFileAsync(peer, file.Id, file.Path, batch);
            batch?.FileDone(error);
            if (saved == null)
            {
                batch?.Finish(error);
                return (top, count, error);
            }
            top ??= TopLevel(saved, file.Path);
            count++;
        }
        return (top, count, null);
    }

    // Fare geçişi düzeni öbür bilgisayara gider; orada da aynı düzen kurulur.
    public Task<string?> SendLayoutAsync(PeerComputer peer, string json) => ExchangeAsync(peer, "layout", json);

    // Karşının önerdiği dosyayı (panosundaki) buradaki İndirilenler klasörüne indirir. name bir göreli yol olabilir
    // ("Klasör/alt/dosya.txt"): alt klasörler kurulur.
    // batch: birlikte indirilen dosyaların panel satırı; verilmezse dosya kendi satırını açar.
    public static async Task<(string? Path, string? Failure)> DownloadFileAsync(PeerComputer peer, string id, string name, TransferRow? batch = null)
    {
        if (peer.Outdated)
            return (null, OutdatedMessage);
        string? partial = null;
        TransferRow? own = null;
        string? failure = "Yarıda kaldı: bağlantı koptu.";
        try
        {
            await using var link = await OpenAsync(peer, LinkProtocol.FileStream);
            await link.WriteAsync(Encoding.UTF8.GetBytes($"get {id}\n"));
            await link.FlushAsync();

            var reply = await LineReader.ReadAsync(link, LineReader.SmallLimit * 8, CancellationToken.None);
            if (reply?.Split(' ') is not ["ok", var sizeText] || !long.TryParse(sizeText, out var size) || size < 0)
                return (null, Reason(reply));

            var folder = Folders.Downloads.Prepare();
            if (Elevation.Guards(folder))
                return (null, Elevation.GuardedMessage);
            if (size >= SaveFolder.FreeSpace(folder))
                return (null, "Bu bilgisayarda yeterli yer yok.");
            var target = SaveFolder.UniqueRelativePath(folder, name);
            var shown = Path.GetFileName(name);
            var row = batch ?? (own = Transfers.Begin($"{peer.Name} bilgisayarından alınıyor", shown, outgoing: false, size));
            row.NextFile(shown, size);
            await using (var file = SaveFolder.CreatePartial(target, out partial))
            {
                var buffer = new byte[FileBufferBytes];
                for (var remaining = size; remaining > 0;)
                {
                    var read = await link.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
                    if (read == 0)
                        throw new EndOfStreamException();
                    await file.WriteAsync(buffer.AsMemory(0, read));
                    remaining -= read;
                    row.Add(read);
                }
            }
            File.Move(partial, target);
            SaveFolder.MarkFromInternet(target);
            failure = null;
            return (target, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, $"Bu bilgisayardaki klasöre yazılamadı: {Folders.Downloads.Current}");
        }
        catch (Exception e) when (IsLinkFailure(e))
        {
            return (null, UnreachableMessage);
        }
        finally
        {
            own?.FileDone(failure);
            // Yarım kalan dosya klasörde kalmasın.
            if (partial != null && File.Exists(partial))
                File.Delete(partial);
        }
    }

    // Karşı bilgisayardan gelen bağlantı. from: gösterdiği anahtardan tanınan bilgisayar. invite: kodla eklemede
    // gösterilen davet anahtarı; o zaman from yoktur, ilk satır "intro <kod>" olmalı ve bilgisayar o an eklenir.
    public async Task RunAsync(Stream stream, PeerComputer? from, byte[]? invite, CancellationToken cancel)
    {
        var lines = new LineBuffer(stream);
        while (await lines.ReadLineAsync(LineReader.LargeLimit, cancel) is { } line)
        {
            var space = line.IndexOf(' ');
            var command = space < 0 ? line : line[..space];
            var text = space < 0 ? "" : LineReader.DecodeText(line[(space + 1)..]);

            if (!permissions.PeerMessaging)
            {
                await ReplyAsync(stream, "err " + Encoded(DisabledMessage), cancel);
                continue;
            }

            if (from == null)
            {
                if (command == "intro" && text != null && PeerComputer.Parse(text) is { } added && added.Fingerprint != OwnFingerprint
                    && invite != null && AcceptInvite(added, invite) is { IssuedToken: { } issued } accepted)
                {
                    // Ekranda görünen davet anahtarı onun anahtarı olarak kalmaz: ona yeni bir anahtar verilir.
                    from = accepted;
                    await ReplyAsync(stream, "ok " + Encoded(CodeFor(issued)), cancel);
                    continue;
                }
                await ReplyAsync(stream, "err " + Encoded("Bu kod artık geçerli değil. Karşı bilgisayardaki güncel kodu yapıştırın."), cancel);
                return;
            }

            // Kimlik anahtardan bilinir: tanıtılan kod başka bir bilgisayarınsa kabul edilmez, sadece adres ve ad güncellenir.
            if (command == "intro" && text != null && PeerComputer.Parse(text) is { } peer)
            {
                if (peer.Fingerprint != from.Fingerprint)
                {
                    await ReplyAsync(stream, "err " + Encoded("Geçersiz kimlik."), cancel);
                    return;
                }
                if (Refresh(@from with { Name = peer.Name, Host = peer.Host, Port = peer.Port, Token = peer.Token }) is not { } known)
                    return;
                from = known;
                await ReplyAsync(stream, "ok", cancel);
            }
            else if (command == "ping")
            {
                await ReplyAsync(stream, "ok", cancel);
            }
            else if (command == "msg" && from != null && !string.IsNullOrEmpty(text))
            {
                Record(new PeerMessage(from.Fingerprint, false, text, DateTime.Now));
                MessageReceived?.Invoke(from, text);
                await ReplyAsync(stream, "ok", cancel);
            }
            else if (command == "clip" && from != null && text != null)
            {
                await ReplyAsync(stream, ReceiveClipboard(from, text), cancel);
            }
            else if (command == "clipsync" && from != null && text != null)
            {
                await ReplyAsync(stream, ReceiveClipboardSync(text), cancel);
            }
            else if (command == "clipget" && !permissions.PeerClipboardSync)
            {
                await ReplyAsync(stream, "err " + Encoded("Karşı bilgisayarda fare geçerken panonun geçmesi kapalı; oradaki pano buraya alınmaz."), cancel);
            }
            else if (command == "clipget" && from != null)
            {
                await ReplyAsync(stream, ClipboardForPeer(from), cancel);
            }
            else if (command == "layout" && from != null && text != null)
            {
                LayoutReceived?.Invoke(from, text);
                await ReplyAsync(stream, "ok", cancel);
            }
            else if (command == "shares" && from != null)
            {
                await ReplyAsync(stream, "ok " + Encoded(JsonSerializer.Serialize(Shares().Select(s => new { id = s.Id, name = s.Name, writable = s.Writable }))), cancel);
            }
            else if (command == "browse" && from != null && text != null)
            {
                await ReplyAsync(stream, Browse(text), cancel);
            }
            else if (command == "fetch" && from != null && text != null)
            {
                await ReplyAsync(stream, Fetch(from, text), cancel);
            }
            else if (command is "shortcuts" or "run" && from != null && !permissions.PeerCommands)
            {
                await ReplyAsync(stream, "err " + Encoded(CommandsDisabledMessage), cancel);
            }
            else if (command == "shortcuts" && from != null)
            {
                var list = (Shortcuts?.Invoke() ?? []).Select(s => new { id = s.Id, label = s.Label });
                await ReplyAsync(stream, "ok " + Encoded(JsonSerializer.Serialize(list)), cancel);
            }
            else if (command == "run" && from != null && text != null)
            {
                await ReplyAsync(stream, RunShortcut(from, text), cancel);
            }
            else
            {
                await ReplyAsync(stream, "err " + Encoded("Bilinmeyen istek."), cancel);
            }
        }
    }

    string ReceiveClipboard(PeerComputer from, string text)
    {
        try
        {
            // Deneme modunda kullanıcının gerçek panosu değişmesin.
            if (!dryRun)
                ClipboardBridge.SetText(text);
        }
        catch (ExternalException)
        {
            return "err " + Encoded("Pano şu an başka bir program tarafından kullanılıyor.");
        }

        const string notice = "Pano bu bilgisayara alındı.";
        Record(new PeerMessage(from.Fingerprint, false, notice, DateTime.Now));
        MessageReceived?.Invoke(from, notice);
        return "ok";
    }

    // Fare bu bilgisayara geçerken öbüründe kopyalanan: sessizce panoya konur, mesaj ya da bildirim olmaz.
    // Dosyalar karşıdan az önce buraya gönderilenlerdir; sadece İndirilenler klasöründekiler panoya konur.
    string ReceiveClipboardSync(string json)
    {
        ClipboardContent content;
        try
        {
            var root = JsonDocument.Parse(json).RootElement;
            var text = root.TryGetProperty("text", out var t) ? t.GetString() : null;
            var image = root.TryGetProperty("image", out var i) && i.GetString() is { } png ? Convert.FromBase64String(png) : null;
            if (image != null && !ClipboardBridge.IsAcceptableImage(image))
                return "err " + Encoded("Panodaki resim çok büyük ya da okunamadı.");
            var files = root.TryGetProperty("files", out var f) ? f.EnumerateArray().Select(p => p.GetString() ?? "").ToArray() : null;
            if (files != null && !files.All(IsReceivedFile))
                return "err " + Encoded("Geçersiz dosya yolu.");
            content = new ClipboardContent(text, image, files);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return "err " + Encoded("Pano okunamadı.");
        }

        try
        {
            if (dryRun)
            {
                _dryRunClipboard = content;
                return "ok";
            }
            ClipboardBridge.SetContent(content);
            _syncedSequence = ClipboardBridge.Sequence;
            return "ok";
        }
        catch (ExternalException)
        {
            return "err " + Encoded("Pano şu an başka bir program tarafından kullanılıyor.");
        }
        catch (ArgumentException)
        {
            return "err " + Encoded("Resim okunamadı.");
        }
    }

    static bool IsReceivedFile(string path)
    {
        try
        {
            var folder = Path.GetFullPath(Folders.Downloads.Current).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(folder, StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Fare buradan öbür bilgisayara dönerken burada kopyalanan oraya gider. Pano en son diğer bilgisayardan geldiyse
    // ya da bu bilgisayara zaten verildiyse "değişmedi" denir. Dosyalar gönderilmez, öneri olarak kimlikleri gider.
    string ClipboardForPeer(PeerComputer from)
    {
        const int MaxImageBytes = ClipboardBridge.MaxImageBytes;
        const int MaxFiles = 1000;

        if (dryRun)
        {
            var dry = _dryRunClipboard;
            return "ok " + Encoded(JsonSerializer.Serialize(new { changed = dry != null, text = dry?.Text }));
        }

        var sequence = ClipboardBridge.Sequence;
        lock (_gate)
        {
            if (sequence == _syncedSequence || _sentSequence.GetValueOrDefault(from.Fingerprint) == sequence)
                return "ok " + Encoded("""{"changed":false}""");
            _sentSequence[from.Fingerprint] = sequence;
        }

        ClipboardContent? content;
        try
        {
            content = ClipboardBridge.GetContent();
        }
        catch (ExternalException)
        {
            return "err " + Encoded("Pano şu an başka bir program tarafından kullanılıyor.");
        }

        // Klasörler alt klasörleriyle önerilir; yollar en üstteki öğenin adıyla başlar.
        var files = (content?.Files ?? [])
            .SelectMany(path => Directory.Exists(path)
                ? FilesIn(path, Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)))
                : File.Exists(path) ? [(path, Path.GetFileName(path))] : Enumerable.Empty<(string Path, string Relative)>())
            .Take(MaxFiles)
            .Select(file => new { id = OfferFile?.Invoke(file.Path, $"{from.Name} bilgisayarına pano gönderiliyor", $"out:clip:{from.Fingerprint}"), path = file.Relative, size = new FileInfo(file.Path).Length })
            .Where(file => file.id != null)
            .ToList();
        var image = content?.Image is { Length: <= MaxImageBytes } png ? Convert.ToBase64String(png) : null;
        return "ok " + Encoded(JsonSerializer.Serialize(new { changed = content != null, text = content?.Text, image, files }));
    }

    const int MaxListedItems = 5000;
    const int MaxFetchedFiles = 5000;

    // Yönetici olarak çalışırken Windows ve Program Files altındaki klasörler paylaşılmaz (bkz. Elevation.Guards).
    List<SharedFolder> Shares() => (SharedFolders?.Invoke() ?? []).Where(s => Directory.Exists(s.Path) && !Elevation.Guards(s.Path)).ToList();

    // İstek: {"share": kimlik, "path": "alt/klasör"}. Yol paylaşılan klasörün dışına çıkamaz; bağlantılar (junction,
    // sembolik bağ) izlenmez, yoksa klasörün içindeki bir bağlantı diskin başka yerini açardı.
    string? ResolveShared(string json, out string failure)
    {
        failure = "Geçersiz istek.";
        try
        {
            var root = JsonDocument.Parse(json).RootElement;
            var id = root.GetProperty("share").GetString();
            var relative = root.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
            if (Shares().FirstOrDefault(s => s.Id == id) is not { } share)
            {
                failure = "Bu klasör artık paylaşılmıyor.";
                return null;
            }

            var current = Path.GetFullPath(share.Path);
            foreach (var part in relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return null;
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return null;
            }
            return current;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            failure = "Dosya ya da klasör bulunamadı.";
            return null;
        }
    }

    // Paylaşılan klasörde bir klasörün içi: önce klasörler, sonra dosyalar.
    string Browse(string json)
    {
        if (ResolveShared(json, out var failure) is not { } folder || !Directory.Exists(folder))
            return "err " + Encoded(failure);
        try
        {
            var items = new DirectoryInfo(folder).EnumerateFileSystemInfos()
                .Where(entry => (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) == 0)
                .Take(MaxListedItems)
                .Select(entry => new
                {
                    name = entry.Name,
                    folder = entry is DirectoryInfo,
                    size = entry is FileInfo file ? file.Length : 0,
                    modified = new DateTimeOffset(entry.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                })
                .OrderByDescending(entry => entry.folder)
                .ThenBy(entry => entry.name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            return "ok " + Encoded(JsonSerializer.Serialize(new { items }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "err " + Encoded("Klasör okunamadı.");
        }
    }

    // İndirilecek dosya ya da klasör: dosyalar tek tek önerilir, yolları seçilen öğenin adıyla başlar.
    string Fetch(PeerComputer from, string json)
    {
        if (ResolveShared(json, out var failure) is not { } path)
            return "err " + Encoded(failure);
        List<(string Path, string Relative)> files = Directory.Exists(path)
            ? FilesIn(path, Path.GetFileName(path)).Take(MaxFetchedFiles + 1).ToList()
            : File.Exists(path) ? [(path, Path.GetFileName(path))] : [];
        if (files.Count > MaxFetchedFiles)
            return "err " + Encoded($"Klasörde {MaxFetchedFiles} dosyadan fazlası var; alt klasörlerini ayrı ayrı indirin.");
        var top = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        var offers = files
            .Select(file => new { id = OfferFile?.Invoke(file.Path, $"{from.Name} bilgisayarına gönderiliyor", $"out:fetch:{from.Fingerprint}:{top}"), path = file.Relative, size = new FileInfo(file.Path).Length })
            .Where(file => file.id != null);
        return "ok " + Encoded(JsonSerializer.Serialize(new { files = offers }));
    }

    // Klasördeki dosyalar, alt klasörleriyle; göreli yollar prefix ile başlar. Bağlantılar ve sistem dosyaları atlanır.
    public static IEnumerable<(string Path, string Relative)> FilesIn(string folder, string prefix)
    {
        var pending = new Stack<(string Folder, string Relative)>();
        pending.Push((folder, prefix));
        while (pending.Count > 0)
        {
            var (current, relative) = pending.Pop();
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(current).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries.Where(e => (e.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) == 0))
            {
                var path = relative.Length == 0 ? entry.Name : $"{relative}/{entry.Name}";
                if (entry is DirectoryInfo)
                    pending.Push((entry.FullName, path));
                else
                    yield return (entry.FullName, path);
            }
        }
    }

    // Klasörün içinden gelen bir dosyanın kaydedildiği yoldan klasörün kendi yolu: göreli yolun derinliği kadar yukarı çıkılır.
    public static string TopLevel(string savedPath, string relative)
    {
        var path = savedPath;
        var depth = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Length - 1;
        for (var i = 0; i < depth; i++)
            path = Path.GetDirectoryName(path) ?? path;
        return path;
    }

    // Karşı bilgisayar sadece kullanıcının burada eklediği kısayollardan birini seçebilir.
    string RunShortcut(PeerComputer from, string id)
    {
        var shortcut = Shortcuts?.Invoke().FirstOrDefault(s => s.Id == id);
        if (shortcut == null)
            return "err " + Encoded("Kısayol bulunamadı.");
        try
        {
            if (!dryRun)
                ShellLauncher.Open(shortcut.Target);
        }
        catch (Exception e)
        {
            return "err " + Encoded($"{shortcut.Label} açılamadı: {e.Message}");
        }

        var notice = $"{from.Name} buradaki kısayolu çalıştırdı: {shortcut.Label}";
        Record(new PeerMessage(from.Fingerprint, false, notice, DateTime.Now));
        MessageReceived?.Invoke(from, notice);
        return "ok";
    }

    static readonly TimeSpan LineLimit = TimeSpan.FromSeconds(10);
    static readonly TimeSpan AskLimit = TimeSpan.FromMinutes(2);
    static readonly TimeSpan PairLimit = TimeSpan.FromMinutes(3);

    // Ağda bulunan bilgisayardan gelen istek (TPR2, bkz. docs/eslesme.md). Sıra:
    //   A "req <ad> <parmak izi> <taahhüt>" → burası "nonce <rastgele>" → A "reveal <rastgele>" → taahhüt doğrulanır,
    //   sayı iki ekranda da gösterilir → burada kabul edilirse "ok" → A'da da "Sayılar aynı" denince "code <A'nın kodu>"
    //   → buranın A için ürettiği anahtarı taşıyan kod "ok <kod>" ile gider.
    // İki taraf da birbirine ayrı anahtar verir. Reddedilirse ya da süre dolarsa hiçbir şey verilmez.
    public async Task RunPairRequestAsync(Stream stream, IPAddress from, CancellationToken cancel)
    {
        string? line;
        using (var first = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            first.CancelAfter(LineLimit);
            line = await LineReader.ReadAsync(stream, LineReader.SmallLimit * 2, first.Token);
        }
        if (line?.Split(' ') is not ["req", var encodedName, var requester, var commit]
            || LineReader.DecodeText(encodedName) is not { } rawName
            || !PairCode.IsFingerprint(requester) || requester == OwnFingerprint || !PairCode.IsCommit(commit))
            return;

        if (!permissions.PeerDiscovery)
        {
            await ReplyAsync(stream, "err " + Encoded("Karşı bilgisayarda arama kapalı. Orada Bilgisayarlar bölümünden açılabilir."), cancel);
            return;
        }
        if (gate.Enter(from) is { } refusal)
        {
            await ReplyAsync(stream, "err " + Encoded(refusal), cancel);
            return;
        }

        var asked = false;
        var rejected = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(PairLimit);

            var serverNonce = PairCode.NewNonce();
            await ReplyAsync(stream, "nonce " + serverNonce, limit.Token);
            using (var reveal = CancellationTokenSource.CreateLinkedTokenSource(limit.Token))
            {
                reveal.CancelAfter(LineLimit);
                line = await LineReader.ReadAsync(stream, LineReader.SmallLimit, reveal.Token);
            }
            if (line?.Split(' ') is not ["reveal", var clientNonce] || !PairCode.Opens(commit, clientNonce))
                return;

            // İsteyen vazgeçerse bağlantıyı kapatır: o an soru da kapanır. Kabulden önce bir şey yazarsa da vazgeçmiş sayılır.
            var next = LineReader.ReadAsync(stream, LineReader.SmallLimit * 8, limit.Token);
            using var dismissed = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            dismissed.CancelAfter(AskLimit);
            _ = next.ContinueWith(task =>
            {
                _ = task.Exception;
                try
                {
                    dismissed.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Soru çoktan bitti.
                }
            }, TaskScheduler.Default);

            var request = new PairRequest(
                PairCode.CleanName(rawName), requester, PairCode.Number(OwnFingerprint, requester, clientNonce, serverNonce), from.ToString());
            asked = true;
            var accepted = PairRequested is { } ask && await ask(request, dismissed.Token);
            if (next.IsCompleted)
                return;
            if (!accepted)
            {
                rejected = true;
                await ReplyAsync(stream, "err " + Encoded("İstek karşı bilgisayarda reddedildi ya da süresi doldu."), limit.Token);
                return;
            }

            await ReplyAsync(stream, "ok", limit.Token);
            var reply = await next;
            if (reply?.Split(' ') is not ["code", var encodedCode]
                || LineReader.DecodeText(encodedCode) is not { } code
                || PeerComputer.Parse(code) is not { } peer
                || peer.Fingerprint != requester)
                return;

            var issued = Pairing.NewToken();
            Remember(peer with { IssuedToken = issued });
            Record(new PeerMessage(peer.Fingerprint, false, "Bilgisayarlar eşleşti.", DateTime.Now));
            await ReplyAsync(stream, "ok " + Encoded(CodeFor(issued)), limit.Token);
        }
        finally
        {
            gate.Leave(from, asked, rejected);
        }
    }

    public const string OutdatedServerMessage = "Karşı taraftaki Köprü güncel değil, güncelleyin.";

    // Ağda bulunan bilgisayara istek gönderir (TPR2). showNumber: karşının rastgele değeri gelip bizimki açılınca iki
    // ekranda görünmesi gereken sayıyla çağrılır. accepted: karşı taraf kabul edince çağrılır. confirmed: buradaki
    // kullanıcı "Sayılar aynı" deyince true olur; demeden eşleşme kaydedilmez. Başarısızsa nedenini döndürür.
    public async Task<string?> RequestPairAsync(
        FoundComputer target, Action<string> showNumber, Task<bool> confirmed, Action accepted, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(PairLimit);
        try
        {
            // Bağlantı duyurudaki parmak iziyle doğrulanır; sayı da o parmak izinden hesaplanır.
            var address = new PeerComputer(target.Fingerprint, target.Name, target.Host, target.Port, "");
            await using var link = await OpenAsync(address, LinkProtocol.PairRequestStream);

            var clientNonce = PairCode.NewNonce();
            await WriteLineAsync(link, $"req {Encoded(OwnName)} {OwnFingerprint} {PairCode.Commit(clientNonce)}", limit.Token);
            var reply = await LineReader.ReadAsync(link, LineReader.SmallLimit * 8, limit.Token);
            if (reply == null)
                return OutdatedServerMessage;
            if (reply.Split(' ') is not ["nonce", var serverNonce] || !PairCode.IsNonce(serverNonce))
                return Reason(reply);

            await WriteLineAsync(link, $"reveal {clientNonce}", limit.Token);
            showNumber(PairCode.Number(target.Fingerprint, OwnFingerprint, clientNonce, serverNonce));

            reply = await LineReader.ReadAsync(link, LineReader.SmallLimit * 8, limit.Token);
            if (reply != "ok")
                return reply == null ? "Eşleşme tamamlanamadı: karşı bilgisayar bağlantıyı kapattı." : Reason(reply);

            accepted();
            if (!await confirmed.WaitAsync(limit.Token))
                return "İptal edildi.";

            var issued = Pairing.NewToken();
            await WriteLineAsync(link, $"code {Encoded(CodeFor(issued))}", limit.Token);
            var final = await LineReader.ReadAsync(link, LineReader.SmallLimit * 8, limit.Token);
            if (final?.StartsWith("ok ", StringComparison.Ordinal) != true
                || LineReader.DecodeText(final[3..]) is not { } code
                || PeerComputer.Parse(code) is not { } peer
                || peer.Fingerprint != target.Fingerprint)
                return "Eşleşme tamamlanamadı.";

            Remember(peer with { IssuedToken = issued });
            Record(new PeerMessage(peer.Fingerprint, true, "Bilgisayarlar eşleşti.", DateTime.Now));
            return null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return "İptal edildi.";
        }
        catch (OperationCanceledException)
        {
            return "Süre doldu: istek karşı bilgisayarda onaylanmadı.";
        }
        catch (Exception e) when (IsLinkFailure(e))
        {
            return UnreachableMessage;
        }
    }

    // Diğer bilgisayar bu bilgisayarın ekranını izliyor. Önce adını yazar; izlendiği sürece pencere uyarı gösterir. Uyarıda
    // yazdığı ad değil, eşleşirken kaydedilen adı görünür: kim olduğu bağlandığı anahtardan bilinir.
    // version: istemcinin istediği ekran akışı; 4.25 2, 4.26 ve sonrası ScreenStream.Version yollar.
    public async Task WatchScreenAsync(Stream stream, PeerComputer from, int version, bool overInternet, CancellationToken cancel)
    {
        await ReadGuestNameAsync(stream, cancel);
        using var cut = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var guest = permissions.PeerScreen ? Guests.Enter($"{PairCode.CleanName(from.Name)} ekranı izliyor", cut) : null;
        if (version >= ScreenStream.FirstVersion)
            await ScreenStream.RunAsync(stream, version, () => permissions.PeerScreen, overInternet, cut.Token);
        else
            await ScreenShare.RunAsync(stream, () => permissions.PeerScreen, overInternet, cut.Token);
    }

    // Diğer bilgisayar bu bilgisayarın sesini dinliyor. Ses başlamadan önce "ok" ya da "err <neden>" satırı gelir.
    public async Task ListenAsync(Stream stream, PeerComputer from, int sampleRate, CancellationToken cancel)
    {
        await ReadGuestNameAsync(stream, cancel);
        if (!permissions.PeerScreen)
        {
            await ReplyAsync(stream, "err " + Encoded("Karşı bilgisayar ekranının ve sesinin izlenmesine izin vermiyor. Orada Bilgisayarlar bölümünden izin verin."), cancel);
            return;
        }

        using var cut = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var guest = Guests.Enter($"{PairCode.CleanName(from.Name)} sesi dinliyor", cut);
        await ReplyAsync(stream, "ok", cut.Token);
        await SpeakerFeed.RunAsync(stream, stream, sampleRate, cut.Token);
    }

    // İstemci önce "from <ad>" yazar (eski sürümler bunu bekler); ad gösterilmez, kimlik anahtardan bilinir.
    static Task<string?> ReadGuestNameAsync(Stream stream, CancellationToken cancel) =>
        LineReader.ReadAsync(stream, LineReader.SmallLimit * 2, cancel);

    // Fare öbür bilgisayara geçerken buradaki pano oraya gider. Dosyalar önce karşıya gönderilmiş olmalı: yolları karşıdakilerdir.
    public Task<string?> PushClipboardAsync(PeerComputer peer, ClipboardContent content) =>
        ExchangeAsync(peer, "clipsync", JsonSerializer.Serialize(new
        {
            text = content.Text,
            image = content.Image == null ? null : Convert.ToBase64String(content.Image),
            files = content.Files,
        }));

    public const long MaxClipboardBytes = 2L * 1024 * 1024 * 1024;

    // Fare öbür bilgisayardan dönerken oradaki pano buraya alınır. Değişmemişse içerik null döner.
    public async Task<(ClipboardContent? Content, string? Failure)> FetchClipboardAsync(PeerComputer peer)
    {
        var (failure, payload) = await QueryAsync(peer, "clipget", "");
        if (failure != null || payload == null)
            return (null, failure);

        var root = JsonDocument.Parse(payload).RootElement;
        if (!root.TryGetProperty("changed", out var changed) || !changed.GetBoolean())
            return (null, null);

        var text = root.TryGetProperty("text", out var t) ? t.GetString() : null;
        // Resim çözülmeden önce boyutu ve en-boyu kontrol edilir; sınırı aşan resim alınmaz.
        var image = root.TryGetProperty("image", out var i) && i.GetString() is { Length: <= ClipboardBridge.MaxImageBytes * 4 / 3 + 4 } png
            ? Convert.FromBase64String(png)
            : null;
        if (image != null && !ClipboardBridge.IsAcceptableImage(image))
            image = null;
        var offered = root.TryGetProperty("files", out var list)
            ? list.EnumerateArray().Select(f => (Id: f.GetProperty("id").GetString() ?? "", Path: f.GetProperty("path").GetString() ?? "", Size: f.GetProperty("size").GetInt64())).ToList()
            : [];
        if (offered.Sum(f => f.Size) > MaxClipboardBytes)
            return (null, "Oradaki panoda fare geçişiyle taşınmayacak kadar büyük dosyalar var; dosyalarına göz atıp indirin.");

        // Panoya en üstteki öğeler konur: dosyalar ve klasörler, oradaki gibi.
        var top = new List<string>();
        var batch = offered.Count == 0 ? null : Transfers.Begin(
            $"{peer.Name} bilgisayarından pano alınıyor",
            offered.Count == 1 ? Path.GetFileName(offered[0].Path) : $"{offered.Count} dosya",
            outgoing: false, offered.Sum(f => f.Size), offered.Count);
        foreach (var file in offered)
        {
            var (path, error) = await DownloadFileAsync(peer, file.Id, file.Path, batch);
            batch?.FileDone(error);
            if (path == null)
            {
                batch?.Finish(error);
                return (null, error);
            }
            var item = TopLevel(path, file.Path);
            if (!top.Contains(item))
                top.Add(item);
        }
        return (new ClipboardContent(text, image, top.Count > 0 ? [.. top] : null), null);
    }

    // Modem yeni adres verdiyse aramada görülen adres kaydedilir. Kimlik parmak izidir, adres değil.
    public void UpdateAddresses(IReadOnlyList<FoundComputer> found)
    {
        foreach (var computer in found)
        {
            PeerComputer? known;
            lock (_gate)
                known = _peers.FirstOrDefault(peer => peer.Fingerprint == computer.Fingerprint);
            if (known != null && (known.Host != computer.Host || known.Port != computer.Port))
                Remember(known with { Host = computer.Host, Port = computer.Port }, onlyKnown: true);
        }
    }

    // Kodla eklemede gelen bilgisayar: davet anahtarı hâlâ geçerliyse (tek kullanımlık) harcanır, yenisi üretilir ve
    // bilgisayara ayrı bir anahtar verilir. Bu arada başka bir bağlantı kullandıysa null döner.
    PeerComputer? AcceptInvite(PeerComputer peer, byte[] invite)
    {
        PeerComputer added;
        lock (_gate)
        {
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(_invite), invite))
                return null;
            added = peer with { IssuedToken = Pairing.NewToken() };
            _invite = Pairing.NewToken();
            Pairing.SaveToken(_invitePath, _invite);
        }
        Cut(peer.Fingerprint);
        return Remember(added);
    }

    // Bilinen bilgisayarın adresi ya da adı değişti. Bu arada silindiyse yeniden eklenmez, null döner.
    PeerComputer? Refresh(PeerComputer peer) => Remember(peer, onlyKnown: true);

    // onlyKnown: listede yoksa (bu arada silindiyse) eklenmez, null döner.
    PeerComputer? Remember(PeerComputer peer, bool onlyKnown = false)
    {
        peer = peer with { Name = PairCode.CleanName(peer.Name) };
        lock (_gate)
        {
            var index = _peers.FindIndex(known => known.Fingerprint == peer.Fingerprint);
            if (index < 0 && onlyKnown)
                return null;
            if (index >= 0 && _peers[index] == peer)
                return peer;

            if (index >= 0)
                _peers[index] = peer;
            else
                _peers.Add(peer);
            _version++;
            SaveList(_peersPath, _peers);
            return peer;
        }
    }

    void Record(PeerMessage message)
    {
        lock (_gate)
        {
            _messages.Add(message);
            if (_messages.Count > MaxMessages)
                _messages.RemoveAt(0);
            _version++;
            SaveList(_messagesPath, _messages);
        }
    }

    // Kendini tanıtır ve tek bir istek yollar. Başarısızsa kullanıcıya gösterilecek nedeni döndürür.
    async Task<string?> ExchangeAsync(PeerComputer peer, string command, string value)
    {
        if (peer.Outdated)
            return OutdatedMessage;
        try
        {
            await using var link = await OpenAsync(peer, LinkProtocol.PeerStream);
            using var limit = new CancellationTokenSource(ConnectLimit);

            foreach (var line in new[] { $"intro {Encoded(CodeFor(peer.IssuedToken!))}", $"{command} {Encoded(value)}" })
            {
                await link.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), limit.Token);
                await link.FlushAsync(limit.Token);
                var reply = await LineReader.ReadAsync(link, LineReader.SmallLimit * 8, limit.Token);
                if (reply != "ok")
                    return Reason(reply);
            }
            return null;
        }
        catch (Exception e) when (IsLinkFailure(e))
        {
            return UnreachableMessage;
        }
    }

    // Yanıtında veri dönen istek: "ok <base64>". Başarısızsa nedeni döner.
    async Task<(string? Failure, string? Payload)> QueryAsync(PeerComputer peer, string command, string value)
    {
        if (peer.Outdated)
            return (OutdatedMessage, null);
        try
        {
            await using var link = await OpenAsync(peer, LinkProtocol.PeerStream);
            using var limit = new CancellationTokenSource(ConnectLimit);

            // Yanıt megabaytlarca olabilir (panodaki resim, klasör listesi): tamponlu okunur.
            var lines = new LineBuffer(link);
            await link.WriteAsync(Encoding.UTF8.GetBytes($"intro {Encoded(CodeFor(peer.IssuedToken!))}\n"), limit.Token);
            await link.FlushAsync(limit.Token);
            var intro = await lines.ReadLineAsync(LineReader.SmallLimit * 8, limit.Token);
            if (intro != "ok")
                return (Reason(intro), null);

            await link.WriteAsync(Encoding.UTF8.GetBytes($"{command} {Encoded(value)}\n"), limit.Token);
            await link.FlushAsync(limit.Token);
            var reply = await lines.ReadLineAsync(LineReader.LargeLimit, limit.Token);
            return reply?.StartsWith("ok ", StringComparison.Ordinal) == true
                ? (null, LineReader.DecodeText(reply[3..]))
                : (Reason(reply), null);
        }
        catch (Exception e) when (IsLinkFailure(e))
        {
            return (UnreachableMessage, null);
        }
    }

    // Sertifika koddaki parmak iziyle eşleşmezse bağlanılmaz: aynı ağdaki başka bir cihaz o bilgisayar gibi davranamaz.
    // Eşleşme isteğinde anahtar yoktur (boş gider); ses akışında açılışta örnekleme hızı yazılır.
    public static async Task<SslStream> OpenAsync(PeerComputer peer, string kind, int sampleRate = 0)
    {
        using var limit = new CancellationTokenSource(ConnectLimit);
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(peer.Host, peer.Port + 1, limit.Token);
            var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = peer.Host,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is X509Certificate2 received && Pairing.Fingerprint(received) == peer.Fingerprint,
            }, limit.Token);

            var token = Encoding.ASCII.GetBytes(peer.Token);
            var hello = new byte[9 + token.Length];
            Encoding.ASCII.GetBytes(kind, hello);
            BitConverter.TryWriteBytes(hello.AsSpan(4), sampleRate);
            hello[8] = (byte)token.Length;
            token.CopyTo(hello, 9);
            await stream.WriteAsync(hello, limit.Token);
            await stream.FlushAsync(limit.Token);
            return stream;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static bool IsLinkFailure(Exception e) => LinkProtocol.IsDisconnect(e) || e is AuthenticationException or ArgumentException;

    // 4.33'ten önceki eşleşme: karşı bilgisayar telefonun anahtarıyla bağlanıyor. Bilgisayarlara artık o anahtarla bir şey
    // verilmez; karşıda yeniden eşleşmek gerektiği yazsın diye ilk isteğe bu cevap gider.
    public static Task RefuseOutdatedAsync(Stream stream, CancellationToken cancel) =>
        ReplyAsync(stream, "err " + Encoded(
            "Karşı bilgisayardaki Köprü güncellendi ve bilgisayarlar arası eşleşme değişti. Bu bilgisayarda da Köprü'yü " +
            "güncelleyin, sonra o bilgisayarı listeden silip yeniden ekleyin."), cancel);

    static async Task ReplyAsync(Stream stream, string line, CancellationToken cancel)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancel);
        await stream.FlushAsync(cancel);
    }

    static Task WriteLineAsync(Stream stream, string line, CancellationToken cancel) => ReplyAsync(stream, line, cancel);

    public static string Encoded(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    public static string Reason(string? reply) =>
        reply?.StartsWith("err ", StringComparison.Ordinal) == true
            ? LineReader.DecodeText(reply[4..]) ?? UnreachableMessage
            : UnreachableMessage;

    static List<T> LoadList<T>(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    static void SaveList<T>(string path, List<T> items)
    {
        try
        {
            // Yazarken kapanırsa eski liste bozulmasın.
            Directory.CreateDirectory(AppSettings.DataDirectory);
            var partial = path + ".yeni";
            File.WriteAllText(partial, JsonSerializer.Serialize(items));
            File.Move(partial, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorLog.Write(e);
        }
    }
}

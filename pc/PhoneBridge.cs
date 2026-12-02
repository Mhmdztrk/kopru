using System.Buffers;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Forms = System.Windows.Forms;

// Kullanıcının programda açıp kapattığı izinler.
sealed class Permissions
{
    volatile bool _fileSharing;
    volatile bool _screenSharing;
    volatile bool _showNotifications;
    volatile bool _shareComputerNotifications;
    volatile bool _peerMessaging;
    volatile bool _autoClipboard;
    volatile bool _phoneData;

    public bool FileSharing { get => _fileSharing; set => _fileSharing = value; }
    public bool AutoClipboard { get => _autoClipboard; set => _autoClipboard = value; }

    // Arama, SMS ve rehber: kapalıyken telefon gönderse de yok sayılır.
    public bool PhoneData { get => _phoneData; set => _phoneData = value; }

    // Diğer bilgisayarlar buradaki kısayolları çalıştırabilir.
    volatile bool _peerCommands;
    public bool PeerCommands { get => _peerCommands; set => _peerCommands = value; }
    public bool ScreenSharing { get => _screenSharing; set => _screenSharing = value; }
    public bool ShowNotifications { get => _showNotifications; set => _showNotifications = value; }
    public bool ShareComputerNotifications { get => _shareComputerNotifications; set => _shareComputerNotifications = value; }

    // Diğer bilgisayarlarla bağlantının ana anahtarı: kapalıyken aşağıdaki izinler de geçersizdir.
    public bool PeerMessaging { get => _peerMessaging; set => _peerMessaging = value; }

    // Diğer bilgisayarlar bu bilgisayarı fareyle ve klavyeyle kullanabilir, ekranını görebilir, yönetebilir.
    // Telefonun izinlerinden ayrıdır; hepsi kullanıcı açana kadar kapalı.
    volatile bool _peerInput;
    volatile bool _peerScreen;
    volatile bool _peerManage;
    volatile bool _peerDiscovery;
    public bool PeerInput { get => _peerMessaging && _peerInput; set => _peerInput = value; }
    public bool PeerScreen { get => _peerMessaging && _peerScreen; set => _peerScreen = value; }
    public bool PeerManage { get => _peerMessaging && _peerManage; set => _peerManage = value; }

    // Ağdaki diğer Köprü'ler bu bilgisayarı görüp bağlantı isteği gönderebilir.
    public bool PeerDiscovery { get => _peerMessaging && _peerDiscovery; set => _peerDiscovery = value; }

    // Fare geçerken pano da geçer: kapalıyken diğer bilgisayar buradaki panoyu isteyemez.
    volatile bool _peerClipboardSync;
    public bool PeerClipboardSync { get => _peerMessaging && _peerClipboardSync; set => _peerClipboardSync = value; }
}

record PhoneStatus(int Battery, bool Charging, string Network, int Signal);

// Telefonda çalan müzik ve telefonun medya ses düzeyi. Çalan bir şey yoksa Title boştur.
record PhoneMediaState(string App, string Title, string Artist, bool Playing, int Volume, int VolumeMax);

// Programın dosya kaydettiği bir klasör. Kullanıcı seçmediyse varsayılan yer kullanılır.
// Seçim arayüzden yapılır, okuma ağ ve kamera iş parçacıklarından.
sealed class SaveFolder(string defaultPath)
{
    volatile string? _chosen;

    public string Current => _chosen ?? defaultPath;

    public string? Chosen
    {
        get => _chosen;
        set => _chosen = string.Equals(value, defaultPath, StringComparison.OrdinalIgnoreCase) ? null : value;
    }

    // Klasör sonradan silinmiş ya da disk çıkarılmış olabilir; her kayıttan önce yeniden hazırlanır.
    public string Prepare()
    {
        var path = Current;
        Directory.CreateDirectory(path);
        return path;
    }

    public static bool IsWritable(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            using var probe = new FileStream(
                Path.Combine(path, Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception e) when (IsWriteFailure(e))
        {
            return false;
        }
    }

    public static bool IsWriteFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    // Diğer bilgisayardan gelen klasörün içindeki dosya: alt klasörler oluşturulur, hiçbir parça klasörün dışına çıkamaz.
    public static string UniqueRelativePath(string folder, string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(FileBridge.SafeName).ToList();
        if (parts.Count == 0)
            parts.Add(FileBridge.SafeName(null));
        var directory = Path.Combine([folder, .. parts[..^1]]);
        Directory.CreateDirectory(directory);
        return UniquePath(directory, parts[^1]);
    }

    // Aynı adda dosya varsa üzerine yazılmaz, adına sayı eklenir.
    public static string UniquePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var i = 2; File.Exists(path); i++)
            path = Path.Combine(folder, $"{stem} ({i}){extension}");
        return path;
    }

    // Ağ klasörlerinde boş yer bu yolla sorulamaz; yer yoksa yazarken anlaşılır.
    public static long FreeSpace(string path) =>
        path.StartsWith(@"\\") ? long.MaxValue : new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;

    // Gelen dosya önce hedefin yanında rastgele adlı yeni bir dosyaya yazılır, bitince yerine taşınır. Ad tahmin
    // edilemediği ve dosya yeni açıldığı için önceden konmuş bir dosyanın (ya da bağlantının) üzerine yazılmaz.
    public static FileStream CreatePartial(string target, out string partial)
    {
        partial = Path.Combine(Path.GetDirectoryName(target)!, $"{Path.GetRandomFileName()}.part");
        return new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    // Başka cihazdan gelen dosya internetten indirilmiş gibi işaretlenir (Mark-of-the-Web): Windows açarken uyarır,
    // Office korumalı görünümde açar. Desteklemeyen disklerde (FAT, ağ klasörü) işaretsiz kalır.
    public static void MarkFromInternet(string path)
    {
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // İşaret konamadı; dosya yine de kaydedildi.
        }
    }
}

static class Folders
{
    const string AppFolder = "Köprü";

    public static SaveFolder Downloads { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", AppFolder));

    public static SaveFolder Pictures { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), AppFolder));

    public static SaveFolder Music { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), AppFolder));

    public static SaveFolder Videos { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), AppFolder));

    public static SaveFolder Screenshots { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), AppFolder, "Ekran görüntüleri"));

    public static void Load(AppSettings settings)
    {
        Downloads.Chosen = settings.DownloadFolder;
        Pictures.Chosen = settings.PhotoFolder;
        Music.Chosen = settings.RecordingFolder;
        Videos.Chosen = settings.VideoFolder;
        Screenshots.Chosen = settings.ScreenshotFolder;
    }

    public static void Store(AppSettings settings)
    {
        settings.DownloadFolder = Downloads.Chosen;
        settings.PhotoFolder = Pictures.Chosen;
        settings.RecordingFolder = Music.Chosen;
        settings.VideoFolder = Videos.Chosen;
        settings.ScreenshotFolder = Screenshots.Chosen;
    }
}

// Telefonla sürekli açık bağlantı. Telefon durumunu ve bildirimleri yollar; bilgisayar da çaldırma,
// pano ve dosya bilgisini bu yoldan iletir. Satır protokolü: "<komut> <base64 içerik>".
sealed class CompanionHub(Permissions permissions)
{
    readonly Lock _gate = new();
    Stream? _output;
    SemaphoreSlim? _writeLock;
    PhoneStatus? _status;
    PhoneMediaState? _media;
    AudioLink _link;

    public event Action<NotificationEntry>? NotificationReceived;

    // Telefonda kopyalanan yazı; otomatik pano açıksa gelir.
    public event Action<string>? ClipboardReceived;

    // Telefonda arama durumu değişti. Numara ve ad sadece telefonda ve burada izin açıkken dolu gelir.
    public event Action<CallInfo>? CallChanged;

    public PhoneDataCache PhoneData { get; } = new();

    // Fare telefonun sol kenarından çıktı: bilgisayara dönülür.
    public event Action? PhoneInputExited;

    // Telefonun paylaştığı klasör: içerik listesi ya da indirme isteğinin yanıtı.
    public event Action<string, JsonElement>? PhoneFilesReplied;

    // "files-list <kimlik>" ya da "files-get <kimlik>". Kimlik boşsa paylaşılan klasörün kendisi.
    public Task<bool> RequestPhoneFilesAsync(string command, string id) => PushAsync(command, id);

    // Bilgisayarın faresi ve klavyesi telefona: "move dx dy", "down", "up", "text <base64>" gibi.
    public Task<bool> PushInputAsync(string line) => PushAsync("input", line);

    // Telefondan SMS ya da rehber ister; yanıt PhoneData'ya yazılır. İzin kapalıyken hiç istenmez.
    public Task<bool> RequestPhoneDataAsync(string command, string payload) =>
        permissions.PhoneData ? PushAsync(command, payload) : Task.FromResult(false);

    public bool Connected
    {
        get
        {
            lock (_gate)
                return _output != null;
        }
    }

    // Telefonun hangi yoldan bağlı olduğu.
    public AudioLink Link
    {
        get
        {
            lock (_gate)
                return _link;
        }
    }

    public PhoneStatus? Status
    {
        get
        {
            lock (_gate)
                return _status;
        }
    }

    public PhoneMediaState? Media
    {
        get
        {
            lock (_gate)
                return _media;
        }
    }

    public NotificationHistory History { get; } = new("bildirimler.json");

    public async Task RunAsync(Stream input, Stream output, AudioLink link, CancellationToken cancel)
    {
        var writeLock = new SemaphoreSlim(1);
        lock (_gate)
        {
            _output = output;
            _writeLock = writeLock;
            _link = link;
        }

        try
        {
            var lines = new LineBuffer(input);
            while (await lines.ReadLineAsync(LineReader.LargeLimit, cancel) is { } line)
                HandleLine(line);
        }
        finally
        {
            lock (_gate)
            {
                // Telefon yeniden bağlandıysa yeni bağlantı silinmesin.
                if (_output == output)
                {
                    _output = null;
                    _writeLock = null;
                    _status = null;
                    _media = null;
                }
            }
        }
    }

    public Task<bool> RingAsync() => PushAsync("ring", "");

    public Task<bool> StopRingAsync() => PushAsync("ring-stop", "");

    public Task<bool> PushClipboardAsync(string text) => PushAsync("clip", text);

    // Telefon bildirim gösterir, dokununca tarayıcıda açılır.
    public Task<bool> PushLinkAsync(string url) => PushAsync("url", url);

    // Telefondaki bildirimin yanıt kutusuna yazar; mesajlaşma uygulaması yanıtı kendisi gönderir.
    public Task<bool> ReplyAsync(string key, string text) => PushAsync("reply", JsonSerializer.Serialize(new { key, text }));

    public Task<bool> DismissAsync(string key) => PushAsync("dismiss", key);

    // "play-pause", "next" ya da "previous".
    public Task<bool> ControlPhoneMediaAsync(string action) => PushAsync("media", action);

    public Task<bool> SetPhoneVolumeAsync(int volume) => PushAsync("volume", volume.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // Klasör verilirse dosya telefonun paylaştığı klasöre (o alt klasöre) kaydedilir; boş metin paylaşılan klasörün kendisi.
    // Yol, sürüklenen klasörlerin içindekiler için alt klasörlü göreli yoldur.
    public Task<bool> OfferFileAsync(string id, string name, long size, string? folder = null, string? path = null) =>
        PushAsync("file", folder == null
            ? JsonSerializer.Serialize(new { id, name, size })
            : JsonSerializer.Serialize(new { id, name, size, folder, path = path ?? name }));

    public Task<bool> PushComputerNotificationAsync(string json) => PushAsync("pcnotify", json);

    void HandleLine(string line)
    {
        var space = line.IndexOf(' ');
        var command = space < 0 ? line : line[..space];
        var payload = space < 0 ? "" : LineReader.DecodeText(line[(space + 1)..]);
        if (payload == null)
            return;

        try
        {
            switch (command)
            {
                case "status":
                    var status = JsonSerializer.Deserialize<PhoneStatus>(payload, LineReader.Json);
                    lock (_gate)
                        _status = status;
                    break;
                case "notify" when permissions.ShowNotifications:
                    AddNotification(JsonDocument.Parse(payload).RootElement);
                    break;
                case "clip" when permissions.AutoClipboard && payload.Length > 0:
                    ClipboardReceived?.Invoke(payload);
                    break;
                case "media":
                    var media = JsonSerializer.Deserialize<PhoneMediaState>(payload, LineReader.Json);
                    lock (_gate)
                        _media = media;
                    break;
                case "call":
                    var call = JsonDocument.Parse(payload).RootElement;
                    string Text(string name) => call.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
                    var shared = permissions.PhoneData;
                    CallChanged?.Invoke(new CallInfo(
                        Text("state"), shared ? Text("number") : "", shared ? Text("name") : "",
                        call.TryGetProperty("pause", out var pause) && pause.ValueKind == JsonValueKind.True));
                    break;
                case "sms-threads" or "sms-thread" or "sms-send" or "contacts" when permissions.PhoneData:
                    PhoneData.Store(command, JsonDocument.Parse(payload).RootElement);
                    break;
                case "wipe":
                    PhoneData.Clear();
                    break;
                case "input-exit":
                    PhoneInputExited?.Invoke();
                    break;
                case "files-list" or "files-get" or "files-saved":
                    PhoneFilesReplied?.Invoke(command, JsonDocument.Parse(payload).RootElement.Clone());
                    break;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            // Bozuk mesaj bağlantıyı düşürmez.
        }
    }

    void AddNotification(JsonElement json)
    {
        string Field(string name) =>
            json.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

        // Telefon bildirimin geldiği anı yollar: bağlantıdan önce gelenler de doğru saatte görünür.
        var now = DateTime.Now;
        var time = json.TryGetProperty("time", out var sent)
            ? DateTimeOffset.FromUnixTimeMilliseconds(sent.GetInt64()).LocalDateTime
            : now;
        var replyable = json.TryGetProperty("reply", out var reply) && reply.ValueKind == JsonValueKind.True;
        var notification = new NotificationEntry(Field("app"), Field("title"), Field("text"), time < now ? time : now, Field("key"), replyable);

        if (History.Add(notification))
            NotificationReceived?.Invoke(notification);
    }

    async Task<bool> PushAsync(string command, string payload)
    {
        Stream? output;
        SemaphoreSlim? writeLock;
        lock (_gate)
        {
            output = _output;
            writeLock = _writeLock;
        }
        if (output == null || writeLock == null)
            return false;

        var line = $"{command} {Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))}\n";
        await writeLock.WaitAsync();
        try
        {
            await output.WriteAsync(Encoding.UTF8.GetBytes(line));
            await output.FlushAsync();
            return true;
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            return false;
        }
        finally
        {
            writeLock.Release();
        }
    }
}

// Satır okuma ve metin kodlama yardımcıları.
static class LineReader
{
    public const int SmallLimit = 256;
    public const int LargeLimit = 4 * 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Sınır olmazsa bağlanan bir cihaz bilgisayarın belleğini doldurabilirdi.
    public static async Task<string?> ReadAsync(Stream input, int limit, CancellationToken cancel)
    {
        var bytes = new List<byte>(64);
        var one = new byte[1];
        while (true)
        {
            if (await input.ReadAsync(one, cancel) == 0)
                return null;
            if (one[0] == (byte)'\n')
                return Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
            if (bytes.Count == limit)
                return null;
            bytes.Add(one[0]);
        }
    }

    // Yanıtı tek satır olan kısa alışverişlerde kullanılır. Sürekli satır okunan bağlantılarda LineBuffer daha hızlı.
    public static string? DecodeText(string base64)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

// Bir bağlantıdan art arda satır okuma. LineReader bayt bayt okur: TLS akışında her bayt ayrı bir çağrı demek,
// fare ve dokunmatik yüzeyin saniyede yüzlerce satırında ya da megabaytlık bir pano satırında gereksiz yük.
// Burada okunanlar tamponda tutulur, satır sonu tamponda aranır. Bağlantıdan başka türlü okunacaksa kullanılmamalı:
// tamponda kalan baytlar o okumaya gitmez.
sealed class LineBuffer(Stream input)
{
    const int BufferBytes = 16 * 1024;
    readonly byte[] _buffer = new byte[BufferBytes];
    int _start;
    int _end;

    // Satır sınırı aşarsa ya da bağlantı kapanırsa null döner (LineReader ile aynı).
    public async Task<string?> ReadLineAsync(int limit, CancellationToken cancel)
    {
        ArrayBufferWriter<byte>? longLine = null;
        while (true)
        {
            var pending = _buffer.AsSpan(_start, _end - _start);
            var newline = pending.IndexOf((byte)'\n');
            if (newline >= 0)
            {
                if ((longLine?.WrittenCount ?? 0) + newline > limit)
                    return null;
                string line;
                if (longLine == null)
                {
                    line = Encoding.UTF8.GetString(pending[..newline]);
                }
                else
                {
                    longLine.Write(pending[..newline]);
                    line = Encoding.UTF8.GetString(longLine.WrittenSpan);
                }
                _start += newline + 1;
                return line.TrimEnd('\r');
            }

            // Satır tampondan uzun: okunan kısım biriktirilir, tampon yeniden doldurulur.
            if ((longLine?.WrittenCount ?? 0) + pending.Length > limit)
                return null;
            if (pending.Length > 0)
            {
                longLine ??= new ArrayBufferWriter<byte>(BufferBytes * 2);
                longLine.Write(pending);
            }
            _start = 0;
            _end = await input.ReadAsync(_buffer, cancel);
            if (_end == 0)
                return null;
        }
    }
}

// Bilgisayarlar arasında taşınan pano. Resim PNG olarak, dosyalar yol olarak tutulur.
sealed record ClipboardContent(string? Text, byte[]? Image, string[]? Files);

// Pano, sadece tek iş parçacıklı (STA) ortamda açılabilir ve başka program kullanıyorsa hata verebilir.
static class ClipboardBridge
{
    const int Attempts = 5;

    public static string GetText()
    {
        var text = "";
        RunOnSta(() => text = Forms.Clipboard.ContainsText() ? Forms.Clipboard.GetText() : "");
        return text;
    }

    public static void SetText(string text) => RunOnSta(() => Forms.Clipboard.SetDataObject(text, copy: true));

    // Şifre yöneticileri (Bitwarden, KeePass, 1Password) kopyaladıkları şifreyi bu biçimle işaretler.
    const string HiddenFromMonitors = "ExcludeClipboardContentFromMonitorProcessing";

    // Pano her değiştiğinde artan sayı: aynı içeriğin tekrar gönderilmesini önler.
    public static uint Sequence => GetClipboardSequenceNumber();

    // Dosya, yazı ya da resim; hangisi varsa o. Şifre yöneticisinin kopyası hiç okunmaz.
    public static ClipboardContent? GetContent()
    {
        ClipboardContent? content = null;
        RunOnSta(() =>
        {
            content = null;
            var data = Forms.Clipboard.GetDataObject();
            if (data == null || data.GetDataPresent(HiddenFromMonitors))
                return;
            if (data.GetData(Forms.DataFormats.FileDrop) is string[] { Length: > 0 } files)
            {
                content = new ClipboardContent(null, null, files);
            }
            else if (Forms.Clipboard.ContainsText())
            {
                content = new ClipboardContent(Forms.Clipboard.GetText(), null, null);
            }
            else if (Forms.Clipboard.GetImage() is { } image)
            {
                using (image)
                {
                    using var png = new MemoryStream();
                    image.Save(png, ImageFormat.Png);
                    content = new ClipboardContent(null, png.ToArray(), null);
                }
            }
        });
        return content;
    }

    // Diğer bilgisayardan gelen resmin sınırları. Küçük bir PNG dosyası çok büyük bir resim olarak açılıp belleği
    // doldurabilirdi: bayt sayısı ve PNG başlığındaki en-boy çözülmeden önce kontrol edilir.
    public const int MaxImageBytes = 2_800_000;
    const int MaxImageSide = 16_384;
    const long MaxImagePixels = 40_000_000;

    public static bool IsAcceptableImage(byte[] png)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (png.Length is < 24 or > MaxImageBytes || !png.AsSpan(0, 8).SequenceEqual(signature) || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            return false;
        var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16));
        var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20));
        return width is > 0 and <= MaxImageSide && height is > 0 and <= MaxImageSide && (long)width * height <= MaxImagePixels;
    }

    public static void SetContent(ClipboardContent content)
    {
        if (content.Files is not { Length: > 0 } && content.Image is { } image && !IsAcceptableImage(image))
            throw new ArgumentException("Resim çok büyük ya da okunamadı.");
        RunOnSta(() => Fill(content));
    }

    static void Fill(ClipboardContent content)
    {
        if (content.Files is { Length: > 0 } files)
        {
            var list = new System.Collections.Specialized.StringCollection();
            list.AddRange(files);
            Forms.Clipboard.SetFileDropList(list);
        }
        else if (content.Image is { } png)
        {
            using var stream = new MemoryStream(png);
            using var image = Image.FromStream(stream);
            Forms.Clipboard.SetImage(image);
        }
        else if (content.Text != null)
        {
            Forms.Clipboard.SetDataObject(content.Text, copy: true);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();

    static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                try
                {
                    action();
                    failure = null;
                    return;
                }
                catch (System.Runtime.InteropServices.ExternalException e)
                {
                    failure = e;
                    Thread.Sleep(50);
                }
                catch (Exception e) when (e is ArgumentException or OutOfMemoryException)
                {
                    // Bozuk resim (GDI+ bunu bellek hatası olarak da bildirir): bu iş parçacığında kalırsa program kapanırdı.
                    failure = new ArgumentException("Resim okunamadı.", e);
                    return;
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null)
            throw failure;
    }
}

// Dosya alışverişi. Telefon sadece kendi gönderdiğini yazabilir ve bilgisayarın ona önerdiğini alabilir;
// bilgisayardaki dosyaları gezemez, yol belirtemez. Akış: "put <base64 ad> <boyut>" ya da "get <kimlik>".
// Diğer bilgisayar klasör gönderirken "putpath <base64 göreli yol> <boyut>" kullanır: alt klasörler İndirilenler'in
// içinde kurulur. "putshare <base64 {share, path}> <boyut>" paylaşılan klasöre atar; klasör buna açıksa.
sealed class FileBridge(Permissions permissions, CompanionHub companion)
{
    // Paylaşılan klasöre atılan dosyanın yeri ya da reddetme nedeni; bkz. ComputerPeers.UploadTarget.
    public Func<string, (string? Target, string Failure)>? UploadTarget { get; set; }

    const int BufferBytes = 256 * 1024;
    const string DisabledMessage = "Bilgisayardaki programda dosya alışverişine izin verin.";

    // Shared: kullanıcının açıkça paylaştığı (paylaşılan klasör ya da pano); dosya izni kapalıyken de verilir.
    // Title ve Group aktarım panelinde gösterilir; Batch, birlikte gönderilen dosyaların ortak satırı.
    sealed record Offered(string Path, bool Shared, string Title, string? Group, TransferRow? Batch);

    readonly ConcurrentDictionary<string, Offered> _offers = new();

    public event Action<string>? FileReceived;

    // Diğer bilgisayar panodaki ya da paylaşılan klasördeki dosyayı ister: telefona haber verilmez, kimlik yanıtla gider.
    // group: aynı istekle önerilen dosyalar (bir klasör) panelde tek satırda görünür.
    public string Offer(string path, string title, string? group)
    {
        var id = Guid.NewGuid().ToString("N");
        _offers[id] = new Offered(path, true, title, group, null);
        return id;
    }

    // Kullanıcının bilgisayarda seçtiği dosyayı telefona önerir. Klasör verilirse telefonun paylaştığı klasöre gider.
    // batch: birlikte bırakılan dosyaların panel satırı; yoksa dosya kendi satırını açar.
    public async Task<bool> OfferAsync(string path, string? phoneFolder = null, string? relativePath = null, TransferRow? batch = null)
    {
        var id = Guid.NewGuid().ToString("N");
        _offers[id] = new Offered(path, false, "Telefona gönderiliyor", null, batch);
        var info = new FileInfo(path);
        var sent = await companion.OfferFileAsync(id, info.Name, info.Length, phoneFolder, relativePath);
        if (!sent)
            _offers.TryRemove(id, out _);
        return sent;
    }

    // fromPeer: bağlanan eşleşmiş bir bilgisayar. Klasör (putpath) ve paylaşılan klasöre (putshare) sadece bilgisayarlar
    // gönderir; telefonun anahtarıyla gelen bağlantı tek dosya gönderip önerileni alabilir.
    public async Task RunAsync(Stream stream, bool fromPeer, CancellationToken cancel)
    {
        var input = new BufferedStream(stream, 16 * 1024);
        var line = await LineReader.ReadAsync(input, LineReader.SmallLimit * 8, cancel);
        if (line == null)
            return;

        var parts = line.Split(' ');
        var commands = fromPeer ? new[] { "put", "putpath", "putshare" } : ["put"];
        var uploadSize = parts is [var command, _, var sizeText] && commands.Contains(command) && long.TryParse(sizeText, out var size) && size >= 0 ? size : -1;

        if (parts is ["get", var shared] && _offers.TryGetValue(shared, out var offer) && offer.Shared)
            await SendAsync(stream, shared, cancel);
        else if (!permissions.FileSharing)
            await RefuseAsync(input, stream, DisabledMessage, Math.Max(uploadSize, 0), cancel);
        else if (uploadSize >= 0 && parts[0] == "putshare")
        {
            var (target, refusal) = LineReader.DecodeText(parts[1]) is { } json && UploadTarget is { } resolve
                ? resolve(json)
                : (null, "Geçersiz istek.");
            if (target == null)
                await RefuseAsync(input, stream, refusal, uploadSize, cancel);
            else
                await ReceiveAsync(input, stream, "", uploadSize, relative: true, cancel, target, ("in:share:" + Path.GetDirectoryName(target), "Paylaşılan klasöre dosya geliyor"));
        }
        else if (uploadSize >= 0 && parts[0] == "putpath")
        {
            // Klasör tek tek dosya olarak gelir: panelde en üstteki klasörün adıyla tek satır.
            var top = (LineReader.DecodeText(parts[1]) ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            await ReceiveAsync(input, stream, parts[1], uploadSize, relative: true, cancel, group: ("in:path:" + top, "Klasör alınıyor: " + top));
        }
        else if (uploadSize >= 0)
            await ReceiveAsync(input, stream, parts[1], uploadSize, relative: false, cancel);
        else if (parts is ["get", var id])
            await SendAsync(stream, id, cancel);
    }

    // Telefon yanıtı dosyanın tamamını yolladıktan sonra okur. Bağlantı hemen kapatılırsa nedeni göremez,
    // sadece "bağlantı koptu" görür; bu yüzden gelenler okunup atılır.
    static async Task RefuseAsync(Stream input, Stream output, string reason, long size, CancellationToken cancel)
    {
        await ReplyAsync(output, "err " + Convert.ToBase64String(Encoding.UTF8.GetBytes(reason)), cancel);

        var buffer = new byte[BufferBytes];
        for (var remaining = size; remaining > 0;)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancel);
            if (read == 0)
                return;
            remaining -= read;
        }
    }

    // fixedTarget: paylaşılan klasördeki yer, önceden hesaplanmış. Yoksa İndirilenler.
    // group: aynı anahtarlı dosyalar panelde tek satırda toplanır (anahtar, başlık).
    async Task ReceiveAsync(Stream input, Stream output, string encodedName, long size, bool relative, CancellationToken cancel,
        string? fixedTarget = null, (string Key, string Title)? group = null)
    {
        var target = "";
        var partial = "";
        var refusal = "";
        FileStream? opened = null;
        try
        {
            var folder = fixedTarget != null ? Path.GetDirectoryName(fixedTarget)! : Folders.Downloads.Prepare();
            if (Elevation.Guards(folder))
            {
                refusal = Elevation.GuardedMessage;
            }
            else if (size < SaveFolder.FreeSpace(folder))
            {
                target = fixedTarget ?? (relative
                    ? SaveFolder.UniqueRelativePath(folder, LineReader.DecodeText(encodedName) ?? "")
                    : SaveFolder.UniquePath(folder, SafeName(LineReader.DecodeText(encodedName))));
                opened = SaveFolder.CreatePartial(target, out partial);
            }
            else
            {
                refusal = "Bilgisayarda yeterli yer yok.";
            }
        }
        catch (Exception e) when (SaveFolder.IsWriteFailure(e))
        {
            refusal = fixedTarget != null ? "Paylaşılan klasöre yazılamadı." : $"Bilgisayardaki klasöre yazılamadı: {Folders.Downloads.Current}";
        }

        if (opened == null)
        {
            await RefuseAsync(input, output, refusal, size, cancel);
            return;
        }

        var name = Path.GetFileName(target);
        var row = group is { } shared
            ? Transfers.Begin(shared.Title, name, outgoing: false, size, key: shared.Key)
            : Transfers.Begin("Dosya alınıyor", name, outgoing: false, size);
        row.NextFile(name, size);
        string? failure = "Yarıda kaldı: bağlantı koptu.";
        try
        {
            await using (var file = opened)
            {
                var buffer = new byte[BufferBytes];
                var remaining = size;
                while (remaining > 0)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancel);
                    if (read == 0)
                        throw new EndOfStreamException();
                    await file.WriteAsync(buffer.AsMemory(0, read), cancel);
                    remaining -= read;
                    row.Add(read);
                }
            }
            File.Move(partial, target);
            SaveFolder.MarkFromInternet(target);
            failure = null;
        }
        finally
        {
            row.FileDone(failure);
            // Yarım kalan dosya klasörde kalmasın.
            if (File.Exists(partial))
                File.Delete(partial);
        }

        await ReplyAsync(output, "ok " + Convert.ToBase64String(Encoding.UTF8.GetBytes(target)), cancel);
        // Klasörün dosyaları tek tek bildirilmez; gönderen bilgisayar bitince bir mesaj yollar.
        if (!relative)
            FileReceived?.Invoke(target);
    }

    async Task SendAsync(Stream output, string id, CancellationToken cancel)
    {
        if (!_offers.TryRemove(id, out var offer) || !File.Exists(offer.Path))
        {
            await ReplyAsync(output, "err " + Convert.ToBase64String(Encoding.UTF8.GetBytes("Dosya bulunamadı.")), cancel);
            return;
        }

        FileStream file;
        try
        {
            file = File.OpenRead(offer.Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var reason = $"{Path.GetFileName(offer.Path)} açılamadı; başka bir programda açık olabilir.";
            await ReplyAsync(output, "err " + Convert.ToBase64String(Encoding.UTF8.GetBytes(reason)), cancel);
            return;
        }

        var name = Path.GetFileName(offer.Path);
        var row = offer.Batch ?? Transfers.Begin(offer.Title, offer.Group ?? name, outgoing: true, file.Length, key: offer.Group);
        row.NextFile(name, file.Length);
        string? failure = "Yarıda kaldı: bağlantı koptu.";
        try
        {
            await using (file)
            {
                await ReplyAsync(output, $"ok {file.Length}", cancel);
                var buffer = new byte[BufferBytes];
                int read;
                while ((read = await file.ReadAsync(buffer, cancel)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                    row.Add(read);
                }
                await output.FlushAsync(cancel);
            }
            failure = null;
        }
        finally
        {
            row.FileDone(failure);
        }
    }

    static async Task ReplyAsync(Stream output, string line, CancellationToken cancel)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancel);
        await output.FlushAsync(cancel);
    }

    // Telefondan gelen ad klasör dışına çıkamasın.
    internal static string SafeName(string? name)
    {
        var clean = Path.GetFileName((name ?? "").Replace('\\', '/').Split('/').Last());
        foreach (var invalid in Path.GetInvalidFileNameChars())
            clean = clean.Replace(invalid, '_');
        clean = clean.Trim(' ', '.');
        return clean.Length == 0 ? "dosya" : clean;
    }
}

// Eski ekran akışı (4.24 ve öncesi istemciler için): bütün ekran JPEG kareler halinde, onay beklemeden.
// Akış: [4 bayt uzunluk][2 bayt en][2 bayt boy][JPEG]. Uzunluk 0 ise kullanıcı izin vermemiş demektir.
// Yeni istemciler ScreenStream'i kullanır.
static class ScreenShare
{
    const int MaxWidth = 1280;
    const long JpegQuality = 60;
    const int FrameDelayMs = 90;

    // İnternette evin çıkış hızı sınırlı: kare küçülüp seyrekleşmezse görüntü saniyelerce gecikir.
    const int InternetMaxWidth = 960;
    const long InternetJpegQuality = 40;
    const int InternetFrameDelayMs = 200;

    // Yakınlaştırınca yazılar okunsun diye telefondan seçilebilir.
    const int HighMaxWidth = 1920;
    const long HighJpegQuality = 80;

    // Telefonun seçimi: "auto" bağlantıya göre karar verir, "low" ve "high" hep öyle kalır.
    static volatile string _choice = "auto";

    public static string Choice => _choice;

    // Seçim her karede okunur, açık akışa da hemen yansır. Gerçekten değiştiyse true döner.
    public static bool SetQuality(string choice)
    {
        if (choice is not ("auto" or "low" or "high") || choice == _choice)
            return false;
        _choice = choice;
        return true;
    }

    // Telefon ve diğer bilgisayarlar ayrı izinle izler: izin her karede yeniden sorulur.
    public static async Task RunAsync(Stream output, Func<bool> allowed, bool overInternet, CancellationToken cancel)
    {
        if (!allowed())
        {
            await output.WriteAsync(new byte[8], cancel);
            await output.FlushAsync(cancel);
            return;
        }

        var jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var parameters = new EncoderParameters(1);
        using var memory = new MemoryStream();
        using var frames = new ScreenFrames();
        string? applied = null;
        var maxWidth = MaxWidth;
        var frameDelay = overInternet ? InternetFrameDelayMs : FrameDelayMs;
        var header = new byte[8];
        var sentAt = 0L;
        var unchanged = 0;

        // İzin kapatılırsa aktarım hemen durur.
        while (allowed())
        {
            var choice = _choice;
            var changed = false;
            if (choice != applied)
            {
                var high = choice == "high";
                var low = choice == "low" || (choice == "auto" && overInternet);
                maxWidth = high ? HighMaxWidth : low ? InternetMaxWidth : MaxWidth;
                parameters.Param[0]?.Dispose();
                parameters.Param[0] = new EncoderParameter(
                    System.Drawing.Imaging.Encoder.Quality, high ? HighJpegQuality : low ? InternetJpegQuality : JpegQuality);
                applied = choice;
                changed = true;
            }

            // Ekran değişmediyse küçültülmez, sıkıştırılmaz, gönderilmez. Sadece arada bir son kare yinelenir.
            changed |= frames.Capture();
            if (changed)
            {
                unchanged = 0;
                memory.SetLength(0);
                var (width, height) = frames.Encode(memory, jpeg, parameters, maxWidth);
                BitConverter.TryWriteBytes(header, (int)memory.Length);
                BitConverter.TryWriteBytes(header.AsSpan(4), (ushort)width);
                BitConverter.TryWriteBytes(header.AsSpan(6), (ushort)height);
            }
            else
            {
                unchanged++;
            }

            if (changed || Environment.TickCount64 - sentAt > KeepAliveMs)
            {
                await output.WriteAsync(header, cancel);
                await output.WriteAsync(memory.GetBuffer().AsMemory(0, (int)memory.Length), cancel);
                await output.FlushAsync(cancel);
                sentAt = Environment.TickCount64;
            }

            // Ekran bir süredir durağansa daha seyrek bakılır; değişince hemen eski hızına döner.
            await Task.Delay(unchanged >= IdleAfterFrames ? Math.Max(frameDelay, IdleFrameDelayMs) : frameDelay, cancel);
        }
    }

    const int IdleAfterFrames = 5;
    const int IdleFrameDelayMs = 250;
    const long KeepAliveMs = 3000;

    // Bütün ekranların görüntüsünü tam çözünürlükte kaydeder ve dosyanın yolunu döndürür.
    public static string SaveScreenshot()
    {
        using var image = Grab(Forms.SystemInformation.VirtualScreen);
        var path = SaveFolder.UniquePath(Folders.Screenshots.Prepare(), $"Ekran {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
        image.Save(path, ImageFormat.Png);
        return path;
    }

    static Bitmap Grab(Rectangle bounds)
    {
        var image = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(image);
        graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        var cursor = Forms.Cursor.Position;
        Forms.Cursors.Arrow.Draw(graphics, new Rectangle(cursor.X - bounds.X, cursor.Y - bounds.Y, 32, 32));
        return image;
    }

    // Ana ekranın art arda kareleri. Çekme ve küçültme Windows'un çizim katmanında (GDI), programın kendi ayırdığı
    // görüntü belleğinde yapılır; .NET sadece JPEG'e çevirirken aynı belleği okur. Bellek her karede yeniden ayrılmaz,
    // son iki karenin pikselleri karşılaştırılarak ekranın değişip değişmediği anlaşılır.
    sealed class ScreenFrames : IDisposable
    {
        const int Halftone = 4;
        const uint SourceCopy = 0x00CC0020;

        Dib? _full;
        Dib? _scaled;
        byte[] _current = [];
        byte[] _previous = [];
        bool _captured;

        // Ekran değiştiyse (ya da ilk kareyse) true. Ekran kilitliyken çekilemez: değişmemiş sayılır, son kare kalır.
        public bool Capture()
        {
            var bounds = Forms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            if (_full == null || _full.Width != bounds.Width || _full.Height != bounds.Height)
            {
                _full?.Dispose();
                _full = new Dib(bounds.Width, bounds.Height);
                _captured = false;
            }

            var screen = GetDC(IntPtr.Zero);
            bool copied;
            try
            {
                copied = BitBlt(_full.Dc, 0, 0, bounds.Width, bounds.Height, screen, bounds.X, bounds.Y, SourceCopy);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screen);
            }
            if (!copied)
                return !_captured;

            using (var graphics = Graphics.FromHdc(_full.Dc))
            {
                var cursor = Forms.Cursor.Position;
                Forms.Cursors.Arrow.Draw(graphics, new Rectangle(cursor.X - bounds.X, cursor.Y - bounds.Y, 32, 32));
            }
            GdiFlush();

            var length = _full.Stride * _full.Height;
            if (_current.Length != length)
                (_current, _previous) = (new byte[length], new byte[length]);
            System.Runtime.InteropServices.Marshal.Copy(_full.Bits, _current, 0, length);

            var changed = !_captured || !_current.AsSpan().SequenceEqual(_previous);
            (_current, _previous) = (_previous, _current);
            _captured = true;
            return changed;
        }

        // Son çekilen kare JPEG olarak yazılır, gerekirse küçültülür. Küçültmeyi Windows'un yarım ton yöntemi yapar:
        // alanın ortalamasını aldığı için yazılar okunur kalır, .NET'in yüksek kaliteli küçültmesinden hızlı.
        public (int Width, int Height) Encode(Stream target, ImageCodecInfo jpeg, EncoderParameters parameters, int maxWidth)
        {
            var full = _full!;
            if (full.Width <= maxWidth)
            {
                full.Image.Save(target, jpeg, parameters);
                return (full.Width, full.Height);
            }

            var height = full.Height * maxWidth / full.Width;
            if (_scaled == null || _scaled.Width != maxWidth || _scaled.Height != height)
            {
                _scaled?.Dispose();
                _scaled = new Dib(maxWidth, height);
            }
            SetStretchBltMode(_scaled.Dc, Halftone);
            SetBrushOrgEx(_scaled.Dc, 0, 0, IntPtr.Zero);
            StretchBlt(_scaled.Dc, 0, 0, maxWidth, height, full.Dc, 0, 0, full.Width, full.Height, SourceCopy);
            GdiFlush();
            _scaled.Image.Save(target, jpeg, parameters);
            return (maxWidth, height);
        }

        public void Dispose()
        {
            _full?.Dispose();
            _scaled?.Dispose();
        }

        // 24 bitlik, yukarıdan aşağı dizilmiş görüntü belleği: hem GDI çizer, hem .NET aynı belleği Bitmap olarak okur.
        sealed class Dib : IDisposable
        {
            readonly IntPtr _bitmap;
            readonly IntPtr _previous;

            public Dib(int width, int height)
            {
                Width = width;
                Height = height;
                Stride = (width * 3 + 3) & ~3;
                var header = new BitmapInfoHeader { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 24 };
                Dc = CreateCompatibleDC(IntPtr.Zero);
                _bitmap = CreateDIBSection(Dc, ref header, 0, out var bits, IntPtr.Zero, 0);
                if (_bitmap == IntPtr.Zero)
                {
                    DeleteDC(Dc);
                    throw new OutOfMemoryException("Ekran görüntüsü için bellek ayrılamadı.");
                }
                Bits = bits;
                _previous = SelectObject(Dc, _bitmap);
                Image = new Bitmap(width, height, Stride, PixelFormat.Format24bppRgb, bits);
            }

            public int Width { get; }
            public int Height { get; }
            public int Stride { get; }
            public IntPtr Dc { get; }
            public IntPtr Bits { get; }
            public Bitmap Image { get; }

            public void Dispose()
            {
                Image.Dispose();
                SelectObject(Dc, _previous);
                DeleteObject(_bitmap);
                DeleteDC(Dc);
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct BitmapInfoHeader
        {
            public int Size;
            public int Width;
            public int Height;
            public short Planes;
            public short BitCount;
            public int Compression;
            public int SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public int ClrUsed;
            public int ClrImportant;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr GetDC(IntPtr window);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern int ReleaseDC(IntPtr window, IntPtr dc);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr dc);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern IntPtr SelectObject(IntPtr dc, IntPtr item);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr item);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern bool StretchBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint operation);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern int SetStretchBltMode(IntPtr dc, int mode);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern bool GdiFlush();
    }
}

// Kapalı bilgisayarı ağdan açmak için (Wake-on-LAN) gereken adres.
static class NetworkInfo
{
    public static string? FindLanMac() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Where(n => n.GetIPProperties().GatewayAddresses.Any(g =>
                g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                !g.Address.Equals(System.Net.IPAddress.Any)))
            .Select(n => n.GetPhysicalAddress().ToString())
            .FirstOrDefault(mac => mac.Length == 12);
}

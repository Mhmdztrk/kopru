using System.IO;
using System.Text.Json;

// Telefondan açılabilen program ya da site. Telefon sadece kimliği ve adı görür.
record ShortcutEntry(string Id, string Label, string Target);

// Fare geçişi düzeninde bir bilgisayar: parmak izi, adı ve ızgaradaki yeri.
record LayoutEntry(string Fingerprint, string Name, int Column, int Row);

// Diğer bilgisayarlara açılan klasör. Diğer bilgisayar sadece kimliği ve adı görür, buradaki yolu görmez.
// Writable: diğer bilgisayarlar içine dosya atabilir (silemez, üzerine yazamaz). Kullanıcı ayrıca açmadıkça kapalı.
record SharedFolder(string Id, string Name, string Path, bool Writable = false);

// Kumandası açılan televizyon (Google TV): adı ve adresi. Televizyondaki Köprü TV ile eşleşildiyse onun anahtarı ve
// sertifikasının parmak izi (ekranı görmek için). RemoteFingerprint: televizyonun kumanda sertifikasının parmak izi;
// kumanda eşleşince (eski kayıtlarda ilk bağlantıda) saklanır, sonra başka sertifikalı bir cihaza bağlanılmaz.
record TvEntry(string Name, string Host, string? Token = null, string? Fingerprint = null, string? RemoteFingerprint = null);

// Bluetooth ile bağlanmasına izin verilen cihaz: adresi ve izin verilirken görünen adı.
record BluetoothEntry(string Address, string Name);

// Beklenmeyen hataları sorun çözerken okunabilsin diye dosyaya yazar. Aynı hata art arda yazılmaz.
static class ErrorLog
{
    const long MaxBytes = 256 * 1024;
    static string? _last;

    public static void Write(Exception error)
    {
        var text = error.ToString();
        if (text == _last)
            return;
        _last = text;

        try
        {
            Directory.CreateDirectory(AppSettings.DataDirectory);
            var path = Path.Combine(AppSettings.DataDirectory, "hata.log");
            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{text}\n\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Hata kaydı yazılamadıysa program yine de çalışmaya devam etmeli.
        }
    }
}

// Kullanıcının seçimleri. Program kapanıp açılınca aynen geri gelir.
sealed class AppSettings
{
    public string? Device { get; set; }
    public double Gain { get; set; } = 1;
    public bool NoiseSuppression { get; set; }
    public bool UsbBridge { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool TrayHintShown { get; set; }

    // Telefon bilgisayarı kapatabildiği için varsayılan olarak kapalı.
    public bool PhoneControl { get; set; }

    // Ekran ve dosyalar en hassas izinler: kullanıcı açana kadar kapalı.
    public bool ScreenSharing { get; set; }
    public bool FileSharing { get; set; }

    public bool ShowNotifications { get; set; } = true;

    // Mesaj içerikleri de telefona gider: kullanıcı açana kadar kapalı.
    public bool ShareComputerNotifications { get; set; }

    // Kullanıcı açana kadar diğer bilgisayarlardan mesaj ve pano kabul edilmez.
    public bool PeerMessaging { get; set; }

    // Diğer bilgisayarlar buradaki kısayolları çalıştırabilsin: program açtırabildiği için kullanıcı açana kadar kapalı.
    public bool PeerCommands { get; set; }

    // Diğer bilgisayarlar bu bilgisayarı fareyle ve klavyeyle kullanabilsin, ekranını görebilsin, yönetebilsin.
    // Bilgisayarı tamamen kullandırdıkları için kullanıcı açana kadar kapalı.
    public bool PeerInput { get; set; }
    public bool PeerScreen { get; set; }
    public bool PeerManage { get; set; }

    // Ağdaki diğer Köprü'ler bu bilgisayarı görüp bağlantı isteği gönderebilsin.
    public bool PeerDiscovery { get; set; }

    // Aynı Wi-Fi'daki telefonlar bu bilgisayarı aramada görüp kod okutmadan bağlanma isteği gönderebilsin. Görünmek
    // bağlanmaya yetmez, her istek bu bilgisayarda onaylanır; kullanıcı istediği için açık başlar.
    public bool PhoneVisible { get; set; } = true;

    // Eski sürümün fare geçişi ayarı (parmak izi → "left", "right", "top", "bottom"). Açılışta düzene çevrilir.
    public Dictionary<string, string> PeerSides { get; set; } = [];

    // Fare geçişi düzeni: her bilgisayarın ızgaradaki yeri, bu bilgisayar da içinde. Düzen bilgisayarlar arasında
    // eşitlenir; burada eşleşmemiş bir bilgisayar da bulunabilir, adı onu göstermek için tutulur.
    public List<LayoutEntry> PeerLayout { get; set; } = [];

    // Dizinin ucundaki kenardan çıkınca öbür uçtaki bilgisayara geçilir.
    public bool PeerWrap { get; set; }

    // Diğer bilgisayarların göz atıp indirebildiği klasörler (sadece okunur). Kullanıcı eklemedikçe hiçbiri paylaşılmaz.
    public List<SharedFolder> SharedFolders { get; set; } = [];

    // "push": kenara itince geçer, "ctrl": Ctrl basılıyken, "hotkey": sadece Ctrl+Alt+F tuşlarıyla.
    public string PeerEdgeMode { get; set; } = "push";
    public bool PeerSkipFullscreen { get; set; } = true;
    public bool PeerTypeBoth { get; set; }
    public bool PeerLockTogether { get; set; }

    // Fare öbür bilgisayardayken burası, buradayken öbürü uykuya ve ekran koruyucuya geçmesin.
    public bool PeerKeepAwake { get; set; } = true;

    // Fare geçerken pano ve panodaki dosyalar da geçer.
    public bool PeerClipboardSync { get; set; } = true;

    // Kapalı bilgisayarı ağdan açmak için, bağlanılınca öğrenilen ağ kartı adresleri.
    public Dictionary<string, string> PeerMacs { get; set; } = [];

    // Eklenen televizyonlar. Kullanıcı eklemedikçe hiçbiri yok.
    public List<TvEntry> Tvs { get; set; } = [];

    // Bluetooth ile bağlanmasına izin verilen cihazlar. Yeni cihaz ilk bağlandığında sorulur.
    public List<BluetoothEntry> BluetoothDevices { get; set; } = [];

    // Evin dışından bağlanılacak alan adı.
    public string? RemoteHost { get; set; }

    // Telefon bilgisayarı internetten yönetebildiği için kullanıcı açana kadar kapalı. Bağlantı sayfasından ve tepsiden anında değişir.
    public bool RemoteAccess { get; set; }

    // Fare ekranın sağ kenarından telefona geçsin. Açıkken fare ve klavye kancaları hep kurulu kalır.
    public bool EdgeSwitch { get; set; }

    // Arama, SMS ve rehber: en hassas bilgiler, kullanıcı açana kadar kapalı. Açılsa da diske yazılmaz.
    public bool PhoneData { get; set; }

    // Şifre yöneticilerinin gizli işaretlediği kopyalar hiçbir zaman gönderilmez.
    public bool AutoClipboard { get; set; } = true;

    // Telefon hep bağlı kalabildiği için açılmazsa ekran hiç kapanmazdı: kullanıcı açana kadar kapalı.
    public bool KeepAwakeWhileConnected { get; set; }

    public bool MuteIndicator { get; set; } = true;
    public bool MirrorCamera { get; set; }
    public List<ShortcutEntry> Shortcuts { get; set; } = [];

    // Kayıt klasörleri. Boşsa varsayılan yerler kullanılır, bkz. Folders.
    public string? DownloadFolder { get; set; }
    public string? PhotoFolder { get; set; }
    public string? RecordingFolder { get; set; }
    public string? VideoFolder { get; set; }
    public string? ScreenshotFolder { get; set; }

    // Anahtar ve sertifika burada: kaybolursa telefon yeniden eşleşmek zorunda kalır.
    // Testler --data-dir ile başka bir klasör verip gerçek ayarlara dokunmadan çalışır.
    public static string DataDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kopru");

    // Programın eski adıyla kalan klasör taşınır. Taşınamazsa eskisiyle devam edilir, eşleşmeler kaybolmasın.
    public static void MoveOldData()
    {
        var old = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TelefonMikrofon");
        if (!Directory.Exists(old) || Directory.Exists(DataDirectory))
            return;

        try
        {
            Directory.Move(old, DataDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DataDirectory = old;
        }
    }

    static string FilePath => Path.Combine(DataDirectory, "ayarlar.json");

    public static AppSettings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}

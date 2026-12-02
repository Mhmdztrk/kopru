using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using Windows.Media.Control;
using Forms = System.Windows.Forms;

record ControlAction(string Id, string Label, string Group, string? Confirm);

record StatusRow(string Label, string Value, int? Percent);

record NowPlaying(string Title, string Artist, bool Playing);

// Diğer bilgisayardan gelen kontrol bağlantısı: telefonun izni yerine bilgisayarlar için verilen izinler geçerlidir.
// Yönetim (kapat, ses, ışıklar) ve girdi (fare, klavye) ayrı izinlerdir.
sealed record PeerAccess(Func<bool> Manage, Func<bool> Input);

// Telefondan bilgisayarı yönetme. Yapılabilecek her şey aşağıdaki listededir; istemciler listeyi buradan alıp çizer.
// Telefon sadece bu kimlikleri isteyebilir: rastgele komut ya da dosya erişimi yoktur.
// Ekran görüntüsü işlemi görüntüyü bilgisayara kaydeder, telefona göndermez.
sealed class PcControl
{
    const int ShutdownDelaySeconds = 60;
    const string PowerGroup = "Güç";
    const string SoundGroup = "Ses";
    const string MediaGroup = "Medya";
    const string MediaTimerGroup = "Zamanlı medya durdurma";
    const string ScreenGroup = "Ekran";
    const string PresentationGroup = "Sunum";
    const string TimerGroup = "Zamanlı kapatma";
    const string ConnectionGroup = "İnternet bağlantısı";
    const string FindGroup = "Bilgisayarı bul";
    const int MaxSharedText = 64 * 1024;
    const string DisabledMessage = "Bilgisayardaki programın Ayarlar sekmesinde \"Telefondan kontrole izin ver\" seçeneğini açın.";
    const string PeerDisabledMessage = "Karşı bilgisayar buradan yönetilmeye izin vermiyor. Orada Bilgisayarlar bölümünden izin verin.";
    const string PeerInputDisabledMessage = "Karşı bilgisayar fareyle ve klavyeyle kullanılmaya izin vermiyor. Orada Bilgisayarlar bölümünden izin verin.";

    // Bağlantının kimden geldiği: ControlProtocol diğer bilgisayarlar için bağlantı boyunca ayarlar.
    static readonly AsyncLocal<PeerAccess?> Peer = new();

    public static void UsePeerAccess(PeerAccess access) => Peer.Value = access;

    bool Allowed => Peer.Value is { } peer ? peer.Manage() : _enabled;

    bool InputAllowed => Peer.Value is { } peer ? peer.Input() : _enabled;

    static string Disabled => Peer.Value != null ? PeerDisabledMessage : DisabledMessage;
    const nint Broadcast = 0xFFFF;
    const uint SysCommand = 0x0112;
    const nint MonitorPower = 0xF170;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // /t 0'dan büyükse shutdown /f de uygular: açık programlar sorulmadan kapatılır. Onay metni bunu söylemeli.
    static readonly string ShutdownWarning =
        $"{ShutdownDelaySeconds} saniye sonra açık programlar zorla kapatılır, kaydedilmemiş işler kaybolur. Bu sürede iptal edebilirsiniz.";

    static readonly (ControlAction Action, Func<string> Run)[] Commands =
    [
        (new("lock", "Kilitle", PowerGroup, null), Lock),
        (new("sleep", "Uyut", PowerGroup, null), Sleep),
        (new("restart", "Yeniden başlat", PowerGroup, $"Bilgisayar yeniden başlatılsın mı? {ShutdownWarning}"), Restart),
        (new("shutdown", "Kapat", PowerGroup, $"Bilgisayar kapatılsın mı? {ShutdownWarning}"), Shutdown),
        (new("cancel-shutdown", "Kapatmayı iptal et", PowerGroup, null), CancelShutdown),
        (new("volume-down", "Kıs", SoundGroup, null), () => ChangeVolume(-0.05f)),
        (new("volume-up", "Aç", SoundGroup, null), () => ChangeVolume(0.05f)),
        (new("volume-mute", "Sessiz", SoundGroup, null), ToggleVolumeMute),
        (new("media-previous", "Önceki", MediaGroup, null), () => PressMedia(0xB1, "Önceki parça")),
        (new("media-play-pause", "Oynat / Duraklat", MediaGroup, null), () => PressMedia(0xB3, "Oynat / Duraklat")),
        (new("media-next", "Sonraki", MediaGroup, null), () => PressMedia(0xB0, "Sonraki parça")),
        (new("media-stop-5", "5 dk sonra", MediaTimerGroup, null), () => StartMediaTimer(5)),
        (new("media-stop-15", "15 dk sonra", MediaTimerGroup, null), () => StartMediaTimer(15)),
        (new("media-stop-30", "30 dk sonra", MediaTimerGroup, null), () => StartMediaTimer(30)),
        (new("media-stop-60", "1 saat sonra", MediaTimerGroup, null), () => StartMediaTimer(60)),
        (new("media-stop-120", "2 saat sonra", MediaTimerGroup, null), () => StartMediaTimer(120)),
        (new("media-stop-cancel", "İptal et", MediaTimerGroup, null), CancelMediaTimer),
        (new("screen-off", "Ekranı kapat", ScreenGroup, null), TurnScreenOff),
        (new("screen-on", "Ekranı aç", ScreenGroup, null), TurnScreenOn),
        (new("show-desktop", "Masaüstünü göster", ScreenGroup, null), ShowDesktop),
        (new("screenshot", "Ekran görüntüsü al", ScreenGroup, null), () => $"Bilgisayara kaydedildi: {ScreenShare.SaveScreenshot()}"),
        (new("present-start", "Sunumu başlat", PresentationGroup, null), () => PressNamedKey("f5", "Sunum başlatıldı.")),
        (new("present-end", "Sunumu bitir", PresentationGroup, null), () => PressNamedKey("escape", "Sunum bitirildi.")),
        (new("present-previous", "Önceki slayt", PresentationGroup, null), () => PressNamedKey("left", "Önceki slayt")),
        (new("present-next", "Sonraki slayt", PresentationGroup, null), () => PressNamedKey("right", "Sonraki slayt")),
        (new("shutdown-15", "15 dk sonra", TimerGroup, TimerWarning(15)), () => ScheduleShutdown(15)),
        (new("shutdown-30", "30 dk sonra", TimerGroup, TimerWarning(30)), () => ScheduleShutdown(30)),
        (new("shutdown-60", "1 saat sonra", TimerGroup, TimerWarning(60)), () => ScheduleShutdown(60)),
        (new("shutdown-120", "2 saat sonra", TimerGroup, TimerWarning(120)), () => ScheduleShutdown(120)),
        (new("find-computer", "Bilgisayarı çaldır", FindGroup, null), ComputerAlarm.Start),
        (new("find-computer-stop", "Çalmayı durdur", FindGroup, null), ComputerAlarm.Stop),
    ];

    static string TimerWarning(int minutes) =>
        $"Bilgisayar {minutes} dakika sonra kapatılsın mı? O anda açık programlar zorla kapatılır, kaydedilmemiş işler kaybolur. Bu sürede \"Kapatmayı iptal et\" ile vazgeçebilirsiniz.";

    // Telefona yanıt gidebilsin diye internet bağlantısı komuttan biraz sonra kesilir.
    static readonly TimeSpan RemoteChangeDelay = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan MediaReadLimit = TimeSpan.FromSeconds(1);
    static readonly Lazy<StatusRow[]> SystemRows = new(ReadSystemRows);
    static readonly Lock NetworkGate = new();
    static readonly Lock MediaTimerGate = new();
    static Timer? _mediaTimer;
    static DateTime? _mediaStopsAt;
    static long _networkReceived;
    static long _networkSent;
    static long _networkReadAt;
    static long _downloadSpeed;
    static long _uploadSpeed;

    readonly (ControlAction Action, Func<string> Run)[] _commands;
    readonly bool _dryRun;
    volatile bool _enabled;
    volatile bool _remoteAccess;
    volatile string? _lastCommand;
    volatile IReadOnlyList<ShortcutEntry> _shortcuts = [];
    string _dryRunClipboard = "";

    public PcControl(bool enabled, bool dryRun)
    {
        _enabled = enabled;
        _dryRun = dryRun;
        Lights = new AuraLights(dryRun);
        SessionWatch.Start();
        _commands =
        [
            .. Commands,
            (new("internet-on", "İnternete aç", ConnectionGroup, null), () => RequestRemoteAccess(true)),
            (new("internet-off", "İnternete kapat", ConnectionGroup,
                "Bilgisayar internete kapatılsın mı? İnternetten bağlıysanız bağlantınız kopar. Yeniden açmak için bilgisayardan ya da Wi-Fi, Bluetooth veya USB ile bağlı telefondan açmanız gerekir."),
                () => RequestRemoteAccess(false)),
        ];
    }

    public bool RemoteAccess
    {
        get => _remoteAccess;
        set => _remoteAccess = value;
    }

    // Telefon internet bağlantısını açtı ya da kapattı.
    public Action<bool>? RemoteAccessRequested { get; set; }

    string RequestRemoteAccess(bool open)
    {
        _ = Task.Delay(RemoteChangeDelay).ContinueWith(_ => RemoteAccessRequested?.Invoke(open), TaskScheduler.Default);
        return open ? "Bilgisayar internete açıldı." : "Bilgisayar internete kapatıldı.";
    }

    public IReadOnlyList<ShortcutEntry> Shortcuts
    {
        get => _shortcuts;
        set => _shortcuts = value;
    }

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public string? LastCommand => _lastCommand;

    public ComputerNotifications? Notifications { get; set; }

    public AuraLights Lights { get; }

    // Yönetici olarak açılan yeni kopya yerini istedi: bu kopya kapanır.
    public Action? ExitRequested { get; set; }

    // Telefon evin dışındayken buraya bağlanır, bağlanınca öğrenir. Boş gönderilirse telefon da unutur.
    public string? RemoteHost { get; set; }

    public string ListJson() => JsonSerializer.Serialize(new
    {
        ok = true,
        enabled = Allowed,
        actions = _commands.Select(c => c.Action),
        // Hedef yolu telefona gönderilmez; telefon sadece kimliği bilir.
        shortcuts = _shortcuts.Select(s => new { id = s.Id, label = s.Label }),
        mac = NetworkInfo.FindLanMac(),
        name = Environment.MachineName,
        remote = RemoteHost ?? "",
        lights = Lights.Available,
    }, Json);

    public async Task<string> StatusJson()
    {
        if (!Allowed)
            return JsonSerializer.Serialize(new { ok = true, enabled = false, rows = Array.Empty<StatusRow>(), message = Disabled }, Json);

        var rows = await ReadStatusAsync();
        rows.Add(new StatusRow(ConnectionGroup, _remoteAccess ? "Açık" : "Kapalı", null));
        rows.Add(new StatusRow("Ekran kilidi", SessionWatch.Locked ? "Kilitli" : "Açık", null));
        rows.AddRange(SystemRows.Value);

        // Telefon kalan süreyi kendi saatiyle her saniye azaltır, buradan gelen değerle düzeltir.
        int? mediaStopIn = null;
        lock (MediaTimerGate)
        {
            if (_mediaStopsAt is { } stopsAt)
                mediaStopIn = (int)Math.Ceiling((stopsAt - DateTime.Now).TotalSeconds);
        }

        var media = await ReadNowPlayingAsync();
        return JsonSerializer.Serialize(new { ok = true, enabled = true, rows, media, mediaStopIn }, Json);
    }

    public string RunJson(string id)
    {
        if (!Allowed)
            return Failure(Disabled);

        var command = _commands.FirstOrDefault(c => c.Action.Id == id);
        if (command.Action == null)
            return Failure("Bilinmeyen işlem.");

        _lastCommand = $"{command.Action.Label} ({DateTime.Now:HH:mm})";
        Console.WriteLine($"Komut: {id}");

        // Deneme modunda hiçbir işlem gerçekten yapılmaz; test için.
        if (_dryRun)
            return Success($"[deneme] {command.Action.Label}");

        try
        {
            return Success(command.Run());
        }
        catch (Exception e)
        {
            return Failure($"{command.Action.Label} yapılamadı: {e.Message}");
        }
    }

    public string HandleLine(string line) => line switch
    {
        "list" => ListJson(),
        "clip-get" => ReadClipboardJson(),
        "cursor" => CursorJson(),
        "lights" => LightsJson(),
        "lights-release" => ReleaseLightsJson(),
        _ when line.StartsWith("lights-set ", StringComparison.Ordinal) => SetLightsJson(line[11..]),
        _ when line.StartsWith("share-text ", StringComparison.Ordinal) => ShareTextJson(line[11..]),
        "audio" => SpeakersJson(),
        _ when line.StartsWith("audio-", StringComparison.Ordinal) => SetSpeakerJson(line[6..]),
        _ when line.StartsWith("run ", StringComparison.Ordinal) => RunJson(line[4..]),
        _ when line.StartsWith("open ", StringComparison.Ordinal) => OpenShortcutJson(line[5..]),
        _ when line.StartsWith("clip-set ", StringComparison.Ordinal) => WriteClipboardJson(line[9..]),
        // Bildirim yanıtları telefona ait; diğer bilgisayar burada bildirim görmez.
        _ when line.StartsWith("notifications ", StringComparison.Ordinal) && Notifications != null && Peer.Value == null => Notifications.ReplyJson(line[14..]),
        _ => Failure("Bilinmeyen istek."),
    };

    // Fare ve klavye: hızlı aktığı için yanıt beklemez. Biçim: "!move dx dy", "!abs x y", "!down left",
    // "!up left", "!click left", "!scroll n", "!key enter", "!key alt+tab", "!text <base64>", "!quality auto".
    public void HandleInput(string line)
    {
        var parts = line.Split(' ');

        // Girdi değil, görüntü ayarı: ekranı izleme izni kontrol izninden ayrıdır.
        if (parts is ["!quality", var quality])
        {
            if (ScreenShare.SetQuality(quality))
                Console.WriteLine($"Girdi: {line}");
            return;
        }

        if (!InputAllowed)
            return;

        if (_dryRun)
        {
            var unknownKey = parts is ["!key", var name] && !InputSender.KnowsKey(name);
            Console.WriteLine(unknownKey ? $"Girdi: {line} (bilinmeyen tuş)" : $"Girdi: {line}");
            return;
        }

        switch (parts)
        {
            case ["!move", var dx, var dy] when int.TryParse(dx, out var x) && int.TryParse(dy, out var y):
                InputSender.MoveBy(Math.Clamp(x, -MaxMouseStep, MaxMouseStep), Math.Clamp(y, -MaxMouseStep, MaxMouseStep));
                break;
            case ["!abs", var ax, var ay]
                when double.TryParse(ax, CultureInfo.InvariantCulture, out var nx)
                     && double.TryParse(ay, CultureInfo.InvariantCulture, out var ny):
                InputSender.MoveTo(nx, ny);
                break;
            case ["!vabs", var vx, var vy]
                when double.TryParse(vx, CultureInfo.InvariantCulture, out var nvx)
                     && double.TryParse(vy, CultureInfo.InvariantCulture, out var nvy):
                InputSender.MoveToVirtual(nvx, nvy);
                break;
            case ["!down", var button]:
                InputSender.Button(button, down: true);
                break;
            case ["!up", var button]:
                InputSender.Button(button, down: false);
                break;
            case ["!click", var button]:
                if (InputSender.Button(button, down: true))
                    InputSender.Button(button, down: false);
                break;
            case ["!scroll", var notches] when int.TryParse(notches, out var n):
                InputSender.Scroll(Math.Clamp(n, -MaxScrollStep, MaxScrollStep));
                break;
            case ["!key", var key]:
                InputSender.Key(key);
                break;
            case ["!text", var encoded]:
                if (LineReader.DecodeText(encoded) is { } text)
                    InputSender.Type(text);
                break;
            case ["!pointer", var dx, var dy] when int.TryParse(dx, out var x) && int.TryParse(dy, out var y):
                LaserPointer.Move(Math.Clamp(x, -MaxMouseStep, MaxMouseStep), Math.Clamp(y, -MaxMouseStep, MaxMouseStep));
                break;
            case ["!pointer-off"]:
                LaserPointer.Hide();
                break;
            case ["!ink", ..]:
                InkOverlay.Handle(parts);
                break;
            case ["!pen", var state, var px, var py, var pp]
                when double.TryParse(px, CultureInfo.InvariantCulture, out var penX)
                     && double.TryParse(py, CultureInfo.InvariantCulture, out var penY)
                     && double.TryParse(pp, CultureInfo.InvariantCulture, out var pressure):
                PenInput.Send(state, penX, penY, pressure);
                break;

            // Diğer bilgisayarın klavyesi: tuş tuş basılıp bırakılır, Ctrl ve Shift basılı tutulabilir.
            // Biçim: "!vk d|u <sanal tuş> <tarama kodu> <genişletilmiş 0|1>".
            case ["!vk", var state, var vk, var scan, var extended]
                when state is "d" or "u" && ushort.TryParse(vk, out var key) && ushort.TryParse(scan, out var code):
                InputSender.KeyRaw(key, code, extended == "1", up: state == "u");
                break;
            case ["!wheel", var delta] when int.TryParse(delta, out var d):
                InputSender.Wheel(Math.Clamp(d, -MaxWheelDelta, MaxWheelDelta), horizontal: false);
                break;
            case ["!hwheel", var delta] when int.TryParse(delta, out var d):
                InputSender.Wheel(Math.Clamp(d, -MaxWheelDelta, MaxWheelDelta), horizontal: true);
                break;
            case ["!pointer-at", var px, var py]
                when double.TryParse(px, CultureInfo.InvariantCulture, out var pointX)
                     && double.TryParse(py, CultureInfo.InvariantCulture, out var pointY):
                LaserPointer.MoveTo(pointX, pointY);
                break;

            // Diğer bilgisayar kullanılırken bu bilgisayar uykuya ve ekran koruyucuya geçmesin; bir kez boşta kalma süresini sıfırlar.
            case ["!awake"]:
                SetThreadExecutionState(SystemRequired | DisplayRequired);
                break;

            // "Birlikte kilitle": diğer bilgisayar kilitlenince bu da kilitlenir.
            case ["!lock"]:
                LockWorkStation();
                break;
        }
    }

    const int MaxMouseStep = 4000;
    const int MaxScrollStep = 40;
    const int MaxWheelDelta = 120 * 40;
    const uint SystemRequired = 0x1;
    const uint DisplayRequired = 0x2;

    // Telefon imleci dokunmatik yüzey gibi sürerken buradan devam eder, imleç sıçramaz. Konum ana ekrana göre 0-1 arasıdır.
    // Diğer bilgisayar fareyi buraya geçirirken ekranın boyunu buradan öğrenir: girdi izni yeter.
    string CursorJson()
    {
        if (!Allowed && !InputAllowed)
            return Failure(Peer.Value != null ? PeerInputDisabledMessage : Disabled);
        if (Forms.Screen.PrimaryScreen is not { } screen)
            return Failure("Ekran bulunamadı.");

        var cursor = Forms.Cursor.Position;
        // Diğer bilgisayar gerçek piksel farkı gönderir; alan da gerçek piksel olsun, fare ekran ölçeğinden bağımsız
        // aynı hızda gitsin.
        var area = PhysicalScreens.Virtual();
        return JsonSerializer.Serialize(new
        {
            ok = true,
            x = (cursor.X - screen.Bounds.X) / (double)screen.Bounds.Width,
            y = (cursor.Y - screen.Bounds.Y) / (double)screen.Bounds.Height,
            // Çizim tableti çizim alanını ekranın oranında çizer.
            width = screen.Bounds.Width,
            height = screen.Bounds.Height,
            // Diğer bilgisayarın faresi bütün ekranları kapsayan alanda gezer ("!vabs").
            vwidth = area.Width,
            vheight = area.Height,
        }, Json);
    }

    string OpenShortcutJson(string id)
    {
        if (!Allowed)
            return Failure(Disabled);

        // Telefon sadece kullanıcının bilgisayarda eklediği kısayollardan birini seçebilir.
        var shortcut = _shortcuts.FirstOrDefault(s => s.Id == id);
        if (shortcut == null)
            return Failure("Kısayol bulunamadı.");

        _lastCommand = $"{shortcut.Label} ({DateTime.Now:HH:mm})";
        Console.WriteLine($"Kısayol: {shortcut.Label}");
        if (_dryRun)
            return Success($"[deneme] {shortcut.Label}");

        try
        {
            ShellLauncher.Open(shortcut.Target);
            return Success($"{shortcut.Label} açıldı.");
        }
        catch (Exception e)
        {
            return Failure($"{shortcut.Label} açılamadı: {e.Message}");
        }
    }

    string SpeakersJson()
    {
        if (!Allowed)
            return JsonSerializer.Serialize(new { ok = true, enabled = false, message = Disabled }, Json);

        var devices = _dryRun
            ? [new SpeakerDevice("deneme-1", "Hoparlör", 40, false, true), new SpeakerDevice("deneme-2", "Kulaklık", 70, true, false)]
            : SpeakerDevices.List();
        return JsonSerializer.Serialize(new
        {
            ok = true,
            enabled = true,
            devices = devices.Select(d => new { id = d.Id, name = d.Name, volume = d.Volume, muted = d.Muted, @default = d.Default }),
        }, Json);
    }

    // Biçim: "audio-set <aygıt> <yüzde>", "audio-mute <aygıt> <0|1>", "audio-default <aygıt>". Yanıtta güncel liste döner.
    string SetSpeakerJson(string request)
    {
        if (!Allowed)
            return Failure(Disabled);

        var parts = request.Split(' ');
        if (_dryRun)
            return SpeakersJson();

        string? error;
        try
        {
            error = parts switch
            {
                ["set", var id, var value] when int.TryParse(value, out var percent) => SpeakerDevices.SetVolume(id, percent),
                ["mute", var id, var value] when value is "0" or "1" => SpeakerDevices.SetMute(id, value == "1"),
                ["default", var id] => SpeakerDevices.MakeDefault(id),
                _ => "Geçersiz ses ayarı.",
            };
        }
        catch (Exception e) when (e is COMException or InvalidOperationException)
        {
            error = $"Ses ayarlanamadı: {e.Message}";
        }
        if (error != null)
            return Failure(error);

        _lastCommand = $"Ses aygıtları ({DateTime.Now:HH:mm})";
        return SpeakersJson();
    }

    // Telefonun "Paylaş" menüsünden gelen yazı. İçinde web adresi varsa tarayıcıda açılır, yoksa panoya konur.
    string ShareTextJson(string encoded)
    {
        if (!Allowed)
            return Failure(Disabled);

        var text = LineReader.DecodeText(encoded)?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxSharedText)
            return Failure("Paylaşılan yazı okunamadı.");

        var link = WebLink.Find(text);
        _lastCommand = $"Paylaşılan {(link != null ? "bağlantı" : "yazı")} ({DateTime.Now:HH:mm})";
        Console.WriteLine($"Paylaşılan: {(link != null ? "bağlantı" : "yazı")}");
        if (_dryRun)
            return Success(link != null ? $"[deneme] açılacak: {link.Host}" : "[deneme] panoya");

        try
        {
            if (link != null)
            {
                ShellLauncher.Open(link.AbsoluteUri);
                return Success("Bağlantı bilgisayarda açıldı.");
            }
            ClipboardBridge.SetText(text);
            return Success("Yazı bilgisayarın panosuna kopyalandı.");
        }
        catch (Exception e)
        {
            return Failure($"Açılamadı: {e.Message}");
        }
    }

    string LightsJson()
    {
        if (!Allowed)
            return JsonSerializer.Serialize(new { ok = true, enabled = false, message = Disabled }, Json);

        return JsonSerializer.Serialize(new { ok = true, enabled = true, state = Lights.State(), effects = AuraLights.Effects }, Json);
    }

    // Biçim: "lights-set <ayar> <değer>". Yanıtta güncel durum döner, ekran ona göre kendini çizer.
    string SetLightsJson(string request)
    {
        if (!Allowed)
            return Failure(Disabled);

        var parts = request.Split(' ');
        if (parts is not [var key, var value])
            return Failure("Geçersiz ışık ayarı.");

        if (Lights.Set(key, value) is { } error)
            return Failure(error);

        _lastCommand = $"Işıklar ({DateTime.Now:HH:mm})";
        return LightsJson();
    }

    string ReleaseLightsJson()
    {
        if (!Allowed)
            return Failure(Disabled);

        Lights.Release();
        _lastCommand = $"Işıklar ({DateTime.Now:HH:mm})";
        return LightsJson();
    }

    string ReadClipboardJson()
    {
        if (!Allowed)
            return Failure(Disabled);

        try
        {
            var text = _dryRun ? _dryRunClipboard : ClipboardBridge.GetText();
            return JsonSerializer.Serialize(new { ok = true, text }, Json);
        }
        catch (Exception e)
        {
            return Failure($"Pano okunamadı: {e.Message}");
        }
    }

    string WriteClipboardJson(string encoded)
    {
        if (!Allowed)
            return Failure(Disabled);

        var text = LineReader.DecodeText(encoded);
        if (text == null)
            return Failure("Geçersiz metin.");

        try
        {
            if (_dryRun)
                _dryRunClipboard = text;
            else
                ClipboardBridge.SetText(text);
            return Success("Bilgisayarın panosuna kopyalandı.");
        }
        catch (Exception e)
        {
            return Failure($"Panoya yazılamadı: {e.Message}");
        }
    }

    static string Success(string message) => JsonSerializer.Serialize(new { ok = true, message }, Json);

    static string Failure(string error) => JsonSerializer.Serialize(new { ok = false, error }, Json);

    static string Lock()
    {
        if (!LockWorkStation())
            throw new InvalidOperationException("Windows isteği reddetti.");
        return "Bilgisayar kilitlendi.";
    }

    // Uyku makine uyanana kadar geri dönmez, bu yüzden önce telefona yanıt gidebilsin diye sonraya bırakılır.
    static string Sleep()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000);
            Forms.Application.SetSuspendState(Forms.PowerState.Suspend, false, false);
        });
        return "Bilgisayar uyutuluyor.";
    }

    static string Restart()
    {
        RunShutdown($"/r /t {ShutdownDelaySeconds}", out var code);
        return code == 0 ? $"{ShutdownDelaySeconds} saniye sonra yeniden başlayacak." : ShutdownFailure(code);
    }

    static string Shutdown()
    {
        RunShutdown($"/s /t {ShutdownDelaySeconds}", out var code);
        return code == 0 ? $"{ShutdownDelaySeconds} saniye sonra kapanacak." : ShutdownFailure(code);
    }

    static string ScheduleShutdown(int minutes)
    {
        RunShutdown($"/s /t {minutes * 60}", out var code);
        return code == 0 ? $"{minutes} dakika sonra kapanacak." : ShutdownFailure(code);
    }

    static string PressNamedKey(string key, string message)
    {
        InputSender.Key(key);
        return message;
    }

    static string CancelShutdown()
    {
        const int NoShutdownInProgress = 1116;
        RunShutdown("/a", out var code);
        return code switch
        {
            0 => "Kapatma iptal edildi.",
            NoShutdownInProgress => "Bekleyen kapatma yok.",
            _ => ShutdownFailure(code),
        };
    }

    static string ShutdownFailure(int code)
    {
        const int AlreadyScheduled = 1190;
        return code == AlreadyScheduled
            ? "Zaten bekleyen bir kapatma var. Önce iptal edin."
            : throw new InvalidOperationException($"shutdown {code} koduyla döndü.");
    }

    static void RunShutdown(string arguments, out int exitCode)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("shutdown başlatılamadı.");
        process.WaitForExit();
        exitCode = process.ExitCode;
    }

    static string ChangeVolume(float change)
    {
        using var enumerator = new MMDeviceEnumerator();
        var volume = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).AudioEndpointVolume;
        volume.MasterVolumeLevelScalar = Math.Clamp(volume.MasterVolumeLevelScalar + change, 0f, 1f);
        if (change > 0)
            volume.Mute = false;
        return $"Ses %{Math.Round(volume.MasterVolumeLevelScalar * 100)}";
    }

    static string ToggleVolumeMute()
    {
        using var enumerator = new MMDeviceEnumerator();
        var volume = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).AudioEndpointVolume;
        volume.Mute = !volume.Mute;
        return volume.Mute ? "Hoparlör sessize alındı." : "Hoparlör sesi açıldı.";
    }

    static string PressMedia(byte key, string message)
    {
        PressKeys(key);
        return message;
    }

    // Windows'un "geçerli" saydığı oturum duraklatılmış olabilir: önce gerçekten çalan aranır.
    // Yanıt vermeyen bir oynatıcı durum bilgisini geciktirmesin diye süre sınırı var.
    static async Task<NowPlaying?> ReadNowPlayingAsync()
    {
        const GlobalSystemMediaTransportControlsSessionPlaybackStatus Playing =
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().WaitAsync(MediaReadLimit);
            var session = manager.GetSessions().FirstOrDefault(s => s.GetPlaybackInfo().PlaybackStatus == Playing)
                ?? manager.GetCurrentSession();
            if (session == null)
                return null;

            var media = await session.TryGetMediaPropertiesAsync().AsTask().WaitAsync(MediaReadLimit);
            return new NowPlaying(media.Title ?? "", media.Artist ?? "", session.GetPlaybackInfo().PlaybackStatus == Playing);
        }
        catch (Exception e) when (e is COMException or TimeoutException)
        {
            return null;
        }
    }

    // Sayaç bilgisayarda çalışır, telefonun bağlı kalması gerekmez. Yeni süre öncekinin yerine geçer.
    static string StartMediaTimer(int minutes)
    {
        var stopsAt = DateTime.Now.AddMinutes(minutes);
        lock (MediaTimerGate)
        {
            _mediaTimer?.Dispose();
            _mediaStopsAt = stopsAt;
            _mediaTimer = new Timer(_ => _ = StopMediaAsync(), null, TimeSpan.FromMinutes(minutes), Timeout.InfiniteTimeSpan);
        }
        return $"Medya durdurulacak: {stopsAt:HH:mm}";
    }

    static string CancelMediaTimer()
    {
        lock (MediaTimerGate)
        {
            if (_mediaTimer == null)
                return "Bekleyen medya zamanlayıcısı yok.";

            ClearMediaTimer();
        }
        return "Medya zamanlayıcısı iptal edildi.";
    }

    static void ClearMediaTimer()
    {
        _mediaTimer?.Dispose();
        _mediaTimer = null;
        _mediaStopsAt = null;
    }

    // Oynat/duraklat tuşu zaten durmuş medyayı yeniden başlatırdı; bu yüzden Windows'un medya oturumlarına "duraklat" denir.
    // Oturum bildirmeyen eski oynatıcılar için durdurma tuşuna basılır.
    static async Task StopMediaAsync()
    {
        const byte MediaStopKey = 0xB2;

        lock (MediaTimerGate)
            ClearMediaTimer();

        var paused = false;
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            foreach (var session in manager.GetSessions())
                paused |= await session.TryPauseAsync();
        }
        catch (COMException e)
        {
            ErrorLog.Write(e);
        }

        if (!paused)
            PressKeys(MediaStopKey);
        Console.WriteLine($"Medya durduruldu ({DateTime.Now:HH:mm})");
    }

    // SendMessage burada takılabilir: yayın, yanıt vermeyen bir pencereyi bekler. PostMessage beklemez.
    static string TurnScreenOff()
    {
        const nint PowerOff = 2;
        if (!PostMessage(Broadcast, SysCommand, MonitorPower, PowerOff))
            throw new InvalidOperationException("Windows isteği reddetti.");
        return "Ekran kapatıldı.";
    }

    // Açma isteği tek başına her bilgisayarda ekranı uyandırmıyor; en güvenilir yol gerçek bir girdi.
    // Fare bir piksel gidip geldiği için imleç yerinde kalır.
    static string TurnScreenOn()
    {
        const nint PowerOn = -1;
        const uint DisplayRequired = 2;
        PostMessage(Broadcast, SysCommand, MonitorPower, PowerOn);
        SetThreadExecutionState(DisplayRequired);
        InputSender.MoveBy(1, 0);
        InputSender.MoveBy(-1, 0);
        return "Ekran açıldı.";
    }

    static string ShowDesktop()
    {
        const byte WindowsKey = 0x5B;
        const byte KeyD = 0x44;
        PressKeys(WindowsKey, KeyD);
        return "Masaüstü gösterildi.";
    }

    static void PressKeys(params byte[] keys)
    {
        const uint KeyUp = 2;
        foreach (var key in keys)
            keybd_event(key, 0, 0, 0);
        foreach (var key in keys.Reverse())
            keybd_event(key, 0, KeyUp, 0);
    }

    static async Task<List<StatusRow>> ReadStatusAsync()
    {
        var rows = new List<StatusRow>();

        var cpu = await ReadCpuPercentAsync();
        rows.Add(new StatusRow("İşlemci", $"%{cpu}", cpu));

        // İşlemci sıcaklığı Windows'tan güvenli bir yolla okunamıyor (ACPI'nin verdiği sabit, gerçek değil); sadece ekran kartı.
        if (ReadGpuTemperature() is { } gpu)
            rows.Add(new StatusRow("Ekran kartı sıcaklığı", $"{gpu} °C", null));

        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref memory))
        {
            var used = memory.TotalPhysical - memory.AvailablePhysical;
            rows.Add(new StatusRow("Bellek", $"{FormatBytes(used)} / {FormatBytes(memory.TotalPhysical)}", (int)memory.MemoryLoad));
        }

        rows.AddRange(DriveRows.Get(ReadDriveRows));

        if (ReadBatteryRow() is { } battery)
            rows.Add(battery);

        if (ReadVolumeRow() is { } volume)
            rows.Add(volume);

        rows.AddRange(ReadNetworkRows());
        rows.AddRange(ProcessRows.Get(ReadProcessRows));
        rows.Add(new StatusRow("Açık kalma süresi", FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64)), null));
        return rows;
    }

    // Sürücü akla yatkın aralığın dışında bir değer verirse gösterilmez.
    static int? ReadGpuTemperature()
    {
        const int Lowest = 1;
        const int Highest = 125;
        try
        {
            return GpuTemperature.Read() is { } degrees and >= Lowest and <= Highest ? degrees : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    // Disk doluluğu ve çalışan programlar yavaş değişir ama okuması pahalı (bütün süreçler taranır): telefon ve diğer
    // bilgisayar birkaç saniyede bir sorduğu için sonuç bir süre saklanır.
    static readonly Cached<List<StatusRow>> DriveRows = new(TimeSpan.FromSeconds(30));
    static readonly Cached<List<StatusRow>> ProcessRows = new(TimeSpan.FromSeconds(10));

    static List<StatusRow> ReadDriveRows()
    {
        var rows = new List<StatusRow>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var used = drive.TotalSize - drive.AvailableFreeSpace;
            rows.Add(new StatusRow(
                $"Disk {drive.Name.TrimEnd('\\')}",
                $"{FormatBytes((ulong)drive.AvailableFreeSpace)} boş / {FormatBytes((ulong)drive.TotalSize)}",
                (int)(used * 100 / drive.TotalSize)));
        }
        return rows;
    }

    sealed class Cached<T>(TimeSpan lifetime) where T : class
    {
        readonly Lock _gate = new();
        T? _value;
        long _readAt;

        public T Get(Func<T> read)
        {
            lock (_gate)
            {
                if (_value == null || Environment.TickCount64 - _readAt > lifetime.TotalMilliseconds)
                {
                    _value = read();
                    _readAt = Environment.TickCount64;
                }
                return _value;
            }
        }
    }

    // Hız iki okuma arasındaki farktan hesaplanır. Aynı anda iki ekran sorarsa çok kısa aralık yanıltmasın diye son sonuç kullanılır.
    static List<StatusRow> ReadNetworkRows()
    {
        const long MinimumSpanMs = 500;
        try
        {
            var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.GetIPProperties().GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)));
            if (adapter == null)
                return [new StatusRow("Ağ", "Bağlı değil", null)];

            var statistics = adapter.GetIPStatistics();
            var now = Environment.TickCount64;
            lock (NetworkGate)
            {
                var span = now - _networkReadAt;
                if (_networkReadAt == 0 || span >= MinimumSpanMs)
                {
                    if (_networkReadAt != 0)
                    {
                        _downloadSpeed = Math.Max(0, statistics.BytesReceived - _networkReceived) * 1000 / span;
                        _uploadSpeed = Math.Max(0, statistics.BytesSent - _networkSent) * 1000 / span;
                    }
                    _networkReceived = statistics.BytesReceived;
                    _networkSent = statistics.BytesSent;
                    _networkReadAt = now;
                }

                var address = adapter.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
                return
                [
                    new StatusRow("İndirme", FormatSpeed(_downloadSpeed), null),
                    new StatusRow("Yükleme", FormatSpeed(_uploadSpeed), null),
                    new StatusRow("Ağ", $"{adapter.Name}, {address}", null),
                ];
            }
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    static string FormatSpeed(long bytesPerSecond) => bytesPerSecond >= 1048576
        ? $"{FormatNumber(bytesPerSecond / 1048576.0)} MB/sn"
        : $"{bytesPerSecond / 1024} KB/sn";

    static List<StatusRow> ReadProcessRows()
    {
        var processes = Process.GetProcesses();
        try
        {
            var top = processes.GroupBy(p => p.ProcessName)
                .Select(g => (Name: g.Key, Bytes: g.Sum(p => p.WorkingSet64)))
                .MaxBy(p => p.Bytes);
            return
            [
                new StatusRow("Çalışan işlem", processes.Length.ToString(CultureInfo.InvariantCulture), null),
                new StatusRow("En çok bellek", $"{top.Name} ({FormatBytes((ulong)top.Bytes)})", null),
            ];
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            // İşlem o anda kapanmış olabilir; satırlar bir sonraki okumada gelir.
            return [];
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    // Değişmeyen bilgiler bir kez okunur.
    static StatusRow[] ReadSystemRows()
    {
        const string WindowsKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        const string ProcessorKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
        const string DisplayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        const int Windows11Build = 22000;
        const int DisplayAdapterSlots = 8;

        var rows = new List<StatusRow>
        {
            new("Bilgisayar", Environment.MachineName, null),
            new("Kullanıcı", Environment.UserName, null),
        };

        var windows = Environment.OSVersion.Version.Build >= Windows11Build ? 11 : 10;
        rows.Add(new StatusRow("Windows", $"{windows} {ReadRegistry(WindowsKey, "EditionID")} {ReadRegistry(WindowsKey, "DisplayVersion")}".Trim(), null));

        if (ReadRegistry(ProcessorKey, "ProcessorNameString") is { } processor)
            rows.Add(new StatusRow("İşlemci modeli", $"{processor.Trim()} ({Environment.ProcessorCount} iş parçacığı)", null));

        for (var slot = 0; slot < DisplayAdapterSlots; slot++)
        {
            if (ReadRegistry($@"{DisplayClassKey}\{slot:D4}", "DriverDesc") is { } adapter)
                rows.Add(new StatusRow("Ekran kartı", adapter, null));
        }

        if (Forms.Screen.PrimaryScreen is { } screen)
            rows.Add(new StatusRow("Ekran", $"{screen.Bounds.Width}x{screen.Bounds.Height}, {Forms.Screen.AllScreens.Length} ekran", null));

        return [.. rows];
    }

    static string? ReadRegistry(string path, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch (Exception e) when (e is SecurityException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static readonly Lock CpuGate = new();
    static (long Idle, long Total, long At)? _cpuLast;
    static int _cpuPercent;

    // Önceki sorudan bu yana geçen sürenin ortalaması: telefon birkaç saniyede bir sorduğu için her soruda ayrıca
    // ölçüm beklenmez. İlk soruda ya da uzun aradan sonra kısa bir ölçüm yapılır; çok sık sorulursa son sonuç döner.
    static async Task<int> ReadCpuPercentAsync()
    {
        const long MinimumSpanMs = 500;
        const long MaximumSpanMs = 30_000;

        (long Idle, long Total, long At)? last;
        lock (CpuGate)
        {
            last = _cpuLast;
            if (last is { } recent && Environment.TickCount64 - recent.At < MinimumSpanMs)
                return _cpuPercent;
        }

        if (last is not { } previous || Environment.TickCount64 - previous.At > MaximumSpanMs)
        {
            previous = CpuTimes();
            await Task.Delay(150);
        }

        var current = CpuTimes();
        // Çekirdek süresi boşta geçen süreyi de içerir.
        var idle = current.Idle - previous.Idle;
        var total = current.Total - previous.Total;
        var percent = total <= 0 ? 0 : (int)Math.Clamp(100 - idle * 100 / total, 0, 100);
        lock (CpuGate)
        {
            _cpuLast = current;
            _cpuPercent = percent;
        }
        return percent;
    }

    static (long Idle, long Total, long At) CpuTimes()
    {
        GetSystemTimes(out var idle, out var kernel, out var user);
        return (idle, kernel + user, Environment.TickCount64);
    }

    static StatusRow? ReadBatteryRow()
    {
        const byte NoBattery = 128;
        const byte Unknown = 255;
        if (!GetSystemPowerStatus(out var power) || (power.BatteryFlag & NoBattery) != 0 || power.BatteryLifePercent == Unknown)
            return null;

        var charging = power.AcLineStatus == 1 ? ", prizde" : "";
        return new StatusRow("Pil", $"%{power.BatteryLifePercent}{charging}", power.BatteryLifePercent);
    }

    static StatusRow? ReadVolumeRow()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var volume = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).AudioEndpointVolume;
            var percent = (int)Math.Round(volume.MasterVolumeLevelScalar * 100);
            return new StatusRow("Ses seviyesi", volume.Mute ? $"%{percent}, sessiz" : $"%{percent}", percent);
        }
        catch (COMException)
        {
            // Varsayılan ses aygıtı yoksa bu satır gösterilmez.
            return null;
        }
    }

    // Bilgisayarın dil ayarı ne olursa olsun telefonda hep ondalık virgül görünsün.
    static string FormatNumber(double value) =>
        value.ToString("0.#", CultureInfo.InvariantCulture).Replace('.', ',');

    static string FormatBytes(ulong bytes)
    {
        var gigabytes = bytes / 1073741824.0;
        return gigabytes >= 1024 ? $"{FormatNumber(gigabytes / 1024)} TB" : $"{FormatNumber(gigabytes)} GB";
    }

    static string FormatUptime(TimeSpan uptime)
    {
        if (uptime.TotalDays >= 1)
            return $"{(int)uptime.TotalDays} gün {uptime.Hours} saat";
        return uptime.TotalHours >= 1 ? $"{(int)uptime.TotalHours} saat {uptime.Minutes} dk" : $"{uptime.Minutes} dk";
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool LockWorkStation();

    [DllImport("user32.dll")]
    static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemPowerStatus(out PowerStatus status);
}

// Uygulamanın Bluetooth, Wi-Fi ve USB'de kullandığı satır protokolü.
// İstek: "list", "status" ya da "run <kimlik>". Yanıt: tek satır JSON.
static class ControlProtocol
{
    public static async Task RunAsync(Stream input, Stream output, PcControl control, CancellationToken cancel, PeerAccess? peer = null)
    {
        if (peer != null)
            PcControl.UsePeerAccess(peer);

        // Sürükleme sürerken bağlantı koparsa bilgisayarda fare düğmesi basılı kalmasın.
        var held = new HashSet<string>();
        // Diğer bilgisayarın klavyesinde basılı tuşlar: bağlantı koparsa burada Ctrl ya da Shift basılı kalmasın.
        var keys = new HashSet<string>();
        // Telefon çizim ekranından çıkarken temizleme isteği yolda kalabilir: bağlantı kapanınca çizim de silinir.
        var drew = false;
        try
        {
            var lines = new LineBuffer(input);
            while (await lines.ReadLineAsync(LineReader.LargeLimit, cancel) is { } line)
            {
                if (line.StartsWith('!'))
                {
                    if (line.StartsWith("!down ", StringComparison.Ordinal))
                        held.Add(line[6..]);
                    else if (line.StartsWith("!up ", StringComparison.Ordinal))
                        held.Remove(line[4..]);
                    else if (line.StartsWith("!vk d ", StringComparison.Ordinal))
                        keys.Add(line[6..]);
                    else if (line.StartsWith("!vk u ", StringComparison.Ordinal))
                        keys.Remove(line[6..]);
                    else if (line.StartsWith("!ink ", StringComparison.Ordinal))
                        drew = true;

                    control.HandleInput(line);
                    continue;
                }

                var reply = line == "status" ? await control.StatusJson() : control.HandleLine(line);
                await output.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), cancel);
                await output.FlushAsync(cancel);
            }
        }
        finally
        {
            foreach (var button in held)
                control.HandleInput($"!up {button}");
            foreach (var key in keys)
                control.HandleInput($"!vk u {key}");
            if (drew)
                control.HandleInput("!ink clear");
        }
    }
}

using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using NAudio.CoreAudioApi;
using Forms = System.Windows.Forms;

record LightEffect(string Id, string Label, string Group, bool Color, bool Speed);

// Telefondan yapılan seçimler. Program kapanıp açılınca aynen geri gelir.
sealed class LightSettings
{
    // Kullanıcı telefondan bir seçim yapana kadar ışıklara dokunulmaz, Armoury Crate yönetmeye devam eder.
    public bool Managed { get; set; }
    public bool On { get; set; } = true;
    public string Effect { get; set; } = "wave";
    public string Color { get; set; } = "FF5A00";
    public int Brightness { get; set; } = 100;
    public int Speed { get; set; } = 50;
    public int Leds { get; set; } = 60;

    public LightSettings Copy() => (LightSettings)MemberwiseClone();
}

// Anakartın adreslenebilir LED başlığını yönetir. Armoury Crate'in yanında yönetici izni olmadan çalışır.
// Telefon sadece bu listedeki efektleri seçebilir; değerler burada sınırlanır.
// Denetleyicinin kendi efektlerinde parlaklık ayarlanamaz. Parlaklık her efektte çalışsın diye hepsi burada çizilir,
// bu yüzden hareketli efektler Köprü kapanınca son karede durur.
sealed class AuraLights
{
    const string BasicGroup = "Temel";
    const string MovingGroup = "Hareketli";
    const string ReactiveGroup = "Tepki veren";
    const string SettingsFile = "isiklar.json";

    const int MinBrightness = 1;
    const int MaxBrightness = 100;
    const int MaxSpeed = 100;
    const int MaxLeds = AuraDevice.StripCapacity;
    const double MinGain = 0.006;
    const int ChaseLength = 12;
    const double SparkleChance = 0.02;
    const double SparkleFade = 0.9;
    const long MarkerMilliseconds = 4000;
    const int MarkerFrameMilliseconds = 100;
    const double MarkerDim = 40;

    static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);
    static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    // Armoury Crate'in servisi bilgisayar açılınca, uykudan dönünce, ekran kapanıp açılınca ve kilitte kendi efektini yeniden yazar.
    // Ne zaman yazacağı belli değil, olaydan sonraki saniyelere yayılıyor: seçim onun ardından birkaç kez tekrarlanır.
    // Tek yazmak yetmedi: servis dosyalarını izleyip bir kez yazınca (2,5 sn sonra) ışık onun efektinde kaldı.
    static readonly TimeSpan[] ReapplyDelays =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6),
        TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(45),
    ];

    static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    public static readonly LightEffect[] Effects =
    [
        new("static", "Sabit renk", BasicGroup, true, false),
        new("breathe", "Nefes", BasicGroup, true, true),
        new("flash", "Yanıp sönme", BasicGroup, true, true),
        new("cycle", "Renk döngüsü", BasicGroup, false, true),
        new("cycle-breathe", "Renkli nefes", BasicGroup, false, true),
        new("wave", "Gökkuşağı dalgası", MovingGroup, false, true),
        new("comet", "Kayan ışık", MovingGroup, true, true),
        new("cycle-comet", "Renkli kayan ışık", MovingGroup, false, true),
        new("chase", "Yürüyen şeritler", MovingGroup, true, true),
        new("sparkle", "Parıltı", MovingGroup, true, true),
        new("fire", "Ateş", MovingGroup, false, false),
        new("sound-pulse", "Sese göre nabız", ReactiveGroup, false, false),
        new("sound-meter", "Ses seviyesi çubuğu", ReactiveGroup, false, false),
        new("cpu", "İşlemci yükü", ReactiveGroup, false, false),
        new("screen", "Ekran rengi", ReactiveGroup, false, false),
    ];

    readonly Lock _gate = new();
    readonly AutoResetEvent _changed = new(false);
    readonly byte[] _strip = new byte[MaxLeds * 3];
    readonly byte[] _fixed = new byte[AuraDevice.FixedLeds * 3];
    readonly double[] _sparkle = new double[MaxLeds];
    readonly bool _dryRun;
    readonly Timer _saveTimer;
    readonly LightSettings _settings;
    long _version;
    long _markerUntil;

    volatile bool _found;
    volatile bool _reassert;
    PowerSettingCallback? _displayCallback;
    int _displayState = -1;
    AuraDevice? _device;
    bool _direct;
    int _clearedFor = -1;

    readonly MeterSource _meter = new();
    readonly CpuSource _cpu = new();
    readonly ScreenSource _screen = new();

    public AuraLights(bool dryRun)
    {
        _dryRun = dryRun;
        _settings = Load();
        _saveTimer = new Timer(_ => Save());

        // Deneme modunda ışıklara hiç dokunulmaz, sadece seçimler tutulur.
        if (_dryRun)
            return;

        // Işık yönetilmiyorken denetleyicinin varlığı yine de telefona bildirilir. Telefon program açılır açılmaz
        // bağlanabildiği için iş parçacığı beklenmeden bakılır.
        _found = AuraDevice.Exists();
        new Thread(Run) { IsBackground = true, Name = "isiklar" }.Start();
        Reapply();
    }

    // Denetleyici yoksa telefon Işıklar menüsünü hiç göstermez.
    public bool Available => _dryRun || _found;

    public object State()
    {
        lock (_gate)
        {
            return new
            {
                available = Available,
                managed = _settings.Managed,
                on = _settings.On,
                effect = _settings.Effect,
                color = _settings.Color,
                brightness = _settings.Brightness,
                speed = _settings.Speed,
                leds = _settings.Leds,
            };
        }
    }

    // Geçersiz değerde hata metni, aksi halde null döner.
    public string? Set(string key, string value)
    {
        lock (_gate)
        {
            switch (key)
            {
                case "power" when value is "on" or "off":
                    _settings.On = value == "on";
                    break;
                case "effect" when Effects.Any(e => e.Id == value):
                    _settings.Effect = value;
                    _settings.On = true;
                    break;
                case "color" when IsColor(value):
                    _settings.Color = value.ToUpperInvariant();
                    _settings.On = true;
                    // Renk seçmek, renk kullanmayan bir efektte hiçbir şey değiştirmemiş olmasın.
                    if (!Find(_settings.Effect).Color)
                        _settings.Effect = "static";
                    break;
                case "brightness" when int.TryParse(value, out var brightness):
                    _settings.Brightness = Math.Clamp(brightness, MinBrightness, MaxBrightness);
                    _settings.On = true;
                    break;
                case "speed" when int.TryParse(value, out var speed):
                    _settings.Speed = Math.Clamp(speed, 0, MaxSpeed);
                    break;
                case "leds" when int.TryParse(value, out var leds):
                    _settings.Leds = Math.Clamp(leds, 1, MaxLeds);
                    Volatile.Write(ref _markerUntil, Environment.TickCount64 + MarkerMilliseconds);
                    break;
                default:
                    return "Geçersiz ışık ayarı.";
            }

            _settings.Managed = true;
            _version++;
        }

        Console.WriteLine($"Işık: {key} {value}");
        _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        _changed.Set();
        return null;
    }

    // Işıklar Armoury Crate'e bırakılır: Köprü yazmayı keser, bilgisayar açılınca da bir şey uygulamaz.
    public void Release()
    {
        lock (_gate)
        {
            _settings.Managed = false;
            _version++;
        }

        Console.WriteLine("Işık: Armoury Crate'e bırakıldı");
        _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        _changed.Set();
    }

    static bool IsColor(string value) =>
        value.Length == 6 && int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);

    static LightEffect Find(string id) => Effects.FirstOrDefault(e => e.Id == id) ?? Effects[0];

    static LightSettings Load()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<LightSettings>(File.ReadAllText(Path.Combine(AppSettings.DataDirectory, SettingsFile)));
            if (saved == null || !IsColor(saved.Color))
                return new LightSettings();

            saved.Brightness = Math.Clamp(saved.Brightness, MinBrightness, MaxBrightness);
            saved.Speed = Math.Clamp(saved.Speed, 0, MaxSpeed);
            saved.Leds = Math.Clamp(saved.Leds, 1, MaxLeds);
            saved.Effect = Find(saved.Effect).Id;
            return saved;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new LightSettings();
        }
    }

    void Save()
    {
        string json;
        lock (_gate)
            json = JsonSerializer.Serialize(_settings);

        try
        {
            Directory.CreateDirectory(AppSettings.DataDirectory);
            File.WriteAllText(Path.Combine(AppSettings.DataDirectory, SettingsFile), json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorLog.Write(e);
        }
    }

    void Reapply()
    {
        foreach (var delay in ReapplyDelays)
        {
            _ = Task.Delay(delay).ContinueWith(_ =>
            {
                _reassert = true;
                _changed.Set();
            }, TaskScheduler.Default);
        }
    }

    // Pencere gerektirmez. Windows kayıt anında mevcut durumu da bir kez bildirir.
    void WatchDisplay()
    {
        const uint DeviceNotifyCallback = 2;

        _displayCallback = OnPowerSetting;
        var recipient = Marshal.AllocHGlobal(Marshal.SizeOf<PowerNotifyRecipient>());
        Marshal.StructureToPtr(new PowerNotifyRecipient { Callback = Marshal.GetFunctionPointerForDelegate(_displayCallback) }, recipient, false);
        var setting = ConsoleDisplayState;
        var error = PowerSettingRegisterNotification(ref setting, DeviceNotifyCallback, recipient, out _);
        if (error != 0)
            ErrorLog.Write(new Win32Exception((int)error));
    }

    uint OnPowerSetting(nint context, uint type, nint setting)
    {
        const uint PowerSettingChange = 0x8013;
        const int DataOffset = 20;
        const int Dimmed = 2;

        if (type != PowerSettingChange)
            return 0;

        var state = Marshal.ReadInt32(setting, DataOffset);
        if (state != Dimmed && state != _displayState)
        {
            _displayState = state;
            Console.WriteLine($"Ekran durumu: {state}");
            Reapply();
        }
        return 0;
    }

    void Run()
    {
        // Bu iş parçacığından abone olunca Windows olayları ayrı bir pencerede dinlenir, arayüze bağlı kalmaz.
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Resume)
                Reapply();
        };
        SystemEvents.SessionSwitch += (_, _) => Reapply();
        WatchDisplay();

        var applied = -1L;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var last = 0.0;
        var phase = 0.0;

        while (true)
        {
            LightSettings settings;
            long version;
            lock (_gate)
            {
                settings = _settings.Copy();
                version = _version;
            }

            if (!settings.Managed)
            {
                CloseDevice();
                _found = AuraDevice.Exists();
                applied = version;
                _changed.WaitOne();
                continue;
            }

            try
            {
                if (_device == null)
                {
                    _device = AuraDevice.Open();
                    _found = _device != null;
                    if (_device == null)
                    {
                        _changed.WaitOne(RetryDelay);
                        continue;
                    }
                    _direct = false;
                    _clearedFor = -1;
                    applied = -1;
                }

                // Armoury Crate araya girmiş olabilir: seçim baştan yazılır.
                if (_reassert)
                {
                    _reassert = false;
                    _direct = false;
                    applied = -1;
                }

                // LED sayısı denetleyiciden okunamıyor: kullanıcı son LED'i görerek doğru sayıyı bulur.
                if (Environment.TickCount64 < Volatile.Read(ref _markerUntil))
                {
                    EnterDirect(settings);
                    RenderMarker(settings);
                    SendFrame(settings);
                    applied = -1;
                    _changed.WaitOne(MarkerFrameMilliseconds);
                    continue;
                }

                var effect = Find(settings.Effect);
                if (!settings.On || effect.Id == "static")
                {
                    if (version != applied)
                    {
                        ApplyStill(settings);
                        applied = version;
                    }
                    _changed.WaitOne();
                    continue;
                }

                var now = clock.Elapsed.TotalSeconds;
                phase += (now - last) * SpeedFactor(settings);
                last = now;

                var started = clock.ElapsedMilliseconds;
                EnterDirect(settings);
                Render(settings, effect.Id, phase);
                SendFrame(settings);
                applied = version;

                var wait = FrameMilliseconds(effect.Id) - (clock.ElapsedMilliseconds - started);
                if (wait > 0)
                    _changed.WaitOne((int)wait);
            }
            catch (Exception e) when (e is Win32Exception or IOException)
            {
                // Denetleyici uykuda ya da yeniden başlıyor olabilir: kapatıp birazdan yeniden denenir.
                CloseDevice();
                _found = AuraDevice.Exists();
                _changed.WaitOne(RetryDelay);
            }
            catch (Exception e)
            {
                // Bu iş parçacığındaki yakalanmamış hata bütün programı kapatırdı: ışıklar dursun, program çalışmaya devam etsin.
                ErrorLog.Write(e);
                CloseDevice();
                _changed.WaitOne(RetryDelay);
            }
        }
    }

    void CloseDevice()
    {
        _device?.Dispose();
        _device = null;
        _direct = false;
        _clearedFor = -1;
    }

    void ApplyStill(LightSettings settings)
    {
        if (!settings.On)
        {
            _device!.SetMode(AuraDevice.ModeOff);
            _direct = false;
            return;
        }

        EnterDirect(settings);
        var (r, g, b) = Base(settings);
        Fill(settings, r, g, b);
        SendFrame(settings);
    }

    void EnterDirect(LightSettings settings)
    {
        if (!_direct)
        {
            _device!.SetMode(AuraDevice.ModeDirect);
            _direct = true;
            _clearedFor = -1;
        }
    }

    void SendFrame(LightSettings settings)
    {
        _device!.SendDirect(AuraDevice.FixedChannel, _fixed);
        var used = settings.Leds * 3;

        // Sayı azaltılınca ya da başka bir efektten gelince dışarıda kalan LED'ler takılı kalmasın.
        // Söndürme aynı karede yapılır: ayrı siyah kare ayar yeniden yazılırken ışığı kırpıştırırdı.
        if (_clearedFor != settings.Leds)
        {
            Array.Clear(_strip, used, _strip.Length - used);
            _clearedFor = settings.Leds;
            used = _strip.Length;
        }
        _device.SendDirect(AuraDevice.StripChannel, _strip.AsSpan(0, used));
    }

    static int FrameMilliseconds(string effect) => effect switch
    {
        "cpu" => 200,
        "screen" => 125,
        "fire" => 50,
        _ => 33,
    };

    static (double R, double G, double B) Base(LightSettings settings)
    {
        var color = int.Parse(settings.Color, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ((color >> 16) & 255, (color >> 8) & 255, color & 255);
    }

    // Göz parlaklığı doğrusal algılamaz: kaydırıcının ortası gözle de ortada görünsün. En düşük ayar da yanık kalır.
    static double Gain(LightSettings settings) => Math.Max(MinGain, Math.Pow(settings.Brightness / 100.0, 2));

    static double SpeedFactor(LightSettings settings) => Math.Pow(4, (settings.Speed - 50) / 50.0);

    void Put(byte[] target, int index, double r, double g, double b, double gain)
    {
        target[index * 3] = (byte)Math.Clamp(r * gain, 0, 255);
        target[index * 3 + 1] = (byte)Math.Clamp(g * gain, 0, 255);
        target[index * 3 + 2] = (byte)Math.Clamp(b * gain, 0, 255);
    }

    void Fill(LightSettings settings, double r, double g, double b)
    {
        var gain = Gain(settings);
        for (var i = 0; i < settings.Leds; i++)
            Put(_strip, i, r, g, b, gain);
        for (var i = 0; i < AuraDevice.FixedLeds; i++)
            Put(_fixed, i, r, g, b, gain);
    }

    void Render(LightSettings settings, string effect, double phase)
    {
        var gain = Gain(settings);
        var count = settings.Leds;
        var (r, g, b) = Base(settings);

        switch (effect)
        {
            case "breathe":
                var breath = 0.5 - 0.5 * Math.Cos(phase * Math.PI / 2);
                Fill(settings, r * breath, g * breath, b * breath);
                break;

            case "flash":
                var lit = phase * 2 % 1 < 0.5 ? 1 : 0;
                Fill(settings, r * lit, g * lit, b * lit);
                break;

            case "cycle":
                var cycle = Hue(phase * 40);
                Fill(settings, cycle.R, cycle.G, cycle.B);
                break;

            case "cycle-breathe":
                var soft = Hue(phase * 40);
                var softLevel = 0.5 - 0.5 * Math.Cos(phase * Math.PI / 2);
                Fill(settings, soft.R * softLevel, soft.G * softLevel, soft.B * softLevel);
                break;

            case "wave":
                for (var i = 0; i < count; i++)
                {
                    var color = Hue(360.0 * i / count - phase * 120);
                    Put(_strip, i, color.R, color.G, color.B, gain);
                }
                SetFixed(Hue(-phase * 120), gain);
                break;

            case "comet":
            case "cycle-comet":
                var comet = effect == "comet" ? (R: r, G: g, B: b) : Hue(phase * 40);
                var head = phase * 20 % count;
                var tail = Math.Max(4, count / 4.0);
                for (var i = 0; i < count; i++)
                {
                    var distance = ((head - i) % count + count) % count;
                    var level = distance < tail ? 1 - distance / tail : 0;
                    Put(_strip, i, comet.R * level, comet.G * level, comet.B * level, gain);
                }
                SetFixed(comet, gain);
                break;

            case "chase":
                for (var i = 0; i < count; i++)
                {
                    var stripe = ((i - phase * 10) % ChaseLength + ChaseLength) % ChaseLength < ChaseLength / 3.0 ? 1 : 0;
                    Put(_strip, i, r * stripe, g * stripe, b * stripe, gain);
                }
                SetFixed((r, g, b), gain);
                break;

            case "sparkle":
                var chance = SparkleChance * SpeedFactor(settings);
                for (var i = 0; i < count; i++)
                {
                    _sparkle[i] = Random.Shared.NextDouble() < chance ? 1 : _sparkle[i] * SparkleFade;
                    Put(_strip, i, r * _sparkle[i], g * _sparkle[i], b * _sparkle[i], gain);
                }
                SetFixed((r, g, b), gain);
                break;

            case "fire":
                for (var i = 0; i < count; i++)
                {
                    var flame = 0.35 + 0.65 * Random.Shared.NextDouble();
                    Put(_strip, i, 255 * flame, 70 * flame * flame, 0, gain);
                }
                SetFixed((255, 50, 0), gain);
                break;

            case "sound-pulse":
                var pulse = Hue(phase * 40);
                var loudness = Math.Sqrt(_meter.Read());
                Fill(settings, pulse.R * loudness, pulse.G * loudness, pulse.B * loudness);
                break;

            case "sound-meter":
                var reach = Math.Sqrt(_meter.Read()) * count;
                for (var i = 0; i < count; i++)
                {
                    var color = i < reach ? Hue(120 - 120.0 * i / count) : (R: 0.0, G: 0.0, B: 0.0);
                    Put(_strip, i, color.R, color.G, color.B, gain);
                }
                SetFixed(Hue(120 - 120 * reach / count), gain);
                break;

            case "cpu":
                var load = Hue(120 * (1 - _cpu.Read()));
                Fill(settings, load.R, load.G, load.B);
                break;

            case "screen":
                var screen = _screen.Read();
                Fill(settings, screen.R, screen.G, screen.B);
                break;
        }
    }

    // Parlaklık düşükken de görünsün diye ayardan bağımsızdır.
    void RenderMarker(LightSettings settings)
    {
        for (var i = 0; i < settings.Leds; i++)
            Put(_strip, i, 0, MarkerDim, 0, 1);
        Put(_strip, settings.Leds - 1, 255, 0, 0, 1);
        Array.Clear(_fixed);
    }

    void SetFixed((double R, double G, double B) color, double gain)
    {
        for (var i = 0; i < AuraDevice.FixedLeds; i++)
            Put(_fixed, i, color.R, color.G, color.B, gain);
    }

    static (double R, double G, double B) Hue(double hue)
    {
        hue = (hue % 360 + 360) % 360;
        var x = 1 - Math.Abs(hue / 60 % 2 - 1);
        (double R, double G, double B) color = hue switch
        {
            < 60 => (1.0, x, 0.0),
            < 120 => (x, 1.0, 0.0),
            < 180 => (0.0, 1.0, x),
            < 240 => (0.0, x, 1.0),
            < 300 => (x, 0.0, 1.0),
            _ => (1.0, 0.0, x),
        };
        return (color.R * 255, color.G * 255, color.B * 255);
    }

    delegate uint PowerSettingCallback(nint context, uint type, nint setting);

    [StructLayout(LayoutKind.Sequential)]
    struct PowerNotifyRecipient
    {
        public nint Callback;
        public nint Context;
    }

    [DllImport("powrprof.dll")]
    static extern uint PowerSettingRegisterNotification(ref Guid setting, uint flags, nint recipient, out nint handle);

    // Hoparlörde çalan sesin seviyesi: 0-1. Varsayılan çıkış değişirse birkaç saniyede bir yenilenerek yakalanır.
    sealed class MeterSource
    {
        const long RefreshMilliseconds = 2000;

        // Ses nesneleri kullanıldıkları iş parçacığında oluşturulmalı, bu yüzden ilk okumada açılır.
        MMDeviceEnumerator? _enumerator;
        MMDevice? _device;
        long _readAt;

        public double Read()
        {
            try
            {
                var now = Environment.TickCount64;
                if (_device == null || now - _readAt > RefreshMilliseconds)
                {
                    _device?.Dispose();
                    _enumerator ??= new MMDeviceEnumerator();
                    _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    _readAt = now;
                }
                return _device.AudioMeterInformation.MasterPeakValue;
            }
            catch (COMException)
            {
                // Ses aygıtı yok ya da yeniden başlıyor: o an ses yok sayılır.
                _device = null;
                return 0;
            }
        }
    }

    // İşlemci yükü: 0-1. Yumuşatılır, anlık sıçramalar ışıkta titremesin.
    sealed class CpuSource
    {
        const double Smoothing = 0.3;

        long _idle;
        long _total;
        double _load;

        public double Read()
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
                return _load;

            // Çekirdek süresi boşta geçen süreyi de içerir.
            var total = kernel + user;
            if (total > _total && _total > 0)
                _load += (1 - (double)(idle - _idle) / (total - _total) - _load) * Smoothing;
            _idle = idle;
            _total = total;
            return _load;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    }

    // Ana ekranın ortalama rengi, en güçlü kanalı tam parlak olacak şekilde. Kilit ekranında ekran okunamaz, son renkte kalır.
    sealed class ScreenSource
    {
        const int SampleStep = 40;
        const double Smoothing = 0.35;
        const double DarkLimit = 20;

        Bitmap? _bitmap;
        Graphics? _graphics;
        double _r, _g, _b;

        public (double R, double G, double B) Read()
        {
            try
            {
                if (Forms.Screen.PrimaryScreen is not { } screen)
                    return (_r, _g, _b);

                var bounds = screen.Bounds;
                if (_bitmap == null || _bitmap.Width != bounds.Width || _bitmap.Height != bounds.Height)
                {
                    _graphics?.Dispose();
                    _bitmap?.Dispose();
                    _bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
                    _graphics = Graphics.FromImage(_bitmap);
                }

                _graphics!.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                var (r, g, b) = Average(_bitmap);
                var strongest = Math.Max(r, Math.Max(g, b));
                var scale = strongest > DarkLimit ? 255 / strongest : 1;
                _r += (r * scale - _r) * Smoothing;
                _g += (g * scale - _g) * Smoothing;
                _b += (b * scale - _b) * Smoothing;
            }
            catch (Exception e) when (e is ExternalException or ArgumentException)
            {
                // Ekran şu an okunamıyor.
            }
            return (_r, _g, _b);
        }

        static (double R, double G, double B) Average(Bitmap bitmap)
        {
            var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                long r = 0, g = 0, b = 0, count = 0;
                for (var y = SampleStep / 2; y < data.Height; y += SampleStep)
                {
                    var line = data.Scan0 + y * data.Stride;
                    for (var x = SampleStep / 2; x < data.Width; x += SampleStep)
                    {
                        var pixel = Marshal.ReadInt32(line, x * 4);
                        r += (pixel >> 16) & 255;
                        g += (pixel >> 8) & 255;
                        b += pixel & 255;
                        count++;
                    }
                }
                return count == 0 ? (0, 0, 0) : ((double)r / count, (double)g / count, (double)b / count);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
    }
}

// ASUS PRIME Z490-V'nin AURA denetleyicisi: 2 RGB LED ve 1 adreslenebilir başlık.
// Komutları ASUS belgelemiyor; OpenRGB projesindekilerle aynı. 0xEC 0x3F 0x55 ayarı kalıcı belleğe yazar, kullanılmaz.
sealed class AuraDevice : IDisposable
{
    public const int FixedLeds = 2;
    public const int StripCapacity = 120;
    public const byte ModeOff = 0;
    public const byte ModeDirect = 0xFF;
    public const byte FixedChannel = 4;
    public const byte StripChannel = 0;

    const string DevicePath = "vid_0b05&pid_1939";
    const int ReportLength = 65;
    const byte ReportId = 0xEC;
    const byte SetEffect = 0x35;
    const byte SetDirect = 0x40;
    const byte FixedEffect = 0;
    const byte StripEffect = 1;
    const byte Apply = 0x80;
    const int LedsPerReport = 20;

    const uint GenericWrite = 0x40000000;
    const uint ShareReadWrite = 3;
    const uint OpenExisting = 3;

    readonly SafeFileHandle _handle;
    readonly byte[] _report = new byte[ReportLength];

    AuraDevice(SafeFileHandle handle) => _handle = handle;

    public static bool Exists() => FindPath() != null;

    public static AuraDevice? Open()
    {
        if (FindPath() is not { } path)
            return null;

        var handle = CreateFile(path, GenericWrite, ShareReadWrite, 0, OpenExisting, 0, 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return new AuraDevice(handle);
    }

    public void Dispose() => _handle.Dispose();

    public void SetMode(byte mode)
    {
        foreach (var channel in new[] { FixedEffect, StripEffect })
        {
            Array.Clear(_report);
            _report[0] = ReportId;
            _report[1] = SetEffect;
            _report[2] = channel;
            _report[5] = mode;
            Write();
        }
    }

    // Son raporda ışıklar birlikte güncellenir.
    public void SendDirect(byte channel, ReadOnlySpan<byte> rgb)
    {
        var count = rgb.Length / 3;
        var sent = 0;
        while (sent < count)
        {
            var size = Math.Min(LedsPerReport, count - sent);
            Array.Clear(_report);
            _report[0] = ReportId;
            _report[1] = SetDirect;
            _report[2] = (byte)(sent + size >= count ? channel | Apply : channel);
            _report[3] = (byte)sent;
            _report[4] = (byte)size;
            rgb.Slice(sent * 3, size * 3).CopyTo(_report.AsSpan(5));
            Write();
            sent += size;
        }
    }

    void Write()
    {
        if (!WriteFile(_handle, _report, ReportLength, out _, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    static string? FindPath()
    {
        HidD_GetHidGuid(out var hid);
        if (CM_Get_Device_Interface_List_Size(out var size, ref hid, null, 0) != 0 || size == 0)
            return null;

        var buffer = new char[size];
        if (CM_Get_Device_Interface_List(ref hid, null, buffer, size, 0) != 0)
            return null;

        return new string(buffer)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(path => path.Contains(DevicePath, StringComparison.OrdinalIgnoreCase));
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, int length, out int written, nint overlapped);

    [DllImport("hid.dll")]
    static extern void HidD_GetHidGuid(out Guid guid);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_List_Size(out int size, ref Guid guid, string? device, int flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_List(ref Guid guid, string? device, char[] buffer, int size, int flags);
}

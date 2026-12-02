using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Windows;

static class Program
{
    const string Title = "Köprü";
    const int PreviousExitLimit = 15000;

    [STAThread]
    static int Main(string[] args)
    {
        string? Option(string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        // Pencerenin konsolu yok; bu iki seçenek çıktısını test ve betikler için yazar.
        var headless = args.Contains("--headless");
        var listDevices = args.Contains("--list-devices");
        if (headless || listDevices)
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });

        if (listDevices)
        {
            AudioDevices.ListNames().ForEach(Console.WriteLine);
            return 0;
        }

        // Testler gerçek ayarlara, anahtara ve bildirim geçmişine dokunmasın diye ayrı klasörle çalışır.
        if (Option("--data-dir") is { } dataDirectory)
            AppSettings.DataDirectory = dataDirectory;
        else
            AppSettings.MoveOldData();

        var host = IPAddress.Parse(Option("--host") ?? "0.0.0.0");
        var port = int.Parse(Option("--port") ?? "8765");
        var wavPath = Option("--wav");

        // Deneme modunda kontrol işlemleri yapılmaz, sadece kaydedilir. Telefonun mikrofon bağlantısını
        // kapmasın diye mikrofonun Bluetooth servisi de açılmaz.
        var dryRun = args.Contains("--dry-run");

        if (headless)
        {
            var voice = new VoiceSettings
            {
                Gain = float.Parse(Option("--gain") ?? "1", CultureInfo.InvariantCulture),
                NoiseSuppression = args.Contains("--noise"),
            };
            var device = AudioDevices.FindName(Option("--device") ?? AudioDevices.VirtualCable);
            var control = new PcControl(enabled: dryRun || args.Contains("--allow-control"), dryRun);
            var permissions = new Permissions
            {
                FileSharing = dryRun,
                ScreenSharing = dryRun,
                ShowNotifications = true,
                ShareComputerNotifications = dryRun,
                PeerMessaging = dryRun,
                AutoClipboard = dryRun,
                PhoneData = dryRun,
                PeerCommands = dryRun,
                PeerInput = dryRun,
                PeerScreen = dryRun,
                PeerManage = dryRun,
                PeerDiscovery = dryRun,
                PeerClipboardSync = dryRun,
            };
            var saved = AppSettings.Load();
            Folders.Load(saved);
            var server = new MicServer(host, port, device, wavPath, voice, control, permissions, micBluetooth: !dryRun, dryRun);
            server.RemoteHost = saved.RemoteHost;
            server.RemoteAccess = saved.RemoteAccess;
            server.ComputerNotifications.ReadWindows = !dryRun;
            // Pencere yok, yeni Bluetooth cihazı için sorulamaz: sadece daha önce izin verilenler bağlanır.
            server.Bluetooth.SetAllowed(saved.BluetoothDevices.Select(entry => entry.Address));
            // Pencere yok, onay sorulamaz: ağda görünür olunmaz. Denemede (--accept-phone) istekler kendiliğinden kabul edilir.
            if (dryRun && args.Contains("--accept-phone"))
            {
                server.PhoneVisible = true;
                server.PhonePairing.Asked = (_, _) => Task.FromResult(true);
            }
            if (dryRun)
                UseTestPairing(server, args.Contains("--pair-found"), Option("--share"));
            return RunHeadless(server);
        }

        // Başka bir yerden açılan exe kurulu Köprü'yü günceller. Windows'un açılışta başlattığı kopya ve testler hariç.
        if (!dryRun && Option("--data-dir") == null && !args.Contains("--tray") && Installer.Run(port, Option(Installer.InstallOption)))
            return 0;

        var theme = Option("--theme") switch
        {
            "light" => ThemeMode.Light,
            "dark" => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
        return RunWindow(host, port, Option("--device"), wavPath, dryRun, startHidden: args.Contains("--tray"), theme);
    }

    // Deneme modunda arama açık başlar, eşleşme istekleri sorulmadan kabul edilir. --pair-found ile ağda bulunan
    // ilk bilgisayara kendisi istek gönderir, --share ile verilen klasörü paylaşır. Hepsi çıktıya yazılır; iki kopyayla
    // bilgisayarlar arası deneme için.
    static void UseTestPairing(MicServer server, bool pairFound, string? share)
    {
        var requested = 0;
        server.Discovery.SetEnabled(true);
        if (share != null)
            server.Peers.SharedFolders = () => [new SharedFolder("deneme", Path.GetFileName(share), share)];
        server.Peers.LayoutReceived += (from, json) => Console.WriteLine($"Düzen geldi: {from.Name} {json}");
        server.Peers.PairRequested = (request, _) =>
        {
            Console.WriteLine($"Eşleşme isteği: {request.Name} {request.Code}");
            return Task.FromResult(true);
        };
        server.Peers.Guests.Changed += () => Console.WriteLine($"İzleyenler: {string.Join(", ", server.Peers.Guests.Labels)}");
        server.Discovery.Changed += () =>
        {
            var found = server.Discovery.Found;
            foreach (var computer in found)
                Console.WriteLine($"Bulundu: {computer.Name} {computer.Host}:{computer.Port}");
            if (!pairFound || found.Count == 0 || Interlocked.Exchange(ref requested, 1) == 1)
                return;
            _ = Task.Run(async () =>
            {
                var failure = await server.Peers.RequestPairAsync(
                    found[0], number => Console.WriteLine($"Sayı: {number}"), Task.FromResult(true), () => Console.WriteLine("Eşleşme kabul edildi"), CancellationToken.None);
                Console.WriteLine(failure == null ? $"Eşleşme: tamam, {server.Peers.Computers.Count} bilgisayar" : $"Eşleşme: {failure}");
            });
        };
    }

    static int RunHeadless(MicServer server)
    {
        server.StartAsync().GetAwaiter().GetResult();
        Console.WriteLine($"Adres: {server.Url}");
        Console.WriteLine($"Eşleme: {server.PairingLink}");
        Console.WriteLine($"Ses çıkışı: {server.Sink.DeviceName ?? "seçilmedi"}");
        Console.WriteLine($"Wi-Fi: {server.WifiError ?? "hazır"}");
        Console.WriteLine($"Bluetooth: {server.BluetoothError ?? "hazır"}");
        Console.WriteLine($"Tünel: {server.TunnelError ?? "hazır"}");
        Console.WriteLine("Sunucu hazır.");
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    // Onay kutusu ve kaydırıcı gibi denetimler Windows'un vurgu rengini kullanır; onlar da simgeyle aynı renkte olsun.
    // Tema açık zeminde koyu, koyu zeminde açık tonu kendisi seçer. Tonlar Windows'un dizilişiyle aynı.
    static void UseBrandAccent(Application app)
    {
        void Set(ResourceKey color, ResourceKey brush, byte r, byte g, byte b)
        {
            var value = System.Windows.Media.Color.FromRgb(r, g, b);
            app.Resources[color] = value;
            app.Resources[brush] = new System.Windows.Media.SolidColorBrush(value);
        }

        Set(SystemColors.AccentColorKey, SystemColors.AccentColorBrushKey, 0x0F, 0xB5, 0xAE);
        Set(SystemColors.AccentColorLight1Key, SystemColors.AccentColorLight1BrushKey, 0x2D, 0xC9, 0xC2);
        Set(SystemColors.AccentColorLight2Key, SystemColors.AccentColorLight2BrushKey, 0x5C, 0xDA, 0xD4);
        Set(SystemColors.AccentColorLight3Key, SystemColors.AccentColorLight3BrushKey, 0x93, 0xE8, 0xE4);
        Set(SystemColors.AccentColorDark1Key, SystemColors.AccentColorDark1BrushKey, 0x0A, 0x7F, 0x7A);
        Set(SystemColors.AccentColorDark2Key, SystemColors.AccentColorDark2BrushKey, 0x07, 0x5F, 0x5B);
        Set(SystemColors.AccentColorDark3Key, SystemColors.AccentColorDark3BrushKey, 0x05, 0x3F, 0x3C);
    }

    // Çalışan kopyadan kapanmasını ister ve kapanınca onun yerini alır.
    static bool TakeOver(Mutex instance, EventWaitHandle handOver)
    {
        handOver.Set();
        try
        {
            return instance.WaitOne(PreviousExitLimit);
        }
        catch (AbandonedMutexException)
        {
            // Eski kopya kapanırken bıraktı; artık bu kopyanın.
            return true;
        }
    }

    static int RunWindow(IPAddress host, int port, string? deviceOption, string? wavPath, bool dryRun, bool startHidden, ThemeMode theme)
    {
        using var instance = new Mutex(true, $@"Local\Kopru-{port}", out var isFirst);
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\Kopru-goster-{port}");
        using var handOver = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\Kopru-devret-{port}");
        // Program tepside çalışıyor olabilir: yeni kopya açmak yerine onun penceresini öne getir.
        // Yönetici olarak açılan kopya ise çalışan kopyanın yerini alır; yoksa kullanıcı
        // yönetici olarak açtığını sanır ama yöneticisiz kopya çalışmaya devam ederdi.
        if (!isFirst && !(Elevation.IsElevated && TakeOver(instance, handOver)))
        {
            showRequest.Set();
            return 0;
        }
        if (!dryRun)
            Installer.Remember();

        var app = new Application { ThemeMode = theme, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        UseBrandAccent(app);
        // Mesaj kutusu açıkken pencere çalışmaya devam eder; aynı hata tekrarlarsa kutular üst üste
        // açılıp yığını taşırıyordu. Bu yüzden aynı anda tek kutu gösterilir, hatalar dosyaya yazılır.
        var showingError = false;
        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            ErrorLog.Write(e.Exception);
            if (showingError)
                return;
            showingError = true;
            MessageBox.Show(e.Exception.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            showingError = false;
        };

        var settings = AppSettings.Load();
        Folders.Load(settings);
        var voice = new VoiceSettings { Gain = (float)settings.Gain, NoiseSuppression = settings.NoiseSuppression };
        var device = AudioDevices.FindName(deviceOption ?? settings.Device ?? AudioDevices.VirtualCable);

        MicServer server;
        try
        {
            var control = new PcControl(settings.PhoneControl, dryRun) { Shortcuts = settings.Shortcuts };
            var permissions = new Permissions
            {
                FileSharing = settings.FileSharing,
                ScreenSharing = settings.ScreenSharing,
                ShowNotifications = settings.ShowNotifications,
                ShareComputerNotifications = settings.ShareComputerNotifications,
                PeerMessaging = settings.PeerMessaging,
                AutoClipboard = settings.AutoClipboard,
                PhoneData = settings.PhoneData,
                PeerCommands = settings.PeerCommands,
                PeerInput = settings.PeerInput,
                PeerScreen = settings.PeerScreen,
                PeerManage = settings.PeerManage,
                PeerDiscovery = settings.PeerDiscovery,
                PeerClipboardSync = settings.PeerClipboardSync,
            };
            server = new MicServer(host, port, device, wavPath, voice, control, permissions, micBluetooth: !dryRun, dryRun)
            {
                RemoteHost = settings.RemoteHost,
                RemoteAccess = settings.RemoteAccess,
            };
        }
        catch (Exception e)
        {
            MessageBox.Show(e.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }

        var window = new MainWindow(server, settings);
        ThreadPool.RegisterWaitForSingleObject(
            showRequest, (_, _) => window.Dispatcher.BeginInvoke(window.ShowFromTray), null, Timeout.Infinite, false);
        ThreadPool.RegisterWaitForSingleObject(
            handOver, (_, _) => server.Control.ExitRequested?.Invoke(), null, Timeout.Infinite, true);

        if (!startHidden)
            window.Show();
        app.Run();

        try
        {
            Task.Run(server.StopAsync).Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // Program kapanıyor; kapanırken çıkan hatanın bir etkisi yok.
        }
        return 0;
    }
}

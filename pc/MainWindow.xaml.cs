using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using QRCoder;

sealed partial class MainWindow : Window
{
    const string AppTitle = "Köprü";
    const string CablePage = "https://vb-audio.com/Cable/";
    const string ObsPage = "https://obsproject.com/download";
    const string AdbPage = "https://developer.android.com/tools/releases/platform-tools";
    const string NoDevice = "Seçilmedi";
    const double CompactLayoutWidth = 760;
    const double RailWidth = 216;
    const double CompactRailWidth = 64;
    static readonly TimeSpan VideoFinishLimit = TimeSpan.FromSeconds(10);

    readonly MicServer _server;
    readonly AppSettings _settings;
    readonly DispatcherTimer _timer;
    readonly TrayIcon _tray;
    readonly GlobalHotkey _hotkey;
    WriteableBitmap? _preview;
    byte[] _previewFrame = [];
    MuteIndicator? _indicator;

    // Pencere kurulurken kaydırıcı ve kutular da olay üretir; bunlar ayar değişikliği sayılmamalı.
    bool _refreshing = true;
    bool _userChoseDevice;
    bool _exiting;
    bool _fullscreen;
    bool _compactLayout;
    WindowState _stateBeforeFullscreen;
    string? _statusTitle;
    double _level;
    volatile bool _cameraTabVisible;
    volatile bool _previewPending;

    readonly TransferPanel _transferPanel;

    public MainWindow(MicServer server, AppSettings settings)
    {
        _server = server;
        _settings = settings;
        _userChoseDevice = settings.Device != null;
        InitializeComponent();

        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Nav.SelectedIndex = 0;
        QrImage.Source = CreateQr(server.Url);
        BluetoothState.Text = "Başlatılıyor…";
        WifiState.Text = "Başlatılıyor…";
        BluetoothSteps.Text =
            "1. Telefonu bu bilgisayarla eşleştirin.\n" +
            $"2. Telefondaki uygulamada {Environment.MachineName} bilgisayarını seçin.\n" +
            "3. Başlat'a basın.";
        RemoteBox.Text = server.RemoteHost ?? "";
        RemoteNote.Text =
            "Evin dışındayken telefon bu adresten bağlanır. Cloudflare tünelinde adresi " +
            $"http://127.0.0.1:{server.TunnelPort} hedefine yönlendirin. Kapalıyken internetten hiçbir bağlantı kabul edilmez, açık olanlar da hemen kesilir. " +
            "Tepsi simgesinin menüsünden de açıp kapatabilirsiniz.";
        RemoteAccessBox.IsChecked = settings.RemoteAccess;

        GainSlider.Value = Math.Round(settings.Gain * 100);
        GainValue.Text = FormatGain(GainSlider.Value);
        NoiseBox.IsChecked = settings.NoiseSuppression;
        UsbBox.IsChecked = settings.UsbBridge;
        PhoneVisibleBox.IsChecked = settings.PhoneVisible;
        server.PhoneVisible = settings.PhoneVisible;
        server.PhonePairing.Asked = AskPhonePairAsync;
        server.Bluetooth.SetAllowed(settings.BluetoothDevices.Select(device => device.Address));
        server.Bluetooth.Asked = AskBluetoothAsync;
        ShowBluetoothDevices();
        StartupEntry.RefreshPath();
        StartupBox.IsChecked = StartupEntry.IsEnabled;
        if (Elevation.IsElevated)
            StartupBox.Content = "Windows açılınca arka planda yönetici olarak başlat";
        _ = ShowStartupWarningAsync();
        CloseToTrayBox.IsChecked = settings.CloseToTray;
        PhoneControlBox.IsChecked = settings.PhoneControl;
        ScreenBox.IsChecked = settings.ScreenSharing;
        FileBox.IsChecked = settings.FileSharing;
        NotifyBox.IsChecked = settings.ShowNotifications;
        ComputerNotifyBox.IsChecked = settings.ShareComputerNotifications;
        PeerAllowBox.IsChecked = settings.PeerMessaging;
        AutoClipboardBox.IsChecked = settings.AutoClipboard;
        PhoneDataBox.IsChecked = settings.PhoneData;
        EdgeSwitchBox.IsChecked = settings.EdgeSwitch;
        PeerCommandsBox.IsChecked = settings.PeerCommands;
        KeepAwakeBox.IsChecked = settings.KeepAwakeWhileConnected;
        IndicatorBox.IsChecked = settings.MuteIndicator;
        MirrorBox.IsChecked = settings.MirrorCamera;
        server.Camera.Mirror = settings.MirrorCamera;
        _refreshing = false;

        ObsWarning.Visibility = ObsVirtualCamera.IsInstalled ? Visibility.Collapsed : Visibility.Visible;
        server.Camera.PreviewReady += OnPreviewReady;
        if (settings.UsbBridge)
            server.Usb.SetEnabled(true);

        RefreshDevices();
        UpdateStatus();

        // Pencere gösterilmeden de (tepside başlarken) kısayol çalışabilsin diye tutamaç hemen alınır.
        var handle = new WindowInteropHelper(this).EnsureHandle();
        _hotkey = new GlobalHotkey(handle, ToggleMute);
        SetUpExtras(handle);
        HotkeyState.Text = _hotkey.IsRegistered
            ? $"Sessize alma kısayolu: {GlobalHotkey.Name} (program arka plandayken de çalışır)"
            : $"{GlobalHotkey.Name} kısayolunu başka bir program kullanıyor.";

        _tray = new TrayIcon(
            AppTitle, ShowFromTray, ToggleMute, () => _server.Voice.Muted,
            () => SetRemoteAccess(!_server.RemoteAccess), () => _server.RemoteAccess, Exit);
        server.Control.ExitRequested = () => Dispatcher.BeginInvoke(() => Exit());
        server.RemoteAccessChanged += open => Dispatcher.BeginInvoke(() =>
        {
            SetRemoteAccess(open);
            _tray.ShowHint(open ? "Bilgisayar internete açıldı" : "Bilgisayar internete kapatıldı", "Telefondan değiştirildi.");
        });
        SetUpPhoneFeatures();
        SetUpPeers();
        SetUpTv();
        // Dosya aktarımları (telefon ve bilgisayarlar, iki yön) sağ altta yüzde, hız ve kalan süreyle görünür.
        _transferPanel = new TransferPanel(Dispatcher);

        _timer = new DispatcherTimer { Interval = VisiblePace };
        _timer.Tick += (_, _) => UpdateStatus();
        _timer.Start();
        IsVisibleChanged += (_, _) => UpdatePace();
        StateChanged += (_, _) => UpdatePace();
        UpdatePace();
        // Pencere yavaş güncellenirken de sessize alma uyarısı kısayola hemen tepki versin.
        _server.Voice.MuteChanged += _ => Dispatcher.BeginInvoke(UpdateStatus);

        _ = StartServerAsync();
        _ = CheckFirewallAsync();
        // Windows'un izin penceresi ya da ayar sayfası kapanınca pencereye dönülür: durum yeniden okunur.
        Activated += (_, _) => _ = CheckFirewallAsync();
    }

    // Görünürken ses çubuğu akıcı oynasın diye saniyede 20 kez güncellenir. Tepsideyken ya da simge durumundayken
    // görünen bir şey yok; sadece bağlantıya bağlı işler (ekranı açık tutma, bildirim geçmişi) sürer, saniyede bir yeter.
    static readonly TimeSpan VisiblePace = TimeSpan.FromMilliseconds(50);
    static readonly TimeSpan HiddenPace = TimeSpan.FromSeconds(1);

    void UpdatePace() => _timer.Interval = IsVisible && WindowState != WindowState.Minimized ? VisiblePace : HiddenPace;

    // Dar pencerede soldaki bölüm listesinde sadece simgeler kalır, QR kodun yanındaki yazı da altına geçer.
    void OnWindowSizeChanged(object sender, SizeChangedEventArgs e) => ApplyLayout(e.NewSize.Width < CompactLayoutWidth);

    void ApplyLayout(bool compact)
    {
        if (compact == _compactLayout)
            return;
        _compactLayout = compact;

        RailColumn.Width = new GridLength(compact ? CompactRailWidth : RailWidth);
        Nav.Tag = compact ? "compact" : null;
        BrandName.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RailStatusText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

        Grid.SetRow(WifiInfo, compact ? 1 : 0);
        Grid.SetColumn(WifiInfo, compact ? 0 : 1);
        Grid.SetColumnSpan(WifiInfo, compact ? 2 : 1);
        WifiInfo.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(16, 0, 0, 0);
    }

    void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        // Ctrl ile tıklanınca seçim kalkabiliyor; o zaman hiçbir bölüm görünmezdi.
        if (Nav.SelectedItem == null)
        {
            if (e.RemovedItems.Count > 0)
                Nav.SelectedItem = e.RemovedItems[0];
            return;
        }

        for (var i = 0; i < Pages.Children.Count; i++)
            Pages.Children[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        _cameraTabVisible = CameraPage.Visibility == Visibility.Visible;
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
            SetFullscreen(!_fullscreen);
        else if (e.Key == Key.Escape && _fullscreen)
            SetFullscreen(false);
        else
            return;
        e.Handled = true;
    }

    void OnCameraFullscreen(object sender, RoutedEventArgs e)
    {
        CameraOverlay.Visibility = Visibility.Visible;
        SetFullscreen(true);
    }

    void OnExitFullscreen(object sender, RoutedEventArgs e) => SetFullscreen(false);

    void SetFullscreen(bool fullscreen)
    {
        if (fullscreen == _fullscreen)
            return;
        _fullscreen = fullscreen;

        if (fullscreen)
        {
            // Pencere zaten büyütülmüşse görev çubuğu açık kalır; önce normale dönmesi gerekiyor.
            _stateBeforeFullscreen = WindowState;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            return;
        }

        CameraOverlay.Visibility = Visibility.Collapsed;
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        WindowState = _stateBeforeFullscreen;
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    async Task StartServerAsync()
    {
        await _server.StartAsync();
        WifiState.Text = _server.WifiError == null ? "Wi-Fi hazır" : $"Wi-Fi kullanılamıyor: {_server.WifiError}";
        BluetoothState.Text = _server.BluetoothError == null
            ? "Bluetooth hazır"
            : $"Bluetooth kullanılamıyor: {_server.BluetoothError}";
        await CheckRemoteAsync();
    }

    // Program kural eklemez (bkz. FirewallRule); sadece durumu okur ve ne yapılacağını söyler.
    async Task CheckFirewallAsync()
    {
        var state = await Task.Run(FirewallRule.Check);
        FirewallText.Text = state switch
        {
            FirewallState.Blocked =>
                "Windows güvenlik duvarı Köprü'yü engelliyor (izin penceresinde İptal seçilmiş olabilir), telefon Wi-Fi ile bağlanamaz. " +
                "Ayarlarda listeden Köprü'yü bulup kullandığınız ağ türünün (Özel ya da Ortak) kutusunu işaretleyin, sonra Yeniden kontrol et'e basın.",
            FirewallState.NoRule =>
                "Güvenlik duvarı telefonun bağlanmasına henüz izin vermiyor. Windows'un açtığı \"Erişime izin ver\" penceresinde izin verin. " +
                "Pencere kapandıysa ayarlarda \"Başka bir uygulamaya izin ver\" ile bu Köprü dosyasını ekleyin.",
            _ => "",
        };
        FirewallWarning.Visibility = state is FirewallState.Blocked or FirewallState.NoRule ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting || !_settings.CloseToTray)
        {
            if (!_exiting)
            {
                e.Cancel = true;
                Exit();
            }
            return;
        }

        e.Cancel = true;
        Hide();
        if (!_settings.TrayHintShown)
        {
            _settings.TrayHintShown = true;
            _settings.Save();
            _tray.ShowHint(AppTitle, "Program saatin yanında çalışmaya devam ediyor. Kapatmak için simgeye sağ tıklayın.");
        }
    }

    void Exit()
    {
        _exiting = true;
        _timer.Stop();
        _peerMouse?.ReturnHere();
        _cursorHider.Hide();
        _peerAudio?.Dispose();
        _hotkey.Dispose();
        _tray.Dispose();
        _server.Camera.PreviewReady -= OnPreviewReady;
        _server.Voice.StopRecording();
        // Video dosyası ancak kayıt bitince tamamlanır; kapanırken kaybolmasın.
        Task.Run(_server.Camera.StopRecordingAsync).Wait(VideoFinishLimit);
        _indicator?.Close();
        Close();
        Application.Current.Shutdown();
    }

    // VB-CABLE sonradan kurulduysa pencereye dönüldüğünde kendiliğinden görünsün.
    void OnActivated(object? sender, EventArgs e) => RefreshDevices();

    void OnDevicePickerOpened(object? sender, EventArgs e) => RefreshDevices();

    void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing)
            return;

        var device = SelectedDevice();
        _userChoseDevice = device != null;
        _server.Sink.SetDevice(device);
        _settings.Device = device;
        _settings.Save();
        UpdateDeviceHint();
    }

    string? SelectedDevice() => DevicePicker.SelectedItem is string name && name != NoDevice ? name : null;

    void RefreshDevices()
    {
        if (_server.UsesFile)
        {
            DevicePicker.IsEnabled = false;
            DeviceHint.Text = "Test modu: ses dosyaya yazılıyor.";
            return;
        }

        var names = AudioDevices.ListNames();
        var cable = names.FirstOrDefault(IsVirtualCable);
        var current = _server.Sink.DeviceName;
        var selected = names.FirstOrDefault(n => n == current);
        if (selected == null && !_userChoseDevice)
            selected = cable;

        _refreshing = true;
        DevicePicker.ItemsSource = names.Prepend(NoDevice).ToList();
        DevicePicker.SelectedItem = selected ?? NoDevice;
        _refreshing = false;

        _server.Sink.SetDevice(selected);
        CableWarning.Visibility = cable == null ? Visibility.Visible : Visibility.Collapsed;
        UpdateDeviceHint();
    }

    void UpdateDeviceHint()
    {
        var selected = SelectedDevice();
        DeviceHint.Text = selected switch
        {
            null => "Hoparlör seçerseniz telefonun sesini buradan duyarsınız.",
            _ when IsVirtualCable(selected) => "Programlarda mikrofon olarak \"CABLE Output\" seçin.",
            _ => "Ses bu aygıttan çalar, programlarda mikrofon olarak görünmez. Geri besleme olmaması için sesi kısık tutun.",
        };
    }

    void UpdateStatus()
    {
        var status = _server.Sink.Status;
        var connected = status.Link != null;
        var companion = _server.Companion;
        var muted = _server.Voice.Muted;
        UpdateExtras();

        // Mikrofon kapalıyken de telefonun bağlı olduğu görünür.
        var title = (connected || companion.Connected, muted) switch
        {
            (_, true) => "Sessize alındı",
            (true, false) => "Telefon bağlı",
            _ => "Telefon bekleniyor",
        };
        if (title != _statusTitle)
        {
            _statusTitle = title;
            StatusTitle.Text = title;
            RailStatusText.Text = title;
            var dotColor = title switch
            {
                "Telefon bağlı" => "SystemFillColorSuccessBrush",
                "Sessize alındı" => "SystemFillColorCautionBrush",
                _ => "TextFillColorTertiaryBrush",
            };
            StatusDot.SetResourceReference(Shape.FillProperty, dotColor);
            RailDot.SetResourceReference(Shape.FillProperty, dotColor);
            MuteButton.Content = muted ? "Sesi aç" : "Sessize al";
        }

        var linkName = LinkName(status.Link ?? AudioLink.WiFi);
        SetText(StatusDetail, (connected, status.Error) switch
        {
            (false, _) when companion.Connected => $"{LinkName(companion.Link)} ile bağlı. Ses için telefonda Başlat'a basın.",
            (false, _) => "Telefonda Bağlan'a basın ya da Wi-Fi kodunu okutun.",
            (true, { } error) => $"Ses çıkışı açılamadı: {error}",
            _ when _server.Sink.DeviceName == null && !_server.UsesFile => "Ses geliyor ama çıkış seçilmedi, hiçbir yere gitmiyor.",
            _ => $"{linkName} ile bağlı, {status.SampleRate} Hz",
        });

        // Konuşma tepe değerleri düşük olduğu için çubuk karekökle ölçeklenir, yoksa neredeyse hiç oynamaz.
        _level = Math.Max(_server.Sink.TakeLevel(), _level * 0.85);
        LevelScale.ScaleX = Math.Sqrt(_level);

        UpdateCameraState();
        UpdateUsbState();
        UpdatePhoneState();
        UpdatePeerState();
        SetText(LastCommandText, _server.Control.LastCommand is { } command ? $"Son komut: {command}" : "Son komut: yok");
    }

    void UpdateCameraState()
    {
        var camera = _server.Camera.Status;
        SetText(CameraState, camera switch
        {
            { Error: { } error } => error,
            { Connected: true } => $"Görüntü geliyor: {camera.Height}p, {camera.FramesPerSecond} kare/sn",
            _ => "Kamera bekleniyor",
        });
        CameraEmpty.Visibility = _preview == null ? Visibility.Visible : Visibility.Collapsed;

        var videoLabel = _server.Camera.IsRecording ? "Videoyu durdur" : "Videoyu kaydet";
        if ((string)VideoButton.Content != videoLabel)
            VideoButton.Content = videoLabel;
    }

    void UpdateUsbState()
    {
        var state = _server.Usb.State;
        SetText(UsbState, state switch
        {
            global::UsbState.Off => "Kapalı",
            global::UsbState.AdbMissing => "adb bulunamadı. Android Platform Tools kurulu olmalı.",
            global::UsbState.WaitingForPhone => "Telefon bekleniyor",
            _ => "Telefon hazır",
        });
        AdbButton.Visibility = state == global::UsbState.AdbMissing ? Visibility.Visible : Visibility.Collapsed;
        PairButton.IsEnabled = state == global::UsbState.Ready;
    }

    static void SetText(TextBlock block, string text)
    {
        if (block.Text != text)
            block.Text = text;
    }

    void ToggleMute() => _server.Voice.SetMuted(!_server.Voice.Muted);

    void OnMuteClicked(object sender, RoutedEventArgs e) => ToggleMute();

    void OnGainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        GainValue.Text = FormatGain(e.NewValue);
        if (_refreshing)
            return;
        _settings.Gain = e.NewValue / 100;
        _server.Voice.Gain = (float)_settings.Gain;
        _settings.Save();
    }

    static string FormatGain(double percent) => $"%{percent:0}";

    void OnNoiseChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.NoiseSuppression = NoiseBox.IsChecked == true;
        _server.Voice.NoiseSuppression = _settings.NoiseSuppression;
        _settings.Save();
    }

    void OnUsbChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.UsbBridge = UsbBox.IsChecked == true;
        _server.Usb.SetEnabled(_settings.UsbBridge);
        _settings.Save();
    }

    void OnPhoneVisibleChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.PhoneVisible = PhoneVisibleBox.IsChecked == true;
        _server.PhoneVisible = _settings.PhoneVisible;
        _settings.Save();
    }

    void OnSendPairing(object sender, RoutedEventArgs e)
    {
        var link = _server.PairingLink;
        _ = Task.Run(() => _server.Usb.SendPairing(link));
    }

    void OnStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        StartupEntry.SetEnabled(StartupBox.IsChecked == true);
        _ = ShowStartupWarningAsync();
    }

    // Yönetici olarak başlatan görev, normal kullanıcıların değiştirebildiği bir exe'yi gösteriyorsa uyarılır: yöneticisiz
    // çalışan herhangi bir program o exe'yi değiştirip oturum açılınca onaysız yönetici yetkisi alabilir. Özellik kalır,
    // kullanıcı Köprü'yü korunan bir klasöre taşıyabilir.
    async Task ShowStartupWarningAsync()
    {
        var path = await Task.Run(() => StartupEntry.TaskExists() ? StartupEntry.TaskPath() : null);
        var risky = path != null && await Task.Run(() => Elevation.OthersCanWrite(path));
        StartupWarningText.Text = risky
            ? $"Köprü Windows açılınca yönetici olarak başlıyor, ama exe yönetici olmayan programların da değiştirebildiği bir klasörde ({System.IO.Path.GetDirectoryName(path)}). " +
              "Bilgisayardaki zararlı bir program bu exe'yi değiştirirse oturum açılınca onay sorulmadan yönetici olarak çalışır. " +
              "Köprü'yü Program Files gibi sadece yöneticilerin yazabildiği bir klasöre taşıyıp oradan yönetici olarak açın ya da bu seçeneği kapatın."
            : "";
        StartupWarning.Visibility = risky ? Visibility.Visible : Visibility.Collapsed;
    }

    // Bağlantı > Wi-Fi: telefonun anahtarı yenilenir, eşleşmiş bilgisayarlar silinir. Eski bir telefon ya da kodu ele
    // geçmiş biri artık bağlanamaz; herkes yeniden eşleşir.
    void OnResetPairings(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Tüm eşleşmeler sıfırlansın mı?\n\n" +
            "Bu bilgisayarın anahtarı yenilenir: eşleşmiş telefonlar artık bağlanamaz, yeni QR kodu okutmaları ya da ağda arayıp yeniden eşleşmeleri gerekir. " +
            "Eşleşmiş bilgisayarlar listeden silinir; onlarla da yeniden eşleşmeniz gerekir.",
            AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;

        foreach (var peer in _server.Peers.Computers)
            ForgetPeer(peer.Fingerprint);
        _server.ResetPairings();
        SaveLayout();
        QrImage.Source = CreateQr(_server.Url);
        ShowPeers();
        ResetResult.Text = "Eşleşmeler sıfırlandı. Telefonda bu yeni QR kodu okutun ya da ağda arayıp yeniden eşleşin; diğer bilgisayarlarla da yeniden eşleşin.";
        MessageBox.Show(this, ResetResult.Text, AppTitle, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // Windows'ta eşleşmiş bir cihaz Bluetooth ile Köprü'ye ilk kez bağlanıyor (bkz. BluetoothServer). İzin verilirse
    // adresi ayarlara kaydedilir; sonraki bağlantılarda sorulmaz.
    async Task<bool> AskBluetoothAsync(BluetoothRequest request, CancellationToken dismissed)
    {
        var allowed = await AskApprovalAsync(
            "Bluetooth ile bağlanma isteği",
            $"{request.Name} Bluetooth ile bu bilgisayara bağlanmak istiyor.",
            null,
            $"Bluetooth adresi: {request.Address}",
            () => SameNameWarning(request.Name, null, request.Address),
            "Bu cihaz Windows'ta eşleşmiş. Köprü'yü siz bağlamıyorsanız ya da cihazı tanımıyorsanız reddedin: izin verilen cihaz mikrofon, hoparlör ve kumanda bağlantılarını kullanabilir.",
            "İzin ver",
            dismissed);
        if (allowed)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _settings.BluetoothDevices.RemoveAll(device => device.Address == request.Address);
                _settings.BluetoothDevices.Add(new BluetoothEntry(request.Address, request.Name));
                _settings.Save();
                ShowBluetoothDevices();
            });
        }
        return allowed;
    }

    void ShowBluetoothDevices()
    {
        BluetoothDeviceList.Items.Clear();
        foreach (var device in _settings.BluetoothDevices)
            BluetoothDeviceList.Items.Add(new ListBoxItem { Content = $"{device.Name} ({device.Address})", Tag = device.Address });
    }

    void OnRemoveBluetoothDevice(object sender, RoutedEventArgs e)
    {
        if (BluetoothDeviceList.SelectedItem is not ListBoxItem { Tag: string address })
            return;
        _settings.BluetoothDevices.RemoveAll(device => device.Address == address);
        _settings.Save();
        _server.Bluetooth.SetAllowed(_settings.BluetoothDevices.Select(device => device.Address));
        ShowBluetoothDevices();
    }

    void OnCloseToTrayChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.CloseToTray = CloseToTrayBox.IsChecked == true;
        _settings.Save();
    }

    void OnPhoneControlChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.PhoneControl = PhoneControlBox.IsChecked == true;
        _server.Control.Enabled = _settings.PhoneControl;
        _settings.Save();
    }

    void OnExitClicked(object sender, RoutedEventArgs e) => Exit();

    void OnOpenFirewall(object sender, RoutedEventArgs e) => FirewallRule.OpenSettings();

    async void OnCheckFirewall(object sender, RoutedEventArgs e) => await CheckFirewallAsync();

    // Kamera iş parçacığından çağrılır. Önizleme sadece görünürken ve önceki kare çizildiyse güncellenir.
    void OnPreviewReady(byte[] pixels, int width, int height)
    {
        if (!_cameraTabVisible || _previewPending)
            return;

        _previewPending = true;
        if (_previewFrame.Length != pixels.Length)
            _previewFrame = new byte[pixels.Length];
        var frame = _previewFrame;
        Buffer.BlockCopy(pixels, 0, frame, 0, frame.Length);

        Dispatcher.BeginInvoke(() =>
        {
            if (_preview == null || _preview.PixelWidth != width)
            {
                _preview = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                CameraPreview.Source = _preview;
                OverlayPreview.Source = _preview;
            }
            _preview.WritePixels(new Int32Rect(0, 0, width, height), frame, width * 4, 0);
            _previewPending = false;
        });
    }

    void OnOpenCablePage(object sender, RoutedEventArgs e) => Open(CablePage);

    void OnOpenObsPage(object sender, RoutedEventArgs e) => Open(ObsPage);

    void OnOpenAdbPage(object sender, RoutedEventArgs e) => Open(AdbPage);

    void OnOpenBluetoothSettings(object sender, RoutedEventArgs e) => Open("ms-settings:bluetooth");

    async void OnCopyAddress(object sender, RoutedEventArgs e)
    {
        Clipboard.SetDataObject(_server.Url, copy: true);
        CopyButton.Content = "Kopyalandı";
        await Task.Delay(1500);
        CopyButton.Content = "Adresi kopyala";
    }

    async void OnSaveRemote(object sender, RoutedEventArgs e)
    {
        var text = RemoteBox.Text.Trim();
        var host = text.Length == 0 ? null : MicServer.ParseRemoteHost(text);
        if (text.Length > 0 && host == null)
        {
            RemoteState.Text = "Bu adres geçerli bir alan adı değil.";
            return;
        }

        _settings.RemoteHost = host;
        _settings.Save();
        _server.RemoteHost = host;
        RemoteBox.Text = host ?? "";
        QrImage.Source = CreateQr(_server.Url);

        RemoteSave.IsEnabled = false;
        await CheckRemoteAsync();
        RemoteSave.IsEnabled = true;
    }

    void OnRemoteAccessChanged(object sender, RoutedEventArgs e)
    {
        if (!_refreshing)
            SetRemoteAccess(RemoteAccessBox.IsChecked == true);
    }

    void SetRemoteAccess(bool open)
    {
        _server.RemoteAccess = open;
        _settings.RemoteAccess = open;
        _settings.Save();

        var refreshing = _refreshing;
        _refreshing = true;
        RemoteAccessBox.IsChecked = open;
        _refreshing = refreshing;

        _ = CheckRemoteAsync();
    }

    async Task CheckRemoteAsync()
    {
        if (_server.TunnelError != null)
        {
            RemoteState.Text = $"İnternet bağlantısı kullanılamıyor: {_server.TunnelError}";
            return;
        }
        if (!_server.RemoteAccess)
        {
            RemoteState.Text = "İnternete kapalı";
            return;
        }
        if (_server.RemoteHost is not { } host)
        {
            RemoteState.Text = "İnternet adresi girilmedi";
            return;
        }

        RemoteState.Text = "Adres deneniyor…";
        var working = await _server.CheckTunnelAsync();
        // Deneme sürerken kapatıldıysa eski sonuç yazılmaz.
        if (!_server.RemoteAccess)
            return;
        RemoteState.Text = working
            ? $"İnternetten bağlanılabilir: {host}"
            : $"{host} adresine ulaşılamadı. Tünel ayarını ve interneti kontrol edin.";
    }

    static string LinkName(AudioLink link) => link switch
    {
        AudioLink.Bluetooth => "Bluetooth",
        AudioLink.Usb => "USB",
        AudioLink.Internet => "İnternet",
        _ => "Wi-Fi",
    };

    static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    static bool IsVirtualCable(string name) =>
        name.Contains(AudioDevices.VirtualCable, StringComparison.OrdinalIgnoreCase);

    static BitmapSource CreateQr(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.L);
        var rows = data.ModuleMatrix;
        var size = rows.Count;

        var pixels = new byte[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
                pixels[y * size + x] = rows[y][x] ? (byte)0 : (byte)255;
        }
        return BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, pixels, size);
    }
}

using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

// Ağda bulunan bir bilgisayarın satırı.
sealed record FoundPeerRow(string Name, string Detail, string Action, bool CanRequest, FoundComputer Computer);

// Bilgisayarlar arası: ağda bulma ve bağlantı isteği, fare ve klavye geçişi, panonun geçişi, ekranı görme, yönetme,
// sesini dinleme, uyandırma ve bu bilgisayarın izinleri.
sealed partial class MainWindow
{
    const long MaxCrossingBytes = ComputerPeers.MaxClipboardBytes;
    const int MaxCrossingFiles = 1000;
    const int MaxCrossingImage = 2_800_000;

    readonly CursorHider _cursorHider = new();
    readonly DropZone _dropZone = new();
    readonly GuestBanner _guestBanner = new();
    readonly Dictionary<string, uint> _pushedClipboard = [];
    readonly Dictionary<string, Window> _peerWindows = [];
    readonly SemaphoreSlim _clipboardCarry = new(1);
    PeerMouse? _peerMouse;
    PeerAudio? _peerAudio;
    PeerComputer? _listening;
    volatile bool _peerOnRight;
    volatile IReadOnlyList<SharedFolder> _shares = [];
    bool _pairing;
    bool _crossHintShown;
    bool _guestsShown;
    string? _lastPeerHint;

    void SetUpComputers()
    {
        PeerInputBox.IsChecked = _settings.PeerInput;
        PeerScreenBox.IsChecked = _settings.PeerScreen;
        PeerManageBox.IsChecked = _settings.PeerManage;
        PeerDiscoveryBox.IsChecked = _settings.PeerDiscovery;
        PeerClipboardSyncBox.IsChecked = _settings.PeerClipboardSync;
        PeerSkipFullscreenBox.IsChecked = _settings.PeerSkipFullscreen;
        PeerKeepAwakeBox.IsChecked = _settings.PeerKeepAwake;
        PeerLockTogetherBox.IsChecked = _settings.PeerLockTogether;
        PeerTypeBothBox.IsChecked = _settings.PeerTypeBoth;
        PeerWrapBox.IsChecked = _settings.PeerWrap;
        var refreshing = _refreshing;
        _refreshing = true;
        PeerEdgeModePicker.SelectedItem = PeerEdgeModePicker.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _settings.PeerEdgeMode)
            ?? PeerEdgeModePicker.Items[0];
        _refreshing = refreshing;

        _server.Discovery.Changed += () => Dispatcher.BeginInvoke(ShowFoundPeers);
        _server.Discovery.SetEnabled(_settings.PeerMessaging && _settings.PeerDiscovery);
        _server.Peers.PairRequested = AskPairAsync;
        _server.Peers.Guests.Changed += () => Dispatcher.BeginInvoke(ShowGuests);
        _server.Peers.LayoutReceived += (from, json) => Dispatcher.BeginInvoke(() => OnLayoutReceived(from, json));
        _server.Peers.SharedFolders = () => _shares;
        ShowSharedFolders();

        _peerMouse = new PeerMouse();
        ApplyPeerMouseSettings();
        _peerMouse.Moved += (from, to) => Dispatcher.BeginInvoke(() => OnMouseMoved(from, to));
        _peerMouse.Problem += problem => Dispatcher.BeginInvoke(() => PeerHint("Fare geçişi", problem));
        _peerMouse.DragAtEdge += (peer, side, x, y) => Dispatcher.BeginInvoke(() =>
            _dropZone.Show(peer.Name, side, x, y, files => _ = SendDroppedAsync(peer, files)));
        _peerMouse.DragEnded += () => Dispatcher.BeginInvoke(_dropZone.HideSoon);
        if (_phoneMouse != null)
            _phoneMouse.RightEdgeTaken = () => _peerOnRight;

        PrepareLayout();
        ApplyPeerLayout();
        ShowFoundPeers();
        ShowSelectedPeerTools();
        SetUpLayoutBoard();
    }

    // Fare geçişi sadece bağlantı izni açıkken. Düzende olup burada eşleşmemiş bilgisayarlara geçilmez.
    void ApplyPeerLayout()
    {
        if (_peerMouse == null)
            return;

        var known = _server.Peers.Computers.ToDictionary(peer => peer.Fingerprint);
        var own = _server.Peers.OwnFingerprint;
        var hotkeys = Hotkeys();
        var spots = !_settings.PeerMessaging ? [] : _settings.PeerLayout
            .Where(entry => entry.Fingerprint == own || known.ContainsKey(entry.Fingerprint))
            .Select(entry => new LayoutSpot(
                entry.Fingerprint == own ? null : known[entry.Fingerprint],
                entry.Column, entry.Row, hotkeys.GetValueOrDefault(entry.Fingerprint)))
            .ToList();

        // Telefon sağ kenardan sadece sağda bir bilgisayar yokken geçer.
        var home = spots.FirstOrDefault(s => s.Peer == null);
        _peerOnRight = home != null && spots.Any(s => s.Peer != null && s.Row == home.Row && s.Column == home.Column + 1);
        _peerMouse.SetLayout(spots.Count > 1 ? spots : []);
    }

    // Ctrl+Alt+F… numaraları: düzende soldan sağa, yukarıdan aşağıya. Düzen her bilgisayarda aynı olduğu için numaralar da aynı.
    Dictionary<string, int> Hotkeys() => _settings.PeerLayout
        .OrderBy(entry => entry.Row).ThenBy(entry => entry.Column)
        .Select((entry, index) => (entry.Fingerprint, Hotkey: index + 1))
        .Where(entry => entry.Hotkey <= MaxHotkey)
        .ToDictionary(entry => entry.Fingerprint, entry => entry.Hotkey);

    void ApplyPeerMouseSettings()
    {
        if (_peerMouse == null)
            return;
        _peerMouse.Mode = _settings.PeerEdgeMode;
        _peerMouse.SkipFullscreen = _settings.PeerSkipFullscreen;
        _peerMouse.KeepAwake = _settings.PeerKeepAwake;
        _peerMouse.LockTogether = _settings.PeerLockTogether;
        _peerMouse.TypeBoth = _settings.PeerTypeBoth;
        _peerMouse.Wrap = _settings.PeerWrap;
    }

    // Aynı uyarı art arda gelirse bir kez gösterilir.
    void PeerHint(string title, string text)
    {
        if (text == _lastPeerHint)
            return;
        _lastPeerHint = text;
        _tray.ShowHint(title, Limit(text, MaxHintText));
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
        {
            if (_lastPeerHint == text)
                _lastPeerHint = null;
        }), TaskScheduler.Default);
    }

    // Fare bir bilgisayardan öbürüne geçti (null bu bilgisayar). Pano sırayla taşınır: önce ayrılınan bilgisayardan
    // buraya, sonra buradan girilen bilgisayara; böylece iki uzak bilgisayar arasında da pano geçer.
    void OnMouseMoved(PeerComputer? from, PeerComputer? to)
    {
        if (to == null)
        {
            _cursorHider.Hide();
        }
        else if (from == null)
        {
            var screen = Forms.Screen.PrimaryScreen?.Bounds ?? Forms.SystemInformation.VirtualScreen;
            _cursorHider.Show(screen.X + screen.Width / 2, screen.Y + screen.Height / 2);
            if (!_crossHintShown)
            {
                _crossHintShown = true;
                var home = Hotkeys().GetValueOrDefault(_server.Peers.OwnFingerprint);
                _tray.ShowHint($"Fare {to.Name} bilgisayarında", home > 0
                    ? $"Dönmek için fareyi geldiği kenara götürün ya da Ctrl+Alt+F{home} tuşlarına basın."
                    : "Dönmek için fareyi geldiği kenara götürün.");
            }
        }

        if (_settings.PeerClipboardSync)
            _ = CarryClipboardAsync(from, to);
    }

    async Task CarryClipboardAsync(PeerComputer? from, PeerComputer? to)
    {
        await _clipboardCarry.WaitAsync();
        try
        {
            if (from != null)
                await PullClipboardFromAsync(from);
            if (to != null)
                await PushClipboardToAsync(to);
        }
        finally
        {
            _clipboardCarry.Release();
        }
    }

    // Burada kopyalanan, fare geçince orada yapıştırılabilsin. Dosyalar önce oraya gönderilir, panoya oradaki yolları konur.
    async Task PushClipboardToAsync(PeerComputer peer)
    {
        var sequence = ClipboardBridge.Sequence;
        if (_pushedClipboard.GetValueOrDefault(peer.Fingerprint) == sequence)
            return;
        _pushedClipboard[peer.Fingerprint] = sequence;

        ClipboardContent? content;
        try
        {
            content = await Task.Run(ClipboardBridge.GetContent);
        }
        catch (ExternalException)
        {
            return;
        }
        if (content == null)
            return;

        if (content.Image is { Length: > MaxCrossingImage })
        {
            PeerHint("Pano geçmedi", "Panodaki resim fare geçişiyle taşınmayacak kadar büyük.");
            return;
        }

        if (content.Files is { } files)
        {
            // Klasörler alt klasörleriyle gider; çok büyükse fare beklemesin diye hiç gönderilmez.
            var paths = files.Where(path => File.Exists(path) || Directory.Exists(path)).ToList();
            if (paths.Count == 0)
                return;
            var all = await Task.Run(() => paths
                .SelectMany(path => File.Exists(path) ? [path] : ComputerPeers.FilesIn(path, "").Select(file => file.Path))
                .Take(MaxCrossingFiles + 1)
                .ToList());
            if (all.Count > MaxCrossingFiles || all.Sum(path => new FileInfo(path).Length) > MaxCrossingBytes)
            {
                PeerHint("Pano geçmedi", "Panodakiler fare geçişiyle taşınmayacak kadar çok ya da büyük. Bilgisayarlar bölümündeki Dosya gönder ya da Klasör gönder'i kullanın.");
                return;
            }

            var (remote, _, failure) = await ComputerPeers.SendItemsAsync(peer, paths);
            if (failure != null)
            {
                PeerHint("Pano geçmedi", failure);
                return;
            }
            if (remote.Count == 0)
                return;
            content = content with { Files = [.. remote] };
        }

        if (await _server.Peers.PushClipboardAsync(peer, content) is { } problem)
            PeerHint("Pano geçmedi", problem);
    }

    // Orada kopyalanan, fare dönünce burada yapıştırılabilsin.
    async Task PullClipboardFromAsync(PeerComputer peer)
    {
        var (content, failure) = await _server.Peers.FetchClipboardAsync(peer);
        if (failure != null)
        {
            PeerHint("Pano gelmedi", failure);
            return;
        }
        if (content == null)
            return;

        try
        {
            await Task.Run(() => ClipboardBridge.SetContent(content));
            // Gelen içerik tekrar oraya gönderilmesin.
            _pushedClipboard[peer.Fingerprint] = ClipboardBridge.Sequence;
        }
        catch (Exception e) when (e is ExternalException or ArgumentException)
        {
            PeerHint("Pano gelmedi", "Pano şu an başka bir program tarafından kullanılıyor.");
        }
    }

    async Task SendDroppedAsync(PeerComputer peer, string[] paths)
    {
        var failure = await SendItemsWithNoticeAsync(peer, paths, null);
        _tray.ShowHint(failure == null ? $"{peer.Name} bilgisayarına gönderildi" : "Gönderilemedi", Limit(failure ?? "Orada İndirilenler klasöründe.", MaxHintText));
    }

    // Dosya ve klasörleri gönderir; bitince iki tarafın yazışmasına ne gittiği yazılır. Başarısızsa nedeni döner.
    async Task<string?> SendItemsWithNoticeAsync(PeerComputer peer, IReadOnlyList<string> paths, IProgress<string>? progress)
    {
        var (_, count, failure) = await ComputerPeers.SendItemsAsync(peer, paths, progress);
        if (count == 0)
            return failure ?? "Gönderilecek dosya yok; boş klasörler gönderilmez.";

        var folders = paths.Where(Directory.Exists).Select(path => Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar))).ToList();
        var notice = folders.Count > 0
            ? $"Klasör gönderildi: {string.Join(", ", folders)} ({count} dosya)"
            : count == 1 ? $"Dosya gönderildi: {Path.GetFileName(paths[0])}" : $"{count} dosya gönderildi";
        await _server.Peers.SendMessageAsync(peer, failure == null ? notice : $"{notice}, yarıda kaldı");
        return failure;
    }

    async void OnSendPeerFolder(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is not { } peer)
            return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = $"{peer.Name} bilgisayarına gönderilecek klasör", Multiselect = true };
        if (dialog.ShowDialog(this) != true)
            return;

        var progress = new Progress<string>(text => PeerResult.Text = text);
        var failure = await SendItemsWithNoticeAsync(peer, dialog.FolderNames, progress);
        PeerResult.Text = failure ?? $"Gönderildi. {peer.Name} bilgisayarında İndirilenler klasöründe.";
    }

    void OnBrowsePeerFiles(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is { } peer)
            OpenPeerWindow($"dosya-{peer.Fingerprint}", () => new PeerFilesWindow(peer, _server.Peers));
    }

    // Paylaşılan klasörler. Diskin tamamı ya da Windows klasörü seçilirse önce sorulur.
    void ShowSharedFolders()
    {
        _shares = [.. _settings.SharedFolders];
        SharedFolderList.ItemsSource = _shares;
    }

    void OnAddSharedFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Diğer bilgisayarlarla paylaşılacak klasör" };
        if (dialog.ShowDialog(this) != true)
            return;

        var path = Path.GetFullPath(dialog.FolderName);
        if (Elevation.Guards(path))
        {
            MessageBox.Show(this, Elevation.GuardedMessage, AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var broad = Path.GetPathRoot(path)?.TrimEnd('\\') == path.TrimEnd('\\')
            || path.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path.TrimEnd('\\'), profile.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        if (broad && MessageBox.Show(this,
                $"{path} çok geniş bir klasör: içindeki her şeyi diğer bilgisayarlar görüp indirebilir. Yine de paylaşılsın mı?",
                AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        if (_settings.SharedFolders.Any(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase)))
            return;

        var name = Path.GetFileName(path.TrimEnd('\\'));
        _settings.SharedFolders.Add(new SharedFolder(Guid.NewGuid().ToString("N"), name.Length > 0 ? name : path, path));
        _settings.Save();
        ShowSharedFolders();
    }

    // Paylaşmak sadece görüp indirmeye izin verir; içine dosya atılması ayrıca açılır.
    void OnSharedFolderWritableChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string id } box)
            return;
        var index = _settings.SharedFolders.FindIndex(s => s.Id == id);
        if (index < 0)
            return;
        _settings.SharedFolders[index] = _settings.SharedFolders[index] with { Writable = box.IsChecked == true };
        _settings.Save();
        ShowSharedFolders();
    }

    void OnRemoveSharedFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id })
            return;
        _settings.SharedFolders.RemoveAll(s => s.Id == id);
        _settings.Save();
        ShowSharedFolders();
    }

    void ShowGuests()
    {
        var labels = _server.Peers.Guests.Labels;
        _guestBanner.Update(labels, _server.Peers.Guests.CutAll);
        if (labels.Count > 0 && !_guestsShown)
            _tray.ShowHint("Bilgisayarınız izleniyor", string.Join(", ", labels));
        _guestsShown = labels.Count > 0;
    }

    void ShowFoundPeers()
    {
        var discovery = _server.Discovery;
        var on = discovery.Enabled;
        var known = _server.Peers.Computers.Select(peer => peer.Fingerprint).ToHashSet();
        var rows = on
            ? discovery.Found.Select(computer => known.Contains(computer.Fingerprint)
                ? new FoundPeerRow(computer.Name, computer.Host, "Eklendi", false, computer)
                : new FoundPeerRow(computer.Name, computer.Host, "Bağlantı isteği gönder", !_pairing, computer)).ToList()
            : [];
        FoundPeers.ItemsSource = rows;
        PeerDiscoveryNote.Text = discovery.Error ?? (on, rows.Count) switch
        {
            (false, _) => "Arama kapalı. Açınca bu ağda aramayı açmış Köprü'ler burada görünür, siz de onlarda görünürsünüz.",
            (true, 0) => "Aranıyor… Öbür bilgisayarda da Köprü'de Bilgisayarlar bölümünden aramayı açın.",
            _ => "İstek gönderin; öbür bilgisayarda onaylanınca iki tarafın listesine de eklenir.",
        };
    }

    void OnPeerDiscoveryChanged(object sender, RoutedEventArgs e)
    {
        _settings.PeerDiscovery = PeerDiscoveryBox.IsChecked == true;
        _server.Permissions.PeerDiscovery = _settings.PeerDiscovery;
        _settings.Save();
        _server.Discovery.SetEnabled(_settings.PeerMessaging && _settings.PeerDiscovery);
        ShowFoundPeers();
    }

    void OnPeerPermissionChanged(object sender, RoutedEventArgs e)
    {
        _settings.PeerInput = PeerInputBox.IsChecked == true;
        _settings.PeerScreen = PeerScreenBox.IsChecked == true;
        _settings.PeerManage = PeerManageBox.IsChecked == true;
        _server.Permissions.PeerInput = _settings.PeerInput;
        _server.Permissions.PeerScreen = _settings.PeerScreen;
        _server.Permissions.PeerManage = _settings.PeerManage;
        _settings.Save();
        // İzin kapatılınca ekranı izleyenler hemen kesilir.
        if (!_settings.PeerScreen)
            _server.Peers.Guests.CutAll();
    }

    // Bağlantı izni açılıp kapanınca arama ve fare geçişi de ona uyar.
    void ApplyPeerAllowance()
    {
        _server.Discovery.SetEnabled(_settings.PeerMessaging && _settings.PeerDiscovery);
        if (!_settings.PeerMessaging)
            _server.Peers.Guests.CutAll();
        ApplyPeerLayout();
        ShowFoundPeers();
    }

    void OnPeerEdgeModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || PeerEdgeModePicker.SelectedItem is not ComboBoxItem { Tag: string mode })
            return;
        _settings.PeerEdgeMode = mode;
        _settings.Save();
        ApplyPeerMouseSettings();
    }

    void OnPeerMouseSettingChanged(object sender, RoutedEventArgs e)
    {
        _settings.PeerClipboardSync = PeerClipboardSyncBox.IsChecked == true;
        _server.Permissions.PeerClipboardSync = _settings.PeerClipboardSync;
        _settings.PeerSkipFullscreen = PeerSkipFullscreenBox.IsChecked == true;
        _settings.PeerKeepAwake = PeerKeepAwakeBox.IsChecked == true;
        _settings.PeerLockTogether = PeerLockTogetherBox.IsChecked == true;
        _settings.PeerTypeBoth = PeerTypeBothBox.IsChecked == true;
        _settings.PeerWrap = PeerWrapBox.IsChecked == true;
        _settings.Save();
        ApplyPeerMouseSettings();
    }

    // Seçili bilgisayarın ses düğmesi.
    void ShowSelectedPeerTools()
    {
        var peer = SelectedPeer;
        PeerListenButton.Content = _listening != null && _listening.Fingerprint == peer?.Fingerprint ? "Dinlemeyi durdur" : "Sesini dinle";
    }

    void OnViewPeerScreen(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is { } peer)
            OpenPeerWindow($"ekran-{peer.Fingerprint}", () => new PeerScreenWindow(peer, _server.Peers));
    }

    void OnManagePeer(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is { } peer)
            OpenPeerWindow($"yonet-{peer.Fingerprint}", () => new PeerManageWindow(peer, mac => RememberMac(peer, mac)));
    }

    void OpenPeerWindow(string key, Func<Window> create)
    {
        if (!_peerWindows.TryGetValue(key, out var window))
        {
            window = create();
            window.Closed += (_, _) => _peerWindows.Remove(key);
            _peerWindows[key] = window;
            window.Show();
        }
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    void RememberMac(PeerComputer peer, string mac)
    {
        if (_settings.PeerMacs.GetValueOrDefault(peer.Fingerprint) == mac)
            return;
        _settings.PeerMacs[peer.Fingerprint] = mac;
        _settings.Save();
    }

    // Ağ kartı adresi bilgisayar açıkken bir kez öğrenilir; kapalıyken uyandırmak için gerekir.
    async Task LearnMacAsync(PeerComputer peer)
    {
        if (_settings.PeerMacs.ContainsKey(peer.Fingerprint))
            return;
        var (link, _) = await PeerLink.ConnectAsync(peer);
        if (link == null)
            return;
        using (link)
        {
            if (await link.RequestAsync("list") is { } list && list.TryGetProperty("mac", out var mac) && mac.GetString() is { Length: 12 } address)
                RememberMac(peer, address);
        }
    }

    async void OnListenPeer(object sender, RoutedEventArgs e)
    {
        if (_peerAudio != null)
        {
            StopListening();
            return;
        }
        if (SelectedPeer is not { } peer)
            return;

        PeerListenButton.IsEnabled = false;
        PeerResult.Text = "Ses isteniyor…";
        var (audio, failure) = await PeerAudio.StartAsync(peer, _server.Peers.OwnName);
        PeerListenButton.IsEnabled = true;
        PeerResult.Text = failure ?? $"{peer.Name} bilgisayarının sesi burada çalıyor.";
        if (audio == null)
            return;

        _peerAudio = audio;
        _listening = peer;
        audio.Stopped += () => Dispatcher.BeginInvoke(() =>
        {
            if (_peerAudio != audio)
                return;
            StopListening();
            PeerResult.Text = $"{peer.Name} ile ses bağlantısı kesildi.";
        });
        ShowSelectedPeerTools();
    }

    void StopListening()
    {
        _peerAudio?.Dispose();
        _peerAudio = null;
        _listening = null;
        PeerResult.Text = "";
        ShowSelectedPeerTools();
    }

    void OnWakePeer(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is not { } peer)
            return;
        if (_settings.PeerMacs.GetValueOrDefault(peer.Fingerprint) is not { } mac)
        {
            PeerResult.Text = $"{peer.Name} bilgisayarının ağ kartı adresi henüz bilinmiyor. Bilgisayar bir kez açıkken burada seçilince öğrenilir.";
            return;
        }
        PeerResult.Text = WakeOnLan.Send(mac)
            ? $"Uyandırma isteği gönderildi. {peer.Name} bilgisayarının BIOS'unda ve ağ kartında ağdan uyanma açık olmalı; kablosuz bağlantıda çoğu bilgisayar uyanmaz."
            : "Uyandırma isteği gönderilemedi. Bu bilgisayar ağa bağlı mı?";
    }

    // Öbür bilgisayarda "Bağlantı isteği gönder"e basıldı: burada sorulur. Sayı iki ekranda da aynı olmalı.
    Task<bool> AskPairAsync(PairRequest request, CancellationToken dismissed) =>
        AskApprovalAsync(
            "Bağlantı isteği",
            $"{request.Name} bu bilgisayara bağlanmak istiyor.",
            request.Code,
            $"İsteğin geldiği adres: {request.Address}",
            () => SameNameWarning(request.Name, request.Fingerprint, null),
            "Kabul etmeden önce bu sayının öbür bilgisayarda da göründüğünü kontrol edin. İsteği siz göndermediyseniz reddedin: kabul edilen bilgisayar, izin verdiğiniz her şeyi yapabilir.",
            "Kabul et",
            dismissed);

    // Ağda bulunan telefon kod okutmadan eşleşmek istiyor (bkz. PhonePairing).
    Task<bool> AskPhonePairAsync(PhonePairRequest request, CancellationToken dismissed) =>
        AskApprovalAsync(
            "Telefon bağlanmak istiyor",
            $"{request.Name} bu bilgisayara bağlanmak istiyor.",
            request.Code,
            $"İsteğin geldiği adres: {request.Address}",
            () => SameNameWarning(request.Name, null, null),
            "Telefonda da aynı sayı görünmeli. İsteği siz göndermediyseniz ya da sayı farklıysa reddedin: kabul edilen telefon, Köprü'de izin verdiğiniz her şeyi yapabilir.",
            "İzin ver",
            dismissed);

    // Bağlanmak isteyen cihaz için onay penceresi (telefon, bilgisayar, Bluetooth cihazı). Varsayılan ve odaktaki düğme
    // Reddet; İzin ver ilk 2 saniye basılamaz; pencere öne çıkar ama klavye odağını almaz: o an yazılan Enter ya da
    // boşluk isteği kabul etmesin. dismissed iptal edilince (isteyen vazgeçti, süre doldu) pencere kapanır, reddedilmiş sayılır.
    Task<bool> AskApprovalAsync(
        string title, string message, string? number, string source, Func<string?> warning, string note, string acceptText, CancellationToken dismissed) =>
        Dispatcher.InvokeAsync(() =>
        {
            var answer = new TaskCompletionSource<bool>();
            var dialog = PairWindow(title, message, number, note, source, warning());
            dialog.Window.ShowActivated = false;
            dialog.Status.Text = "";
            dialog.Secondary.Content = "Reddet";
            dialog.Secondary.IsDefault = true;
            dialog.Primary.Content = acceptText;
            dialog.Primary.IsDefault = false;
            dialog.Primary.IsEnabled = false;
            FocusManager.SetFocusedElement(dialog.Window, dialog.Secondary);
            dialog.Secondary.Click += (_, _) => dialog.Window.Close();
            dialog.Primary.Click += (_, _) =>
            {
                answer.TrySetResult(true);
                dialog.Window.Close();
            };
            var unlock = new DispatcherTimer { Interval = ApprovalDelay };
            unlock.Tick += (_, _) =>
            {
                unlock.Stop();
                dialog.Primary.IsEnabled = true;
            };
            dialog.Window.Closed += (_, _) =>
            {
                unlock.Stop();
                answer.TrySetResult(false);
            };
            dismissed.Register(() => Dispatcher.BeginInvoke(dialog.Window.Close));
            dialog.Window.Show();
            unlock.Start();
            _tray.ShowHint(title, Limit(message, MaxHintText));
            return answer.Task;
        }).Task.Unwrap();

    // İzin ver düğmesi pencere açıldıktan bu kadar sonra basılabilir: yazarken açılan pencerede yanlışlıkla basılmasın.
    static readonly TimeSpan ApprovalDelay = TimeSpan.FromSeconds(2);

    // Ağdan gelen ad, eşleşmiş bir cihazın adıyla aynıysa uyarılır: ad herkesin seçebildiği bir şeydir, kimlik değildir.
    // fingerprint ve address, isteyenin kendisi zaten eşleşmişse (yeniden eşleşme) onu saymamak için.
    string? SameNameWarning(string name, string? fingerprint, string? address)
    {
        var taken = _server.Peers.Computers.Any(peer => peer.Fingerprint != fingerprint && SameName(peer.Name, name))
            || _settings.BluetoothDevices.Any(device => device.Address != address && SameName(device.Name, name));
        return taken
            ? $"Dikkat: eşleşmiş bir cihazın adı da \"{name}\". Bu istek o cihazdan gelmeyebilir; ada güvenmeyin, adresi ve sayıyı kontrol edin."
            : null;
    }

    static bool SameName(string first, string second) =>
        string.Equals(PairCode.CleanName(first), PairCode.CleanName(second), StringComparison.CurrentCultureIgnoreCase);

    async void OnRequestPeer(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FoundComputer target } || _pairing)
            return;

        _pairing = true;
        ShowFoundPeers();
        var confirmed = new TaskCompletionSource<bool>();
        var cancel = new CancellationTokenSource();
        var accepted = false;
        var dialog = PairWindow(
            "Bağlantı isteği",
            $"{target.Name} bilgisayarına istek gönderiliyor.",
            null,
            "Sayı çıkınca öbür bilgisayarda açılan pencerede de aynı sayı görünmeli. Aynıysa orada Kabul et'e, burada Sayılar aynı'ya basın; farklıysa Vazgeç'e basın.");
        dialog.Status.Text = "Öbür bilgisayara bağlanılıyor…";
        dialog.Secondary.Content = "Vazgeç";
        dialog.Primary.Content = "Sayılar aynı";
        dialog.Primary.IsDefault = false;
        dialog.Primary.IsEnabled = false;
        dialog.Secondary.Click += (_, _) => dialog.Window.Close();
        dialog.Primary.Click += (_, _) =>
        {
            confirmed.TrySetResult(true);
            dialog.Primary.IsEnabled = false;
            dialog.Status.Text = accepted ? "Eşleştiriliyor…" : "Öbür bilgisayarın onayı bekleniyor…";
        };
        dialog.Window.Closed += (_, _) =>
        {
            confirmed.TrySetResult(false);
            cancel.Cancel();
        };
        dialog.Window.Show();

        // Sayı ancak öbür bilgisayarın rastgele değeri gelip buradaki açılınca gösterilir; ondan önce onaylanamaz.
        var failure = await _server.Peers.RequestPairAsync(
            target,
            number => Dispatcher.BeginInvoke(() =>
            {
                dialog.Number.Text = number;
                dialog.Number.Visibility = Visibility.Visible;
                dialog.Primary.IsEnabled = !confirmed.Task.IsCompleted;
                dialog.Status.Text = "Öbür bilgisayarın onayı bekleniyor…";
            }),
            confirmed.Task,
            () => Dispatcher.BeginInvoke(() =>
            {
                accepted = true;
                dialog.Status.Text = confirmed.Task.IsCompleted ? "Eşleştiriliyor…" : "Öbür bilgisayar kabul etti. Sayılar aynıysa Sayılar aynı'ya basın.";
            }),
            cancel.Token);
        dialog.Window.Close();
        _pairing = false;

        PeerAddResult.Text = failure ?? "";
        if (failure == null)
        {
            _addingPeer = false;
            ShowPeers();
            PeerPicker.SelectedItem = _server.Peers.Computers.FirstOrDefault(known => known.Fingerprint == target.Fingerprint);
            PeerResult.Text = $"{target.Name} eklendi.";
        }
        ShowFoundPeers();
    }

    // Eşleşme penceresinin parçaları: sayı (yoksa gizli), durum yazısı, ikinci (sol) ve birinci (sağ) düğme.
    sealed record PairDialog(Window Window, TextBlock Number, TextBlock Status, Button Secondary, Button Primary);

    // source: isteğin geldiği adres; warning: ad uyarısı. İkisi de varsa sayının altında görünür.
    PairDialog PairWindow(string title, string message, string? number, string note, string? source = null, string? warning = null)
    {
        var status = PeerLook.Note();
        status.Margin = new Thickness(0, 12, 0, 0);
        var secondary = new Button { Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var primary = new Button { Style = (Style)FindResource("PrimaryButton"), IsDefault = true };
        var shownNumber = new TextBlock
        {
            Text = number ?? "",
            FontSize = 40,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 16, 0, 12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = string.IsNullOrEmpty(number) ? Visibility.Collapsed : Visibility.Visible,
        };
        var content = new StackPanel { Margin = new Thickness(28, 22, 28, 22), MaxWidth = 440 };
        content.Children.Add(new TextBlock { Text = message, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(shownNumber);
        if (source != null)
        {
            var address = PeerLook.Note(source);
            address.Margin = new Thickness(0, 0, 0, 8);
            content.Children.Add(address);
        }
        if (warning != null)
        {
            var caution = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
            caution.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
            content.Children.Add(caution);
        }
        content.Children.Add(PeerLook.Note(note));
        content.Children.Add(status);
        content.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
            Children = { secondary, primary },
        });
        var window = new Window
        {
            Title = title,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = content,
        };
        PeerLook.Apply(window);
        return new PairDialog(window, shownNumber, status, secondary, primary);
    }
}

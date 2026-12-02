using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

// Bilgisayarlar bölümündeki bir mesaj.
sealed record PeerMessageRow(string Text, string Time, bool Mine);

// Pencerenin diğer bilgisayarlarla ilgili bölümü: kod alışverişi, mesaj, pano, dosya.
sealed partial class MainWindow
{
    static readonly TimeSpan PeerCheckInterval = TimeSpan.FromSeconds(10);

    int _shownPeers = -1;
    bool _addingPeer;
    bool _checkingPeer;

    void SetUpPeers()
    {
        OwnPeerCode.Text = _server.Peers.OwnCode;
        ShowPeerAreas();

        _server.Peers.MessageReceived += (peer, text) => Dispatcher.BeginInvoke(() =>
            _tray.ShowHint(Limit(peer.Name, MaxHintTitle), Limit(text, MaxHintText)));

        // 4.33'ten önceki eşleşmeler artık çalışmıyor: kullanıcı yeniden eşleşsin diye bir kez söylenir.
        if (_server.Peers.Computers.Any(peer => peer.Outdated))
            _tray.ShowHint("Bilgisayarlarla yeniden eşleşin", "Güvenlik güncellemesiyle bilgisayarlar arası eşleşme değişti. Bilgisayarlar bölümünde eski eşleşmeleri silip yeniden ekleyin.");

        // Karşı bilgisayar açık mı? Sadece bu bölüm görünürken sorulur.
        var check = new DispatcherTimer { Interval = PeerCheckInterval };
        check.Tick += (_, _) => _ = CheckSelectedPeerAsync();
        check.Start();

        SetUpComputers();
    }

    PeerComputer? SelectedPeer => PeerPicker.SelectedItem as PeerComputer;

    void UpdatePeerState()
    {
        if (_server.Peers.Version != _shownPeers)
            ShowPeers();
    }

    void ShowPeers()
    {
        var hub = _server.Peers;
        _shownPeers = hub.Version;
        // Koddaki davet anahtarı tek kullanımlık: biri kullanınca yeni kod gösterilir.
        OwnPeerCode.Text = hub.OwnCode;

        var peers = hub.Computers;
        var selected = SelectedPeer?.Fingerprint;
        _refreshing = true;
        PeerPicker.ItemsSource = peers;
        PeerPicker.SelectedItem = peers.FirstOrDefault(peer => peer.Fingerprint == selected) ?? peers.FirstOrDefault();
        _refreshing = false;

        ShowPeerAreas();
        ShowPeerMessages();
        ApplyPeerLayout();
        ShowFoundPeers();
        ShowSelectedPeerTools();
        DrawLayout();
    }

    void ShowPeerAreas()
    {
        var allowed = PeerAllowBox.IsChecked == true;
        var hasPeers = _server.Peers.Computers.Count > 0;
        PeerPermissions.IsEnabled = allowed;
        PeerSetup.Visibility = allowed && (_addingPeer || !hasPeers) ? Visibility.Visible : Visibility.Collapsed;
        PeerConversation.Visibility = allowed && hasPeers ? Visibility.Visible : Visibility.Collapsed;
    }

    void ShowPeerMessages()
    {
        var rows = SelectedPeer is { } peer
            ? _server.Peers.MessagesWith(peer.Fingerprint).Select(ToPeerRow).ToList()
            : [];
        PeerMessages.ItemsSource = rows;
        PeerMessagesEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PeerMessagesScroll.ScrollToEnd();
    }

    static PeerMessageRow ToPeerRow(PeerMessage message)
    {
        var time = message.Time.Date == DateTime.Today
            ? message.Time.ToString("HH:mm", Turkish)
            : message.Time.ToString("d MMM HH:mm", Turkish);
        return new PeerMessageRow(message.Text, time, message.Mine);
    }

    async Task CheckSelectedPeerAsync()
    {
        if (_checkingPeer || !IsVisible || PeersPage.Visibility != Visibility.Visible || SelectedPeer is not { } peer)
            return;
        if (peer.Outdated)
        {
            PeerState.Text = "Yeniden eşleşin";
            PeerResult.Text = ComputerPeers.OutdatedMessage;
            return;
        }

        _checkingPeer = true;
        var reachable = await _server.Peers.IsReachableAsync(peer);
        _checkingPeer = false;
        if (SelectedPeer == peer)
            ShowPeerReachable(reachable);
        if (reachable)
            await LearnMacAsync(peer);
    }

    void ShowPeerReachable(bool? reachable)
    {
        PeerState.Text = reachable switch
        {
            true => "Çevrimiçi",
            false => "Ulaşılamıyor",
            null => "",
        };
        PeerDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, reachable == true ? "SystemFillColorSuccessBrush" : "TextFillColorTertiaryBrush");
    }

    void OnPeerAllowChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.PeerMessaging = PeerAllowBox.IsChecked == true;
        _server.Permissions.PeerMessaging = _settings.PeerMessaging;
        _settings.Save();
        ShowPeerAreas();
        ApplyPeerAllowance();
    }

    async void OnCopyPeerCode(object sender, RoutedEventArgs e)
    {
        Clipboard.SetDataObject(_server.Peers.OwnCode, copy: true);
        CopyPeerCodeButton.Content = "Kopyalandı";
        await Task.Delay(1500);
        CopyPeerCodeButton.Content = "Kodu kopyala";
    }

    async void OnAddPeer(object sender, RoutedEventArgs e)
    {
        var peer = PeerComputer.Parse(PeerCodeBox.Text);
        if (peer == null)
        {
            PeerAddResult.Text = "Bu bir Köprü kodu değil. Diğer bilgisayardaki kodu olduğu gibi yapıştırın.";
            return;
        }
        if (peer.Fingerprint == _server.Peers.OwnFingerprint)
        {
            PeerAddResult.Text = "Bu, bu bilgisayarın kendi kodu. Diğer bilgisayarın kodunu yapıştırın.";
            return;
        }

        PeerAddButton.IsEnabled = false;
        PeerAddResult.Text = "Bağlanılıyor…";
        var failure = await _server.Peers.AddAsync(peer);
        PeerAddButton.IsEnabled = true;
        if (failure != null)
        {
            PeerAddResult.Text = failure;
            return;
        }

        PeerCodeBox.Text = "";
        PeerAddResult.Text = "";
        _addingPeer = false;
        ShowPeers();
        PeerPicker.SelectedItem = _server.Peers.Computers.FirstOrDefault(known => known.Fingerprint == peer.Fingerprint);
        ShowPeerReachable(true);
    }

    void OnToggleAddPeer(object sender, RoutedEventArgs e)
    {
        _addingPeer = !_addingPeer;
        ShowPeerAreas();
    }

    void OnPeerPicked(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_refreshing)
            return;
        PeerResult.Text = "";
        ShowPeerReachable(null);
        ShowPeerMessages();
        ShowSelectedPeerTools();
        _ = CheckSelectedPeerAsync();
    }

    void OnRemovePeer(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is not { } peer)
            return;
        var answer = MessageBox.Show(
            this, $"{peer.Name} listeden ve yazışmaları silinsin mi? Ona verilen anahtar da silinir, buraya açık bağlantıları kesilir. Yeniden eklemek için yeniden eşleşmeniz gerekir.",
            AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        ForgetPeer(peer.Fingerprint);
        _server.Peers.Remove(peer.Fingerprint);
        SaveLayout();
    }

    // Silinen bilgisayarın buradaki izleri: uyandırma adresi, düzendeki yeri, açık pencereleri ve dinlenen sesi.
    void ForgetPeer(string fingerprint)
    {
        _settings.PeerMacs.Remove(fingerprint);
        _settings.PeerLayout.RemoveAll(entry => entry.Fingerprint == fingerprint);
        foreach (var window in _peerWindows.Where(entry => entry.Key.EndsWith(fingerprint, StringComparison.Ordinal)).Select(entry => entry.Value).ToList())
            window.Close();
        if (_listening?.Fingerprint == fingerprint)
            StopListening();
    }

    void OnPeerMessageKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        OnSendPeerMessage(sender, e);
    }

    async void OnSendPeerMessage(object sender, RoutedEventArgs e)
    {
        var text = PeerMessageBox.Text.Trim();
        if (SelectedPeer is not { } peer || text.Length == 0)
            return;

        PeerMessageBox.Text = "";
        var failure = await _server.Peers.SendMessageAsync(peer, text);
        PeerResult.Text = failure ?? "";
        if (failure != null)
            PeerMessageBox.Text = text;
    }

    async void OnSendPeerClipboard(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is not { } peer)
            return;

        var text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        if (text.Length == 0)
        {
            PeerResult.Text = "Panoda gönderilecek metin yok.";
            return;
        }
        PeerResult.Text = await _server.Peers.SendClipboardAsync(peer, text) ?? "";
    }

    async void OnSendPeerFile(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is not { } peer)
            return;

        var dialog = new OpenFileDialog { Title = $"{peer.Name} bilgisayarına gönderilecek dosyalar", Multiselect = true };
        if (dialog.ShowDialog(this) != true)
            return;

        foreach (var file in dialog.FileNames)
        {
            PeerResult.Text = $"{System.IO.Path.GetFileName(file)} gönderiliyor…";
            if (await _server.Peers.SendFileAsync(peer, file) is { } failure)
            {
                PeerResult.Text = failure;
                return;
            }
        }
        PeerResult.Text = "";
    }

    void OnCopyPeerMessage(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PeerMessageRow row })
            Clipboard.SetDataObject(row.Text, copy: true);
    }
}

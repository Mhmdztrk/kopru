using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using Microsoft.Win32;

// Bildirimler sekmesindeki bir satır.
sealed record NotificationRow(string App, string Title, string Text, string Time, string Day, string Initial, NotificationEntry Source);

// Pencerenin telefonla ilgili bölümleri: Telefon, Bildirimler ve Kısayollar, izinler, kayıt, fotoğraf, klasörler.
sealed partial class MainWindow
{
    const int MaxHintTitle = 60;
    const int MaxHintText = 200;

    // Telefon bağlanınca ekranda duran eski bildirimleri de yollar; onlar için uyarı çıkmaz, sadece geçmişe girer.
    static readonly TimeSpan FreshNotification = TimeSpan.FromMinutes(1);
    static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    static readonly TimeSpan ScreenshotDelay = TimeSpan.FromMilliseconds(300);

    int _shownHistory = -1;

    void SetUpPhoneFeatures()
    {
        ShortcutList.ItemsSource = _settings.Shortcuts.ToList();
        ShowFolders();

        _server.Companion.NotificationReceived += notification => Dispatcher.BeginInvoke(() =>
        {
            if (DateTime.Now - notification.Time > FreshNotification)
                return;
            var title = $"{notification.App}: {notification.Title}";
            _tray.ShowHint(Limit(title, MaxHintTitle), Limit(notification.Text, MaxHintText));
        });

        _server.Files.FileReceived += path => Dispatcher.BeginInvoke(() =>
            _tray.ShowHint("Dosya alındı", Limit(Path.GetFileName(path), MaxHintText)));

        _server.Camera.PhotoSaved += path => Dispatcher.BeginInvoke(() =>
        {
            CameraResult.Text = $"Fotoğraf kaydedildi: {path}";
            _tray.ShowHint("Fotoğraf kaydedildi", Limit(Path.GetFileName(path), MaxHintText));
        });

        _server.Camera.PhotoFailed += folder => Dispatcher.BeginInvoke(() =>
        {
            CameraResult.Text = $"Fotoğraf kaydedilemedi, klasöre yazılamıyor: {folder}";
            _tray.ShowHint("Fotoğraf kaydedilemedi", Limit(folder, MaxHintText));
        });

        _server.Camera.VideoSaved += path => Dispatcher.BeginInvoke(() =>
        {
            CameraResult.Text = $"Video kaydedildi: {path}";
            _tray.ShowHint("Video kaydedildi", Limit(Path.GetFileName(path), MaxHintText));
        });

        _server.Camera.VideoFailed += folder => Dispatcher.BeginInvoke(() =>
        {
            CameraResult.Text = $"Video kaydedilemedi: {folder}";
            _tray.ShowHint("Video kaydedilemedi", Limit(folder, MaxHintText));
        });
    }

    static string Limit(string text, int length) =>
        text.Length <= length ? (text.Length == 0 ? " " : text) : text[..(length - 1)] + "…";

    void UpdatePhoneState()
    {
        var companion = _server.Companion;
        var status = companion.Status;
        SetText(PhoneState, companion.Connected ? $"Telefon {LinkName(companion.Link)} ile bağlı" : "Telefon bağlı değil");
        SetText(PhoneDetail, status switch
        {
            null when companion.Connected => "Durum bilgisi bekleniyor…",
            null => "Telefondaki uygulamada Bağlan'a basın.",
            _ => $"Pil %{status.Battery}{(status.Charging ? ", şarj oluyor" : "")}  ·  {status.Network}{SignalText(status.Signal)}",
        });
        RingButton.IsEnabled = companion.Connected;
        StopRingButton.IsEnabled = companion.Connected;
        SendClipboardButton.IsEnabled = companion.Connected;
        SendFileButton.IsEnabled = companion.Connected;

        var muted = _server.Voice.Muted;
        var showIndicator = muted && _settings.MuteIndicator;
        if (showIndicator && _indicator == null)
        {
            _indicator = new MuteIndicator();
            _indicator.Show();
        }
        else if (!showIndicator && _indicator != null)
        {
            _indicator.Close();
            _indicator = null;
        }

        var recording = _server.Voice.RecordingPath != null;
        var recordLabel = recording ? "Kaydı durdur" : "Kaydı başlat";
        if ((string)RecordButton.Content != recordLabel)
            RecordButton.Content = recordLabel;

        if (_server.Companion.History.Version != _shownHistory)
            ShowNotifications();
    }

    static string SignalText(int signal) => signal is >= 0 and <= 4 ? $"  ·  Sinyal {signal}/4" : "";

    void ShowNotifications()
    {
        var history = _server.Companion.History;
        _shownHistory = history.Version;

        var all = history.Items;
        var search = NotificationSearch.Text.Trim();
        var rows = all.Where(n => Matches(n, search)).Select(ToRow).ToList();

        var view = new ListCollectionView(rows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NotificationRow.Day)));
        NotificationList.ItemsSource = view;

        NotificationCount.Text = search.Length > 0
            ? $"{all.Count} bildirimden {rows.Count} tanesi"
            : all.Count > 0 ? $"{all.Count} bildirim" : "";
        NotificationEmpty.Text = all.Count == 0
            ? "Henüz bildirim yok.\nTelefondaki uygulamada Paylaş sekmesinden bildirim iznini, Ayarlar sekmesinden \"Bağlı kal\"ı açın. Telefon bağlanınca ekranında duran bildirimler de buraya gelir."
            : "Aramaya uyan bildirim yok.";
        NotificationEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static bool Matches(NotificationEntry notification, string search)
    {
        bool Has(string text) => Turkish.CompareInfo.IndexOf(text, search, CompareOptions.IgnoreCase) >= 0;
        return search.Length == 0 || Has(notification.App) || Has(notification.Title) || Has(notification.Text);
    }

    static NotificationRow ToRow(NotificationEntry notification)
    {
        var day = notification.Time.Date;
        var dayName = day == DateTime.Today ? "Bugün"
            : day == DateTime.Today.AddDays(-1) ? "Dün"
            : notification.Time.ToString("d MMMM yyyy", Turkish);
        var initial = StringInfo.GetNextTextElement(notification.App).ToUpper(Turkish);

        return new NotificationRow(
            notification.App,
            notification.Title,
            notification.Text,
            notification.Time.ToString("HH:mm", Turkish),
            dayName,
            initial.Length > 0 ? initial : "?",
            notification);
    }

    void OnNotificationSearchChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => ShowNotifications();

    void OnClearNotifications(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            this, "Bütün bildirim geçmişi silinsin mi? Bu geri alınamaz.", AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            _server.Companion.History.Clear();
    }

    void OnCopyNotification(object sender, RoutedEventArgs e)
    {
        if (NotificationList.SelectedItem is not NotificationRow row)
            return;
        var text = string.Join("\n", new[] { row.Title, row.Text }.Where(part => part.Length > 0));
        Clipboard.SetDataObject(text, copy: true);
    }

    static SaveFolder FolderOf(object sender) => ((FrameworkElement)sender).Tag switch
    {
        "Pictures" => Folders.Pictures,
        "Music" => Folders.Music,
        "Videos" => Folders.Videos,
        "Screenshots" => Folders.Screenshots,
        _ => Folders.Downloads,
    };

    void ShowFolders()
    {
        DownloadsPath.Text = Folders.Downloads.Current;
        DownloadsReset.IsEnabled = Folders.Downloads.Chosen != null;
        PicturesPath.Text = Folders.Pictures.Current;
        PicturesReset.IsEnabled = Folders.Pictures.Chosen != null;
        MusicPath.Text = Folders.Music.Current;
        MusicReset.IsEnabled = Folders.Music.Chosen != null;
        VideosPath.Text = Folders.Videos.Current;
        VideosReset.IsEnabled = Folders.Videos.Chosen != null;
        ScreenshotsPath.Text = Folders.Screenshots.Current;
        ScreenshotsReset.IsEnabled = Folders.Screenshots.Chosen != null;
    }

    void SaveFolderChoice(SaveFolder folder, string? path)
    {
        folder.Chosen = path;
        Folders.Store(_settings);
        _settings.Save();
        ShowFolders();
    }

    void OnChooseFolder(object sender, RoutedEventArgs e)
    {
        var folder = FolderOf(sender);
        var dialog = new OpenFolderDialog { Title = "Kayıtların gideceği klasörü seçin" };
        if (Directory.Exists(folder.Current))
            dialog.InitialDirectory = folder.Current;
        if (dialog.ShowDialog(this) != true)
            return;

        if (!SaveFolder.IsWritable(dialog.FolderName))
        {
            FolderResult.Text = $"{dialog.FolderName} klasörüne yazılamıyor. Başka bir klasör seçin.";
            return;
        }

        SaveFolderChoice(folder, dialog.FolderName);
        FolderResult.Text = "Yeni kayıtlar bu klasöre gidecek. Eski dosyalar olduğu yerde kalır.";
    }

    void OnResetFolder(object sender, RoutedEventArgs e)
    {
        SaveFolderChoice(FolderOf(sender), null);
        FolderResult.Text = "Yeni kayıtlar varsayılan klasöre gidecek. Eski dosyalar olduğu yerde kalır.";
    }

    void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var folder = FolderOf(sender);
        try
        {
            Open(folder.Prepare());
            FolderResult.Text = "";
        }
        catch (Exception error) when (SaveFolder.IsWriteFailure(error))
        {
            FolderResult.Text = $"{folder.Current} klasörü açılamadı.";
        }
    }

    async void OnRingClicked(object sender, RoutedEventArgs e) => await _server.Companion.RingAsync();

    async void OnStopRingClicked(object sender, RoutedEventArgs e) => await _server.Companion.StopRingAsync();

    async void OnSendClipboardClicked(object sender, RoutedEventArgs e)
    {
        var text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        if (text.Length == 0)
        {
            PhoneResult.Text = "Panoda gönderilecek metin yok.";
            return;
        }
        var sent = await _server.Companion.PushClipboardAsync(text);
        PhoneResult.Text = sent ? "Pano telefona gönderildi." : "Telefona ulaşılamadı.";
    }

    async void OnSendFileClicked(object sender, RoutedEventArgs e)
    {
        if (!_server.Permissions.FileSharing)
        {
            PhoneResult.Text = "Önce Ayarlar sekmesinde dosya alışverişine izin verin.";
            return;
        }

        var dialog = new OpenFileDialog { Title = "Telefona gönderilecek dosya" };
        if (dialog.ShowDialog(this) != true)
            return;

        var sent = await _server.Files.OfferAsync(dialog.FileName);
        PhoneResult.Text = sent
            ? $"{Path.GetFileName(dialog.FileName)} telefona gönderiliyor."
            : "Telefona ulaşılamadı.";
    }

    void OnRecordClicked(object sender, RoutedEventArgs e)
    {
        if (_server.Voice.RecordingPath == null)
        {
            try
            {
                _server.Voice.StartRecording();
                RecordResult.Text = "Kayıt yapılıyor. Telefondan gelen ses dosyaya yazılıyor.";
            }
            catch (Exception error) when (SaveFolder.IsWriteFailure(error))
            {
                RecordResult.Text = $"Kayıt başlatılamadı, klasöre yazılamıyor: {Folders.Music.Current}";
            }
            return;
        }

        var path = _server.Voice.StopRecording();
        RecordResult.Text = $"Kaydedildi: {path}";
    }

    void OnTakePhotoClicked(object sender, RoutedEventArgs e)
    {
        if (!_server.Camera.Status.Connected)
        {
            CameraResult.Text = "Önce telefondan kamerayı başlatın.";
            return;
        }
        _server.Camera.TakePhoto();
    }

    async void OnVideoClicked(object sender, RoutedEventArgs e)
    {
        if (_server.Camera.IsRecording)
        {
            VideoButton.IsEnabled = false;
            CameraResult.Text = "Video tamamlanıyor…";
            await _server.Camera.StopRecordingAsync();
            VideoButton.IsEnabled = true;
            return;
        }

        if (!_server.Camera.Status.Connected)
        {
            CameraResult.Text = "Önce telefondan kamerayı başlatın.";
            return;
        }

        CameraResult.Text = "";
        await _server.Camera.StartRecordingAsync();
    }

    async void OnScreenshotClicked(object sender, RoutedEventArgs e)
    {
        Hide();
        // Pencerenin ekrandan silinmesi için kısa süre beklenir, yoksa görüntüye girer.
        await Task.Delay(ScreenshotDelay);
        try
        {
            ScreenshotResult.Text = $"Kaydedildi: {ScreenShare.SaveScreenshot()}";
        }
        catch (Exception error) when (SaveFolder.IsWriteFailure(error) || error is System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
        {
            ScreenshotResult.Text = $"Ekran görüntüsü kaydedilemedi: {Folders.Screenshots.Current}";
        }
        ShowFromTray();
    }

    void OnMirrorChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.MirrorCamera = MirrorBox.IsChecked == true;
        _server.Camera.Mirror = _settings.MirrorCamera;
        _settings.Save();
    }

    void OnScreenChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.ScreenSharing = ScreenBox.IsChecked == true;
        _server.Permissions.ScreenSharing = _settings.ScreenSharing;
        _settings.Save();
    }

    void OnFileChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.FileSharing = FileBox.IsChecked == true;
        _server.Permissions.FileSharing = _settings.FileSharing;
        _settings.Save();
    }

    void OnNotifyChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.ShowNotifications = NotifyBox.IsChecked == true;
        _server.Permissions.ShowNotifications = _settings.ShowNotifications;
        _settings.Save();
    }

    async void OnComputerNotifyChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;

        var share = ComputerNotifyBox.IsChecked == true;
        ComputerNotifyResult.Text = "";
        if (share && !await ComputerNotifications.RequestAccessAsync())
        {
            share = false;
            _refreshing = true;
            ComputerNotifyBox.IsChecked = false;
            _refreshing = false;
            ComputerNotifyResult.Text = "Windows izin vermedi. Windows Ayarları > Gizlilik ve güvenlik > Bildirimler bölümünden programların bildirimlere erişimini açın.";
        }

        _settings.ShareComputerNotifications = share;
        _server.Permissions.ShareComputerNotifications = share;
        _settings.Save();
    }

    void OnClearComputerNotifications(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            this, "Telefona gönderilen bilgisayar bildirimlerinin geçmişi silinsin mi? Bu geri alınamaz.", AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        _server.ComputerNotifications.History.Clear();
        ComputerNotifyResult.Text = "Geçmiş silindi.";
    }

    void OnIndicatorChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.MuteIndicator = IndicatorBox.IsChecked == true;
        _settings.Save();
    }

    void OnBrowseShortcut(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Program ya da dosya seçin" };
        if (dialog.ShowDialog(this) != true)
            return;

        ShortcutTarget.Text = dialog.FileName;
        if (string.IsNullOrWhiteSpace(ShortcutName.Text))
            ShortcutName.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
    }

    void OnAddShortcut(object sender, RoutedEventArgs e)
    {
        var label = ShortcutName.Text.Trim();
        var target = ShortcutTarget.Text.Trim();
        if (label.Length == 0 || target.Length == 0)
        {
            ShortcutResult.Text = "Ad ve hedef gerekli.";
            return;
        }

        _settings.Shortcuts.Add(new ShortcutEntry(Guid.NewGuid().ToString("N"), label, target));
        ShortcutName.Text = "";
        ShortcutTarget.Text = "";
        ShortcutResult.Text = $"{label} eklendi.";
        ApplyShortcuts();
    }

    void OnRemoveShortcut(object sender, RoutedEventArgs e)
    {
        if (ShortcutList.SelectedItem is not ShortcutEntry shortcut)
        {
            ShortcutResult.Text = "Önce listeden bir kısayol seçin.";
            return;
        }

        _settings.Shortcuts.Remove(shortcut);
        ShortcutResult.Text = $"{shortcut.Label} silindi.";
        ApplyShortcuts();
    }

    void ApplyShortcuts()
    {
        ShortcutList.ItemsSource = _settings.Shortcuts.ToList();
        _server.Control.Shortcuts = _settings.Shortcuts.ToList();
        _settings.Save();
    }
}

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

// KDE Connect'ten alınan özellikler: otomatik pano, telefonda bağlantı açma, bilgisayarı çaldırma,
// bağlıyken ekranı açık tutma.
sealed partial class MainWindow
{
    const int ClipboardUpdate = 0x031D;
    const uint KeepDisplayOn = 0x80000000 | 0x00000002;
    const uint ReleaseDisplay = 0x80000000;

    // Şifre yöneticileri (Bitwarden, KeePass, 1Password) kopyaladıkları şifreyi bu biçimle işaretler.
    const string HiddenFromMonitors = "ExcludeClipboardContentFromMonitorProcessing";

    // Telefondan gelip panoya konan yazı tekrar telefona gönderilmesin.
    string? _clipboardFromPhone;
    bool _keepingAwake;
    Window? _alarmWindow;
    PhoneMediaState? _shownPhoneMedia;
    bool _showingPhoneVolume;
    MessagesWindow? _messagesWindow;
    PhoneMouse? _phoneMouse;
    PhoneFilesWindow? _phoneFilesWindow;

    void OnOpenPhoneFiles(object sender, RoutedEventArgs e)
    {
        if (_phoneFilesWindow == null)
        {
            _phoneFilesWindow = new PhoneFilesWindow(_server.Companion, _server.Files, _server.Permissions);
            _phoneFilesWindow.Closed += (_, _) => _phoneFilesWindow = null;
        }
        _phoneFilesWindow.Show();
        _phoneFilesWindow.Activate();
    }

    void OnUsePhoneClicked(object sender, RoutedEventArgs e)
    {
        if (!_server.Companion.Connected)
        {
            PhoneResult.Text = "Telefon bağlı değil.";
            return;
        }
        PhoneResult.Text = "Fare ve klavye telefonda. Telefonda Köprü'nün erişilebilirlik ayarı açık olmalı. Dönmek için Esc.";
        _phoneMouse?.Enter();
    }

    // Seçili bilgisayarın kısayolları bir menüde açılır; seçilen orada normal kullanıcı yetkisiyle çalışır.
    async void OnRunPeerShortcut(object sender, RoutedEventArgs e)
    {
        if (SelectedPeer is not { } peer)
            return;
        PeerResult.Text = "Kısayollar isteniyor…";
        var (shortcuts, failure) = await _server.Peers.ShortcutsOfAsync(peer);
        if (shortcuts == null)
        {
            PeerResult.Text = failure ?? "";
            return;
        }
        if (shortcuts.Count == 0)
        {
            PeerResult.Text = $"{peer.Name} bilgisayarında kısayol yok.";
            return;
        }

        PeerResult.Text = "";
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        foreach (var (id, label) in shortcuts)
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => PeerResult.Text = await _server.Peers.RunShortcutAsync(peer, id, label) ?? $"{label} çalıştırıldı.";
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void OnPeerCommandsChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.PeerCommands = PeerCommandsBox.IsChecked == true;
        _server.Permissions.PeerCommands = _settings.PeerCommands;
        _settings.Save();
    }

    void OnEdgeSwitchChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.EdgeSwitch = EdgeSwitchBox.IsChecked == true;
        if (_phoneMouse != null)
            _phoneMouse.EdgeSwitch = _settings.EdgeSwitch;
        _settings.Save();
    }

    void SetUpExtras(IntPtr handle)
    {
        AddClipboardFormatListener(handle);
        HwndSource.FromHwnd(handle)?.AddHook(ClipboardHook);

        _server.Companion.ClipboardReceived += text => Dispatcher.BeginInvoke(() =>
        {
            _clipboardFromPhone = text;
            try
            {
                Clipboard.SetDataObject(text, copy: true);
            }
            catch (ExternalException)
            {
                // Pano o an başka programda açık; bir sonraki kopyada eşitlenir.
            }
        });

        ComputerAlarm.Changed += ringing => Dispatcher.BeginInvoke(() => ShowAlarm(ringing));

        _server.Peers.Shortcuts = () => _server.Control.Shortcuts;

        _phoneMouse = new PhoneMouse(_server.Companion) { EdgeSwitch = _settings.EdgeSwitch };
        _phoneMouse.ActiveChanged += active => Dispatcher.BeginInvoke(() =>
        {
            if (active)
                _tray.ShowHint("Fare ve klavye telefonda", "Bilgisayara dönmek için Esc'ye basın.");
        });

        // Arayan sadece iki tarafta da izin açıkken görünür. Müzik duraklatma kişisel bilgi taşımaz.
        _server.Companion.CallChanged += call => Dispatcher.BeginInvoke(async () =>
        {
            if (call.State == "ringing" && (call.Number.Length > 0 || call.Name.Length > 0))
            {
                var caller = call.Name.Length > 0 ? $"{call.Name} ({call.Number})" : call.Number;
                _tray.ShowHint("Telefon çalıyor", caller);
            }
            if (!call.Pause)
                return;
            if (call.State is "ringing" or "talking")
                await CallPause.PauseAsync();
            else
                await CallPause.ResumeAsync();
        });
    }

    void OnOpenMessages(object sender, RoutedEventArgs e)
    {
        if (!_settings.PhoneData)
        {
            PhoneResult.Text = "Önce Ayarlar'da \"Telefondan arama, SMS ve rehber bilgisi al\" seçeneğini açın. Telefonda da açılmalı.";
            return;
        }
        if (_messagesWindow == null)
        {
            _messagesWindow = new MessagesWindow(_server.Companion);
            _messagesWindow.Closed += (_, _) => _messagesWindow = null;
        }
        _messagesWindow.Show();
        _messagesWindow.Activate();
    }

    void OnPhoneDataChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.PhoneData = PhoneDataBox.IsChecked == true;
        _server.Permissions.PhoneData = _settings.PhoneData;
        _settings.Save();
        if (!_settings.PhoneData)
            _server.Companion.PhoneData.Clear();
    }

    void OnWipePhoneData(object sender, RoutedEventArgs e)
    {
        _server.Companion.PhoneData.Clear();
        PhoneDataResult.Text = "Telefondan gelen SMS ve rehber bilgileri silindi.";
    }

    IntPtr ClipboardHook(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == ClipboardUpdate)
            Dispatcher.BeginInvoke(() => OnClipboardChanged());
        return IntPtr.Zero;
    }

    void OnClipboardChanged()
    {
        if (!_settings.AutoClipboard || !_server.Companion.Connected)
            return;

        string text;
        try
        {
            var data = Clipboard.GetDataObject();
            if (data == null || data.GetDataPresent(HiddenFromMonitors) || !data.GetDataPresent(DataFormats.UnicodeText))
                return;
            text = data.GetData(DataFormats.UnicodeText) as string ?? "";
        }
        catch (ExternalException)
        {
            return;
        }

        if (text.Length == 0 || text == _clipboardFromPhone)
            return;
        _ = _server.Companion.PushClipboardAsync(text);
    }

    // Kart sadece telefon bir şey çalarken ya da duraklatmışken görünür. Kaydırıcı sürüklenirken telefondan
    // gelen eski değer onu geri oynatmaz.
    void UpdatePhoneMedia()
    {
        var media = _server.Companion.Media;
        if (media == _shownPhoneMedia)
            return;
        _shownPhoneMedia = media;

        var visible = media != null && media.Title.Length > 0;
        PhoneMediaCard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (media == null || !visible)
            return;

        PhoneMediaTitle.Text = media.Title;
        PhoneMediaArtist.Text = string.Join("  ·  ", new[] { media.Artist, media.App }.Where(part => part.Length > 0));
        PhonePlayButton.Content = media.Playing ? "Duraklat" : "Oynat";
        if (!PhoneVolumeSlider.IsMouseCaptureWithin)
        {
            _showingPhoneVolume = true;
            PhoneVolumeSlider.Maximum = Math.Max(1, media.VolumeMax);
            PhoneVolumeSlider.Value = media.Volume;
            _showingPhoneVolume = false;
        }
        PhoneVolumeText.Text = $"{media.Volume}/{media.VolumeMax}";
    }

    async void OnPhoneMediaClicked(object sender, RoutedEventArgs e) =>
        await _server.Companion.ControlPhoneMediaAsync((string)((FrameworkElement)sender).Tag);

    async void OnPhoneVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_showingPhoneVolume || (int)e.NewValue == (int)e.OldValue)
            return;
        PhoneVolumeText.Text = $"{(int)e.NewValue}/{(int)PhoneVolumeSlider.Maximum}";
        await _server.Companion.SetPhoneVolumeAsync((int)e.NewValue);
    }

    void UpdateExtras()
    {
        UpdatePhoneMedia();
        var awake = _settings.KeepAwakeWhileConnected && _server.Companion.Connected;
        if (awake == _keepingAwake)
            return;
        _keepingAwake = awake;
        SetThreadExecutionState(awake ? KeepDisplayOn : ReleaseDisplay);
    }

    // Telefondan çaldırılınca ekranın ortasında durdurma düğmesi çıkar.
    void ShowAlarm(bool ringing)
    {
        if (!ringing)
        {
            _alarmWindow?.Close();
            _alarmWindow = null;
            return;
        }
        if (_alarmWindow != null)
            return;

        var stop = new Button
        {
            Content = "Çalmayı durdur",
            Style = (Style)FindResource("PrimaryButton"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 16, 0, 0),
        };
        stop.Click += (_, _) => ComputerAlarm.Stop();
        _alarmWindow = new Window
        {
            Title = AppTitle,
            Topmost = true,
            ShowInTaskbar = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new StackPanel
            {
                Margin = new Thickness(32, 24, 32, 24),
                Children =
                {
                    new TextBlock { Text = "Telefondan aranıyor", FontSize = 24, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = "Bilgisayarı bulmak için ses en yüksekte çalıyor.", Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center },
                    stop,
                },
            },
        };
        _alarmWindow.Closed += (_, _) =>
        {
            _alarmWindow = null;
            if (ComputerAlarm.Ringing)
                ComputerAlarm.Stop();
        };
        _alarmWindow.Show();
        _alarmWindow.Activate();
    }

    // Yazılan bağlantı telefonda bildirim olarak açılır; bağlantı değilse telefonun panosuna gider.
    async void OnSendToPhoneClicked(object sender, RoutedEventArgs e)
    {
        var text = SendToPhoneBox.Text.Trim();
        if (text.Length == 0)
        {
            try
            {
                text = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            }
            catch (ExternalException)
            {
                // Pano başka programda açık.
            }
        }
        if (text.Length == 0)
        {
            PhoneResult.Text = "Önce bir bağlantı ya da yazı girin.";
            return;
        }

        var link = WebLink.Find(text);
        var sent = link != null && text == link.OriginalString
            ? await _server.Companion.PushLinkAsync(link.AbsoluteUri)
            : await _server.Companion.PushClipboardAsync(text);
        PhoneResult.Text = !sent ? "Telefona ulaşılamadı."
            : link != null && text == link.OriginalString ? "Bağlantı telefona gönderildi, bildirime dokununca açılır."
            : "Yazı telefonun panosuna kopyalandı.";
        if (sent)
            SendToPhoneBox.Text = "";
    }

    // Bildirim geçmişinde sağ tık: WhatsApp gibi uygulamaların bildirimine bilgisayardan yanıt.
    async void OnReplyNotification(object sender, RoutedEventArgs e)
    {
        if (NotificationList.SelectedItem is not NotificationRow row)
            return;
        if (!row.Source.Replyable || row.Source.Key.Length == 0)
        {
            MessageBox.Show(this, "Bu bildirime yanıt verilemiyor. Uygulama bildirimde yanıt kutusu göstermiyor ya da bildirim telefonda artık yok.", AppTitle);
            return;
        }

        var box = new TextBox { MinWidth = 360, MinHeight = 70, TextWrapping = TextWrapping.Wrap };
        var send = new Button { Content = "Gönder", Style = (Style)FindResource("PrimaryButton"), IsDefault = true, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = $"{row.App}: {row.Title}",
            Owner = this,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    new TextBlock { Text = Limit(row.Text, MaxHintText), TextWrapping = TextWrapping.Wrap, MaxWidth = 360, Margin = new Thickness(0, 0, 0, 10) },
                    box,
                    send,
                },
            },
        };
        send.Click += (_, _) => dialog.DialogResult = true;
        box.Focus();
        if (dialog.ShowDialog() != true || box.Text.Trim().Length == 0)
            return;

        var sent = await _server.Companion.ReplyAsync(row.Source.Key, box.Text.Trim());
        _tray.ShowHint(sent ? "Yanıt gönderildi" : "Telefona ulaşılamadı", Limit(box.Text.Trim(), MaxHintText));
    }

    async void OnDismissNotification(object sender, RoutedEventArgs e)
    {
        if (NotificationList.SelectedItem is NotificationRow row && row.Source.Key.Length > 0)
            await _server.Companion.DismissAsync(row.Source.Key);
    }

    void OnAutoClipboardChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.AutoClipboard = AutoClipboardBox.IsChecked == true;
        _server.Permissions.AutoClipboard = _settings.AutoClipboard;
        _settings.Save();
    }

    void OnKeepAwakeChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _settings.KeepAwakeWhileConnected = KeepAwakeBox.IsChecked == true;
        _settings.Save();
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool AddClipboardFormatListener(IntPtr window);

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
}

using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Televizyon penceresi: sağda kumanda (Google TV'nin kendi kumanda yöntemiyle, TV'ye bir şey kurmadan), solda
// televizyonun ekranı (televizyona Köprü TV kuruluysa). Pencere seçiliyken klavye de kumanda gibi çalışır.
// Netflix gibi korumalı görüntüler ekranda siyah görünür; bu televizyonun korumasıdır, kumanda yine çalışır.
sealed class TvWindow : Window
{
    const string YouTubeLink = "https://www.youtube.com";
    const string NetflixLink = "https://www.netflix.com/title";
    const int MaxPayload = PeerScreenWindow.MaxPayload;
    static readonly TimeSpan TvStartWait = TimeSpan.FromSeconds(1);
    const int TvStartAttempts = 5;
    static readonly TimeSpan ScreenRetry = TimeSpan.FromSeconds(2);
    static readonly TimeSpan StartWait = TimeSpan.FromSeconds(3);
    static readonly TimeSpan MissingRetry = TimeSpan.FromSeconds(5);

    // Sık kullanılan uygulamaların paket adları yerine okunur adları.
    static readonly Dictionary<string, string> AppNames = new()
    {
        ["com.google.android.youtube.tv"] = "YouTube",
        ["com.google.android.youtube.tvkids"] = "YouTube Kids",
        ["com.netflix.ninja"] = "Netflix",
        ["com.amazon.amazonvideo.livingroom"] = "Prime Video",
        ["com.disney.disneyplus"] = "Disney+",
        ["com.google.android.apps.tv.launcherx"] = "Ana ekran",
        ["com.google.android.tvlauncher"] = "Ana ekran",
        ["com.android.tv.settings"] = "Ayarlar",
        ["com.spotify.tv.android"] = "Spotify",
        ["app.kopru.tv"] = "Köprü TV",
    };

    TvEntry _entry;
    readonly Action<TvEntry> _save;
    readonly TvRemote _remote;
    readonly CancellationTokenSource _closing = new();
    readonly SemaphoreSlim _writing = new(1, 1);
    readonly SemaphoreSlim _pointerWriting = new(1, 1);
    SslStream? _pointer;
    bool _pointerSettingsSent;
    static readonly TimeSpan PointerKeepAliveEvery = TimeSpan.FromSeconds(20);
    Stream? _screenStream;
    TvPairing? _pairing;
    bool _screenRunning;

    readonly Image _screen = new() { Stretch = Stretch.Uniform };
    readonly TextBlock _message = new() { Foreground = Brushes.White, FontSize = 15, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 480, Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _tvPairPanel = new() { CornerRadius = new CornerRadius(8), Padding = new Thickness(20), MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    readonly Button _tvApproveButton;
    readonly Button _tvSameButton;
    readonly TextBlock _tvNumber = new() { FontSize = 34, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 8), Visibility = Visibility.Collapsed };
    CancellationTokenSource? _approving;
    TaskCompletionSource<bool>? _tvConfirmed;
    readonly TextBlock _tvPairResult = PeerLook.Note();

    readonly TextBlock _remoteState = new() { FontWeight = FontWeights.SemiBold, FontSize = 15, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _remoteDetail = PeerLook.Note();
    readonly StackPanel _remotePair = new() { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly Button _remotePairStart;
    readonly StackPanel _remoteCodeRow = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    readonly TextBox _remoteCode = new() { MaxLength = 6, Width = 120, FontSize = 18, Margin = new Thickness(0, 0, 8, 0), CharacterCasing = CharacterCasing.Upper, VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBlock _remotePairResult = PeerLook.Note();
    readonly StackPanel _controls = new() { Margin = new Thickness(0, 12, 0, 0) };
    readonly TextBox _text = new() { VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBlock _status = PeerLook.Note();

    public TvWindow(TvEntry entry, Action<TvEntry> save)
    {
        _entry = entry;
        _save = save;
        Title = $"{entry.Name} kumandası";
        Width = 1120;
        Height = 700;
        MinWidth = 640;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        PeerLook.Apply(this);

        // Ekran ve üstünde durum yazısı ya da Köprü TV eşleşmesi.
        RenderOptions.SetBitmapScalingMode(_screen, BitmapScalingMode.HighQuality);
        _tvPairPanel.SetResourceReference(Border.BackgroundProperty, "ApplicationBackgroundBrush");
        _tvApproveButton = PeerLook.Button("Köprü TV ile eşleş", (_, _) => ApproveTv(), primary: true);
        _tvSameButton = PeerLook.Button("Sayılar aynı", (_, _) => ConfirmTvNumber());
        _tvSameButton.Visibility = Visibility.Collapsed;
        var tvButtons = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        tvButtons.Children.Add(_tvSameButton);
        tvButtons.Children.Add(_tvApproveButton);
        var tvPair = new StackPanel();
        tvPair.Children.Add(PeerLook.Heading("Televizyonun ekranını görmek için"));
        tvPair.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
            Text = "Televizyona Köprü TV uygulamasını kurun ve bir kez eşleşin. \"Köprü TV ile eşleş\"e basınca Köprü TV televizyonda açılır ve onay sorar. İki ekranda aynı sayı görünüyorsa televizyonda kumandayla İzin ver'e, burada Sayılar aynı'ya basın.",
        });
        AutomationProperties.SetName(_tvNumber, "İki ekranda görünmesi gereken sayı");
        tvPair.Children.Add(_tvNumber);
        tvPair.Children.Add(tvButtons);
        tvPair.Children.Add(_tvPairResult);
        _tvPairPanel.Child = tvPair;

        var stage = new Grid { Background = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x10)), ClipToBounds = true };
        stage.Children.Add(_screen);
        stage.Children.Add(_message);
        stage.Children.Add(_tvPairPanel);

        // Kumanda.
        _remotePairStart = PeerLook.Button("Eşleşmeyi başlat", (_, _) => StartRemotePairing(), primary: true);
        var remotePairFinish = PeerLook.Button("Eşleş", (_, _) => FinishRemotePairing(), primary: true);
        _remoteCode.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
                FinishRemotePairing();
        };
        AutomationProperties.SetName(_remoteCode, "Televizyondaki eşleşme kodu");
        _remotePair.Children.Add(PeerLook.Note("Bu bilgisayar televizyonla henüz eşleşmedi. Başlatınca televizyonda 6 haneli bir kod çıkar."));
        _remotePairStart.Margin = new Thickness(0, 8, 8, 4);
        _remotePairStart.HorizontalAlignment = HorizontalAlignment.Left;
        _remotePair.Children.Add(_remotePairStart);
        _remoteCodeRow.Children.Add(_remoteCode);
        _remoteCodeRow.Children.Add(remotePairFinish);
        _remotePair.Children.Add(_remoteCodeRow);
        _remotePair.Children.Add(_remotePairResult);

        BuildControls();

        var panel = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        panel.Children.Add(_remoteState);
        panel.Children.Add(_remoteDetail);
        panel.Children.Add(_remotePair);
        panel.Children.Add(_controls);
        var side = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Width = 320, Content = panel };
        DockPanel.SetDock(side, Dock.Right);

        _status.Margin = new Thickness(12, 6, 12, 8);
        _status.Text = "Pencere seçiliyken klavye de çalışır: oklar, Enter (Tamam), Esc ya da Geri silme (Geri), Home (Ana ekran), + ve − (ses), boşluk (oynat/duraklat). TV görüntüsüne tıklayınca televizyonda orası tıklanır, tekerlek kaydırır, sağ tık geri gider (Köprü TV 1.2).";
        _screen.MouseLeftButtonUp += (_, e) =>
        {
            if (_screen.Source == null || _screen.ActualWidth <= 0 || _screen.ActualHeight <= 0)
                return;
            var point = e.GetPosition(_screen);
            _ = SendPointerAsync(KopruTv.PointerTap(point.X / _screen.ActualWidth, point.Y / _screen.ActualHeight));
        };
        _screen.MouseRightButtonUp += (_, _) =>
        {
            if (_screen.Source != null)
                _ = SendPointerAsync(KopruTv.PointerBack);
        };
        _screen.MouseWheel += (_, e) =>
        {
            if (_screen.Source == null)
                return;
            // Tekerlek yukarı: içerik aşağı iner (sayfa yukarı). Shift basılıyken yana kayar.
            var notches = Math.Sign(e.Delta) * Math.Max(1, Math.Abs(e.Delta) / 120);
            var sideways = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            _ = SendPointerAsync(KopruTv.PointerScroll(sideways ? notches : 0, sideways ? 0 : notches));
        };
        DockPanel.SetDock(_status, Dock.Bottom);

        var root = new DockPanel();
        root.Children.Add(side);
        root.Children.Add(_status);
        root.Children.Add(stage);
        Content = root;

        PreviewKeyDown += OnKeyDown;
        Closed += (_, _) => Shutdown();

        _remote = new TvRemote(entry.Host, entry.RemoteFingerprint);
        _remote.Changed += () => Dispatcher.BeginInvoke(ShowRemote);
        _remote.Pinned += fingerprint => Dispatcher.BeginInvoke(() =>
        {
            _entry = _entry with { RemoteFingerprint = fingerprint };
            _save(_entry);
        });
        ShowRemote();
        _remote.Start();

        if (entry.Token != null && entry.Fingerprint != null)
            StartScreen();
        else
            ShowTvPairing(null);
    }

    void BuildControls()
    {
        var pad = new Grid { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
        for (var i = 0; i < 3; i++)
        {
            pad.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            pad.RowDefinitions.Add(new RowDefinition { Height = new GridLength(54) });
        }
        void Place(UIElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            pad.Children.Add(element);
        }
        Place(KeyButton("▲", TvKeys.Up, "Yukarı", repeat: true), 0, 1);
        Place(KeyButton("◀", TvKeys.Left, "Sol", repeat: true), 1, 0);
        var center = KeyButton("Tamam", TvKeys.Center, "Tamam");
        if (PeerLook.Primary is { } primary)
            center.Style = primary;
        Place(center, 1, 1);
        Place(KeyButton("▶", TvKeys.Right, "Sağ", repeat: true), 1, 2);
        Place(KeyButton("▼", TvKeys.Down, "Aşağı", repeat: true), 2, 1);
        _controls.Children.Add(pad);

        _controls.Children.Add(Row(KeyButton("Geri", TvKeys.Back, "Geri"), KeyButton("Ana ekran", TvKeys.Home, "Ana ekran"), KeyButton("Menü", TvKeys.Menu, "Menü")));
        _controls.Children.Add(Row(KeyButton("Ses −", TvKeys.VolumeDown, "Sesi kıs", repeat: true), KeyButton("Sessiz", TvKeys.Mute, "Sesi kapat ya da aç"), KeyButton("Ses +", TvKeys.VolumeUp, "Sesi aç", repeat: true)));
        _controls.Children.Add(Row(KeyButton("⏪", TvKeys.Rewind, "Geri sar"), KeyButton("⏯", TvKeys.PlayPause, "Oynat ya da duraklat"), KeyButton("⏩", TvKeys.FastForward, "İleri sar")));
        _controls.Children.Add(Row(KeyButton("Aç / kapat", TvKeys.Power, "Televizyonu aç ya da kapat"), KeyButton("Ayarlar", TvKeys.Settings, "Televizyonun ayarları")));

        _controls.Children.Add(PeerLook.Heading("Uygulamalar"));
        _controls.Children.Add(Row(
            PeerLook.Button("YouTube", (_, _) => _ = LaunchAsync(YouTubeLink)),
            PeerLook.Button("Netflix", (_, _) => _ = LaunchAsync(NetflixLink))));

        _controls.Children.Add(PeerLook.Heading("Yazı gönder"));
        _controls.Children.Add(PeerLook.Note("Televizyonda bir arama ya da yazı alanı açıkken yazın, Enter'a basın."));
        AutomationProperties.SetName(_text, "Televizyona gönderilecek yazı");
        _text.Margin = new Thickness(0, 6, 0, 6);
        _text.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                SendText();
                e.Handled = true;
            }
        };
        _controls.Children.Add(_text);
        _controls.Children.Add(Row(
            PeerLook.Button("Gönder", (_, _) => SendText(), primary: true),
            KeyButton("Harf sil", TvKeys.Delete, "Televizyondaki yazıdan bir harf sil", repeat: true)));
    }

    static WrapPanel Row(params UIElement[] items)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        foreach (var item in items)
            row.Children.Add(item);
        return row;
    }

    ButtonBase KeyButton(string label, int code, string name, bool repeat = false)
    {
        ButtonBase button = repeat ? new RepeatButton { Delay = 400, Interval = 120 } : new Button();
        button.Content = label;
        button.ToolTip = name;
        button.Margin = new Thickness(3);
        button.Padding = new Thickness(10, 6, 10, 6);
        button.MinWidth = 72;
        button.FontSize = 15;
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => Press(code);
        return button;
    }

    void Press(int code)
    {
        if (!_remote.IsReady)
        {
            _status.Text = "Televizyona bağlı değil; tuş gönderilemedi.";
            return;
        }
        _remote.SendKey(code);
    }

    async Task LaunchAsync(string link)
    {
        if (!await _remote.LaunchAsync(link))
            _status.Text = "Televizyona bağlı değil; uygulama açılamadı.";
    }

    void SendText()
    {
        if (_text.Text.Length == 0)
            return;
        if (!_remote.IsReady)
        {
            _status.Text = "Televizyona bağlı değil; yazı gönderilemedi.";
            return;
        }
        _remote.SendText(_text.Text);
        _text.Clear();
        _status.Text = "Yazı gönderildi. Görünmediyse televizyonda önce bir yazı alanı açın.";
    }

    void ShowRemote()
    {
        var status = _remote.Status;
        _remoteState.Text = status.Link switch
        {
            TvLink.Ready => status.IsOn ? "Bağlı" : "Bağlı · televizyon bekleme modunda",
            TvLink.NeedsPairing => "Eşleşme gerekiyor",
            TvLink.IdentityChanged => "Televizyonun kimliği değişti; kumandayı yeniden eşleştirin",
            TvLink.Unreachable => "Televizyona ulaşılamıyor",
            _ => "Bağlanılıyor…",
        };
        var details = new List<string>();
        if (status.Link == TvLink.Unreachable)
            details.Add("Televizyon açık ve bu bilgisayarla aynı ağda mı? Yeniden deneniyor.");
        if (status.Link == TvLink.IdentityChanged)
            details.Add("Bu adreste eşleşilen televizyon değil, başka bir cihaz cevap veriyor (televizyon sıfırlanmış ya da modem adresi başka cihaza vermiş olabilir). Güvenlik için tuşlar gönderilmez. Televizyonunuzsa eşleşmeyi yeniden başlatın.");
        if (status.Link == TvLink.Ready && status.IsOn && status.App.Length > 0)
            details.Add($"Açık uygulama: {AppNames.GetValueOrDefault(status.App, status.App)}");
        if (status.Link == TvLink.Ready && status.VolumeMax > 0)
            details.Add($"Ses: {status.Volume}/{status.VolumeMax}{(status.Muted ? " (kapalı)" : "")}");
        _remoteDetail.Text = string.Join("\n", details);
        _remoteDetail.Margin = new Thickness(0, details.Count > 0 ? 4 : 0, 0, 0);

        _remotePair.Visibility = status.Link is TvLink.NeedsPairing or TvLink.IdentityChanged || _pairing != null ? Visibility.Visible : Visibility.Collapsed;
        _controls.IsEnabled = status.Link == TvLink.Ready;
    }

    async void StartRemotePairing()
    {
        _pairing?.Dispose();
        _pairing = null;
        _remotePairStart.IsEnabled = false;
        _remotePairResult.Text = "Televizyona bağlanılıyor…";
        try
        {
            _pairing = await TvPairing.StartAsync(_entry.Host, _closing.Token);
            _remoteCodeRow.Visibility = Visibility.Visible;
            _remoteCode.Clear();
            _remoteCode.Focus();
            _remotePairResult.Text = "Televizyonda çıkan 6 haneli kodu yazın (rakamlar ve A-F harfleri).";
        }
        catch (Exception e) when (IsLinkFailure(e))
        {
            if (_closing.IsCancellationRequested)
                return;
            _remotePairResult.Text = "Televizyona ulaşılamadı. Açık ve bu bilgisayarla aynı ağda mı?";
        }
        finally
        {
            _remotePairStart.IsEnabled = true;
            ShowRemote();
        }
    }

    async void FinishRemotePairing()
    {
        if (_pairing is not { } pairing)
            return;
        try
        {
            switch (await pairing.FinishAsync(_remoteCode.Text, _closing.Token))
            {
                case TvPairing.Result.Paired:
                    // Kumanda bundan sonra sadece bu sertifikayla konuşur.
                    _entry = _entry with { RemoteFingerprint = pairing.ServerFingerprint };
                    _save(_entry);
                    _remote.Pin(pairing.ServerFingerprint);
                    EndRemotePairing("");
                    _remote.Resume();
                    _status.Text = "Televizyonla eşleşildi.";
                    break;
                case TvPairing.Result.Mistyped:
                    _remotePairResult.Text = "Kod yanlış yazılmış. Televizyondaki kodu kontrol edip yeniden yazın.";
                    _remoteCode.SelectAll();
                    _remoteCode.Focus();
                    break;
                default:
                    EndRemotePairing("Televizyon kodu kabul etmedi. Eşleşmeyi yeniden başlatın.");
                    break;
            }
        }
        catch (Exception e) when (IsLinkFailure(e))
        {
            if (_closing.IsCancellationRequested)
                return;
            EndRemotePairing("Bağlantı koptu. Eşleşmeyi yeniden başlatın.");
        }
    }

    void EndRemotePairing(string message)
    {
        _pairing?.Dispose();
        _pairing = null;
        _remoteCodeRow.Visibility = Visibility.Collapsed;
        _remotePairResult.Text = message;
        ShowRemote();
    }

    static bool IsLinkFailure(Exception e) =>
        LinkProtocol.IsDisconnect(e) || e is AuthenticationException or InvalidDataException;

    // Köprü TV eşleşmesi: onay Köprü TV'nin ekranında çıkar, Köprü TV kumandayla televizyonda açtırılır.
    void ShowTvPairing(string? reason)
    {
        _screenRunning = false;
        _message.Text = "";
        _tvPairResult.Text = reason ?? "";
        _tvPairPanel.Visibility = Visibility.Visible;
    }

    // Kod yazmadan eşleşme (TAP2): Köprü TV televizyonda açılır, iki ekranda aynı sayı görünür. Televizyonda kumandayla
    // İzin ver'e, burada Sayılar aynı'ya basılınca eşleşilir. Basılıyken düğme Vazgeç olur.
    async void ApproveTv()
    {
        if (_approving != null)
        {
            _approving.Cancel();
            return;
        }
        using var approving = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _approving = approving;
        var confirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tvConfirmed = confirmed;
        _tvApproveButton.Content = "Vazgeç";
        _tvNumber.Visibility = Visibility.Collapsed;
        _tvPairResult.Text = "Köprü TV televizyonda açılıyor…";
        try
        {
            // Köprü TV sadece ana ekranı açıkken ya da bu bağlantıdan sonraki 2 dakikada eşleşme kabul eder.
            var opened = await _remote.LaunchAsync(KopruTv.PairLink);
            (KopruTv.Paired? Result, string? Error, bool Unreachable) answer = default;
            for (var attempt = 1; attempt <= (opened ? TvStartAttempts : 1); attempt++)
            {
                if (attempt > 1)
                    await Task.Delay(TvStartWait, approving.Token);
                answer = await KopruTv.RequestApprovalAsync(_entry.Host, number => Dispatcher.BeginInvoke(() => ShowTvNumber(number)), confirmed.Task, approving.Token);
                if (!answer.Unreachable)
                    break;
            }
            if (answer.Result is not { } paired)
            {
                _tvPairResult.Text = answer.Error ?? "";
                return;
            }
            _entry = _entry with { Token = paired.Token, Fingerprint = paired.Fingerprint };
            _save(_entry);
            _tvPairResult.Text = "";
            _tvPairPanel.Visibility = Visibility.Collapsed;
            StartScreen();
        }
        catch (OperationCanceledException)
        {
            if (!_closing.IsCancellationRequested)
                _tvPairResult.Text = "İptal edildi.";
        }
        finally
        {
            _approving = null;
            _tvConfirmed = null;
            confirmed.TrySetResult(false);
            _tvNumber.Visibility = Visibility.Collapsed;
            _tvSameButton.Visibility = Visibility.Collapsed;
            _tvApproveButton.Content = "Köprü TV ile eşleş";
        }
    }

    // Sayı ancak Köprü TV kendi değerini gönderip bu bilgisayarınki açıldıktan sonra gösterilir.
    void ShowTvNumber(string number)
    {
        if (_tvConfirmed == null)
            return;
        _tvNumber.Text = number;
        _tvNumber.Visibility = Visibility.Visible;
        _tvSameButton.Visibility = Visibility.Visible;
        _tvSameButton.IsEnabled = true;
        _tvPairResult.Text = "Televizyonda da bu sayı görünmeli. Aynıysa televizyonda kumandayla İzin ver'e, burada Sayılar aynı'ya basın; farklıysa Vazgeç'e basın.";
    }

    void ConfirmTvNumber()
    {
        if (_tvConfirmed?.TrySetResult(true) != true)
            return;
        _tvSameButton.IsEnabled = false;
        _tvPairResult.Text = "Televizyondaki onay bekleniyor…";
    }

    void StartScreen()
    {
        if (_screenRunning)
            return;
        _screenRunning = true;
        _tvPairPanel.Visibility = Visibility.Collapsed;
        _message.Text = "Televizyonun ekranına bağlanılıyor…";
        _ = ScreenLoopAsync();
    }

    // Köprü TV'den ekran akışı. Köprü TV kapalıysa kumandayla açtırılır; paylaşım izni yoksa izin penceresi
    // televizyonda bir kez açtırılır, sonra izin verilene kadar yeniden denenir.
    async Task ScreenLoopAsync()
    {
        var unreachable = 0;
        var silentCloses = 0;
        var askedShare = false;
        while (_screenRunning && !_closing.IsCancellationRequested)
        {
            if (_entry.Token is not { } token || _entry.Fingerprint is not { } fingerprint)
            {
                ShowTvPairing(null);
                return;
            }

            TimeSpan wait;
            try
            {
                await using var stream = await KopruTv.OpenScreenAsync(_entry.Host, token, fingerprint, _closing.Token);
                unreachable = 0;
                var magic = new byte[4];
                try
                {
                    await stream.ReadExactlyAsync(magic, _closing.Token);
                }
                catch (IOException) when (!_closing.IsCancellationRequested)
                {
                    // Köprü TV anahtarı tanımazsa hiçbir şey yazmadan kapatır.
                    if (++silentCloses >= 2)
                    {
                        ShowTvPairing("Köprü TV bu bilgisayarı tanımıyor (yeniden kurulmuş ya da eşleşme silinmiş olabilir). Yeniden eşleşin.");
                        return;
                    }
                    await Task.Delay(ScreenRetry, _closing.Token);
                    continue;
                }
                silentCloses = 0;
                if (!magic.AsSpan().SequenceEqual(ScreenStream.Magic3))
                {
                    _message.Text = "Köprü TV'nin sürümü bu programla uyumlu değil. İkisini de güncelleyin.";
                    _screenRunning = false;
                    return;
                }

                _screenStream = stream;
                await ReadPartsAsync(stream);
                // Paylaşım izni yok (DISABLED).
                if (!askedShare)
                {
                    askedShare = true;
                    _message.Text = await _remote.LaunchAsync(KopruTv.ShareLink)
                        ? "Televizyonda ekran paylaşımı izni penceresi açıldı. Kumandadan \"Şimdi başlat\"ı seçip Tamam'a basın."
                        : "Televizyonda ekran paylaşımına izin verilmemiş. Köprü TV'yi televizyonda açıp \"Ekranı paylaş\"a basın.";
                }
                else if (_message.Text.Length == 0)
                {
                    _message.Text = "Televizyonda ekran paylaşımı izni bekleniyor…";
                }
                wait = ScreenRetry;
            }
            catch (AuthenticationException) when (!_closing.IsCancellationRequested)
            {
                ShowTvPairing("Televizyondaki Köprü TV'nin kimliği değişmiş (yeniden kurulmuş olabilir). Yeniden eşleşin.");
                return;
            }
            catch (Exception e) when (!_closing.IsCancellationRequested &&
                (e is SocketException || e is OperationCanceledException || (e is IOException && e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })))
            {
                // Köprü TV çalışmıyor: ilk seferde kumandayla açtırılır.
                unreachable++;
                if (unreachable == 1 && await _remote.LaunchAsync(KopruTv.OpenLink))
                {
                    _message.Text = "Köprü TV başlatılıyor…";
                    wait = StartWait;
                }
                else
                {
                    _message.Text = _remote.IsReady
                        ? "Köprü TV bu televizyonda kurulu değil ya da kapalı. Kumanda yine çalışır."
                        : "Televizyona ulaşılamıyor. Açık ve bu bilgisayarla aynı ağda mı?";
                    wait = MissingRetry;
                }
            }
            catch (Exception e) when (!_closing.IsCancellationRequested && (LinkProtocol.IsDisconnect(e) || e is InvalidDataException))
            {
                _message.Text = "Televizyonun ekranıyla bağlantı koptu, yeniden bağlanılıyor…";
                wait = ScreenRetry;
            }
            catch (Exception) when (_closing.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                _screenStream = null;
            }

            try
            {
                await Task.Delay(wait, _closing.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // KSC3 iletileri: [tür][uzunluk][içerik]. Görüntü tek bir yazılabilir bitmap'te yerinde güncellenir, her kare
    // ekrana konunca 1 bayt onay gider. Televizyondan imleç ya da ekran listesi gelmez. Paylaşım kapalıysa (DISABLED)
    // döner.
    async Task ReadPartsAsync(Stream stream)
    {
        WriteableBitmap? canvas = null;
        var head = new byte[5];
        var ack = new byte[] { ScreenStream.AckRequest };
        while (true)
        {
            await stream.ReadExactlyAsync(head, _closing.Token);
            var length = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(1));
            if (length is < 0 or > MaxPayload)
                throw new InvalidDataException("Bozuk ileti");
            var payload = new byte[length];
            await stream.ReadExactlyAsync(payload, _closing.Token);
            switch (head[0])
            {
                case ScreenStream.SizeMessage when payload.Length >= 4:
                    var width = BinaryPrimitives.ReadUInt16LittleEndian(payload);
                    var height = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2));
                    if (PeerScreenWindow.FitsScreen(width, height))
                    {
                        canvas = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                        _screen.Source = canvas;
                    }
                    break;
                case ScreenStream.FrameMessage:
                    var parts = await Task.Run(() => PeerScreenWindow.DecodeParts(payload));
                    if (canvas != null)
                    {
                        foreach (var (x, y, partWidth, partHeight, pixels) in parts)
                        {
                            var w = Math.Min(partWidth, canvas.PixelWidth - x);
                            var h = Math.Min(partHeight, canvas.PixelHeight - y);
                            if (w > 0 && h > 0)
                                canvas.WritePixels(new Int32Rect(0, 0, w, h), pixels, partWidth * 4, x, y);
                        }
                        _message.Text = "";
                    }
                    await SendAsync(stream, ack);
                    break;
                case ScreenStream.DisabledMessage:
                    return;
            }
        }
    }

    async Task SendAsync(Stream stream, byte[] data)
    {
        await _writing.WaitAsync();
        try
        {
            await stream.WriteAsync(data, _closing.Token);
            await stream.FlushAsync(_closing.Token);
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Okuma tarafı fark eder.
        }
        finally
        {
            _writing.Release();
        }
    }

    // Yazı kutusundayken tuşlar yazıya gider; düğmedeyken Enter ve boşluk düğmeye basar.
    void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase)
            return;
        if (Keyboard.FocusedElement is ButtonBase && e.Key is Key.Enter or Key.Space)
            return;
        int? code = e.Key switch
        {
            Key.Up => TvKeys.Up,
            Key.Down => TvKeys.Down,
            Key.Left => TvKeys.Left,
            Key.Right => TvKeys.Right,
            Key.Enter => TvKeys.Center,
            Key.Escape or Key.Back or Key.BrowserBack => TvKeys.Back,
            Key.Home or Key.BrowserHome => TvKeys.Home,
            Key.Add or Key.OemPlus => TvKeys.VolumeUp,
            Key.Subtract or Key.OemMinus => TvKeys.VolumeDown,
            Key.Space => TvKeys.PlayPause,
            _ => null,
        };
        if (code is not { } key)
            return;
        Press(key);
        e.Handled = true;
    }

    // Fare (Köprü TV 1.2): bağlantı ilk komutta açılır, 20 saniyede bir canlı tutulur, koparsa sonraki komutta yeniden
    // açılır. Köprü TV'de fare izni kapalıysa ayar ekranı bir kez kumandayla televizyonda açtırılır.
    async Task SendPointerAsync(byte[] message)
    {
        if (_entry.Token is not { } token || _entry.Fingerprint is not { } fingerprint)
            return;
        await _pointerWriting.WaitAsync();
        try
        {
            if (_pointer == null)
            {
                var (link, error, disabled) = await KopruTv.OpenPointerAsync(_entry.Host, token, fingerprint, _closing.Token);
                if (link == null)
                {
                    _status.Text = error ?? "";
                    if (disabled && !_pointerSettingsSent)
                        _pointerSettingsSent = await _remote.LaunchAsync(KopruTv.PointerLink);
                    return;
                }
                _pointer = link;
                _ = KeepPointerAliveAsync(link);
            }
            await _pointer.WriteAsync(message, _closing.Token);
            await _pointer.FlushAsync(_closing.Token);
        }
        catch (Exception e) when (IsLinkFailure(e) || e is SocketException || e is OperationCanceledException)
        {
            _pointer?.Dispose();
            _pointer = null;
            if (!_closing.IsCancellationRequested)
                _status.Text = "Köprü TV'ye ulaşılamadı; fare komutu gitmedi. Televizyon açık mı?";
        }
        finally
        {
            _pointerWriting.Release();
        }
    }

    async Task KeepPointerAliveAsync(SslStream link)
    {
        try
        {
            while (true)
            {
                await Task.Delay(PointerKeepAliveEvery, _closing.Token);
                if (_pointer != link)
                    return;
                await SendPointerAsync(KopruTv.PointerKeepAlive);
            }
        }
        catch (OperationCanceledException)
        {
            // Pencere kapandı.
        }
    }

    void Shutdown()
    {
        _screenRunning = false;
        _closing.Cancel();
        _pointer?.Dispose();
        _remote.Dispose();
        _pairing?.Dispose();
        _pairing = null;
        _screenStream?.Dispose();
    }
}

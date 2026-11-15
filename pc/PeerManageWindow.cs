using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

// Diğer bilgisayarı buradan yönetme: telefondaki "Bilgisayarı yönet" ekranının aynısı. Kontroller (güç, ses, medya,
// sunum, bilgisayarı çaldırma), durum, ses aygıtları ve ışıklar. Karşıda "yönetilebilsin" izni açık olmalı.
sealed class PeerManageWindow : Window
{
    static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(3);

    readonly PeerComputer _peer;
    readonly Action<string> _learnedMac;
    readonly TabControl _tabs = new() { Margin = new Thickness(12, 8, 12, 0) };
    readonly TextBlock _result = PeerLook.Note();
    readonly StackPanel _controls = new() { Margin = new Thickness(4) };
    readonly StackPanel _status = new() { Margin = new Thickness(4) };
    readonly StackPanel _sound = new() { Margin = new Thickness(4) };
    readonly StackPanel _lights = new() { Margin = new Thickness(4) };
    readonly TabItem _lightsTab;
    readonly DispatcherTimer _refresh = new() { Interval = RefreshInterval };
    PeerLink? _link;
    bool _busy;

    public PeerManageWindow(PeerComputer peer, Action<string> learnedMac)
    {
        _peer = peer;
        _learnedMac = learnedMac;
        Title = $"{peer.Name} bilgisayarını yönet";
        Width = 720;
        Height = 680;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        PeerLook.Apply(this);

        _tabs.Items.Add(Tab("Kontroller", _controls));
        _tabs.Items.Add(Tab("Durum", _status));
        _tabs.Items.Add(Tab("Ses", _sound));
        _lightsTab = Tab("Işıklar", _lights);
        _tabs.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource == _tabs)
                _ = RefreshAsync();
        };

        var root = new DockPanel();
        _result.Margin = new Thickness(16, 8, 16, 12);
        _result.MinHeight = 20;
        DockPanel.SetDock(_result, Dock.Bottom);
        root.Children.Add(_result);
        root.Children.Add(_tabs);
        Content = root;

        _refresh.Tick += (_, _) => _ = RefreshAsync();
        Closed += (_, _) =>
        {
            _refresh.Stop();
            _link?.Close();
        };
        _ = StartAsync();
    }

    static TabItem Tab(string header, Panel content) => new()
    {
        Header = header,
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content, Padding = new Thickness(8) },
    };

    async Task StartAsync()
    {
        _result.Text = "Bağlanılıyor…";
        var (link, failure) = await PeerLink.ConnectAsync(_peer);
        if (link == null)
        {
            _result.Text = failure;
            return;
        }
        _link = link;
        link.Closed += () => Dispatcher.BeginInvoke(() => _result.Text = $"{_peer.Name} ile bağlantı koptu. Pencereyi kapatıp yeniden açın.");

        if (await RequestAsync("list") is not { } list)
            return;
        if (list.TryGetProperty("mac", out var mac) && mac.GetString() is { Length: 12 } address)
            _learnedMac(address);
        if (list.TryGetProperty("lights", out var lights) && lights.GetBoolean())
            _tabs.Items.Add(_lightsTab);
        ShowControls(list);
        _result.Text = "";
        _refresh.Start();
    }

    async Task<JsonElement?> RequestAsync(string line)
    {
        if (_link is not { IsOpen: true } link)
            return null;
        var reply = await link.RequestAsync(line);
        if (reply is not { } value)
        {
            _result.Text = $"{_peer.Name} yanıt vermedi.";
            return null;
        }
        if (value.TryGetProperty("ok", out var ok) && !ok.GetBoolean())
        {
            _result.Text = value.TryGetProperty("error", out var error) ? error.GetString() : "İşlem yapılamadı.";
            return null;
        }
        return value;
    }

    // Yanıttaki iletiyi (ör. "Ses %40") alttaki satırda gösterir.
    async Task RunAsync(string line)
    {
        if (await RequestAsync(line) is { } reply && reply.TryGetProperty("message", out var message))
            _result.Text = message.GetString();
    }

    void ShowControls(JsonElement list)
    {
        _controls.Children.Clear();
        if (list.TryGetProperty("enabled", out var enabled) && !enabled.GetBoolean())
            _controls.Children.Add(PeerLook.Note($"{_peer.Name} buradan yönetilmeye izin vermiyor. Orada Köprü'de Bilgisayarlar bölümünden \"Bu bilgisayarı yönetebilsin\" iznini açın."));

        foreach (var group in list.GetProperty("actions").EnumerateArray().GroupBy(a => a.GetProperty("group").GetString() ?? ""))
        {
            _controls.Children.Add(PeerLook.Heading(group.Key));
            var row = new WrapPanel();
            foreach (var action in group)
            {
                var id = action.GetProperty("id").GetString() ?? "";
                var label = action.GetProperty("label").GetString() ?? "";
                var confirm = action.TryGetProperty("confirm", out var c) ? c.GetString() : null;
                row.Children.Add(PeerLook.Button(label, async (_, _) =>
                {
                    if (confirm != null && MessageBox.Show(this, confirm, _peer.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                        return;
                    await RunAsync($"run {id}");
                }));
            }
            _controls.Children.Add(row);
        }

        var shortcuts = list.GetProperty("shortcuts").EnumerateArray().ToList();
        if (shortcuts.Count > 0)
        {
            _controls.Children.Add(PeerLook.Heading("Kısayollar"));
            var row = new WrapPanel();
            foreach (var shortcut in shortcuts)
            {
                var id = shortcut.GetProperty("id").GetString() ?? "";
                row.Children.Add(PeerLook.Button(shortcut.GetProperty("label").GetString() ?? "", async (_, _) => await RunAsync($"open {id}")));
            }
            _controls.Children.Add(row);
        }

        _controls.Children.Add(PeerLook.Heading("Bağlantı ya da yazı aç"));
        var box = new TextBox { Margin = new Thickness(0, 0, 8, 0) };
        var send = PeerLook.Button("Gönder", async (_, _) =>
        {
            if (box.Text.Trim().Length == 0)
                return;
            await RunAsync($"share-text {ComputerPeers.Encoded(box.Text.Trim())}");
            box.Text = "";
        }, primary: true);
        send.Margin = new Thickness(0);
        var share = new DockPanel();
        DockPanel.SetDock(send, Dock.Right);
        share.Children.Add(send);
        share.Children.Add(box);
        _controls.Children.Add(share);
        _controls.Children.Add(PeerLook.Note("Web adresi orada tarayıcıda açılır; başka bir yazı orada panoya kopyalanır."));
    }

    // Görünen sekme birkaç saniyede bir yenilenir. Kaydırıcı sürüklenirken yenilenmez.
    async Task RefreshAsync()
    {
        if (_busy || !IsVisible || _link is not { IsOpen: true } || System.Windows.Input.Mouse.Captured != null)
            return;
        _busy = true;
        try
        {
            var tab = _tabs.SelectedItem;
            if (tab == _tabs.Items[1] && await RequestAsync("status") is { } status)
                ShowStatus(status);
            else if (tab == _tabs.Items[2] && await RequestAsync("audio") is { } audio)
                ShowSound(audio);
            else if (tab == _lightsTab && await RequestAsync("lights") is { } lights && _lights.Children.Count == 0)
                ShowLights(lights);
        }
        finally
        {
            _busy = false;
        }
    }

    void ShowStatus(JsonElement status)
    {
        _status.Children.Clear();
        if (!status.GetProperty("enabled").GetBoolean())
        {
            _status.Children.Add(PeerLook.Note(status.TryGetProperty("message", out var m) ? m.GetString() ?? "" : ""));
            return;
        }

        if (status.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object)
        {
            var title = media.GetProperty("title").GetString();
            var artist = media.GetProperty("artist").GetString();
            var playing = media.GetProperty("playing").GetBoolean() ? "Çalıyor" : "Duraklatıldı";
            _status.Children.Add(PeerLook.Heading("Medya"));
            _status.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(artist) ? title : $"{title} · {artist}", TextWrapping = TextWrapping.Wrap });
            _status.Children.Add(PeerLook.Note(playing));
        }

        _status.Children.Add(PeerLook.Heading("Durum"));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var row in status.GetProperty("rows").EnumerateArray())
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = PeerLook.Note(row.GetProperty("label").GetString() ?? "");
            label.Margin = new Thickness(0, 4, 12, 4);
            var value = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            value.Children.Add(new TextBlock { Text = row.GetProperty("value").GetString(), TextWrapping = TextWrapping.Wrap });
            if (row.TryGetProperty("percent", out var percent) && percent.ValueKind == JsonValueKind.Number)
                value.Children.Add(new ProgressBar { Value = percent.GetInt32(), Height = 4, Margin = new Thickness(0, 4, 0, 0), MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left, Width = 320 });
            Grid.SetRow(label, grid.RowDefinitions.Count - 1);
            Grid.SetRow(value, grid.RowDefinitions.Count - 1);
            Grid.SetColumn(value, 1);
            grid.Children.Add(label);
            grid.Children.Add(value);
        }
        _status.Children.Add(grid);
    }

    void ShowSound(JsonElement audio)
    {
        _sound.Children.Clear();
        if (!audio.GetProperty("enabled").GetBoolean())
        {
            _sound.Children.Add(PeerLook.Note(audio.TryGetProperty("message", out var m) ? m.GetString() ?? "" : ""));
            return;
        }

        foreach (var device in audio.GetProperty("devices").EnumerateArray())
        {
            var id = device.GetProperty("id").GetString() ?? "";
            var isDefault = device.GetProperty("default").GetBoolean();
            var header = new DockPanel { Margin = new Thickness(0, 14, 0, 6) };
            if (!isDefault)
            {
                var make = PeerLook.Button("Varsayılan yap", async (_, _) => await ApplySoundAsync($"audio-default {id}"));
                make.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(make, Dock.Right);
                header.Children.Add(make);
            }
            header.Children.Add(new TextBlock
            {
                Text = isDefault ? $"{device.GetProperty("name").GetString()} (varsayılan)" : device.GetProperty("name").GetString(),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var volume = new Slider { Minimum = 0, Maximum = 100, Value = device.GetProperty("volume").GetInt32(), IsMoveToPointEnabled = true, Margin = new Thickness(0, 0, 12, 0) };
            volume.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(async (_, _) => await ApplySoundAsync($"audio-set {id} {(int)volume.Value}")));
            volume.PreviewMouseLeftButtonUp += async (_, _) =>
            {
                if (!volume.IsMouseCaptureWithin)
                    await ApplySoundAsync($"audio-set {id} {(int)volume.Value}");
            };
            var mute = new CheckBox { Content = "Sessiz", IsChecked = device.GetProperty("muted").GetBoolean(), VerticalAlignment = VerticalAlignment.Center };
            mute.Click += async (_, _) => await ApplySoundAsync($"audio-mute {id} {(mute.IsChecked == true ? 1 : 0)}");
            var row = new DockPanel();
            DockPanel.SetDock(mute, Dock.Right);
            row.Children.Add(mute);
            row.Children.Add(volume);

            _sound.Children.Add(header);
            _sound.Children.Add(row);
        }
    }

    async Task ApplySoundAsync(string line)
    {
        if (await RequestAsync(line) is { } audio)
            ShowSound(audio);
    }

    void ShowLights(JsonElement reply)
    {
        _lights.Children.Clear();
        if (!reply.GetProperty("enabled").GetBoolean())
        {
            _lights.Children.Add(PeerLook.Note(reply.TryGetProperty("message", out var m) ? m.GetString() ?? "" : ""));
            return;
        }

        var state = reply.GetProperty("state");
        var power = new CheckBox { Content = "Işıklar açık", IsChecked = state.GetProperty("on").GetBoolean(), Margin = new Thickness(0, 4, 0, 4) };
        power.Click += async (_, _) => await SetLightAsync("power", power.IsChecked == true ? "on" : "off");
        _lights.Children.Add(power);

        _lights.Children.Add(PeerLook.Heading("Parlaklık"));
        _lights.Children.Add(LightSlider(state.GetProperty("brightness").GetInt32(), 1, "brightness"));
        _lights.Children.Add(PeerLook.Heading("Hız"));
        _lights.Children.Add(LightSlider(state.GetProperty("speed").GetInt32(), 0, "speed"));

        _lights.Children.Add(PeerLook.Heading("Renk"));
        var colors = new WrapPanel();
        foreach (var hex in new[] { "FF5A00", "FF0000", "FFD60A", "30D158", "00C7BE", "0A84FF", "BF5AF2", "FFFFFF" })
        {
            var swatch = new Button
            {
                Width = 30,
                Height = 30,
                Margin = new Thickness(0, 0, 8, 8),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex)),
            };
            swatch.Click += async (_, _) => await SetLightAsync("color", hex);
            colors.Children.Add(swatch);
        }
        _lights.Children.Add(colors);

        foreach (var group in reply.GetProperty("effects").EnumerateArray().GroupBy(e => e.GetProperty("group").GetString() ?? ""))
        {
            _lights.Children.Add(PeerLook.Heading(group.Key));
            var row = new WrapPanel();
            foreach (var effect in group)
            {
                var id = effect.GetProperty("id").GetString() ?? "";
                row.Children.Add(PeerLook.Button(effect.GetProperty("label").GetString() ?? "", async (_, _) => await SetLightAsync("effect", id), primary: id == state.GetProperty("effect").GetString()));
            }
            _lights.Children.Add(row);
        }

        _lights.Children.Add(PeerLook.Heading("Armoury Crate"));
        _lights.Children.Add(PeerLook.Button("Işıkları Armoury Crate'e bırak", async (_, _) => await ApplyLightsAsync("lights-release")));
    }

    Slider LightSlider(int value, int minimum, string key)
    {
        var slider = new Slider { Minimum = minimum, Maximum = 100, Value = value, IsMoveToPointEnabled = true, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, Width = 420 };
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(async (_, _) => await SetLightAsync(key, ((int)slider.Value).ToString())));
        slider.PreviewMouseLeftButtonUp += async (_, _) =>
        {
            if (!slider.IsMouseCaptureWithin)
                await SetLightAsync(key, ((int)slider.Value).ToString());
        };
        return slider;
    }

    Task SetLightAsync(string key, string value) => ApplyLightsAsync($"lights-set {key} {value}");

    async Task ApplyLightsAsync(string line)
    {
        if (await RequestAsync(line) is { } lights)
            ShowLights(lights);
    }
}

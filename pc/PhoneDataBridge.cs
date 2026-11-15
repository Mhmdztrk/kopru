using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Windows.Media.Control;

// Telefonda arama gelince bilgisayarda çalan medyayı duraklatır; arama bitince sadece kendi duraklattıklarını sürdürür.
static class CallPause
{
    static readonly Lock Gate = new();
    static readonly HashSet<string> Paused = [];

    public static async Task PauseAsync()
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        foreach (var session in manager.GetSessions())
        {
            if (session.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                continue;
            if (await session.TryPauseAsync())
            {
                lock (Gate)
                    Paused.Add(session.SourceAppUserModelId);
            }
        }
    }

    public static async Task ResumeAsync()
    {
        string[] paused;
        lock (Gate)
        {
            paused = [.. Paused];
            Paused.Clear();
        }
        if (paused.Length == 0)
            return;

        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        foreach (var session in manager.GetSessions().Where(s => paused.Contains(s.SourceAppUserModelId)))
            await session.TryPlayAsync();
    }
}

record CallInfo(string State, string Number, string Name, bool Pause);

// Telefondan gelen SMS ve rehber. Diske hiç yazılmaz: Köprü kapanınca, izin kapatılınca ya da "sil" denince gider.
sealed class PhoneDataCache
{
    readonly Lock _gate = new();
    JsonElement? _threads;
    readonly Dictionary<long, JsonElement> _messages = [];
    JsonElement? _contacts;

    public event Action<string>? Changed;

    public JsonElement? Threads
    {
        get
        {
            lock (_gate)
                return _threads;
        }
    }

    public JsonElement? Contacts
    {
        get
        {
            lock (_gate)
                return _contacts;
        }
    }

    public JsonElement? Messages(long thread)
    {
        lock (_gate)
            return _messages.TryGetValue(thread, out var messages) ? messages : null;
    }

    // Telefonun son yanıtındaki hata, örneğin SMS paylaşımı kapalı ya da gönderilemedi.
    public string? LastError { get; private set; }

    public void Store(string command, JsonElement reply)
    {
        lock (_gate)
        {
            LastError = reply.TryGetProperty("error", out var error) ? error.GetString() : null;
            switch (command)
            {
                case "sms-threads":
                    _threads = reply.Clone();
                    break;
                case "sms-thread" when reply.TryGetProperty("thread", out var thread):
                    _messages[thread.GetInt64()] = reply.Clone();
                    break;
                case "contacts":
                    _contacts = reply.Clone();
                    break;
            }
        }
        Changed?.Invoke(command);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _threads = null;
            _messages.Clear();
            _contacts = null;
        }
        Changed?.Invoke("wipe");
    }
}

// Telefondaki SMS'ler: solda konuşmalar, sağda seçilenin mesajları, altta yanıt. Yeni mesaj rehberden ya da numarayla.
sealed class MessagesWindow : Window
{
    static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    readonly CompanionHub _companion;
    readonly ListBox _threads = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    readonly StackPanel _messages = new();
    readonly ScrollViewer _messageScroll;
    readonly TextBox _address = new() { Margin = new Thickness(0, 0, 0, 8) };
    readonly ComboBox _contacts = new() { Margin = new Thickness(0, 0, 0, 8), IsEditable = false };
    readonly TextBox _text = new() { MinHeight = 60, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
    readonly TextBlock _status = new() { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    long _thread = -1;

    public MessagesWindow(CompanionHub companion)
    {
        _companion = companion;
        Title = "Mesajlar";
        Width = 920;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");

        _messageScroll = new ScrollViewer { Content = _messages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _threads.SelectionChanged += (_, _) =>
        {
            if (_threads.SelectedItem is ListBoxItem { Tag: (long thread, string address) })
            {
                _thread = thread;
                _address.Text = address;
                _ = _companion.RequestPhoneDataAsync("sms-thread", thread.ToString(CultureInfo.InvariantCulture));
                ShowMessages();
            }
        };
        _contacts.SelectionChanged += (_, _) =>
        {
            if (_contacts.SelectedItem is ComboBoxItem { Tag: string number })
            {
                _thread = -1;
                _threads.SelectedItem = null;
                _address.Text = number;
                _messages.Children.Clear();
            }
        };

        var send = new Button { Content = "Gönder", Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        send.SetResourceReference(StyleProperty, "PrimaryButton");
        send.Click += async (_, _) => await SendAsync();
        _text.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                await SendAsync();
            }
        };

        var refresh = new Button { Content = "Yenile", Margin = new Thickness(0, 0, 8, 0) };
        refresh.Click += (_, _) => Request();
        var wipe = new Button { Content = "Bilgisayardan sil ve kapat" };
        wipe.Click += (_, _) =>
        {
            _companion.PhoneData.Clear();
            Close();
        };

        var left = new DockPanel { Margin = new Thickness(16, 16, 8, 16) };
        var leftTop = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        leftTop.Children.Add(refresh);
        leftTop.Children.Add(wipe);
        DockPanel.SetDock(leftTop, Dock.Top);
        left.Children.Add(leftTop);
        left.Children.Add(_threads);

        var right = new DockPanel { Margin = new Thickness(8, 16, 16, 16) };
        var compose = new StackPanel();
        compose.Children.Add(new TextBlock { Text = "Rehberden seç", Margin = new Thickness(0, 0, 0, 4) });
        compose.Children.Add(_contacts);
        compose.Children.Add(new TextBlock { Text = "Numara", Margin = new Thickness(0, 0, 0, 4) });
        compose.Children.Add(_address);
        compose.Children.Add(_text);
        compose.Children.Add(send);
        compose.Children.Add(_status);
        DockPanel.SetDock(compose, Dock.Bottom);
        right.Children.Add(compose);
        right.Children.Add(_messageScroll);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        Content = grid;

        _companion.PhoneData.Changed += OnChanged;
        Closed += (_, _) => _companion.PhoneData.Changed -= OnChanged;
        ShowThreads();
        ShowContacts();
        Request();
    }

    void Request()
    {
        _ = _companion.RequestPhoneDataAsync("sms-threads", "");
        _ = _companion.RequestPhoneDataAsync("contacts", "");
        _status.Text = _companion.Connected ? "Telefondan isteniyor…" : "Telefon bağlı değil.";
    }

    void OnChanged(string command) => Dispatcher.BeginInvoke(() =>
    {
        switch (command)
        {
            case "sms-threads":
                ShowThreads();
                break;
            case "sms-thread":
                ShowMessages();
                break;
            case "contacts":
                ShowContacts();
                break;
            case "sms-send":
                _status.Text = _companion.PhoneData.LastError ?? "Gönderildi.";
                _ = _companion.RequestPhoneDataAsync("sms-threads", "");
                if (_thread >= 0)
                    _ = _companion.RequestPhoneDataAsync("sms-thread", _thread.ToString(CultureInfo.InvariantCulture));
                break;
            case "wipe":
                Close();
                break;
        }
    });

    void ShowThreads()
    {
        var reply = _companion.PhoneData.Threads;
        _threads.Items.Clear();
        if (reply is not { } data)
            return;
        if (data.TryGetProperty("error", out var error))
        {
            _status.Text = error.GetString();
            return;
        }
        _status.Text = "";
        foreach (var thread in data.GetProperty("threads").EnumerateArray())
        {
            var address = thread.GetProperty("address").GetString() ?? "";
            var name = thread.GetProperty("name").GetString() ?? "";
            var panel = new StackPanel { Margin = new Thickness(4, 6, 4, 6) };
            panel.Children.Add(new TextBlock
            {
                Text = name.Length > 0 ? $"{name}  ({address})" : address,
                FontWeight = thread.GetProperty("unread").GetBoolean() ? FontWeights.Bold : FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            panel.Children.Add(new TextBlock { Text = Time(thread.GetProperty("date").GetInt64()), FontSize = 12, Opacity = 0.7 });
            panel.Children.Add(new TextBlock { Text = thread.GetProperty("snippet").GetString(), TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.85 });
            _threads.Items.Add(new ListBoxItem { Content = panel, Tag = (thread.GetProperty("thread").GetInt64(), address) });
        }
    }

    void ShowMessages()
    {
        _messages.Children.Clear();
        if (_thread < 0 || _companion.PhoneData.Messages(_thread) is not { } data)
            return;
        if (data.TryGetProperty("error", out var error))
        {
            _status.Text = error.GetString();
            return;
        }

        foreach (var message in data.GetProperty("messages").EnumerateArray())
        {
            var sent = message.GetProperty("sent").GetBoolean();
            var bubble = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(sent ? 80 : 0, 4, sent ? 0 : 80, 4),
                HorizontalAlignment = sent ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = message.GetProperty("body").GetString(), TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = Time(message.GetProperty("date").GetInt64()), FontSize = 11, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Right },
                    },
                },
            };
            bubble.SetResourceReference(Border.BackgroundProperty, sent ? "AccentFillColorDefaultBrush" : "SubtleFillColorSecondaryBrush");
            if (sent)
                bubble.SetResourceReference(TextElement.ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
            _messages.Children.Add(bubble);
        }
        _messageScroll.ScrollToEnd();
    }

    void ShowContacts()
    {
        _contacts.Items.Clear();
        if (_companion.PhoneData.Contacts is not { } data || data.TryGetProperty("error", out _))
        {
            _contacts.IsEnabled = false;
            _contacts.Items.Add(new ComboBoxItem { Content = "Rehber paylaşımı kapalı" });
            _contacts.SelectedIndex = 0;
            return;
        }
        _contacts.IsEnabled = true;
        foreach (var contact in data.GetProperty("contacts").EnumerateArray())
        {
            var name = contact.GetProperty("name").GetString();
            foreach (var number in contact.GetProperty("numbers").EnumerateArray())
                _contacts.Items.Add(new ComboBoxItem { Content = $"{name}  ·  {number.GetString()}", Tag = number.GetString() });
        }
    }

    async Task SendAsync()
    {
        var address = _address.Text.Trim();
        var text = _text.Text.Trim();
        if (address.Length == 0 || text.Length == 0)
        {
            _status.Text = "Numara ve mesaj gerekli.";
            return;
        }
        var sent = await _companion.RequestPhoneDataAsync("sms-send", JsonSerializer.Serialize(new { address, text }));
        _status.Text = sent ? "Telefona iletildi, gönderiliyor…" : "Telefon bağlı değil.";
        if (sent)
            _text.Text = "";
    }

    static string Time(long unixMilliseconds)
    {
        var time = DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).LocalDateTime;
        return time.Date == DateTime.Today ? time.ToString("HH:mm", Turkish) : time.ToString("d MMM HH:mm", Turkish);
    }
}

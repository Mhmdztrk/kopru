using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

// Süren dosya aktarımları: telefona ve telefondan, diğer bilgisayarlara ve onlardan. Her satır bir dosya ya da
// birlikte gönderilen dosyalardır (klasör, pano, bırakılan dosyalar). Aktarımı yapan kod satırı açar, okuyup
// yazdıkça Add ile ilerletir; TransferPanel bunları yüzde, hız ve kalan süreyle gösterir.
sealed class TransferRow
{
    // Bu kadar süre hiç ilerlemeyen aktarım durmuş sayılır (karşı taraf dosyayı hiç istemedi ya da bağlantı asılı).
    const long StallMs = 90_000;
    const long SpeedWindowMs = 3000;

    readonly Lock _gate = new();
    readonly Queue<(long At, long Done)> _samples = new();
    readonly long _startedAt = Environment.TickCount64;
    string _name;
    long _total;
    long _done;
    long _fileTotal;
    long _fileDone;
    int _files;
    int _filesDone;
    long _lastProgressAt = Environment.TickCount64;
    long _finishedAt;
    bool _finished;
    string? _failure;

    internal TransferRow(string title, string name, bool outgoing, long total, int files, string? key)
    {
        Title = title;
        _name = name;
        Outgoing = outgoing;
        _total = total;
        _files = files;
        Key = key;
        // Karşının tek tek gönderdiği klasör dosyaları: kaç dosya geleceği bilinmez, yüzde o anki dosyanınki.
        Open = key != null;
    }

    public string Title { get; }
    public bool Outgoing { get; }
    internal string? Key { get; }
    internal bool Open { get; }

    internal bool Finished
    {
        get
        {
            lock (_gate)
                return _finished;
        }
    }

    internal long FinishedAt
    {
        get
        {
            lock (_gate)
                return _finishedAt;
        }
    }

    internal bool Failed
    {
        get
        {
            lock (_gate)
                return _failure != null;
        }
    }

    // Sıradaki dosya başlıyor.
    public void NextFile(string name, long size)
    {
        lock (_gate)
        {
            _name = name;
            _fileTotal = size;
            _fileDone = 0;
            _lastProgressAt = Environment.TickCount64;
        }
    }

    public void Add(long bytes)
    {
        lock (_gate)
        {
            _done += bytes;
            _fileDone += bytes;
            _lastProgressAt = Environment.TickCount64;
        }
    }

    // Bir dosya bitti (ya da yarıda kaldı). Bütün dosyalar bitince satır biter.
    public void FileDone(string? failure = null)
    {
        lock (_gate)
        {
            _filesDone++;
            if (failure != null)
                _failure ??= failure;
            if (_filesDone >= _files && !_finished)
            {
                _finished = true;
                _finishedAt = Environment.TickCount64;
            }
        }
    }

    public void Finish(string? failure = null)
    {
        lock (_gate)
        {
            if (failure != null)
                _failure ??= failure;
            if (_finished)
                return;
            _finished = true;
            _finishedAt = Environment.TickCount64;
        }
    }

    // Aynı anahtarlı yeni dosya geldi: satır sürer (kısa süre önce bittiyse yeniden açılır).
    internal void Join(long total, int files)
    {
        lock (_gate)
        {
            _total += total;
            _files += files;
            _finished = false;
            _lastProgressAt = Environment.TickCount64;
        }
    }

    internal TransferView View(long now)
    {
        lock (_gate)
        {
            if (!_finished && now - _lastProgressAt > StallMs)
            {
                _failure ??= "Aktarım durdu: karşı taraf yanıt vermiyor.";
                _finished = true;
                _finishedAt = now;
            }

            // Hız son birkaç saniyedeki ilerlemeden: ağ yavaşlayınca kalan süre de hemen güncellenir.
            _samples.Enqueue((now, _done));
            while (_samples.Count > 2 && now - _samples.Peek().At > SpeedWindowMs)
                _samples.Dequeue();
            var first = _samples.Peek();
            var speed = now - first.At >= 500 ? (_done - first.Done) * 1000.0 / (now - first.At) : 0;

            var visible = _finished ? _failure != null || now - _startedAt > 400 || _done > 0 : now - _startedAt > 400 || _total > 4 << 20;
            if (_finished)
            {
                var summary = _failure ?? (_filesDone > 1
                    ? $"{_filesDone} dosya · {Transfers.Size(_done)} tamamlandı"
                    : $"{Transfers.Size(_done)} tamamlandı");
                return new TransferView(Title, _name, _failure == null ? 1 : null, summary, _failure != null, true, visible);
            }

            var parts = new List<string>();
            double? fraction;
            if (Open)
            {
                fraction = _fileTotal > 0 ? Math.Clamp(_fileDone / (double)_fileTotal, 0, 1) : null;
                parts.Add($"{_filesDone + 1}. dosya");
                if (fraction is { } part)
                    parts.Add($"%{part * 100:0}");
                parts.Add($"{Transfers.Size(_done)} geldi");
            }
            else
            {
                fraction = _total > 0 ? Math.Clamp(_done / (double)_total, 0, 1) : null;
                if (fraction is { } part)
                    parts.Add($"%{part * 100:0}");
                parts.Add(_total > 0 ? $"{Transfers.Size(_done)} / {Transfers.Size(_total)}" : Transfers.Size(_done));
                if (_files > 1)
                    parts.Add($"{Math.Min(_filesDone + 1, _files)}/{_files} dosya");
            }
            if (speed > 0)
            {
                parts.Add($"{Transfers.Size((long)speed)}/sn");
                if (!Open && _total > _done)
                    parts.Add($"{Transfers.Duration((_total - _done) / speed)} kaldı");
            }
            else if (_done == 0)
            {
                parts.Add("bekleniyor…");
            }
            return new TransferView(Title, _name, fraction, string.Join(" · ", parts), false, false, visible);
        }
    }
}

sealed record TransferView(string Title, string Name, double? Fraction, string Detail, bool Failed, bool Done, bool Visible);

static class Transfers
{
    const long KeepDoneMs = 4000;
    const long KeepFailedMs = 12000;
    const long JoinWithinMs = 4000;
    static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    static readonly Lock Gate = new();
    static readonly List<TransferRow> Rows = [];

    // Yeni aktarım başladı: panel açılır.
    public static event Action? Started;

    // files: birlikte gönderilen dosya sayısı, total: hepsinin boyu. key verilirse aynı anahtarlı süren ya da az önce
    // biten satıra eklenir; karşının klasör olarak gönderdiği dosyalar böylece tek satırda görünür.
    public static TransferRow Begin(string title, string name, bool outgoing, long total, int files = 1, string? key = null)
    {
        TransferRow row;
        lock (Gate)
        {
            Prune(Environment.TickCount64);
            var now = Environment.TickCount64;
            var joined = key == null ? null : Rows.LastOrDefault(r => r.Key == key && !r.Failed && (!r.Finished || now - r.FinishedAt < JoinWithinMs));
            if (joined != null)
            {
                joined.Join(total, files);
                row = joined;
            }
            else
            {
                row = new TransferRow(title, name, outgoing, total, files, key);
                Rows.Add(row);
            }
        }
        Started?.Invoke();
        return row;
    }

    // Tek dosya.
    public static TransferRow Single(string title, string name, bool outgoing, long size)
    {
        var row = Begin(title, name, outgoing, size);
        row.NextFile(name, size);
        return row;
    }

    public static List<TransferView> Snapshot()
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            var views = Rows.Select(row => row.View(now)).ToList();
            Prune(now);
            return views;
        }
    }

    public static bool Any
    {
        get
        {
            lock (Gate)
                return Rows.Count > 0;
        }
    }

    static void Prune(long now) =>
        Rows.RemoveAll(row => row.Finished && now - row.FinishedAt > (row.Failed ? KeepFailedMs : KeepDoneMs));

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.00", Turkish) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", Turkish) + " MB",
        >= 1L << 10 => (bytes / 1024.0).ToString("0", Turkish) + " KB",
        _ => $"{bytes} bayt",
    };

    public static string Duration(double seconds)
    {
        var total = (long)Math.Ceiling(seconds);
        return total switch
        {
            < 60 => $"{Math.Max(1, total)} sn",
            < 3600 => $"{total / 60} dk {total % 60} sn",
            _ => $"{total / 3600} sa {total % 3600 / 60} dk",
        };
    }
}

// Ekranın sağ altında, odak almayan küçük pencere. Aktarım başlayınca açılır, hepsi bitince birkaç saniye sonra
// kapanır. Kullanıcı kapatırsa yeni bir aktarım başlayana kadar açılmaz.
sealed class TransferPanel
{
    const double PanelWidth = 380;
    const double Gap = 12;
    const int MaxRows = 5;

    readonly DispatcherTimer _timer;
    readonly StackPanel _list = new() { Margin = new Thickness(14, 10, 14, 12) };
    Window? _window;
    bool _dismissed;

    public TransferPanel(Dispatcher dispatcher)
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => Refresh(), dispatcher);
        _timer.Stop();
        Transfers.Started += () => dispatcher.BeginInvoke(() =>
        {
            _dismissed = false;
            if (!_timer.IsEnabled)
                _timer.Start();
        });
    }

    void Refresh()
    {
        var views = Transfers.Snapshot().Where(view => view.Visible).ToList();
        if (!Transfers.Any)
            _timer.Stop();
        if (views.Count == 0 || _dismissed)
        {
            _window?.Hide();
            return;
        }

        _list.Children.Clear();
        foreach (var view in views.TakeLast(MaxRows))
            _list.Children.Add(Row(view));
        if (views.Count > MaxRows)
            _list.Children.Insert(0, PeerLook.Note($"+{views.Count - MaxRows} aktarım daha"));
        Show();
    }

    static FrameworkElement Row(TransferView view)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        panel.Children.Add(new TextBlock { Text = view.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(new TextBlock { Text = view.Name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
        panel.Children.Add(new ProgressBar
        {
            Height = 6,
            Minimum = 0,
            Maximum = 1,
            Value = view.Fraction ?? 0,
            IsIndeterminate = view.Fraction == null && !view.Done,
            Margin = new Thickness(0, 6, 0, 4),
        });
        var detail = PeerLook.Note(view.Detail);
        if (view.Failed)
            detail.Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0x34, 0x38));
        panel.Children.Add(detail);
        return panel;
    }

    void Show()
    {
        if (_window == null)
        {
            _window = new Window
            {
                Title = "Dosya aktarımları",
                Width = PanelWidth,
                SizeToContent = SizeToContent.Height,
                WindowStyle = WindowStyle.ToolWindow,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                Content = _list,
            };
            PeerLook.Apply(_window);
            _window.SizeChanged += (_, _) => Place();
            // Kapatmak gizler: aktarım sürer, yeni aktarım başlayınca yeniden görünür.
            _window.Closing += (_, e) =>
            {
                e.Cancel = true;
                _dismissed = true;
                _window.Hide();
            };
        }
        if (!_window.IsVisible)
        {
            _window.Show();
            Place();
        }
    }

    void Place()
    {
        if (_window == null)
            return;
        var area = SystemParameters.WorkArea;
        _window.Left = area.Right - _window.ActualWidth - Gap;
        _window.Top = area.Bottom - _window.ActualHeight - Gap;
    }
}

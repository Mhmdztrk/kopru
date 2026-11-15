using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

// Telefonun bilgisayarla paylaştığı klasör. Klasöre çift tıklayınca içine girilir, dosyaya çift tıklayınca ya da
// İndir'e basınca telefon dosyayı gönderir; telefondan gelen her dosya gibi İndirilenler'e kaydedilir.
// Telefon kendi Ayarlar'ında klasör seçmedikçe hiçbir şey görünmez. Telefonda "dosya atabilsin" açıksa pencereye
// sürüklenen dosya ve klasörler telefonda o an açık olan klasöre kaydedilir.
sealed class PhoneFilesWindow : Window
{
    static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    const int MaxDropFiles = 2000;

    readonly CompanionHub _companion;
    readonly FileBridge _files;
    readonly Permissions _permissions;
    readonly DispatcherTimer _reload = new() { Interval = TimeSpan.FromMilliseconds(600) };
    readonly ListBox _items = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    readonly TextBlock _path = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _status = new() { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly Button _back = new() { Content = "Geri", Margin = new Thickness(0, 0, 8, 0) };

    // Gezilen klasörler: (kimlik, ad). İlki paylaşılan klasörün kendisi.
    readonly List<(string Id, string Name)> _trail = [("", "Paylaşılan klasör")];

    // Telefon bu klasöre dosya atılmasına izin veriyor mu (son listeden).
    bool _writable;

    // Sürükle-bırak ile atılanlar: telefon her dosya için kaydedildi ya da kaydedilemedi diye yanıt verir.
    int _total;
    int _waiting;
    int _saved;
    int _failed;
    string? _lastError;

    // Bırakılan dosyaların aktarım paneli satırları: telefon hepsine yanıt verince kapanır.
    readonly List<TransferRow> _batches = [];

    public PhoneFilesWindow(CompanionHub companion, FileBridge files, Permissions permissions)
    {
        _companion = companion;
        _files = files;
        _permissions = permissions;
        Title = "Telefonun dosyaları";
        Width = 640;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");

        _back.Click += (_, _) =>
        {
            if (_trail.Count > 1)
                _trail.RemoveAt(_trail.Count - 1);
            Load();
        };
        var refresh = new Button { Content = "Yenile", Margin = new Thickness(0, 0, 8, 0) };
        refresh.Click += (_, _) => Load();
        var download = new Button { Content = "İndir" };
        download.SetResourceReference(StyleProperty, "PrimaryButton");
        download.Click += (_, _) => Open(_items.SelectedItem as ListBoxItem);
        _items.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left)
                Open(_items.SelectedItem as ListBoxItem);
        };

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_back);
        buttons.Children.Add(refresh);
        buttons.Children.Add(download);
        DockPanel.SetDock(buttons, Dock.Right);
        top.Children.Add(buttons);
        top.Children.Add(_path);

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(_status);
        root.Children.Add(_items);
        Content = root;

        _companion.PhoneFilesReplied += OnReply;
        _reload.Tick += (_, _) =>
        {
            _reload.Stop();
            Load(byUser: false);
        };
        Closed += (_, _) =>
        {
            _companion.PhoneFilesReplied -= OnReply;
            _reload.Stop();
        };
        FileDropTarget.Attach(this, dropped => _ = SendToPhoneAsync(dropped));
        Load();
    }

    // Kullanıcı başka klasöre geçince ya da yenileyince biten aktarımın sonucu artık gösterilmez.
    void Load(bool byUser = true)
    {
        if (byUser && _waiting == 0)
            _total = 0;
        _path.Text = string.Join(" / ", _trail.Select(t => t.Name));
        _back.IsEnabled = _trail.Count > 1;
        _items.Items.Clear();
        _status.Text = _companion.Connected ? "Telefondan isteniyor…" : "Telefon bağlı değil.";
        _ = _companion.RequestPhoneFilesAsync("files-list", _trail[^1].Id);
    }

    void Open(ListBoxItem? item)
    {
        if (item?.Tag is not (string id, string name, bool folder))
            return;
        if (folder)
        {
            _trail.Add((id, name));
            Load();
            return;
        }
        if (!_permissions.FileSharing)
        {
            _status.Text = "Önce Ayarlar'da dosya alışverişine izin verin, dosya ondan sonra kaydedilebilir.";
            return;
        }
        _status.Text = $"{name} telefondan isteniyor. Gelince İndirilenler/Köprü klasörüne kaydedilir.";
        _ = _companion.RequestPhoneFilesAsync("files-get", id);
    }

    void OnReply(string command, JsonElement reply) => Dispatcher.BeginInvoke(() =>
    {
        if (command == "files-saved")
        {
            OnSaved(reply);
            return;
        }
        if (reply.TryGetProperty("error", out var error))
        {
            _status.Text = error.GetString();
            return;
        }
        if (command != "files-list")
            return;

        _writable = reply.TryGetProperty("writable", out var writable) && writable.GetBoolean();
        _items.Items.Clear();
        foreach (var entry in reply.GetProperty("items").EnumerateArray())
        {
            var name = entry.GetProperty("name").GetString() ?? "";
            var folder = entry.GetProperty("folder").GetBoolean();
            var detail = folder ? "Klasör" : Size(entry.GetProperty("size").GetInt64());
            var modified = entry.GetProperty("modified").GetInt64();
            if (modified > 0)
                detail += "  ·  " + DateTimeOffset.FromUnixTimeMilliseconds(modified).LocalDateTime.ToString("d MMM yyyy HH:mm", Turkish);

            var row = new DockPanel { Margin = new Thickness(4, 6, 4, 6) };
            var meta = new TextBlock { Text = detail, Opacity = 0.7, Margin = new Thickness(12, 0, 0, 0) };
            DockPanel.SetDock(meta, Dock.Right);
            row.Children.Add(meta);
            row.Children.Add(new TextBlock
            {
                Text = (folder ? "📁  " : "📄  ") + name,
                FontWeight = folder ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            _items.Items.Add(new ListBoxItem { Content = row, Tag = (entry.GetProperty("id").GetString() ?? "", name, folder) });
        }
        if (_total > 0)
            ShowProgress();
        else if (_items.Items.Count == 0)
            _status.Text = _writable ? "Klasör boş. Bilgisayardan dosya atmak için dosyaları buraya sürükleyip bırakın." : "Klasör boş.";
        else
            _status.Text = "Klasöre girmek ya da dosyayı indirmek için çift tıklayın." +
                (_writable ? " Bilgisayardan dosya atmak için dosyaları buraya sürükleyip bırakın." : "");
    });

    async Task SendToPhoneAsync(string[] dropped)
    {
        if (!_companion.Connected)
        {
            _status.Text = "Telefon bağlı değil.";
            return;
        }
        if (!_permissions.FileSharing)
        {
            _status.Text = "Önce Ayarlar'da dosya alışverişine izin verin, sonra dosyaları yeniden bırakın.";
            return;
        }
        if (!_writable)
        {
            _status.Text = "Telefon bu klasöre dosya atılmasına izin vermiyor. Telefonda Köprü'nün Ayarlar sekmesinden " +
                "\"Bilgisayar bu klasöre dosya atabilsin\"i açın. Bu seçenek yoksa telefondaki Köprü'yü güncelleyin.";
            return;
        }

        var folder = _trail[^1].Id;
        _status.Text = "Dosyalar hazırlanıyor…";
        var files = await Task.Run(() => Collect(dropped));
        if (files.Count == 0)
        {
            _status.Text = "Gönderilecek dosya yok; boş klasörler gönderilmez.";
            return;
        }
        if (files.Count > MaxDropFiles)
        {
            _status.Text = $"Bir seferde en çok {MaxDropFiles} dosya atılabilir. Daha az dosya bırakın.";
            return;
        }

        if (_waiting == 0)
        {
            _total = 0;
            _saved = 0;
            _failed = 0;
            _lastError = null;
        }
        var bytes = await Task.Run(() => files.Sum(file => LengthOf(file.Path)));
        var batch = Transfers.Begin("Telefona gönderiliyor",
            files.Count == 1 ? Path.GetFileName(files[0].Path) : $"{files.Count} dosya", outgoing: true, bytes, files.Count);
        _batches.Add(batch);
        foreach (var (path, relative) in files)
        {
            if (!await _files.OfferAsync(path, folder, relative, batch))
            {
                _status.Text = "Telefona ulaşılamadı.";
                batch.Finish("Telefona ulaşılamadı.");
                return;
            }
            _total++;
            _waiting++;
            ShowProgress();
        }
    }

    static long LengthOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    // Bırakılan dosyalar ve klasörlerin içindekiler. Klasörün kendi adı göreli yolun başında kalır, telefonda
    // aynı klasör yapısı kurulur. Gizli ve sistem dosyaları atlanır.
    static List<(string Path, string Relative)> Collect(string[] dropped)
    {
        var result = new List<(string, string)>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        foreach (var path in dropped)
        {
            if (File.Exists(path))
            {
                result.Add((path, Path.GetFileName(path)));
                continue;
            }
            if (!Directory.Exists(path))
                continue;
            var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path;
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                {
                    result.Add((file, Path.GetRelativePath(root, file).Replace('\\', '/')));
                    if (result.Count > MaxDropFiles)
                        return result;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Okunamayan klasör atlanır.
            }
        }
        return result;
    }

    // Telefon bir dosyayı kaydetti ya da kaydedemedi. Açık klasöre kaydedildiyse liste kısa bir beklemeyle yenilenir,
    // art arda gelen yanıtlar tek yenilemede toplanır.
    void OnSaved(JsonElement reply)
    {
        if (_waiting > 0)
            _waiting--;
        if (reply.TryGetProperty("error", out var error))
        {
            _failed++;
            _lastError = error.GetString();
        }
        else
        {
            _saved++;
        }
        if (reply.TryGetProperty("folder", out var folder) && folder.GetString() == _trail[^1].Id)
        {
            _reload.Stop();
            _reload.Start();
        }
        // Telefon kaydedemediyse (izin kapalı, yer yok) bilgisayardaki gönderme bitmiş görünse de hata gösterilir.
        if (_waiting == 0)
        {
            foreach (var batch in _batches)
                batch.Finish(_failed > 0 ? _lastError : null);
            _batches.Clear();
        }
        ShowProgress();
    }

    void ShowProgress()
    {
        if (_total == 0)
            return;
        if (_waiting > 0)
            _status.Text = $"Telefona gönderiliyor: {_saved + _failed} / {_total} dosya…";
        else if (_failed == 0)
            _status.Text = _total == 1 ? "Dosya telefona kaydedildi." : $"{_saved} dosya telefona kaydedildi.";
        else
            _status.Text = $"{_saved} dosya kaydedildi, {_failed} dosya kaydedilemedi: {_lastError}";
    }

    static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} bayt",
    };
}

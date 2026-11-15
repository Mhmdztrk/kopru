using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

// Diğer bilgisayarın paylaştığı klasörler. En üstte paylaşılan klasörler durur; klasöre çift tıklayınca içine girilir.
// İndir'e basınca seçilen dosya ya da klasör (alt klasörleriyle) buradaki İndirilenler klasörüne gelir. Orada hiçbir şey
// silinemez, değiştirilemez. Klasör orada "dosya atılabilsin" diye işaretliyse pencereye sürüklenen dosya ve klasörler
// o an açık olan klasöre kaydedilir. Klasör orada Bilgisayarlar bölümünden paylaşılmalı.
sealed class PeerFilesWindow : Window
{
    static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    readonly PeerComputer _peer;
    readonly ComputerPeers _peers;
    readonly ListBox _items = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Stretch, SelectionMode = SelectionMode.Extended };
    readonly TextBlock _path = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _status = PeerLook.Note();
    readonly Button _back = new() { Content = "Geri", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 5, 12, 5) };
    readonly Button _download = new() { Content = "İndir", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 5, 14, 5) };
    readonly Button _open = new() { Content = "İndirilenleri aç", Padding = new Thickness(12, 5, 12, 5) };

    // Gezilen yer: paylaşılan klasörün kimliği ve içindeki göreli yol. Kimlik boşsa paylaşılan klasörlerin listesi.
    string _share = "";
    string _shareName = "";
    readonly Dictionary<string, bool> _writable = [];
    readonly List<string> _trail = [];
    bool _busy;

    sealed record Row(string Name, bool Folder, string Share);

    public PeerFilesWindow(PeerComputer peer, ComputerPeers peers)
    {
        _peer = peer;
        _peers = peers;
        Title = $"{peer.Name} dosyaları";
        Width = 680;
        Height = 580;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        PeerLook.Apply(this);
        if (PeerLook.Primary is { } primary)
            _download.Style = primary;

        _back.Click += (_, _) => Up();
        _download.Click += async (_, _) => await DownloadAsync();
        _open.Click += (_, _) => ShellLauncher.Open(Folders.Downloads.Prepare());
        _items.MouseDoubleClick += async (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && _items.SelectedItem is ListBoxItem { Tag: Row row })
            {
                if (row.Folder)
                    Enter(row);
                else
                    await DownloadAsync();
            }
        };
        _items.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Back)
                Up();
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_back);
        buttons.Children.Add(_download);
        buttons.Children.Add(_open);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(buttons, Dock.Right);
        top.Children.Add(buttons);
        top.Children.Add(_path);

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        _status.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(_status);
        root.Children.Add(_items);
        Content = root;

        FileDropTarget.Attach(this, dropped => _ = UploadAsync(dropped));
        _ = LoadAsync();
    }

    bool Writable => _share.Length > 0 && _writable.GetValueOrDefault(_share);

    async Task UploadAsync(string[] dropped)
    {
        if (_busy)
            return;
        if (_share.Length == 0)
        {
            _status.Text = "Dosya atmak için önce paylaşılan klasörlerden birine girin, sonra dosyaları yeniden bırakın.";
            return;
        }
        if (!Writable)
        {
            _status.Text = ComputerPeers.ShareWriteDisabledMessage + " Kutu yoksa oradaki Köprü'yü güncelleyin.";
            return;
        }

        _busy = true;
        _download.IsEnabled = false;
        var progress = new Progress<string>(text => _status.Text = text);
        var folder = RelativePath();
        var (count, failure) = await ComputerPeers.UploadAsync(_peer, _share, folder, dropped, progress);
        _busy = false;
        _download.IsEnabled = true;

        if (count > 0)
        {
            var place = string.Join("/", new[] { _shareName }.Concat(_trail));
            await _peers.SendMessageAsync(_peer, count == 1 ? $"{place} klasörüne 1 dosya atıldı" : $"{place} klasörüne {count} dosya atıldı");
            await LoadAsync();
        }
        _status.Text = failure != null
            ? (count > 0 ? $"{count} dosya atıldı, sonra durdu: {failure}" : failure)
            : count == 0
                ? "Gönderilecek dosya yok; boş klasörler gönderilmez."
                : $"{count} dosya {_peer.Name} bilgisayarına, bu klasöre kaydedildi.";
    }

    void Enter(Row row)
    {
        if (_share.Length == 0)
        {
            _share = row.Share;
            _shareName = row.Name;
        }
        else
        {
            _trail.Add(row.Name);
        }
        _ = LoadAsync();
    }

    void Up()
    {
        if (_trail.Count > 0)
            _trail.RemoveAt(_trail.Count - 1);
        else
            _share = "";
        _ = LoadAsync();
    }

    string RelativePath(string? name = null) => string.Join('/', name == null ? _trail : [.. _trail, name]);

    async Task LoadAsync()
    {
        _path.Text = _share.Length == 0 ? "Paylaşılan klasörler" : string.Join(" / ", new[] { _shareName }.Concat(_trail));
        _back.IsEnabled = _share.Length > 0;
        _items.Items.Clear();
        _status.Text = $"{_peer.Name} bilgisayarından isteniyor…";

        if (_share.Length == 0)
        {
            var (shares, failure) = await _peers.SharesOfAsync(_peer);
            if (shares == null)
            {
                _status.Text = failure;
                return;
            }
            _writable.Clear();
            foreach (var (id, name, writable) in shares)
            {
                _writable[id] = writable;
                _items.Items.Add(Item(new Row(name, true, id), writable ? "Paylaşılan klasör · dosya atılabilir" : "Paylaşılan klasör"));
            }
            _status.Text = shares.Count == 0
                ? $"{_peer.Name} henüz bir klasör paylaşmamış. Orada Köprü'de Bilgisayarlar bölümünden \"Klasör paylaş\"a basılmalı."
                : "Klasöre girmek için çift tıklayın. Seçip İndir'e basınca klasör, alt klasörleriyle buraya gelir.";
            return;
        }

        var (items, error) = await _peers.BrowseAsync(_peer, _share, RelativePath());
        if (items == null)
        {
            _status.Text = error;
            return;
        }
        foreach (var item in items)
        {
            var detail = item.Folder ? "Klasör" : Size(item.Size);
            if (item.Modified > 0)
                detail += "  ·  " + DateTimeOffset.FromUnixTimeMilliseconds(item.Modified).LocalDateTime.ToString("d MMM yyyy HH:mm", Turkish);
            _items.Items.Add(Item(new Row(item.Name, item.Folder, _share), detail));
        }
        var drop = Writable ? " Buraya dosya atmak için dosyaları bu pencereye sürükleyip bırakın." : "";
        _status.Text = (items.Count == 0 ? "Klasör boş." : "Klasöre girmek için çift tıklayın, dosyayı indirmek için çift tıklayın ya da seçip İndir'e basın.") + drop;
    }

    static ListBoxItem Item(Row row, string detail)
    {
        var line = new DockPanel { Margin = new Thickness(4, 6, 4, 6) };
        var meta = PeerLook.Note(detail);
        meta.TextWrapping = TextWrapping.NoWrap;
        meta.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(meta, Dock.Right);
        line.Children.Add(meta);
        line.Children.Add(new TextBlock
        {
            Text = (row.Folder ? "📁  " : "📄  ") + row.Name,
            FontWeight = row.Folder ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        return new ListBoxItem { Content = line, Tag = row };
    }

    // Seçilen her öğe sırayla indirilir; paylaşılan klasörün kendisi de bütünüyle indirilebilir.
    async Task DownloadAsync()
    {
        var rows = _items.SelectedItems.Cast<ListBoxItem>().Select(item => (Row)item.Tag).ToList();
        if (rows.Count == 0 || _busy)
        {
            if (rows.Count == 0)
                _status.Text = "Önce indirilecek dosyayı ya da klasörü seçin.";
            return;
        }

        _busy = true;
        _download.IsEnabled = false;
        var progress = new Progress<string>(text => _status.Text = text);
        var files = 0;
        string? saved = null;
        string? failure = null;
        foreach (var row in rows)
        {
            var (path, count, error) = _share.Length == 0
                ? await _peers.FetchAsync(_peer, row.Share, "", progress)
                : await _peers.FetchAsync(_peer, _share, RelativePath(row.Name), progress);
            files += count;
            saved = path ?? saved;
            failure = error;
            if (error != null)
                break;
        }
        _busy = false;
        _download.IsEnabled = true;

        _status.Text = failure != null
            ? failure
            : files == 0
                ? "İndirilecek dosya yok; boş klasörler indirilmez."
                : $"{files} dosya indirildi: {(rows.Count == 1 && saved != null ? saved : Folders.Downloads.Current)}";
    }

    static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} bayt",
    };
}

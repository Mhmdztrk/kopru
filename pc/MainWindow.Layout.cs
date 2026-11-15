using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

// Fare geçişi düzeni: bilgisayarlar 5×3'lük bir ızgaraya, masadaki yerlerine göre dizilir. Kutular sürüklenerek taşınır,
// bir kutu dolu bir hücreye bırakılırsa yer değiştirirler. Düzen değişince düzendeki bütün bilgisayarlara gönderilir;
// böylece hepsinde aynı düzen ve aynı Ctrl+Alt+F numaraları olur.
sealed partial class MainWindow
{
    const int BoardColumns = 5;
    const int BoardRows = 3;
    const double CellWidth = 150;
    const double CellHeight = 92;
    const double CellGap = 12;
    const double DragThreshold = 4;
    const int MaxHotkey = 12;
    const int MaxLayoutEntries = BoardColumns * BoardRows;

    static readonly TimeSpan BoardRefresh = TimeSpan.FromSeconds(2);

    (LayoutEntry Entry, Border Tile, Point Start, double Left, double Top, bool Moved)? _drag;

    void SetUpLayoutBoard()
    {
        LayoutBoard.Width = BoardColumns * CellWidth + (BoardColumns - 1) * CellGap;
        LayoutBoard.Height = BoardRows * CellHeight + (BoardRows - 1) * CellGap;
        LayoutBoard.Background = Brushes.Transparent;
        LayoutBoard.MouseMove += OnBoardMouseMove;
        LayoutBoard.MouseLeftButtonUp += OnBoardMouseUp;
        LayoutBoard.LostMouseCapture += (_, _) =>
        {
            if (_drag != null)
                DrawLayout();
            _drag = null;
        };

        // Bağlantı durumları birkaç saniyede bir yenilenir; sadece bölüm görünürken ve sürükleme yokken.
        var refresh = new DispatcherTimer { Interval = BoardRefresh };
        refresh.Tick += (_, _) =>
        {
            if (_drag == null && IsVisible && PeersPage.Visibility == Visibility.Visible)
                DrawLayout();
        };
        refresh.Start();
        DrawLayout();
    }

    // Eski sürümün "sağında, solunda" ayarı düzene çevrilir; bu bilgisayar düzende yoksa ortaya konur. Bilgisayarın
    // adresi değişince parmak izi de değişir: aynı adlı eski kendi kutusu yenisiyle değiştirilir.
    void PrepareLayout()
    {
        var own = _server.Peers.OwnFingerprint;
        var layout = _settings.PeerLayout;
        var known = _server.Peers.Computers.ToDictionary(peer => peer.Fingerprint);
        var changed = false;

        if (layout.All(entry => entry.Fingerprint != own))
        {
            var stale = layout.FindIndex(entry => entry.Name == _server.Peers.OwnName && !known.ContainsKey(entry.Fingerprint));
            if (stale >= 0)
                layout[stale] = layout[stale] with { Fingerprint = own };
            else if (FreeCell(2, 1) is { } cell)
                layout.Add(new LayoutEntry(own, _server.Peers.OwnName, cell.Column, cell.Row));
            changed = true;
        }

        foreach (var (fingerprint, side) in _settings.PeerSides)
        {
            if (!known.TryGetValue(fingerprint, out var peer) || layout.Any(entry => entry.Fingerprint == fingerprint))
                continue;
            var home = layout.First(entry => entry.Fingerprint == own);
            var (column, row) = side switch
            {
                "left" => (home.Column - 1, home.Row),
                "right" => (home.Column + 1, home.Row),
                "top" => (home.Column, home.Row - 1),
                _ => (home.Column, home.Row + 1),
            };
            if (column is >= 0 and < BoardColumns && row is >= 0 and < BoardRows && Occupant(column, row) == null)
                layout.Add(new LayoutEntry(fingerprint, peer.Name, column, row));
        }
        if (_settings.PeerSides.Count > 0)
        {
            _settings.PeerSides.Clear();
            changed = true;
        }

        if (changed)
            _settings.Save();
    }

    LayoutEntry? Occupant(int column, int row) =>
        _settings.PeerLayout.FirstOrDefault(entry => entry.Column == column && entry.Row == row);

    // Verilen hücreye en yakın boş hücre: önce sağı, solu, üstü, altı.
    (int Column, int Row)? FreeCell(int column, int row)
    {
        var cells = Enumerable.Range(0, BoardRows)
            .SelectMany(r => Enumerable.Range(0, BoardColumns).Select(c => (Column: c, Row: r)))
            .Where(cell => Occupant(cell.Column, cell.Row) == null)
            .OrderBy(cell => Math.Abs(cell.Column - column) + Math.Abs(cell.Row - row))
            .ThenBy(cell => cell.Row == row ? 0 : 1)
            .ThenBy(cell => cell.Column >= column ? 0 : 1);
        return cells.Cast<(int, int)?>().FirstOrDefault();
    }

    void DrawLayout()
    {
        LayoutBoard.Children.Clear();
        for (var row = 0; row < BoardRows; row++)
        {
            for (var column = 0; column < BoardColumns; column++)
            {
                var slot = new Rectangle
                {
                    Width = CellWidth,
                    Height = CellHeight,
                    RadiusX = 8,
                    RadiusY = 8,
                    StrokeThickness = 1,
                    StrokeDashArray = [4, 3],
                };
                slot.SetResourceReference(Shape.StrokeProperty, "TextFillColorTertiaryBrush");
                Canvas.SetLeft(slot, column * (CellWidth + CellGap));
                Canvas.SetTop(slot, row * (CellHeight + CellGap));
                LayoutBoard.Children.Add(slot);
            }
        }

        var hotkeys = Hotkeys();
        foreach (var entry in _settings.PeerLayout)
        {
            var tile = Tile(entry, hotkeys.GetValueOrDefault(entry.Fingerprint));
            Canvas.SetLeft(tile, entry.Column * (CellWidth + CellGap));
            Canvas.SetTop(tile, entry.Row * (CellHeight + CellGap));
            LayoutBoard.Children.Add(tile);
        }

        ShowSpareComputers();
    }

    Border Tile(LayoutEntry entry, int hotkey)
    {
        var own = entry.Fingerprint == _server.Peers.OwnFingerprint;
        var peer = _server.Peers.Computers.FirstOrDefault(p => p.Fingerprint == entry.Fingerprint);
        var (state, color, detail) = TileState(entry, own, peer);

        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(Shape.FillProperty, color);
        var status = new TextBlock { Text = state, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var shortcut = new TextBlock { Text = hotkey > 0 ? $"Ctrl+Alt+F{hotkey}" : "", FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
        shortcut.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");

        var content = new StackPanel { Margin = new Thickness(12, 10, 10, 8) };
        var header = new DockPanel();
        if (!own)
        {
            var remove = new Button
            {
                Content = "×",
                Padding = new Thickness(6, 0, 6, 1),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Top,
                ToolTip = "Düzenden çıkar",
                Cursor = Cursors.Hand,
            };
            AutomationProperties.SetName(remove, $"{entry.Name} düzenden çıkar");
            remove.Click += (_, _) =>
            {
                _settings.PeerLayout.Remove(entry);
                SaveLayout();
            };
            DockPanel.SetDock(remove, Dock.Right);
            header.Children.Add(remove);
        }
        header.Children.Add(new TextBlock
        {
            Text = peer?.Name ?? entry.Name,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(header);
        content.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0), Children = { dot, status } });
        content.Children.Add(shortcut);

        var tile = new Border
        {
            Width = CellWidth,
            Height = CellHeight,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(own ? 2 : 1),
            Child = content,
            Cursor = Cursors.SizeAll,
            ToolTip = detail,
        };
        tile.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        if (own)
            tile.BorderBrush = (Brush)FindResource("BrandBrush");
        else
            tile.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        AutomationProperties.SetName(tile, $"{entry.Name}, {state}");

        tile.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && FindParent<Button>(source) != null)
                return;
            _drag = (entry, tile, e.GetPosition(LayoutBoard), Canvas.GetLeft(tile), Canvas.GetTop(tile), false);
            Panel.SetZIndex(tile, 1);
            LayoutBoard.CaptureMouse();
            e.Handled = true;
        };
        return tile;
    }

    static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        for (var current = child; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match)
                return match;
        }
        return null;
    }

    // Kutunun altındaki durum: bağlantı hazır mı, karşıda izin var mı, bu bilgisayarda eşleşmiş mi.
    (string State, string Color, string? Detail) TileState(LayoutEntry entry, bool own, PeerComputer? peer)
    {
        if (own)
            return ("Bu bilgisayar", "SystemFillColorSuccessBrush", null);
        if (peer == null)
            return ("Burada eşleşmemiş", "TextFillColorTertiaryBrush", "Bu bilgisayar düzende başka bir bilgisayardan geldi. Fareyi oraya geçirmek için onu da buraya ekleyin.");
        if (!_settings.PeerMessaging)
            return ("Bağlantı kapalı", "TextFillColorTertiaryBrush", null);
        if (_peerMouse?.IsReady(peer.Fingerprint) == true)
            return ("Hazır", "SystemFillColorSuccessBrush", null);
        return _peerMouse?.FailureOf(peer.Fingerprint) is { } failure
            ? (failure.Contains("izin", StringComparison.OrdinalIgnoreCase) ? "İzin kapalı" : "Ulaşılamıyor", "SystemFillColorCautionBrush", failure)
            : ("Bağlanılıyor…", "TextFillColorTertiaryBrush", null);
    }

    void OnBoardMouseMove(object sender, MouseEventArgs e)
    {
        if (_drag is not { } drag)
            return;
        var position = e.GetPosition(LayoutBoard);
        var (dx, dy) = (position.X - drag.Start.X, position.Y - drag.Start.Y);
        if (!drag.Moved && Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold)
            return;
        _drag = drag with { Moved = true };
        Canvas.SetLeft(drag.Tile, Math.Clamp(drag.Left + dx, 0, LayoutBoard.Width - CellWidth));
        Canvas.SetTop(drag.Tile, Math.Clamp(drag.Top + dy, 0, LayoutBoard.Height - CellHeight));
    }

    // Bırakılan hücre kutunun ortasına göre bulunur. Doluysa iki bilgisayar yer değiştirir. Sürüklenmeden
    // bırakılırsa tıklama sayılır: o bilgisayar aşağıda seçilir.
    void OnBoardMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag is not { } drag)
            return;
        _drag = null;
        LayoutBoard.ReleaseMouseCapture();

        if (!drag.Moved)
        {
            if (_server.Peers.Computers.FirstOrDefault(peer => peer.Fingerprint == drag.Entry.Fingerprint) is { } picked)
                PeerPicker.SelectedItem = picked;
            DrawLayout();
            return;
        }

        var centerX = Canvas.GetLeft(drag.Tile) + CellWidth / 2;
        var centerY = Canvas.GetTop(drag.Tile) + CellHeight / 2;
        var column = Math.Clamp((int)(centerX / (CellWidth + CellGap)), 0, BoardColumns - 1);
        var row = Math.Clamp((int)(centerY / (CellHeight + CellGap)), 0, BoardRows - 1);
        var layout = _settings.PeerLayout;
        var index = layout.IndexOf(drag.Entry);
        if (index < 0 || (column == drag.Entry.Column && row == drag.Entry.Row))
        {
            DrawLayout();
            return;
        }

        if (Occupant(column, row) is { } other)
            layout[layout.IndexOf(other)] = other with { Column = drag.Entry.Column, Row = drag.Entry.Row };
        layout[index] = drag.Entry with { Column = column, Row = row };
        SaveLayout();
    }

    // Düzende olmayan bilgisayarlar: tıklanınca bu bilgisayarın yanındaki ilk boş hücreye konur.
    void ShowSpareComputers()
    {
        var placed = _settings.PeerLayout.Select(entry => entry.Fingerprint).ToHashSet();
        var spare = _server.Peers.Computers.Where(peer => !placed.Contains(peer.Fingerprint)).ToList();
        LayoutSpare.Children.Clear();
        LayoutSpareTitle.Visibility = spare.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var peer in spare)
        {
            var add = new Button { Content = $"+  {peer.Name}", Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(12, 5, 12, 5) };
            AutomationProperties.SetName(add, $"{peer.Name} düzene ekle");
            add.Click += (_, _) =>
            {
                var home = _settings.PeerLayout.FirstOrDefault(entry => entry.Fingerprint == _server.Peers.OwnFingerprint);
                if (_settings.PeerLayout.Count >= MaxLayoutEntries || FreeCell(home?.Column ?? 2, home?.Row ?? 1) is not { } cell)
                {
                    LayoutResult.Text = "Düzende boş yer kalmadı; önce bir bilgisayarı çıkarın.";
                    return;
                }
                _settings.PeerLayout.Add(new LayoutEntry(peer.Fingerprint, peer.Name, cell.Column, cell.Row));
                SaveLayout();
            };
            LayoutSpare.Children.Add(add);
        }
    }

    // Değişen düzen kaydedilir, fareye uygulanır ve düzendeki bütün bilgisayarlara gönderilir.
    async void SaveLayout()
    {
        _settings.Save();
        ApplyPeerLayout();
        DrawLayout();
        LayoutResult.Text = "";

        if (!_settings.PeerMessaging)
            return;
        var json = JsonSerializer.Serialize(_settings.PeerLayout);
        var targets = _server.Peers.Computers.Where(peer => _settings.PeerLayout.Any(entry => entry.Fingerprint == peer.Fingerprint)).ToList();
        var results = await Task.WhenAll(targets.Select(async peer => (peer.Name, Failure: await _server.Peers.SendLayoutAsync(peer, json))));
        var missed = results.Where(result => result.Failure != null).Select(result => result.Name).ToList();
        LayoutResult.Text = missed.Count == 0
            ? ""
            : $"Düzen şu bilgisayarlara gönderilemedi: {string.Join(", ", missed)}. Açık değiller ya da orada bağlantı izni kapalı; açılınca düzeni bir kez daha değiştirin.";
    }

    // Başka bir bilgisayarda düzen değişti. Bu bilgisayarı içermeyen ya da bozuk düzen yok sayılır.
    void OnLayoutReceived(PeerComputer from, string json)
    {
        List<LayoutEntry>? layout;
        try
        {
            layout = JsonSerializer.Deserialize<List<LayoutEntry>>(json);
        }
        catch (JsonException)
        {
            return;
        }

        var valid = layout is { Count: > 0 and <= MaxLayoutEntries }
            && layout.All(entry => entry.Column is >= 0 and < BoardColumns && entry.Row is >= 0 and < BoardRows
                && !string.IsNullOrEmpty(entry.Fingerprint) && entry.Name is { Length: > 0 and <= 80 })
            && layout.Select(entry => (entry.Column, entry.Row)).Distinct().Count() == layout.Count
            && layout.Select(entry => entry.Fingerprint).Distinct().Count() == layout.Count
            && layout.Any(entry => entry.Fingerprint == _server.Peers.OwnFingerprint);
        if (!valid)
            return;

        _settings.PeerLayout = layout!;
        _settings.Save();
        ApplyPeerLayout();
        DrawLayout();
        LayoutResult.Text = $"Düzen {from.Name} bilgisayarında değiştirildi, burada da aynısı kuruldu.";
    }
}

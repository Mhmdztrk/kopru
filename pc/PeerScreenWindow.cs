using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Diğer bilgisayarın ekranı. Dört kip var: İzle (sadece görüntü), Kontrol et (fare ve klavye oraya gider), Çiz (ekranının
// üstüne çizim, sunumda bir yerin altını çizmek için) ve Lazer (orada kırmızı nokta). Dosya pencereye bırakılınca oraya gider.
// Görüntü için orada ekran izni, kontrol, çizim ve lazer için fare izni açık olmalı. F11 tam ekran.
sealed class PeerScreenWindow : Window
{
    const string Watch = "watch";
    const string Control = "control";
    const string Draw = "draw";
    const string Laser = "laser";

    // Gelen iletilerin sınırları: bozuk ya da kötü niyetli bir uzunluk belleği dolduramasın. Ekran en çok 16384 piksel
    // genişlikte ve 40 milyon piksel (8K'nın üstü), imleç en çok 256 piksel. Televizyon penceresi de bunları kullanır.
    internal const int MaxPayload = 64 * 1024 * 1024;
    const int MaxSide = 16_384;
    const long MaxPixels = 40_000_000;
    const int MaxCursorSide = 256;

    internal static bool FitsScreen(int width, int height) =>
        width is > 0 and <= MaxSide && height is > 0 and <= MaxSide && (long)width * height <= MaxPixels;

    // Bu tuşlar klavyenin genişletilmiş bölümünde: karşıda doğru tuş olarak algılansın diye işaretlenir.
    static readonly HashSet<int> ExtendedKeys = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2C, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0x90, 0xA3, 0xA5];

    static readonly (string Name, string Hex)[] InkColors =
    [
        ("Kırmızı", "FF2D2D"), ("Sarı", "FFD60A"), ("Yeşil", "30D158"), ("Mavi", "0A84FF"), ("Beyaz", "FFFFFF"),
    ];

    readonly PeerComputer _peer;
    readonly ComputerPeers _peers;

    // Görüntü ve üstünde karşının imleci aynı yüzeyde, karşı ekranın piksel boyunda; pencereye sığdırılarak büyür, küçülür.
    readonly Image _screen = new() { Stretch = Stretch.Fill, Cursor = Cursors.Arrow };
    readonly Image _cursor = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    readonly Grid _surface = new();
    readonly ComboBox _screens = new() { Width = 150, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Hangi ekran", Visibility = Visibility.Collapsed };
    readonly SemaphoreSlim _writing = new(1, 1);
    Stream? _stream;
    bool _listingScreens;
    (int X, int Y) _hotspot;
    (int X, int Y) _cursorAt;
    bool _cursorShown;
    ScreenLayout? _layout;
    readonly TextBlock _message = new() { Foreground = Brushes.White, FontSize = 15, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _status = PeerLook.Note();
    readonly StackPanel _inkTools = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
    readonly DockPanel _toolbar = new() { Margin = new Thickness(12, 10, 12, 10) };
    readonly Dictionary<string, ToggleButton> _modes = [];
    readonly HashSet<string> _heldKeys = [];
    readonly HashSet<string> _heldButtons = [];
    readonly CancellationTokenSource _closing = new();
    PeerLink? _link;
    Task<PeerLink?>? _connecting;
    string _mode = Watch;
    bool _fullscreen;
    bool _drawing;
    bool _drew;

    public PeerScreenWindow(PeerComputer peer, ComputerPeers peers)
    {
        _peer = peer;
        _peers = peers;
        Title = $"{peer.Name} ekranı";
        Width = 1100;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        PeerLook.Apply(this);

        var modes = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (id, label) in new[] { (Watch, "İzle"), (Control, "Kontrol et"), (Draw, "Çiz"), (Laser, "Lazer") })
        {
            var button = new ToggleButton { Content = label, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 4, 0), IsChecked = id == Watch };
            button.Click += (_, _) => SetMode(id);
            _modes[id] = button;
            modes.Children.Add(button);
        }

        var quality = new ComboBox { Width = 130, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Görüntü kalitesi" };
        foreach (var (id, label) in new[] { ("auto", "Otomatik"), ("low", "Düşük kalite"), ("high", "Yüksek kalite") })
            quality.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        quality.SelectedIndex = 0;
        quality.SelectionChanged += async (_, _) =>
        {
            if (quality.SelectedItem is ComboBoxItem { Tag: string choice } && await LinkAsync() is { } link)
                link.Send($"!quality {choice}");
        };
        var fullscreen = new Button { Content = "Tam ekran", Padding = new Thickness(12, 5, 12, 5), ToolTip = "F11" };
        fullscreen.Click += (_, _) => SetFullscreen(!_fullscreen);

        foreach (var (name, hex) in InkColors)
        {
            var swatch = new Button
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = name,
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex)),
            };
            swatch.Click += (_, _) => _link?.Send($"!ink color {hex}");
            _inkTools.Children.Add(swatch);
        }
        _inkTools.Children.Add(PeerLook.Button("Geri al", (_, _) => _link?.Send("!ink undo")));
        _inkTools.Children.Add(PeerLook.Button("Temizle", (_, _) => _link?.Send("!ink clear")));

        _screens.SelectionChanged += async (_, _) =>
        {
            if (!_listingScreens && _screens.SelectedIndex >= 0)
                await SendAsync([ScreenStream.ScreenRequest, (byte)_screens.SelectedIndex]);
        };

        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(_screens);
        right.Children.Add(quality);
        right.Children.Add(fullscreen);
        DockPanel.SetDock(right, Dock.Right);
        var top = new StackPanel();
        top.Children.Add(modes);
        top.Children.Add(_inkTools);
        _toolbar.Children.Add(right);
        _toolbar.Children.Add(top);

        var overlay = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        overlay.Children.Add(_cursor);
        _surface.Children.Add(_screen);
        _surface.Children.Add(overlay);
        var stage = new Grid { Background = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x10)), ClipToBounds = true };
        stage.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = _surface });
        stage.Children.Add(_message);

        var root = new DockPanel();
        DockPanel.SetDock(_toolbar, Dock.Top);
        _status.Margin = new Thickness(12, 6, 12, 8);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_toolbar);
        root.Children.Add(_status);
        root.Children.Add(stage);
        Content = root;

        _screen.MouseMove += OnScreenMouseMove;
        _screen.MouseDown += OnScreenMouseDown;
        _screen.MouseUp += OnScreenMouseUp;
        _screen.MouseWheel += OnScreenWheel;
        _screen.MouseLeave += (_, _) =>
        {
            if (_mode == Laser)
                _link?.Send("!pointer-off");
        };
        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;
        Deactivated += (_, _) => ReleaseHeld();
        FileDropTarget.Attach(this, files => _ = SendFilesAsync(files));
        Closed += (_, _) => Shutdown();

        _message.Text = "Bağlanılıyor…";
        _status.Text = "Dosya göndermek için pencereye sürükleyip bırakın.";
        _ = ReceiveAsync();
    }

    string ScreenDisabledText =>
        $"{_peer.Name} ekranının izlenmesine izin vermiyor. Orada Köprü'de Bilgisayarlar bölümünden \"Ekranımı görebilsin\" iznini açın.";

    // Karşı 4.25 ve sonrasıysa yeni akış gelir (ScreenStream): sadece değişen parçalar, her kare onaylanır. 4.26 ve
    // sonrası ayrıca imleci ayrı yollar ve ekran seçtirir. Eski sürüm ilk dört baytta kare uzunluğu yazar, o zaman eski
    // akış okunur.
    async Task ReceiveAsync()
    {
        try
        {
            await using var stream = await ComputerPeers.OpenAsync(_peer, LinkProtocol.PeerScreenStream, ScreenStream.Version);
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"from {ComputerPeers.Encoded(_peers.OwnName)}\n"), _closing.Token);
            await stream.FlushAsync(_closing.Token);

            var header = new byte[8];
            await stream.ReadExactlyAsync(header.AsMemory(0, 4), _closing.Token);
            if (header.AsSpan(0, 4).SequenceEqual(ScreenStream.Magic) || header.AsSpan(0, 4).SequenceEqual(ScreenStream.Magic3))
            {
                _stream = stream;
                await ReadPartsAsync(stream);
                return;
            }

            await stream.ReadExactlyAsync(header.AsMemory(4, 4), _closing.Token);
            while (true)
            {
                var length = BitConverter.ToInt32(header, 0);
                if (length <= 0)
                {
                    _message.Text = ScreenDisabledText;
                    return;
                }
                if (length > MaxPayload)
                    throw new InvalidDataException("Bozuk ileti");
                var jpeg = new byte[length];
                await stream.ReadExactlyAsync(jpeg, _closing.Token);

                // Kare çözülürken okuma bekler; karşı taraf da göndermeyi yavaşlatır, görüntü birikip gecikmez.
                var frame = await Task.Run(() => Decode(jpeg));
                if (frame != null)
                {
                    _surface.Width = frame.PixelWidth;
                    _surface.Height = frame.PixelHeight;
                    _screen.Source = frame;
                    _message.Text = "";
                }
                await stream.ReadExactlyAsync(header, _closing.Token);
            }
        }
        catch (Exception e) when (ComputerPeers.IsLinkFailure(e) || e is InvalidDataException)
        {
            if (!_closing.IsCancellationRequested)
                _message.Text = $"{_peer.Name} ile bağlantı koptu. Pencereyi kapatıp yeniden açın.";
        }
        finally
        {
            _stream = null;
        }
    }

    // Karşıya giden onay ve istekler: aynı anda iki yazma olmasın.
    async Task SendAsync(byte[] data)
    {
        if (_stream is not { } stream)
            return;
        await _writing.WaitAsync();
        try
        {
            await stream.WriteAsync(data, _closing.Token);
            await stream.FlushAsync(_closing.Token);
        }
        catch (Exception e) when (ComputerPeers.IsLinkFailure(e))
        {
            // Okuma tarafı fark eder.
        }
        finally
        {
            _writing.Release();
        }
    }

    // Yeni akış: [tür][uzunluk][içerik]. Görüntü tek bir yazılabilir bitmap'te yerinde güncellenir; parçalar arka
    // planda çözülür, kare ekrana konunca karşıya 1 bayt onay gider.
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
                case ScreenStream.SizeMessage:
                    if (payload.Length < 4)
                        throw new InvalidDataException("Bozuk ileti");
                    var screenWidth = BinaryPrimitives.ReadUInt16LittleEndian(payload);
                    var screenHeight = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2));
                    if (!FitsScreen(screenWidth, screenHeight))
                        throw new InvalidDataException("Ekran boyu geçersiz");
                    canvas = new WriteableBitmap(screenWidth, screenHeight, 96, 96, PixelFormats.Bgr32, null);
                    _surface.Width = canvas.PixelWidth;
                    _surface.Height = canvas.PixelHeight;
                    _screen.Source = canvas;
                    break;
                case ScreenStream.FrameMessage:
                    var parts = await Task.Run(() => DecodeParts(payload));
                    if (canvas != null)
                    {
                        foreach (var (x, y, width, height, pixels) in parts)
                        {
                            var w = Math.Min(width, canvas.PixelWidth - x);
                            var h = Math.Min(height, canvas.PixelHeight - y);
                            if (w > 0 && h > 0)
                                canvas.WritePixels(new Int32Rect(0, 0, w, h), pixels, width * 4, x, y);
                        }
                        _message.Text = "";
                    }
                    await SendAsync(ack);
                    break;
                case ScreenStream.DisabledMessage:
                    _message.Text = ScreenDisabledText;
                    return;
                case ScreenStream.CursorShapeMessage:
                    ShowCursorShape(payload);
                    break;
                case ScreenStream.CursorMessage when payload.Length >= 5:
                    _cursorAt = (BinaryPrimitives.ReadInt16LittleEndian(payload), BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(2)));
                    _cursorShown = payload[4] != 0;
                    PlaceCursor();
                    break;
                case ScreenStream.ScreensMessage:
                    ShowScreens(ScreenLayout.Read(payload));
                    break;
            }
        }
    }

    void ShowCursorShape(byte[] payload)
    {
        if (payload.Length < 8)
            return;
        var width = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6));
        if (width is 0 or > MaxCursorSide || height is 0 or > MaxCursorSide || payload.Length < 8 + width * height * 4)
            return;
        _hotspot = (BinaryPrimitives.ReadUInt16LittleEndian(payload), BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2)));
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, payload[8..], width * 4);
        image.Freeze();
        _cursor.Source = image;
        _cursor.Width = width;
        _cursor.Height = height;
        PlaceCursor();
    }

    void PlaceCursor()
    {
        Canvas.SetLeft(_cursor, _cursorAt.X - _hotspot.X);
        Canvas.SetTop(_cursor, _cursorAt.Y - _hotspot.Y);
        _cursor.Visibility = _cursorShown && _cursor.Source != null ? Visibility.Visible : Visibility.Collapsed;
    }

    // Kontrol kipinde fare konumu: karşının ana ekranı izleniyorsa "!abs", başka ekranı izleniyorsa bütün ekranları
    // kapsayan alana göre "!vabs".
    string PositionLine(Point point)
    {
        if (_layout is { } layout && !layout.Current.Primary)
        {
            var (x, y) = layout.ToVirtual(point.X, point.Y);
            return $"!vabs {Format(new Point(x, y))}";
        }
        return $"!abs {Format(point)}";
    }

    // Karşıda birden çok ekran varsa seçilebilir. Çizim ve lazer karşının ana ekranına gider; başka ekranda kapalı.
    void ShowScreens(ScreenLayout layout)
    {
        _layout = layout;
        _listingScreens = true;
        _screens.Items.Clear();
        for (var i = 0; i < layout.Screens.Length; i++)
        {
            var screen = layout.Screens[i];
            _screens.Items.Add($"Ekran {i + 1}{(screen.Primary ? " (ana)" : "")}");
        }
        _screens.SelectedIndex = layout.Selected;
        _screens.Visibility = layout.Screens.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        _listingScreens = false;

        var primary = layout.Current.Primary;
        _modes[Draw].IsEnabled = primary;
        _modes[Laser].IsEnabled = primary;
        if (!primary && _mode is Draw or Laser)
            SetMode(Watch);
    }

    // Parça başlığı: x, y, en, boy (2'şer bayt, tuvaldeki yeri), JPEG uzunluğu (4), JPEG. JPEG yerinden küçükse büyütülür.
    // Televizyon penceresi de (Köprü TV aynı akışı gönderir) bunu kullanır.
    // Uzunluklar iletinin dışına taşarsa ya da resim (JPEG başlığındaki boyuyla) sınırı aşarsa parça çözülmez.
    internal static List<(int X, int Y, int Width, int Height, byte[] Pixels)> DecodeParts(byte[] payload)
    {
        var parts = new List<(int, int, int, int, byte[])>();
        if (payload.Length < 2)
            return parts;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        var position = 2;
        for (var i = 0; i < count && position + 12 <= payload.Length; i++)
        {
            var x = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(position));
            var y = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(position + 2));
            var areaWidth = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(position + 4));
            var areaHeight = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(position + 6));
            var length = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(position + 8));
            position += 12;
            if (length < 0 || length > payload.Length - position)
                break;
            try
            {
                using var memory = new MemoryStream(payload, position, length);
                // Önce sadece başlık okunur; boyut uygunsa resim çözülür.
                var frame = BitmapDecoder.Create(memory, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                if (!FitsScreen(frame.PixelWidth, frame.PixelHeight) || areaWidth > 0 && areaHeight > 0 && !FitsScreen(areaWidth, areaHeight))
                {
                    position += length;
                    continue;
                }
                BitmapSource image = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
                if (areaWidth > 0 && areaHeight > 0 && (image.PixelWidth != areaWidth || image.PixelHeight != areaHeight))
                    image = new TransformedBitmap(image, new ScaleTransform((double)areaWidth / image.PixelWidth, (double)areaHeight / image.PixelHeight));
                var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
                image.CopyPixels(pixels, image.PixelWidth * 4, 0);
                parts.Add((x, y, image.PixelWidth, image.PixelHeight, pixels));
            }
            catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException)
            {
                // Bozuk parça atlanır; bir sonraki değişiklikte yeniden gelir.
            }
            position += length;
        }
        return parts;
    }

    static BitmapSource? Decode(byte[] jpeg)
    {
        try
        {
            using var memory = new MemoryStream(jpeg);
            var header = BitmapDecoder.Create(memory, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            if (!FitsScreen(header.PixelWidth, header.PixelHeight))
                return null;
            memory.Position = 0;
            var frame = BitmapFrame.Create(memory, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException)
        {
            return null;
        }
    }

    // Kontrol bağlantısı sadece gerektiğinde açılır: sadece izlerken karşıda fare izni gerekmez.
    Task<PeerLink?> LinkAsync()
    {
        if (_link is { IsOpen: true })
            return Task.FromResult<PeerLink?>(_link);
        if (_connecting is { IsCompleted: false })
            return _connecting;
        return _connecting = ConnectAsync();
    }

    async Task<PeerLink?> ConnectAsync()
    {
        var (link, failure) = await PeerLink.ConnectAsync(_peer);
        if (link == null)
        {
            _status.Text = failure;
            return null;
        }
        var reply = await link.RequestAsync("cursor");
        if (reply is not { } screen || !screen.GetProperty("ok").GetBoolean())
        {
            _status.Text = reply is { } error && error.TryGetProperty("error", out var reason) ? reason.GetString() : ComputerPeers.UnreachableMessage;
            link.Close();
            return null;
        }
        if (_closing.IsCancellationRequested)
        {
            link.Close();
            return null;
        }
        _link = link;
        return link;
    }

    async void SetMode(string mode)
    {
        // Karşıda fare izni kapalıysa kip değişmez; nedeni alttaki satırda kalır.
        if (mode != Watch && await LinkAsync() == null)
            mode = _mode;
        foreach (var (id, button) in _modes)
            button.IsChecked = id == mode;
        if (mode == _mode)
            return;
        ReleaseHeld();
        if (_mode == Laser)
            _link?.Send("!pointer-off");

        _mode = mode;
        _inkTools.Visibility = mode == Draw ? Visibility.Visible : Visibility.Collapsed;
        _screen.Cursor = mode switch { Draw => Cursors.Pen, Laser => Cursors.None, _ => Cursors.Arrow };
        _status.Text = mode switch
        {
            Control => "Fare ve klavye bu pencerede karşı bilgisayara gider. F11 tam ekran.",
            Draw => "Ekranın üstüne çizin; çizim karşı ekranda her şeyin üstünde görünür. Pencere kapanınca silinir.",
            Laser => "Fareyi görüntünün üstünde gezdirin, karşı ekranda kırmızı nokta görünür.",
            _ => "Dosya göndermek için pencereye sürükleyip bırakın.",
        };
        if (mode == Control)
            Focus();
    }

    Point? Normalized(MouseEventArgs e)
    {
        if (_screen.ActualWidth <= 0 || _screen.ActualHeight <= 0)
            return null;
        var position = e.GetPosition(_screen);
        return new Point(Math.Clamp(position.X / _screen.ActualWidth, 0, 1), Math.Clamp(position.Y / _screen.ActualHeight, 0, 1));
    }

    static string Format(Point point) =>
        $"{point.X.ToString("0.#####", CultureInfo.InvariantCulture)} {point.Y.ToString("0.#####", CultureInfo.InvariantCulture)}";

    void OnScreenMouseMove(object sender, MouseEventArgs e)
    {
        if (_link == null || Normalized(e) is not { } point)
            return;
        switch (_mode)
        {
            case Control:
                _link.Send(PositionLine(point));
                break;
            case Draw when _drawing:
                _link.Send($"!ink move {Format(point)}");
                break;
            case Laser:
                _link.Send($"!pointer-at {Format(point)}");
                break;
        }
    }

    void OnScreenMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_link == null || Normalized(e) is not { } point)
            return;
        if (_mode == Control && ButtonName(e.ChangedButton) is { } button)
        {
            Focus();
            _link.Send(PositionLine(point));
            _link.Send($"!down {button}");
            _heldButtons.Add(button);
            _screen.CaptureMouse();
            e.Handled = true;
        }
        else if (_mode == Draw && e.ChangedButton == MouseButton.Left)
        {
            _drawing = true;
            _drew = true;
            _link.Send($"!ink down {Format(point)}");
            _screen.CaptureMouse();
            e.Handled = true;
        }
    }

    void OnScreenMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_link == null)
            return;
        if (_mode == Control && ButtonName(e.ChangedButton) is { } button && _heldButtons.Remove(button))
        {
            _link.Send($"!up {button}");
            e.Handled = true;
        }
        else if (_mode == Draw && _drawing && e.ChangedButton == MouseButton.Left)
        {
            _drawing = false;
            _link.Send("!ink up");
        }
        if (_heldButtons.Count == 0 && !_drawing)
            _screen.ReleaseMouseCapture();
    }

    void OnScreenWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mode != Control || _link == null)
            return;
        _link.Send($"!wheel {e.Delta}");
        e.Handled = true;
    }

    static string? ButtonName(MouseButton button) => button switch
    {
        MouseButton.Left => "left",
        MouseButton.Right => "right",
        MouseButton.Middle => "middle",
        MouseButton.XButton1 => "x1",
        MouseButton.XButton2 => "x2",
        _ => null,
    };

    void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            SetFullscreen(!_fullscreen);
            e.Handled = true;
            return;
        }
        if (_mode != Control)
        {
            if (e.Key == Key.Escape && _fullscreen)
                SetFullscreen(false);
            return;
        }
        if (KeyLine(e) is { } key && _link != null)
        {
            _heldKeys.Add(key);
            _link.Send($"!vk d {key}");
        }
        e.Handled = true;
    }

    void OnKeyUp(object sender, KeyEventArgs e)
    {
        if (_mode != Control || e.Key == Key.F11)
            return;
        if (KeyLine(e) is { } key && _link != null)
        {
            _heldKeys.Remove(key);
            _link.Send($"!vk u {key}");
        }
        e.Handled = true;
    }

    static string? KeyLine(KeyEventArgs e)
    {
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key,
        };
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0)
            return null;
        var scan = MapVirtualKey((uint)virtualKey, 0);
        return $"{virtualKey} {scan} {(ExtendedKeys.Contains(virtualKey) ? 1 : 0)}";
    }

    // Pencereden çıkınca karşıda tuş ya da düğme basılı kalmasın.
    void ReleaseHeld()
    {
        foreach (var key in _heldKeys)
            _link?.Send($"!vk u {key}");
        _heldKeys.Clear();
        foreach (var button in _heldButtons)
            _link?.Send($"!up {button}");
        _heldButtons.Clear();
        if (_drawing)
            _link?.Send("!ink up");
        _drawing = false;
        _screen.ReleaseMouseCapture();
    }

    void SetFullscreen(bool fullscreen)
    {
        _fullscreen = fullscreen;
        _toolbar.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        _status.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        WindowState = WindowState.Normal;
        WindowStyle = fullscreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = fullscreen ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowState = fullscreen ? WindowState.Maximized : WindowState.Normal;
    }

    // Bırakılan dosya ve klasörler (alt klasörleriyle) karşının İndirilenler klasörüne gider.
    async Task SendFilesAsync(string[] paths)
    {
        var (_, count, failure) = await ComputerPeers.SendItemsAsync(_peer, paths, new Progress<string>(text => _status.Text = text));
        _status.Text = failure ?? (count == 0
            ? "Gönderilecek dosya yok; boş klasörler gönderilmez."
            : $"{count} dosya gönderildi. {_peer.Name} bilgisayarında İndirilenler klasöründe.");
    }

    void Shutdown()
    {
        _closing.Cancel();
        ReleaseHeld();
        if (_drew)
            _link?.Send("!ink clear");
        if (_mode == Laser)
            _link?.Send("!pointer-off");
        // Satırlar gönderilsin diye bağlantı biraz sonra kapanır.
        var link = _link;
        _ = Task.Delay(300).ContinueWith(_ => link?.Close(), TaskScheduler.Default);
    }

    [DllImport("user32.dll")]
    static extern uint MapVirtualKey(uint code, uint mapType);
}

// Ekran akışının "ekranlar" iletisi (bkz. ScreenStream): karşının ekranları, seçili olanı ve hepsini kapsayan alan.
sealed record ScreenLayout(int Selected, int AreaX, int AreaY, int AreaWidth, int AreaHeight, ScreenLayout.Screen[] Screens)
{
    public readonly record struct Screen(int X, int Y, int Width, int Height, bool Primary);

    public Screen Current => Screens[Math.Clamp(Selected, 0, Screens.Length - 1)];

    public static ScreenLayout Read(byte[] payload)
    {
        var count = payload[0];
        var screens = new Screen[count];
        for (var i = 0; i < count; i++)
        {
            var at = 18 + i * 13;
            screens[i] = new Screen(
                BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(at)), BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(at + 4)),
                BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(at + 8)), BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(at + 10)),
                payload[at + 12] != 0);
        }
        if (screens.Length == 0)
            screens = [new Screen(0, 0, 1, 1, true)];
        return new ScreenLayout(payload[1],
            BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(2)), BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(6)),
            Math.Max(1, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(10))), Math.Max(1, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(14))),
            screens);
    }

    // Seçili ekranda 0-1 arası konum, bütün ekranları kapsayan alanda 0-1 arası konuma çevrilir.
    public (double X, double Y) ToVirtual(double x, double y)
    {
        var screen = Current;
        return ((screen.X - AreaX + x * screen.Width) / AreaWidth, (screen.Y - AreaY + y * screen.Height) / AreaHeight);
    }
}

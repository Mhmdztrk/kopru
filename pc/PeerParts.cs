using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// Gezgin'den sürüklenen dosyalar. Köprü yönetici olarak çalışınca Windows, normal yetkideki Gezgin'den yapılan
// sürükle-bırakı engeller; eski usul WM_DROPFILES iletilerine izin verilince bırakma yine çalışır.
static class FileDropTarget
{
    const int DropFiles = 0x233;
    const int CopyData = 0x4A;
    const int CopyGlobalData = 0x49;
    const uint Allow = 1;
    const uint CountFiles = 0xFFFFFFFF;

    public static void Attach(Window window, Action<string[]> dropped)
    {
        window.Loaded += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            foreach (var message in new[] { DropFiles, CopyData, CopyGlobalData })
                ChangeWindowMessageFilterEx(handle, (uint)message, Allow, IntPtr.Zero);
            // WPF'in kendi bırakma hedefi varsa Gezgin onu kullanmaya çalışır ve yetki farkında reddedilir.
            RevokeDragDrop(handle);
            DragAcceptFiles(handle, true);
            HwndSource.FromHwnd(handle)?.AddHook((IntPtr _, int message, IntPtr wParam, IntPtr _, ref bool handled) =>
            {
                if (message != DropFiles)
                    return IntPtr.Zero;
                var files = new List<string>();
                var count = DragQueryFile(wParam, CountFiles, null, 0);
                for (uint i = 0; i < count; i++)
                {
                    var name = new StringBuilder((int)DragQueryFile(wParam, i, null, 0) + 1);
                    DragQueryFile(wParam, i, name, (uint)name.Capacity);
                    files.Add(name.ToString());
                }
                DragFinish(wParam);
                handled = true;
                if (files.Count > 0)
                    dropped([.. files]);
                return IntPtr.Zero;
            });
        };
    }

    [DllImport("user32.dll")]
    static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr status);

    [DllImport("shell32.dll")]
    static extern void DragAcceptFiles(IntPtr window, bool accept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder? file, uint size);

    [DllImport("shell32.dll")]
    static extern void DragFinish(IntPtr drop);

    [DllImport("ole32.dll")]
    static extern int RevokeDragDrop(IntPtr window);
}

// Köprü'nün ana penceresi dışındaki pencerelerin ortak görünümü: düğme stilleri ana pencereden alınır.
static class PeerLook
{
    public static Style? Primary => Application.Current?.MainWindow?.TryFindResource("PrimaryButton") as Style;

    public static void Apply(Window window)
    {
        window.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
    }

    public static TextBlock Note(string text = "") => Styled(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });

    static TextBlock Styled(TextBlock block)
    {
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return block;
    }

    public static TextBlock Heading(string text) =>
        new() { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 8) };

    public static Button Button(string text, RoutedEventHandler click, bool primary = false)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(12, 5, 12, 5) };
        if (primary && Primary is { } style)
            button.Style = style;
        button.Click += click;
        return button;
    }

    // Ekran koordinatı fiziksel piksel: WPF'in ölçeklemesinden bağımsız olarak tam yerine konur.
    public static void Place(Window window, int x, int y, int width, int height)
    {
        const uint NoActivate = 0x10;
        const uint ShowWindow = 0x40;
        SetWindowPos(new WindowInteropHelper(window).Handle, new IntPtr(-1), x, y, width, height, NoActivate | ShowWindow);
    }

    // Odak almaz ve görev değiştiricide görünmez.
    public static void MakeTool(Window window)
    {
        const int ExStyle = -20;
        const int ToolWindow = 0x80;
        const int NoActivateStyle = 0x8000000;
        var handle = new WindowInteropHelper(window).Handle;
        SetWindowLong(handle, ExStyle, GetWindowLong(handle, ExStyle) | ToolWindow | NoActivateStyle);
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    static extern int SetWindowLong(IntPtr window, int index, int value);
}

// Fare öbür bilgisayardayken buradaki imleç görünmesin: imlecin altına imleci boş, neredeyse saydam küçük bir pencere konur.
// İmleç kımıldamadığı için (hareket kancada kalır) hep bu pencerenin üstünde durur.
sealed class CursorHider
{
    const int Size = 64;
    Window? _window;

    public void Show(int x, int y)
    {
        Hide();
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Cursor = Cursors.None,
            Width = 1,
            Height = 1,
        };
        window.SourceInitialized += (_, _) =>
        {
            PeerLook.MakeTool(window);
            PeerLook.Place(window, x - Size / 2, y - Size / 2, Size, Size);
        };
        window.Show();
        _window = window;
        // İmleç biçimi bir fare iletisiyle güncellenir; yerinde bir kıpırdatma yeter.
        SetCursorPos(x, y);
    }

    public void Hide()
    {
        _window?.Close();
        _window = null;
    }

    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);
}

// Dosya sürüklenirken diğer bilgisayarın kenarına gelinince açılan alan: bırakılan dosyalar oraya gönderilir.
sealed class DropZone
{
    const int Width = 300;
    const int Height = 96;
    Window? _window;
    bool _dropped;

    public void Show(string peerName, PeerSide side, int x, int y, Action<string[]> dropped)
    {
        Hide();
        _dropped = false;
        var text = new StackPanel
        {
            Margin = new Thickness(16, 12, 16, 12),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "Dosyayı buraya bırakın", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White },
                new TextBlock { Text = $"{peerName} bilgisayarına gönderilir.", Margin = new Thickness(0, 4, 0, 0), Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
            },
        };
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Content = new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(235, 0x0A, 0x7F, 0x7A)),
                Child = text,
            },
        };
        FileDropTarget.Attach(window, files =>
        {
            _dropped = true;
            dropped(files);
            Hide();
        });

        var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
        var (left, top) = side switch
        {
            PeerSide.Right => (screen.Right - Width, y - Height / 2),
            PeerSide.Left => (screen.Left, y - Height / 2),
            PeerSide.Top => (x - Width / 2, screen.Top),
            _ => (x - Width / 2, screen.Bottom - Height),
        };
        left = Math.Clamp(left, screen.Left, screen.Right - Width);
        top = Math.Clamp(top, screen.Top, screen.Bottom - Height);
        window.SourceInitialized += (_, _) =>
        {
            PeerLook.MakeTool(window);
            PeerLook.Place(window, left, top, Width, Height);
        };
        window.Show();
        _window = window;
    }

    // Düğme bırakılınca bırakma iletisi biraz sonra gelir: alan hemen kapanırsa dosya kaybolurdu.
    public async void HideSoon()
    {
        var window = _window;
        await Task.Delay(600);
        if (_window == window && !_dropped)
            Hide();
    }

    public void Hide()
    {
        _window?.Close();
        _window = null;
    }
}

// Bu bilgisayarın ekranı izlenirken ya da sesi dinlenirken ekranın üstünde duran uyarı. Kes'e basınca bağlantılar kapanır.
sealed class GuestBanner
{
    Window? _window;
    TextBlock? _text;

    public void Update(IReadOnlyList<string> labels, Action cut)
    {
        if (labels.Count == 0)
        {
            _window?.Close();
            _window = null;
            return;
        }

        if (_window == null)
        {
            _text = new TextBlock { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 14, 0) };
            var stop = new Button { Content = "Kes", Padding = new Thickness(12, 3, 12, 3), Cursor = Cursors.Hand };
            stop.Click += (_, _) => cut();
            _window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                Content = new Border
                {
                    CornerRadius = new CornerRadius(18),
                    Padding = new Thickness(14, 7, 8, 7),
                    Background = new SolidColorBrush(Color.FromArgb(235, 0x20, 0x20, 0x20)),
                    Child = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)), VerticalAlignment = VerticalAlignment.Center },
                            _text,
                            stop,
                        },
                    },
                },
            };
            _window.SourceInitialized += (_, _) => PeerLook.MakeTool(_window);
            _window.Loaded += (_, _) =>
            {
                var area = SystemParameters.WorkArea;
                _window.Left = area.Left + (area.Width - _window.ActualWidth) / 2;
                _window.Top = area.Top + 10;
            };
            _window.Show();
        }
        _text!.Text = string.Join(" · ", labels);
    }
}

// Diğer bilgisayarın sesini burada dinleme: orada çalan ses, buradaki varsayılan çıkıştan çalar.
sealed class PeerAudio : IDisposable
{
    const int SampleRate = 48000;
    static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(400);

    readonly Stream _stream;
    readonly WasapiOut _output;
    readonly BufferedWaveProvider _buffer;
    readonly CancellationTokenSource _stop = new();

    PeerAudio(Stream stream)
    {
        _stream = stream;
        _buffer = new BufferedWaveProvider(new WaveFormat(SampleRate, 16, 2))
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true,
        };
        _output = new WasapiOut(AudioClientShareMode.Shared, 100);
        _output.Init(_buffer);
        _output.Play();
        _ = ReceiveAsync();
    }

    // Bağlantı koptuğunda çağrılır.
    public event Action? Stopped;

    public static async Task<(PeerAudio? Audio, string? Failure)> StartAsync(PeerComputer peer, string ownName)
    {
        Stream? stream = null;
        try
        {
            stream = await ComputerPeers.OpenAsync(peer, LinkProtocol.PeerSpeakerStream, SampleRate);
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"from {ComputerPeers.Encoded(ownName)}\n"));
            await stream.FlushAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var reply = await LineReader.ReadAsync(stream, LineReader.SmallLimit * 8, limit.Token);
            if (reply != "ok")
            {
                await stream.DisposeAsync();
                return (null, ComputerPeers.Reason(reply));
            }
            return (new PeerAudio(stream), null);
        }
        catch (Exception e) when (ComputerPeers.IsLinkFailure(e))
        {
            if (stream != null)
                await stream.DisposeAsync();
            return (null, ComputerPeers.UnreachableMessage);
        }
        catch (COMException)
        {
            if (stream != null)
                await stream.DisposeAsync();
            return (null, "Bu bilgisayarda ses çıkışı açılamadı.");
        }
    }

    async Task ReceiveAsync()
    {
        const int FrameBytes = 4;
        var chunk = new byte[SampleRate * FrameBytes / 25];
        var carry = 0;
        try
        {
            int read;
            while ((read = await _stream.ReadAsync(chunk.AsMemory(carry), _stop.Token)) > 0)
            {
                // Ağ bir an takılınca biriken ses gecikme olarak kalmasın.
                if (_buffer.BufferedDuration > MaxDelay)
                    _buffer.ClearBuffer();

                // Okuma örneğin ortasında bitebilir: artan baytlar bir sonrakinin başına taşınır.
                var total = carry + read;
                var whole = total - total % FrameBytes;
                _buffer.AddSamples(chunk, 0, whole);
                carry = total - whole;
                if (carry > 0)
                    Array.Copy(chunk, whole, chunk, 0, carry);
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Bağlantı koptu ya da durduruldu.
        }
        if (!_stop.IsCancellationRequested)
            Stopped?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stream.Dispose();
        _output.Stop();
        _output.Dispose();
    }
}

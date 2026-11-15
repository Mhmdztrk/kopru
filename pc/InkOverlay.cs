using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

// Telefondan ekranın üstüne çizim: sunumda bir yerin altını çizmek ya da daire içine almak için. Ana ekranı
// kaplayan saydam bir katmandır; her şeyin üstünde durur, tıklamaları alttaki pencereye geçirir, odak almaz,
// bu yüzden sunum fareyle ve klavyeyle ilerlemeye devam eder. Temizlenince katman tamamen kalkar.
// Biçim: "!ink down x y", "!ink move x y", "!ink up", "!ink color RRGGBB", "!ink width n", "!ink undo", "!ink clear".
// Konum ana ekrana göre 0-1 arasıdır.
static class InkOverlay
{
    const double MaxWidth = 40;

    static readonly Lock Gate = new();
    static Dispatcher? _dispatcher;
    static Window? _window;
    static Canvas? _canvas;
    static Polyline? _stroke;
    static Brush _brush = Freeze(Color.FromRgb(0xFF, 0x2D, 0x2D));
    static double _width = 6;

    public static void Handle(string[] parts)
    {
        switch (parts)
        {
            case [_, "down", var x, var y] when TryPoint(x, y, out var point):
                Run(() => Begin(point));
                break;
            case [_, "move", var x, var y] when TryPoint(x, y, out var point):
                Run(() => _stroke?.Points.Add(Scale(point)));
                break;
            case [_, "up"]:
                Run(() => _stroke = null);
                break;
            case [_, "color", var hex] when hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb):
                Run(() => _brush = Freeze(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)));
                break;
            case [_, "width", var value] when double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var width):
                Run(() => _width = Math.Clamp(width, 1, MaxWidth));
                break;
            case [_, "undo"]:
                Run(() =>
                {
                    if (_canvas is { Children.Count: > 0 })
                        _canvas.Children.RemoveAt(_canvas.Children.Count - 1);
                });
                break;
            case [_, "clear"]:
                Run(Clear);
                break;
        }
    }

    static bool TryPoint(string x, string y, out Point point)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (double.TryParse(x, culture, out var px) && double.TryParse(y, culture, out var py))
        {
            point = new Point(Math.Clamp(px, 0, 1), Math.Clamp(py, 0, 1));
            return true;
        }
        point = default;
        return false;
    }

    static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    // Çizim alanı ekranın piksel boyutunda, pencereye göre ölçeklenir: pencere henüz yerleşmeden gelen ilk nokta da doğru yere düşer.
    static Point Scale(Point normalized) =>
        _canvas == null ? normalized : new Point(normalized.X * _canvas.Width, normalized.Y * _canvas.Height);

    static void Begin(Point point)
    {
        EnsureWindow();
        _stroke = new Polyline
        {
            Stroke = _brush,
            StrokeThickness = _width,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        };
        _stroke.Points.Add(Scale(point));
        // Tek dokunuş da nokta olarak görünsün.
        _stroke.Points.Add(Scale(point));
        _canvas!.Children.Add(_stroke);
    }

    static void Clear()
    {
        _stroke = null;
        _canvas?.Children.Clear();
        _window?.Close();
        _window = null;
        _canvas = null;
    }

    // Katman kendi iş parçacığında, kendi ileti döngüsünde yaşar; Köprü'nün penceresine bağlı değildir.
    static void Run(Action action)
    {
        lock (Gate)
        {
            if (_dispatcher == null)
            {
                using var ready = new ManualResetEventSlim();
                var thread = new Thread(() =>
                {
                    _dispatcher = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                }) { IsBackground = true, Name = "ekrana-cizim" };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait();
            }
        }
        _dispatcher!.BeginInvoke(action);
    }

    static void EnsureWindow()
    {
        if (_window != null)
            return;

        var screen = Forms.Screen.PrimaryScreen?.Bounds ?? Forms.SystemInformation.VirtualScreen;
        _canvas = new Canvas { Background = Brushes.Transparent, Width = screen.Width, Height = screen.Height };
        _window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Content = new Viewbox { Stretch = Stretch.Fill, Child = _canvas },
        };
        _window.SourceInitialized += (_, _) =>
        {
            // Tıklamalar alttaki pencereye geçer, katman odak almaz ve görev değiştiricide görünmez.
            const int ExStyle = -20;
            const int Transparent = 0x20;
            const int ToolWindow = 0x80;
            const int NoActivate = 0x8000000;
            var handle = new WindowInteropHelper(_window).Handle;
            SetWindowLong(handle, ExStyle, GetWindowLong(handle, ExStyle) | Transparent | ToolWindow | NoActivate);

            // Konum fiziksel piksel: ölçekleme ne olursa olsun katman ana ekranı tam kaplar.
            var bounds = Forms.Screen.PrimaryScreen?.Bounds ?? Forms.SystemInformation.VirtualScreen;
            const uint NoActivateFlag = 0x10;
            const uint ShowWindow = 0x40;
            SetWindowPos(handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, NoActivateFlag | ShowWindow);
        };
        _window.Show();
    }

    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}

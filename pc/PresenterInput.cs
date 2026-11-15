using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

// Sunumda telefonu hareket ettirerek ekranda gezdirilen kırmızı nokta. Fareyi kımıldatmaz, tıklamaları
// altındaki pencereye geçirir, odak almaz. Telefon bırakınca ya da bir süre hareket gelmezse kaybolur.
static class LaserPointer
{
    const int DotSize = 24;
    const int HideAfterMs = 1500;

    static readonly Lock Gate = new();
    static Dot? _dot;

    public static void Move(int dx, int dy)
    {
        var dot = Ensure();
        dot.BeginInvoke(() => dot.MoveBy(dx, dy));
    }

    // Diğer bilgisayarın ekran penceresinden: nokta, faresinin gösterdiği yerde durur. Konum ana ekrana göre 0-1 arasıdır.
    public static void MoveTo(double x, double y)
    {
        var dot = Ensure();
        dot.BeginInvoke(() => dot.MoveTo(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1)));
    }

    public static void Hide()
    {
        var dot = _dot;
        dot?.BeginInvoke(dot.Hide);
    }

    // Nokta kendi iş parçacığında, kendi ileti döngüsünde yaşar: arayüz iş parçacığına bağlı değildir.
    static Dot Ensure()
    {
        lock (Gate)
        {
            if (_dot != null)
                return _dot;
            using var ready = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                _dot = new Dot();
                _ = _dot.Handle;
                ready.Set();
                Forms.Application.Run();
            }) { IsBackground = true, Name = "isaretci" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
            return _dot!;
        }
    }

    sealed class Dot : Forms.Form
    {
        const int Transparent = 0x20;
        const int Layered = 0x80000;
        const int ToolWindow = 0x80;
        const int NoActivate = 0x8000000;
        const int Topmost = 0x8;

        readonly Forms.Timer _idle = new() { Interval = 250 };
        double _x;
        double _y;
        long _lastMove;

        public Dot()
        {
            FormBorderStyle = Forms.FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = Forms.FormStartPosition.Manual;
            BackColor = Color.FromArgb(235, 40, 40);
            Opacity = 0.85;
            Size = new Size(DotSize, DotSize);
            using var shape = new System.Drawing.Drawing2D.GraphicsPath();
            shape.AddEllipse(0, 0, DotSize, DotSize);
            Region = new Region(shape);
            _idle.Tick += (_, _) =>
            {
                if (Visible && Environment.TickCount64 - _lastMove > HideAfterMs)
                    Hide();
            };
            _idle.Start();
        }

        protected override bool ShowWithoutActivation => true;

        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= Transparent | Layered | ToolWindow | NoActivate | Topmost;
                return parameters;
            }
        }

        public void MoveBy(int dx, int dy)
        {
            var bounds = Forms.SystemInformation.VirtualScreen;
            if (!Visible)
            {
                // Her gösterişte ana ekranın ortasından başlar.
                var screen = Forms.Screen.PrimaryScreen?.Bounds ?? bounds;
                _x = screen.X + screen.Width / 2.0;
                _y = screen.Y + screen.Height / 2.0;
            }
            _x = Math.Clamp(_x + dx, bounds.Left, bounds.Right - 1);
            _y = Math.Clamp(_y + dy, bounds.Top, bounds.Bottom - 1);
            Place();
        }

        public void MoveTo(double x, double y)
        {
            var screen = Forms.Screen.PrimaryScreen?.Bounds ?? Forms.SystemInformation.VirtualScreen;
            _x = screen.X + x * (screen.Width - 1);
            _y = screen.Y + y * (screen.Height - 1);
            Place();
        }

        void Place()
        {
            Location = new Point((int)_x - DotSize / 2, (int)_y - DotSize / 2);
            _lastMove = Environment.TickCount64;
            if (!Visible)
                Show();
        }
    }
}

// Telefon ekranı basınca duyarlı çizim tableti: Windows'a gerçek bir kalem gibi kalem girişi verilir.
// Durumlar: "hover" (kalem yakın), "down", "move", "up", "leave". Konum ana ekrana göre 0-1 arasıdır.
static class PenInput
{
    const int PenType = 3;
    const int FeedbackDefault = 1;
    const uint MaxPressure = 1024;
    const uint PressureMask = 0x1;

    const uint InRange = 0x2;
    const uint InContact = 0x4;
    const uint Primary = 0x2000;
    const uint Down = 0x10000;
    const uint Update = 0x20000;
    const uint Up = 0x40000;

    static readonly Lock Gate = new();
    static IntPtr _device;

    public static void Send(string state, double x, double y, double pressure)
    {
        var flags = state switch
        {
            "hover" => InRange | Update,
            "down" => InRange | InContact | Down,
            "move" => InRange | InContact | Update,
            "up" => InRange | Up,
            "leave" => Update,
            _ => 0u,
        };
        if (flags == 0 || Forms.Screen.PrimaryScreen is not { } screen)
            return;

        var bounds = screen.Bounds;
        var info = new PointerTypeInfo
        {
            Type = PenType,
            Pen = new PenInfo
            {
                Pointer = new PointerInfo
                {
                    Type = PenType,
                    Flags = flags | Primary,
                    PixelX = bounds.X + (int)(Math.Clamp(x, 0, 1) * (bounds.Width - 1)),
                    PixelY = bounds.Y + (int)(Math.Clamp(y, 0, 1) * (bounds.Height - 1)),
                },
                Mask = PressureMask,
                Pressure = (flags & InContact) != 0 ? (uint)(Math.Clamp(pressure, 0, 1) * MaxPressure) : 0,
            },
        };

        lock (Gate)
        {
            if (_device == IntPtr.Zero)
                _device = CreateSyntheticPointerDevice(PenType, 1, FeedbackDefault);
            if (_device != IntPtr.Zero)
                InjectSyntheticPointerInput(_device, ref info, 1);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PointerInfo
    {
        public int Type;
        public uint Id;
        public uint FrameId;
        public uint Flags;
        public IntPtr SourceDevice;
        public IntPtr TargetWindow;
        public int PixelX;
        public int PixelY;
        public int HimetricX;
        public int HimetricY;
        public int PixelRawX;
        public int PixelRawY;
        public int HimetricRawX;
        public int HimetricRawY;
        public uint Time;
        public uint HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong PerformanceCount;
        public int ButtonChange;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PenInfo
    {
        public PointerInfo Pointer;
        public uint PenFlags;
        public uint Mask;
        public uint Pressure;
        public uint Rotation;
        public int TiltX;
        public int TiltY;
    }

    // Dokunma bilgisiyle ortak alan: en büyük üye dokunma bilgisi, 144 bayt.
    [StructLayout(LayoutKind.Explicit, Size = 152)]
    struct PointerTypeInfo
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public PenInfo Pen;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr CreateSyntheticPointerDevice(int type, uint maxCount, int feedback);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool InjectSyntheticPointerInput(IntPtr device, ref PointerTypeInfo info, uint count);
}

using System.Drawing;
using System.Runtime.InteropServices;

// Ekranlar ve imleç gerçek piksel olarak. Köprü ekran ölçeğini tek değer olarak bilen (sistem DPI'ı) bir program:
// ölçeği %100 olmayan ekranda Windows ona küçültülmüş koordinatlar verir. Fare kancası ise konumu her zaman gerçek
// piksel olarak verir; ikisi karışınca fare diğer bilgisayara geçince her harekete sabit bir kayma ekleniyor, imleç
// orada kenara yapışıyordu. Buradaki her çağrı iş parçacığını kısa süreliğine ekran başına DPI kipine alır.
static class PhysicalScreens
{
    static readonly IntPtr PerMonitorV2 = new(-4);
    const uint DefaultToPrimary = 1;
    static readonly Lock Gate = new();
    static Rectangle _virtual;
    static long _readAt = long.MinValue;
    const int CacheMs = 1000;

    // Kanca iş parçacığı baştan bu kipe alınır; diğer iş parçacıkları Scope ile.
    public static void UseOnThisThread() => SetThreadDpiAwarenessContext(PerMonitorV2);

    public static ScopeHandle Scope() => new(SetThreadDpiAwarenessContext(PerMonitorV2));

    public readonly struct ScopeHandle(IntPtr previous) : IDisposable
    {
        public void Dispose()
        {
            if (previous != IntPtr.Zero)
                SetThreadDpiAwarenessContext(previous);
        }
    }

    // Bütün ekranları kapsayan alan. Fare her kımıldadığında sorulduğu için kısa süre saklanır.
    public static Rectangle Virtual()
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (now - _readAt < CacheMs)
                return _virtual;

            using var scope = Scope();
            var union = Rectangle.Empty;
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                if (Bounds(monitor) is { } bounds)
                    union = union.IsEmpty ? bounds : Rectangle.Union(union, bounds);
                return true;
            }, IntPtr.Zero);
            _virtual = union.IsEmpty ? System.Windows.Forms.SystemInformation.VirtualScreen : union;
            _readAt = now;
            return _virtual;
        }
    }

    public static Rectangle Primary()
    {
        using var scope = Scope();
        return Bounds(MonitorFromPoint(new NativePoint(), DefaultToPrimary)) ?? Virtual();
    }

    public readonly record struct Monitor(IntPtr Handle, Rectangle Bounds, bool Primary);

    // Bütün ekranlar: önce ana ekran, sonra soldan sağa. Ekran akışında ekran seçmek için.
    public static List<Monitor> All()
    {
        using var scope = Scope();
        var list = new List<Monitor>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var r = info.Monitor;
                list.Add(new Monitor(monitor, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), (info.Flags & PrimaryFlag) != 0));
            }
            return true;
        }, IntPtr.Zero);
        if (list.Count == 0)
            list.Add(new Monitor(IntPtr.Zero, Primary(), true));
        return [.. list.OrderByDescending(m => m.Primary).ThenBy(m => m.Bounds.X).ThenBy(m => m.Bounds.Y)];
    }

    // Ekranın şimdiki yeri ve boyu; ekran çıkarıldıysa null.
    public static Rectangle? BoundsOf(IntPtr monitor)
    {
        using var scope = Scope();
        return monitor == IntPtr.Zero ? Primary() : Bounds(monitor);
    }

    const uint PrimaryFlag = 1;

    public static void SetCursor(int x, int y)
    {
        using var scope = Scope();
        SetCursorPos(x, y);
    }

    static Rectangle? Bounds(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return null;
        var r = info.Monitor;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    delegate bool MonitorProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc callback, IntPtr data);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll")]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);
}

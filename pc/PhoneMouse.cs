using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Forms = System.Windows.Forms;

// Bilgisayarın faresi ve klavyesiyle telefonu kullanma. Açıkken fare bilgisayarda kımıldamaz; hareket, tık ve
// tekerlek telefona gider, tuşlar telefondaki yazı alanına yazılır. Esc ya da telefonla bağlantının kopması
// her zaman bilgisayara döndürür. Kenar geçişi açıksa fare ekranın sağ kenarına dayanıp itilmeye devam edince
// telefona geçer; telefonun sol kenarından çıkınca geri döner.
sealed class PhoneMouse
{
    const int MouseLowLevel = 14;
    const int KeyboardLowLevel = 13;
    const int MouseMove = 0x200;
    const int LeftDown = 0x201;
    const int LeftUp = 0x202;
    const int RightUp = 0x205;
    const int MiddleUp = 0x208;
    const int Wheel = 0x20A;
    const int KeyDown = 0x100;
    const int SysKeyDown = 0x104;
    const int InjectedMouse = 0x1;
    const int InjectedKey = 0x10;
    const int Quit = 0x12;
    const int WheelStep = 120;
    const int EdgePushes = 3;
    const int ReturnInset = 20;

    const int Escape = 0x1B;
    const int Back = 0x08;
    const int Return = 0x0D;
    const int Capital = 0x14;
    static readonly int[] Modifiers = [0x10, 0xA0, 0xA1, 0x11, 0xA2, 0xA3, 0x12, 0xA4, 0xA5];

    readonly CompanionHub _companion;
    readonly BlockingCollection<string> _outbox = [];
    readonly Lock _gate = new();
    HookProc? _mouseProc;
    HookProc? _keyboardProc;
    Thread? _thread;
    uint _threadId;
    volatile bool _active;
    volatile bool _edge;
    Point _anchor;
    Point _origin;
    int _pushes;

    // Arayüz fare telefondayken uyarı gösterir.
    public event Action<bool>? ActiveChanged;

    public PhoneMouse(CompanionHub companion)
    {
        _companion = companion;
        _companion.PhoneInputExited += ReturnFromPhone;
        // Kancalar hızlı dönmeli: gönderme ayrı iş parçacığında, sırayla yapılır.
        Task.Run(async () =>
        {
            foreach (var line in _outbox.GetConsumingEnumerable())
                await _companion.PushInputAsync(line);
        });
    }

    public bool Active => _active;

    // Sağ kenarda bir bilgisayar varsa fare oraya geçer, telefona değil.
    public Func<bool>? RightEdgeTaken { get; set; }

    public bool EdgeSwitch
    {
        get => _edge;
        set
        {
            _edge = value;
            UpdateHooks();
        }
    }

    // Fare ekranın ortasına alınır: kenardayken o yöndeki hareket ekran sınırında kaybolurdu.
    public void Enter()
    {
        if (_active || !_companion.Connected)
            return;
        GetCursorPos(out _origin);
        var screen = Forms.Screen.PrimaryScreen?.Bounds ?? Forms.SystemInformation.VirtualScreen;
        _anchor = new Point { X = screen.X + screen.Width / 2, Y = screen.Y + screen.Height / 2 };
        SetCursorPos(_anchor.X, _anchor.Y);
        _active = true;
        _outbox.Add("show");
        UpdateHooks();
        ActiveChanged?.Invoke(true);
    }

    // Esc: fare telefona geçmeden önceki yerine döner.
    public void Exit()
    {
        if (!_active)
            return;
        _active = false;
        _outbox.Add("hide");
        SetCursorPos(_origin.X, _origin.Y);
        UpdateHooks();
        ActiveChanged?.Invoke(false);
    }

    // Telefonun sol kenarından dönüş: fare ekranın sağ kenarının biraz içinde belirir.
    void ReturnFromPhone()
    {
        if (!_active)
            return;
        Exit();
        var bounds = Forms.SystemInformation.VirtualScreen;
        SetCursorPos(bounds.Right - ReturnInset, Math.Clamp(_origin.Y, bounds.Top, bounds.Bottom - 1));
    }

    void UpdateHooks()
    {
        lock (_gate)
        {
            var needed = _active || _edge;
            if (needed && _thread == null)
            {
                // İş parçacığının ileti kuyruğu hazır olmadan durdurma isteği gönderilirse kaybolurdu.
                using var ready = new ManualResetEventSlim();
                _thread = new Thread(() => RunHooks(ready)) { IsBackground = true, Name = "telefon-faresi" };
                _thread.Start();
                ready.Wait();
            }
            else if (!needed && _thread != null)
            {
                PostThreadMessage(_threadId, Quit, IntPtr.Zero, IntPtr.Zero);
                _thread = null;
            }
        }
    }

    // Alt düzey kancalar, kurulduğu iş parçacığının ileti döngüsünden çağrılır.
    void RunHooks(ManualResetEventSlim ready)
    {
        const uint KeepMessage = 0;
        _threadId = GetCurrentThreadId();
        _mouseProc = OnMouse;
        _keyboardProc = OnKey;
        var module = GetModuleHandle(null);
        var mouse = SetWindowsHookEx(MouseLowLevel, _mouseProc, module, 0);
        var keyboard = SetWindowsHookEx(KeyboardLowLevel, _keyboardProc, module, 0);
        PeekMessage(out _, IntPtr.Zero, 0, 0, KeepMessage);
        ready.Set();
        try
        {
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally
        {
            UnhookWindowsHookEx(mouse);
            UnhookWindowsHookEx(keyboard);
        }
    }

    IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<MouseInfo>(data);
            if ((info.Flags & InjectedMouse) == 0)
            {
                if (_active)
                {
                    if (!_companion.Connected)
                        Exit();
                    else
                        Forward((int)message, info);
                    return 1;
                }
                if (_edge && (int)message == MouseMove)
                    CheckEdge(info.X);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    void Forward(int message, MouseInfo info)
    {
        switch (message)
        {
            case MouseMove:
                var dx = info.X - _anchor.X;
                var dy = info.Y - _anchor.Y;
                if (dx != 0 || dy != 0)
                    _outbox.Add($"move {dx} {dy}");
                break;
            case LeftDown:
                _outbox.Add("down");
                break;
            case LeftUp:
                _outbox.Add("up");
                break;
            case RightUp:
                _outbox.Add("back");
                break;
            case MiddleUp:
                _outbox.Add("home");
                break;
            case Wheel:
                var notches = (short)(info.MouseData >> 16) / WheelStep;
                if (notches != 0)
                    _outbox.Add($"scroll {notches}");
                break;
        }
    }

    void CheckEdge(int x)
    {
        if (x >= Forms.SystemInformation.VirtualScreen.Right - 1 && RightEdgeTaken?.Invoke() != true)
        {
            if (++_pushes >= EdgePushes)
            {
                _pushes = 0;
                Enter();
            }
        }
        else
        {
            _pushes = 0;
        }
    }

    // Tuşlar bilgisayara gitmez. Esc her durumda geri döndürür.
    IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && _active)
        {
            var info = Marshal.PtrToStructure<KeyInfo>(data);
            if ((info.Flags & InjectedKey) == 0)
            {
                if ((int)message is KeyDown or SysKeyDown)
                    Pressed(info.VirtualKey, info.ScanCode);
                return 1;
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    void Pressed(int key, int scanCode)
    {
        switch (key)
        {
            case Escape:
                Exit();
                return;
            case Back:
                _outbox.Add("key backspace");
                return;
            case Return:
                _outbox.Add("key enter");
                return;
        }
        var text = Translate(key, scanCode);
        if (text.Length > 0)
            _outbox.Add("text " + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
    }

    // Tuş, öndeki pencerenin klavye düzenine göre harfe çevrilir: Türkçe Q'da ğ, ş, AltGr ile @ da çalışır.
    static string Translate(int key, int scanCode)
    {
        var state = new byte[256];
        foreach (var modifier in Modifiers)
        {
            if (GetAsyncKeyState(modifier) < 0)
                state[modifier] = 0x80;
        }
        if ((GetKeyState(Capital) & 1) != 0)
            state[Capital] = 1;

        // Ctrl kısayolları yazı değildir; AltGr Windows'ta Ctrl+Alt olarak gelir.
        var control = state[0xA2] != 0 || state[0xA3] != 0;
        var altGr = state[0xA5] != 0;
        if (control && !altGr)
            return "";

        var layout = GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), out _));
        var buffer = new StringBuilder(8);
        const uint KeepKeyboardState = 4;
        var count = ToUnicodeEx((uint)key, (uint)scanCode, state, buffer, buffer.Capacity, KeepKeyboardState, layout);
        return count > 0 ? buffer.ToString(0, count) : "";
    }

    delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInfo
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KeyInfo
    {
        public int VirtualKey;
        public int ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Position;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int type, HookProc procedure, IntPtr module, uint thread);

    [DllImport("user32.dll")]
    static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll")]
    static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);

    [DllImport("user32.dll")]
    static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll")]
    static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll")]
    static extern bool PostThreadMessage(uint thread, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    static extern short GetKeyState(int key);

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    static extern IntPtr GetKeyboardLayout(uint thread);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ToUnicodeEx(uint key, uint scanCode, byte[] state, StringBuilder buffer, int size, uint flags, IntPtr layout);
}

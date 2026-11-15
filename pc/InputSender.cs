using System.Runtime.InteropServices;

// Telefondan gelen fare ve klavye hareketlerini Windows'a iletir.
// Not: Windows, yönetici olarak çalışan pencerelere normal programdan girdi gönderilmesine izin vermez.
static class InputSender
{
    const uint InputMouse = 0;
    const uint InputKeyboard = 1;

    const uint MouseMove = 0x0001;
    const uint MouseLeftDown = 0x0002;
    const uint MouseLeftUp = 0x0004;
    const uint MouseRightDown = 0x0008;
    const uint MouseRightUp = 0x0010;
    const uint MouseMiddleDown = 0x0020;
    const uint MouseMiddleUp = 0x0040;
    const uint MouseWheel = 0x0800;
    const uint MouseHorizontalWheel = 0x1000;
    const uint MouseXDown = 0x0080;
    const uint MouseXUp = 0x0100;
    const uint MouseAbsolute = 0x8000;
    const uint MouseVirtualDesk = 0x4000;

    const uint KeyExtended = 0x0001;
    const uint KeyUp = 0x0002;
    const uint KeyUnicode = 0x0004;
    const ushort VirtualEnter = 0x0D;
    const int WheelStep = 120;

    static readonly Dictionary<string, ushort> NamedKeys = new()
    {
        ["enter"] = VirtualEnter,
        ["backspace"] = 0x08,
        ["tab"] = 0x09,
        ["escape"] = 0x1B,
        ["space"] = 0x20,
        ["left"] = 0x25,
        ["up"] = 0x26,
        ["right"] = 0x27,
        ["down"] = 0x28,
        ["delete"] = 0x2E,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["f5"] = 0x74,
        ["shift"] = 0x10,
        ["ctrl"] = 0x11,
        ["alt"] = 0x12,
        ["win"] = 0x5B,
        ["c"] = 0x43,
        ["v"] = 0x56,
        ["z"] = 0x5A,
    };

    public static void MoveBy(int dx, int dy) => SendMouse(dx, dy, 0, MouseMove);

    // x ve y, ana ekranın 0-1 arasındaki konumu.
    public static void MoveTo(double x, double y)
    {
        var nx = (int)(Math.Clamp(x, 0, 1) * 65535);
        var ny = (int)(Math.Clamp(y, 0, 1) * 65535);
        SendMouse(nx, ny, 0, MouseMove | MouseAbsolute);
    }

    // x ve y, bütün ekranları kapsayan alanın 0-1 arasındaki konumu: diğer bilgisayarın faresi her ekrana gidebilsin.
    public static void MoveToVirtual(double x, double y)
    {
        var nx = (int)(Math.Clamp(x, 0, 1) * 65535);
        var ny = (int)(Math.Clamp(y, 0, 1) * 65535);
        SendMouse(nx, ny, 0, MouseMove | MouseAbsolute | MouseVirtualDesk);
    }

    // x1 ve x2 farenin yan düğmeleri: tarayıcıda geri ve ileri.
    public static bool Button(string button, bool down)
    {
        uint? flag = (button, down) switch
        {
            ("left", true) => MouseLeftDown,
            ("left", false) => MouseLeftUp,
            ("right", true) => MouseRightDown,
            ("right", false) => MouseRightUp,
            ("middle", true) => MouseMiddleDown,
            ("middle", false) => MouseMiddleUp,
            ("x1" or "x2", true) => MouseXDown,
            ("x1" or "x2", false) => MouseXUp,
            _ => null,
        };
        if (flag == null)
            return false;
        SendMouse(0, 0, button switch { "x1" => 1, "x2" => 2, _ => 0 }, flag.Value);
        return true;
    }

    public static void Scroll(int notches) => SendMouse(0, 0, notches * WheelStep, MouseWheel);

    // Hassas tekerlekler bir çentikten küçük adımlar gönderir; değer olduğu gibi iletilir.
    public static void Wheel(int delta, bool horizontal) =>
        SendMouse(0, 0, delta, horizontal ? MouseHorizontalWheel : MouseWheel);

    // Diğer bilgisayarın klavyesindeki tek tuşun basılması ya da bırakılması. Harfe çeviren bu bilgisayarın klavye düzenidir.
    public static void KeyRaw(ushort key, ushort scan, bool extended, bool up) =>
        Send([KeyboardInput(key, scan, (extended ? KeyExtended : 0) | (up ? KeyUp : 0))]);

    // Tek tuş ("enter") ya da birlikte basılan tuşlar ("alt+tab"). Hepsi tek seferde gönderilir, araya başka girdi girmez.
    public static bool Key(string name)
    {
        if (ParseKeys(name) is not { } keys)
            return false;

        var inputs = new Input[keys.Length * 2];
        for (var i = 0; i < keys.Length; i++)
        {
            inputs[i] = KeyboardInput(keys[i], 0, 0);
            inputs[inputs.Length - 1 - i] = KeyboardInput(keys[i], 0, KeyUp);
        }
        Send(inputs);
        return true;
    }

    public static bool KnowsKey(string name) => ParseKeys(name) != null;

    static ushort[]? ParseKeys(string name)
    {
        var names = name.Split('+');
        var keys = new ushort[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            if (!NamedKeys.TryGetValue(names[i], out keys[i]))
                return null;
        }
        return keys;
    }

    public static void PressVirtualKey(ushort key) =>
        Send([KeyboardInput(key, 0, 0), KeyboardInput(key, 0, KeyUp)]);

    public static void Type(string text)
    {
        foreach (var character in text)
        {
            if (character == '\r')
                continue;
            if (character == '\n')
                PressVirtualKey(VirtualEnter);
            else
                Send([KeyboardInput(0, character, KeyUnicode), KeyboardInput(0, character, KeyUnicode | KeyUp)]);
        }
    }

    static void SendMouse(int dx, int dy, int data, uint flags) => Send(
    [
        new Input
        {
            Type = InputMouse,
            Data = new InputData { Mouse = new MouseData { Dx = dx, Dy = dy, Data = data, Flags = flags } },
        },
    ]);

    static Input KeyboardInput(ushort key, ushort scan, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new InputData { Keyboard = new KeyboardData { Key = key, Scan = scan, Flags = flags } },
    };

    static void Send(Input[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());

    [StructLayout(LayoutKind.Sequential)]
    struct MouseData
    {
        public int Dx;
        public int Dy;
        public int Data;
        public uint Flags;
        public uint Time;
        public nint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KeyboardData
    {
        public ushort Key;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nint Extra;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct InputData
    {
        [FieldOffset(0)] public MouseData Mouse;
        [FieldOffset(0)] public KeyboardData Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint count, Input[] inputs, int size);
}

using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

// Ekranın bir kenarı.
enum PeerSide { None, Left, Right, Top, Bottom }

// Düzende bir bilgisayar: ızgaradaki sütunu ve satırı. Peer boşsa bu bilgisayardır.
// Hotkey: Ctrl+Alt+F… numarası; düzenin tamamından hesaplanır, her bilgisayarda aynıdır. 0 ise kısayolu yok.
sealed record LayoutSpot(PeerComputer? Peer, int Column, int Row, int Hotkey);

// Fare ve klavyenin bilgisayarlar arasında geçişi (Mouse Without Borders gibi). Bilgisayarlar bir ızgaraya dizilir;
// fare bir ekranın kenarına dayanıp itilmeye devam edince o yöndeki komşu bilgisayara geçer, oradan da onun komşusuna:
// fare hangi bilgisayardaysa hareket, tık, tekerlek ve tuşlar oraya gider, bu bilgisayarda imleç gizlenir. Bütün
// bilgisayarları bu bilgisayarın faresi ve klavyesi yönetir. Ctrl+Alt+F1, F2… düzendeki sırayla bilgisayarlara geçirir.
// Bağlantı koparsa ya da bu bilgisayar kilitlenirse fare hemen buraya döner.
sealed class PeerMouse
{
    const int MouseLowLevel = 14;
    const int KeyboardLowLevel = 13;
    const int MouseMove = 0x200;
    const int LeftDown = 0x201;
    const int LeftUp = 0x202;
    const int RightDown = 0x204;
    const int RightUp = 0x205;
    const int MiddleDown = 0x207;
    const int MiddleUp = 0x208;
    const int WheelMessage = 0x20A;
    const int XDown = 0x20B;
    const int XUp = 0x20C;
    const int HorizontalWheel = 0x20E;
    const int KeyDown = 0x100;
    const int SysKeyDown = 0x104;
    const int InjectedMouse = 0x1;
    const int InjectedKey = 0x10;
    const int ExtendedKey = 0x1;
    const int Quit = 0x12;
    const int FirstFunctionKey = 0x70;
    const int LastFunctionKey = 0x7B;
    const int LeftControl = 0xA2;
    const int RightControl = 0xA3;
    const int LeftAlt = 0xA4;
    const int RightAlt = 0xA5;

    // Kenara gelip bir kez daha itince geçer: kaydırma çubuğuna giderken yanlışlıkla geçmesin.
    const int EdgePushes = 2;
    // Köşelerde geçilmez: pencere kapatma düğmesi ve başlat menüsü köşede.
    const int Corner = 40;
    const int Inset = 3;
    const uint SystemRequired = 0x1;
    const uint DisplayRequired = 0x2;

    static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(2);
    static readonly TimeSpan AwakeInterval = TimeSpan.FromSeconds(30);
    static readonly TimeSpan ProblemRepeat = TimeSpan.FromSeconds(30);
    static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    readonly Lock _gate = new();
    readonly Lock _hooksGate = new();
    readonly Timer _maintenance;
    readonly Dictionary<int, string> _remoteKeys = [];
    readonly HashSet<int> _localKeys = [];
    readonly HashSet<string> _remoteButtons = [];
    List<Target> _targets = [];
    (int Column, int Row)? _home;
    int _homeHotkey;
    HookProc? _mouseProc;
    HookProc? _keyboardProc;
    Thread? _thread;
    uint _threadId;
    Target? _active;
    double _x;
    double _y;
    Point _anchor;
    Point _returnPoint;
    PeerSide _pushSide;
    int _pushes;
    int _localButtons;
    bool _dragShown;
    bool _leftControl;
    bool _rightControl;
    bool _leftAlt;
    bool _rightAlt;
    long _lastInput;
    long _lastAwake;
    string? _lastProblem;
    long _lastProblemAt;

    // Ayarlar: arayüz değiştirir.
    public volatile string Mode = "push";
    public volatile bool SkipFullscreen = true;
    public volatile bool TypeBoth;
    public volatile bool KeepAwake = true;
    public volatile bool LockTogether;

    // Dizinin ucundaki kenardan çıkınca öbür uçtaki bilgisayara geçilir.
    public volatile bool Wrap;

    sealed class Target(PeerComputer peer, int column, int row)
    {
        public PeerComputer Peer = peer;
        public int Column = column;
        public int Row = row;
        public int Hotkey;
        public PeerLink? Link;
        public bool Connecting;
        public long RetryAt;
        public int Width;
        public int Height;

        // Karşı bütün ekranlarını tek alan olarak kabul ediyorsa (yeni sürüm) konum o alana göre gönderilir.
        public bool Virtual;
        public string? Failure;
    }

    public PeerMouse()
    {
        _maintenance = new Timer(_ => Maintain(), null, MaintenanceInterval, MaintenanceInterval);
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason != SessionSwitchReason.SessionLock)
                return;
            lock (_gate)
            {
                if (LockTogether)
                {
                    foreach (var target in _targets)
                        target.Link?.Send("!lock");
                }
                if (_active != null)
                    Return(_returnPoint);
            }
        };
    }

    // Fare bir bilgisayardan öbürüne geçti; null bu bilgisayar demek. Arayüz imleci gizler ya da gösterir, panoyu taşır.
    public event Action<PeerComputer?, PeerComputer?>? Moved;

    // Geçilemedi: karşıda izin kapalı ya da bilgisayar kapalı. Aynı uyarı sık tekrarlanmaz.
    public event Action<string>? Problem;

    // Fare düğmesi basılıyken kenara gelindi: arayüz dosya bırakma alanını gösterir.
    public event Action<PeerComputer, PeerSide, int, int>? DragAtEdge;

    public event Action? DragEnded;

    // Bağlantısı hazır bilgisayarlar: düzende çevrimiçi olarak görünür.
    public bool IsReady(string fingerprint)
    {
        lock (_gate)
            return _targets.Any(t => t.Peer.Fingerprint == fingerprint && t.Link is { IsOpen: true });
    }

    public string? FailureOf(string fingerprint)
    {
        lock (_gate)
            return _targets.FirstOrDefault(t => t.Peer.Fingerprint == fingerprint)?.Failure;
    }

    // Bu bilgisayar düzende yoksa fare hiçbir yere geçmez.
    public void SetLayout(IReadOnlyList<LayoutSpot> spots)
    {
        lock (_gate)
        {
            _home = spots.FirstOrDefault(s => s.Peer == null) is { } home ? (home.Column, home.Row) : null;
            _homeHotkey = spots.FirstOrDefault(s => s.Peer == null)?.Hotkey ?? 0;
            var kept = new List<Target>();
            foreach (var spot in spots.Where(s => s.Peer != null && _home != null))
            {
                var peer = spot.Peer!;
                var existing = _targets.FirstOrDefault(t => t.Peer.Fingerprint == peer.Fingerprint);
                if (existing != null && existing.Peer != peer)
                {
                    existing.Link?.Close();
                    existing = null;
                }
                existing ??= new Target(peer, spot.Column, spot.Row);
                existing.Column = spot.Column;
                existing.Row = spot.Row;
                existing.Hotkey = spot.Hotkey;
                kept.Add(existing);
            }

            foreach (var removed in _targets.Except(kept))
            {
                if (_active == removed)
                    Return(_returnPoint);
                removed.Link?.Close();
            }
            _targets = kept;
        }
        UpdateHooks();
        Maintain();
    }

    public void ReturnHere()
    {
        lock (_gate)
        {
            if (_active != null)
                Return(_returnPoint);
        }
    }

    void UpdateHooks()
    {
        bool needed;
        lock (_gate)
            needed = _targets.Count > 0;

        lock (_hooksGate)
        {
            if (needed && _thread == null)
            {
                // İş parçacığının ileti kuyruğu hazır olmadan durdurma isteği gönderilirse kaybolurdu.
                using var ready = new ManualResetEventSlim();
                _thread = new Thread(() => RunHooks(ready)) { IsBackground = true, Name = "bilgisayar-faresi" };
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
        // Kanca konumu gerçek piksel verir; bu iş parçacığındaki ekran ve imleç çağrıları da öyle olsun.
        PhysicalScreens.UseOnThisThread();
        HookProc onMouse = OnMouse;
        HookProc onKey = OnKey;
        _mouseProc = (code, message, data) => Guarded(onMouse, code, message, data);
        _keyboardProc = (code, message, data) => Guarded(onKey, code, message, data);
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

    // Bağlantılar hazır tutulur: fare kenara geldiğinde bağlanmayı beklemesin. Karşının ekran boyu da önceden öğrenilir.
    void Maintain()
    {
        List<Target> targets;
        lock (_gate)
            targets = [.. _targets];

        var now = Environment.TickCount64;
        foreach (var target in targets)
        {
            if (target.Connecting || target.Link is { IsOpen: true } || now < target.RetryAt)
                continue;
            target.Connecting = true;
            _ = ConnectAsync(target);
        }

        if (!KeepAwake || now - _lastAwake < AwakeInterval.TotalMilliseconds || now - Volatile.Read(ref _lastInput) > AwakeInterval.TotalMilliseconds * 2)
            return;
        _lastAwake = now;
        foreach (var target in targets)
            target.Link?.Send("!awake");
        // Fare öbür bilgisayardayken buradaki girdiler kancada kaldığı için bu bilgisayar da boşta sanılmasın.
        lock (_gate)
        {
            if (_active != null)
                SetThreadExecutionState(SystemRequired | DisplayRequired);
        }
    }

    async Task ConnectAsync(Target target)
    {
        try
        {
            // Karşı kapalıysa ya da izin vermiyorsa sık sık yeniden denenmez.
            target.RetryAt = Environment.TickCount64 + (long)RetryDelay.TotalMilliseconds;
            var (link, failure) = await PeerLink.ConnectAsync(target.Peer);
            if (link == null)
            {
                target.Failure = failure;
                return;
            }

            var screen = await link.RequestAsync("cursor");
            if (screen is not { } reply || !reply.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                target.Failure = screen is { } error && error.TryGetProperty("error", out var reason)
                    ? reason.GetString()
                    : ComputerPeers.UnreachableMessage;
                link.Close();
                return;
            }

            // Birden fazla ekranı olan bilgisayarda bütün ekranlar tek alan; eski sürüm sadece ana ekranı bilir.
            target.Virtual = reply.TryGetProperty("vwidth", out var virtualWidth);
            target.Width = Math.Max(2, target.Virtual ? virtualWidth.GetInt32() : reply.GetProperty("width").GetInt32());
            target.Height = Math.Max(2, target.Virtual ? reply.GetProperty("vheight").GetInt32() : reply.GetProperty("height").GetInt32());
            target.Failure = null;
            target.RetryAt = 0;
            link.Closed += () =>
            {
                lock (_gate)
                {
                    if (_active != target)
                        return;
                    Return(_returnPoint);
                }
                Report($"{target.Peer.Name} ile bağlantı koptu, fare bu bilgisayara döndü.");
            };

            lock (_gate)
            {
                if (_targets.Contains(target))
                    target.Link = link;
                else
                    link.Close();
            }
        }
        finally
        {
            target.Connecting = false;
        }
    }

    void Report(string problem)
    {
        var now = Environment.TickCount64;
        if (problem == _lastProblem && now - _lastProblemAt < ProblemRepeat.TotalMilliseconds)
            return;
        _lastProblem = problem;
        _lastProblemAt = now;
        Problem?.Invoke(problem);
    }

    // Kancada çıkan hata programı kapatırdı ve bütün fare, klavye girdisi takılırdı: kaydedilir, girdi geçer.
    static IntPtr Guarded(HookProc handle, int code, IntPtr message, IntPtr data)
    {
        try
        {
            return handle(code, message, data);
        }
        catch (Exception e)
        {
            ErrorLog.Write(e);
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }
    }

    // Komşu: o yönde bitişik hücredeki bilgisayar. Yoksa ve dolanma açıksa aynı satırın ya da sütunun öbür ucundaki.
    // Found false ise o yönde kimse yok; Target null ise komşu bu bilgisayardır.
    (bool Found, Target? Target) Neighbor(int column, int row, PeerSide side)
    {
        var (dx, dy) = side switch
        {
            PeerSide.Left => (-1, 0),
            PeerSide.Right => (1, 0),
            PeerSide.Top => (0, -1),
            _ => (0, 1),
        };

        var spots = _targets.Select(t => (t.Column, t.Row, Target: (Target?)t)).ToList();
        if (_home is { } home)
            spots.Add((home.Column, home.Row, null));

        var next = spots.FindIndex(s => s.Column == column + dx && s.Row == row + dy);
        if (next >= 0)
            return (true, spots[next].Target);
        if (!Wrap)
            return (false, null);

        // Aynı satırda (ya da sütunda) gidilen yönün tersindeki en uç bilgisayar.
        var line = spots.Where(s => dx != 0 ? s.Row == row : s.Column == column).ToList();
        var far = dx > 0 ? line.MinBy(s => s.Column) : dx < 0 ? line.MaxBy(s => s.Column) : dy > 0 ? line.MinBy(s => s.Row) : line.MaxBy(s => s.Row);
        return far.Column == column && far.Row == row ? (false, null) : (true, far.Target);
    }

    static PeerSide Opposite(PeerSide side) => side switch
    {
        PeerSide.Left => PeerSide.Right,
        PeerSide.Right => PeerSide.Left,
        PeerSide.Top => PeerSide.Bottom,
        _ => PeerSide.Top,
    };

    IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code < 0)
            return CallNextHookEx(IntPtr.Zero, code, message, data);

        var info = Marshal.PtrToStructure<MouseInfo>(data);
        if ((info.Flags & InjectedMouse) != 0)
            return CallNextHookEx(IntPtr.Zero, code, message, data);

        Volatile.Write(ref _lastInput, Environment.TickCount64);
        lock (_gate)
        {
            if (_active != null)
            {
                Forward((int)message, info);
                return 1;
            }

            switch ((int)message)
            {
                case LeftDown or RightDown or MiddleDown or XDown:
                    _localButtons++;
                    break;
                case LeftUp or RightUp or MiddleUp or XUp:
                    _localButtons = Math.Max(0, _localButtons - 1);
                    if (_localButtons == 0 && _dragShown)
                    {
                        _dragShown = false;
                        DragEnded?.Invoke();
                    }
                    break;
                case MouseMove when CheckEdge(info.X, info.Y):
                    return 1;
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    // Fare öbür bilgisayardayken: burada kımıldamaz, hareket oradaki konuma eklenir. Kenarında komşu varsa ona geçer.
    void Forward(int message, MouseInfo info)
    {
        var target = _active!;
        var link = target.Link;
        switch (message)
        {
            case MouseMove:
                // Kanca, imleç kımıldamadan önce çağrılır: fark imlecin şu anki yerinden hesaplanır. Sabit bir noktaya
                // göre hesaplansaydı imleci başka biri (imleç gizleyici, ekran ölçeği) biraz oynatınca her harekete
                // sabit bir kayma eklenir, karşıdaki imleç kenara yapışırdı.
                if (!GetCursorPos(out var now))
                    now = _anchor;
                var dx = info.X - now.X;
                var dy = info.Y - now.Y;
                if (dx == 0 && dy == 0)
                    return;
                _x += dx;
                _y += dy;
                if (_remoteButtons.Count == 0 && CrossFromRemote(target))
                    return;
                _x = Math.Clamp(_x, 0, target.Width - 1);
                _y = Math.Clamp(_y, 0, target.Height - 1);
                link?.Send(Position(target));
                break;
            case LeftDown or RightDown or MiddleDown or XDown:
                var down = ButtonName(message, info);
                _remoteButtons.Add(down);
                link?.Send($"!down {down}");
                break;
            case LeftUp or RightUp or MiddleUp or XUp:
                var up = ButtonName(message, info);
                _remoteButtons.Remove(up);
                link?.Send($"!up {up}");
                break;
            case WheelMessage:
                link?.Send($"!wheel {(short)(info.MouseData >> 16)}");
                break;
            case HorizontalWheel:
                link?.Send($"!hwheel {(short)(info.MouseData >> 16)}");
                break;
        }
    }

    static string ButtonName(int message, MouseInfo info) => message switch
    {
        LeftDown or LeftUp => "left",
        RightDown or RightUp => "right",
        MiddleDown or MiddleUp => "middle",
        _ => (info.MouseData >> 16) == 2 ? "x2" : "x1",
    };

    string Position(Target target)
    {
        var x = (_x / (target.Width - 1)).ToString("0.#####", CultureInfo.InvariantCulture);
        var y = (_y / (target.Height - 1)).ToString("0.#####", CultureInfo.InvariantCulture);
        return target.Virtual ? $"!vabs {x} {y}" : $"!abs {x} {y}";
    }

    // Karşı ekranın kenarından taşılıyor mu? O yönde komşu varsa, bir kez daha itilince ona geçilir.
    bool CrossFromRemote(Target target)
    {
        var (width, height) = (target.Width - 1, target.Height - 1);
        var side = _x < 0 ? PeerSide.Left : _x > width ? PeerSide.Right : _y < 0 ? PeerSide.Top : _y > height ? PeerSide.Bottom : PeerSide.None;
        var along = side is PeerSide.Left or PeerSide.Right ? Math.Clamp(_y, 0, height) / height : Math.Clamp(_x, 0, width) / width;
        var length = side is PeerSide.Left or PeerSide.Right ? height : width;
        if (side == PeerSide.None || along * length < Corner || (1 - along) * length < Corner)
        {
            _pushes = 0;
            return false;
        }

        var (found, next) = Neighbor(target.Column, target.Row, side);
        if (!found)
            return false;
        if (side != _pushSide)
        {
            _pushSide = side;
            _pushes = 0;
        }
        if (++_pushes < EdgePushes)
            return false;
        _pushes = 0;

        if (next == null)
        {
            Return(LocalEntry(Opposite(side), along));
            return true;
        }
        return Switch(next, Opposite(side), along);
    }

    // Bu bilgisayara bir kenarından girerken imlecin konacağı nokta.
    static Point LocalEntry(PeerSide side, double along)
    {
        var screen = PhysicalScreens.Virtual();
        var x = screen.Left + (int)Math.Round(along * (screen.Width - 1));
        var y = screen.Top + (int)Math.Round(along * (screen.Height - 1));
        return side switch
        {
            PeerSide.Left => new Point { X = screen.Left + Inset, Y = y },
            PeerSide.Right => new Point { X = screen.Right - 1 - Inset, Y = y },
            PeerSide.Top => new Point { X = x, Y = screen.Top + Inset },
            _ => new Point { X = x, Y = screen.Bottom - 1 - Inset },
        };
    }

    // Fare bu bilgisayardayken: komşusu olan bir kenara itilince geçer. Geçtiyse true döner, hareket burada yutulur.
    bool CheckEdge(int x, int y)
    {
        if (_home is not { } home)
            return false;

        var screen = PhysicalScreens.Virtual();
        var side = x >= screen.Right - 1 ? PeerSide.Right
            : x <= screen.Left ? PeerSide.Left
            : y <= screen.Top ? PeerSide.Top
            : y >= screen.Bottom - 1 ? PeerSide.Bottom
            : PeerSide.None;
        if (side is PeerSide.Left or PeerSide.Right && (y < screen.Top + Corner || y > screen.Bottom - 1 - Corner))
            side = PeerSide.None;
        if (side is PeerSide.Top or PeerSide.Bottom && (x < screen.Left + Corner || x > screen.Right - 1 - Corner))
            side = PeerSide.None;

        var target = side == PeerSide.None ? null : Neighbor(home.Column, home.Row, side).Target;
        if (target == null)
        {
            _pushes = 0;
            return false;
        }

        // Sürüklerken geçilmez: dosya sürükleniyorsa arayüz bırakma alanını gösterir.
        if (_localButtons > 0)
        {
            if (!_dragShown)
            {
                _dragShown = true;
                DragAtEdge?.Invoke(target.Peer, side, x, y);
            }
            return false;
        }

        if (Mode == "hotkey" || (Mode == "ctrl" && !(_leftControl || _rightControl)))
        {
            _pushes = 0;
            return false;
        }
        if (side != _pushSide)
        {
            _pushSide = side;
            _pushes = 0;
        }
        if (++_pushes < EdgePushes)
            return false;
        _pushes = 0;

        // Tam ekran oyun ya da videoda kenara gelmek geçmek demek değil.
        if (SkipFullscreen && IsFullscreenForeground())
            return false;

        var along = side is PeerSide.Left or PeerSide.Right
            ? (y - screen.Top) / (double)Math.Max(1, screen.Height - 1)
            : (x - screen.Left) / (double)Math.Max(1, screen.Width - 1);
        _returnPoint = new Point
        {
            X = Math.Clamp(x, screen.Left + Inset, screen.Right - 1 - Inset),
            Y = Math.Clamp(y, screen.Top + Inset, screen.Bottom - 1 - Inset),
        };
        return Switch(target, Opposite(side), along);
    }

    // Fare bu bilgisayardan ya da başka bir bilgisayardan bu hedefe geçer. entry: hedefin hangi kenarından girildiği,
    // None ise ekranın ortasına (kısayolla). Hedef hazır değilse geçilmez.
    bool Switch(Target target, PeerSide entry, double along)
    {
        if (target.Link is not { IsOpen: true } link || target.Width <= 2)
        {
            Report(target.Failure is { } failure ? $"{target.Peer.Name}: {failure}" : $"{target.Peer.Name} bilgisayarına bağlanılıyor, birazdan yeniden deneyin.");
            return false;
        }

        var previous = _active;
        if (previous != null)
            ReleaseRemote(previous);

        var (width, height) = (target.Width - 1, target.Height - 1);
        (_x, _y) = entry switch
        {
            PeerSide.Left => (Inset, along * height),
            PeerSide.Right => (width - Inset, along * height),
            PeerSide.Top => (along * width, Inset),
            PeerSide.Bottom => (along * width, height - Inset),
            _ => (width / 2.0, height / 2.0),
        };
        _active = target;
        _pushes = 0;
        link.Send(Position(target));

        // İmleç bu ekranın ortasında tutulur: kenarda kalsa o yöndeki hareket ekran sınırında kaybolurdu.
        if (previous == null)
        {
            var screen = PhysicalScreens.Primary();
            _anchor = new Point { X = screen.X + screen.Width / 2, Y = screen.Y + screen.Height / 2 };
            PhysicalScreens.SetCursor(_anchor.X, _anchor.Y);
        }
        Moved?.Invoke(previous?.Peer, target.Peer);
        return true;
    }

    // Ayrılırken orada basılı kalan tuş ve düğmeler bırakılır.
    void ReleaseRemote(Target target)
    {
        foreach (var key in _remoteKeys.Values)
            target.Link?.Send($"!vk u {key}");
        _remoteKeys.Clear();
        foreach (var button in _remoteButtons)
            target.Link?.Send($"!up {button}");
        _remoteButtons.Clear();
    }

    // Kilidin altında çağrılır.
    void Return(Point to)
    {
        if (_active is not { } target)
            return;
        ReleaseRemote(target);
        _active = null;
        _pushes = 0;
        PhysicalScreens.SetCursor(to.X, to.Y);
        Moved?.Invoke(target.Peer, null);
    }

    // Ctrl+Alt+F… düzendeki numaraya göre. Kısayol işlendiyse true.
    bool SwitchTo(int index)
    {
        var hotkey = index + 1;
        var target = _targets.FirstOrDefault(t => t.Hotkey == hotkey);
        if (target == null && _homeHotkey != hotkey)
            return false;
        // Burada fare düğmesi basılıyken geçilirse bırakılışı karşıya giderdi, düğme burada basılı kalırdı.
        if (_localButtons > 0)
            return true;

        if (target == null)
        {
            if (_active != null)
                Return(_returnPoint);
            return true;
        }
        if (_active == target)
            return true;
        if (_active == null)
        {
            GetCursorPos(out var here);
            _returnPoint = here;
        }
        Switch(target, PeerSide.None, 0.5);
        return true;
    }

    IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code < 0)
            return CallNextHookEx(IntPtr.Zero, code, message, data);

        var info = Marshal.PtrToStructure<KeyInfo>(data);
        if ((info.Flags & InjectedKey) != 0)
            return CallNextHookEx(IntPtr.Zero, code, message, data);

        var down = (int)message is KeyDown or SysKeyDown;
        var key = info.VirtualKey;
        Volatile.Write(ref _lastInput, Environment.TickCount64);
        switch (key)
        {
            case LeftControl: _leftControl = down; break;
            case RightControl: _rightControl = down; break;
            case LeftAlt: _leftAlt = down; break;
            case RightAlt: _rightAlt = down; break;
        }

        lock (_gate)
        {
            if (down && (_leftControl || _rightControl) && (_leftAlt || _rightAlt)
                && key is >= FirstFunctionKey and <= LastFunctionKey && SwitchTo(key - FirstFunctionKey))
                return 1;

            var line = $"{key} {info.ScanCode} {((info.Flags & ExtendedKey) != 0 ? 1 : 0)}";
            if (_active is { } active)
            {
                // Geçmeden önce burada basılmış tuş (kısayolun Ctrl'ü ve Alt'ı) burada bırakılsın.
                if (_localKeys.Contains(key))
                {
                    if (!down)
                        _localKeys.Remove(key);
                    return CallNextHookEx(IntPtr.Zero, code, message, data);
                }
                if (down)
                    _remoteKeys[key] = line;
                else
                    _remoteKeys.Remove(key);
                active.Link?.Send($"!vk {(down ? "d" : "u")} {line}");
                return 1;
            }

            if (down)
                _localKeys.Add(key);
            else
                _localKeys.Remove(key);

            // Bütün bilgisayarlara birden yazma: tuş burada da çalışır, düzendeki bütün bilgisayarlara da gider.
            if (TypeBoth)
            {
                foreach (var target in _targets)
                    target.Link?.Send($"!vk {(down ? "d" : "u")} {line}");
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    // Öndeki pencere bulunduğu ekranı tamamen kaplıyorsa (oyun, tam ekran video) tam ekran sayılır. Masaüstü sayılmaz.
    static bool IsFullscreenForeground()
    {
        const uint Nearest = 2;
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || window == GetShellWindow() || !GetWindowRect(window, out var rect))
            return false;

        var name = new System.Text.StringBuilder(32);
        GetClassName(window, name, name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW")
            return false;

        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(window, Nearest), ref monitor))
            return false;
        var screen = monitor.Monitor;
        return rect.Left <= screen.Left && rect.Top <= screen.Top && rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
    }

    delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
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
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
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
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
}

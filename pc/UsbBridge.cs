using System.Diagnostics;
using System.IO;

enum UsbState { Off, AdbMissing, WaitingForPhone, Ready }

// USB'de telefon, adb'nin yönlendirdiği yerel port üzerinden bilgisayara bağlanır.
// Etkinken adb'yi birkaç saniyede bir yoklar, yeni takılan telefona yönlendirmeyi kurar.
sealed class UsbBridge(int linkPort) : IDisposable
{
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(4);

    readonly Lock _gate = new();
    readonly HashSet<string> _ready = [];
    Timer? _timer;
    string? _adb;
    volatile UsbState _state = UsbState.Off;

    public UsbState State => _state;

    public int PhoneCount
    {
        get
        {
            lock (_gate)
                return _ready.Count;
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;

            // Kapatılınca telefonda yönlendirme bırakılmaz.
            var previous = _ready.ToList();
            _ready.Clear();
            _state = UsbState.Off;
            if (enabled)
                _timer = new Timer(_ => Poll(), null, TimeSpan.Zero, PollInterval);
            else if (previous.Count > 0)
                _ = Task.Run(() => previous.ForEach(serial => RunAdb("-s", serial, "reverse", "--remove", $"tcp:{linkPort}")));
        }
    }

    // Telefondaki uygulamaya bu bilgisayarın bilgilerini gönderir; QR okutmaya gerek kalmaz.
    public void SendPairing(string pairingLink)
    {
        foreach (var serial in Snapshot())
            RunAdb("-s", serial, "shell", $"am start -a android.intent.action.VIEW -d '{pairingLink}'");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    List<string> Snapshot()
    {
        lock (_gate)
            return _ready.ToList();
    }

    void Poll()
    {
        _adb ??= FindAdb();
        if (_adb == null)
        {
            _state = UsbState.AdbMissing;
            return;
        }

        var phones = ListPhones();
        foreach (var serial in phones.Except(Snapshot()))
        {
            if (RunAdb("-s", serial, "reverse", $"tcp:{linkPort}", $"tcp:{linkPort}") != null)
            {
                lock (_gate)
                    _ready.Add(serial);
            }
        }

        lock (_gate)
        {
            _ready.IntersectWith(phones);
            if (_timer != null)
                _state = _ready.Count > 0 ? UsbState.Ready : UsbState.WaitingForPhone;
        }
    }

    List<string> ListPhones()
    {
        var output = RunAdb("devices") ?? "";
        return output.Split('\n')
            .Select(line => line.Trim().Split('\t'))
            .Where(parts => parts is [_, "device"])
            .Select(parts => parts[0])
            .ToList();
    }

    string? RunAdb(params string[] arguments)
    {
        if (_adb == null)
            return null;

        var start = new ProcessStartInfo(_adb)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start);
        if (process == null)
            return null;

        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        if (!process.WaitForExit(10_000))
        {
            process.Kill();
            return null;
        }
        return process.ExitCode == 0 ? output : null;
    }

    static string? FindAdb()
    {
        var candidates = new List<string>();
        foreach (var name in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } root)
                candidates.Add(Path.Combine(root, "platform-tools", "adb.exe"));
        }
        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe"));

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        candidates.AddRange(path.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => Path.Combine(folder.Trim(), "adb.exe")));

        return candidates.FirstOrDefault(File.Exists);
    }
}

using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// Program ya da adres açar. Köprü yönetici olarak çalışırken açtığı her şey de yönetici olurdu: tarayıcı ve
// kısayollar Gezgin'e açtırılır, o da normal kullanıcı yetkisiyle açar.
static class ShellLauncher
{
    public static void Open(string target)
    {
        var start = Elevation.IsElevated
            ? new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{target}\"") { UseShellExecute = false }
            : new ProcessStartInfo(target) { UseShellExecute = true };
        using var process = Process.Start(start);
    }
}

// Telefonun paylaştığı yazıdaki web adresi. Sadece http ve https açılır; dosya ya da başka şema açılmaz.
static partial class WebLink
{
    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    public static Uri? Find(string text)
    {
        var match = Pattern().Match(text);
        if (!match.Success)
            return null;
        var candidate = match.Value.TrimEnd('.', ',', ')', ']', '"', '\'');
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
    }
}

// Ekranın kilitli olup olmadığı. Program oturum açılınca başladığı için ilk durum açık kabul edilir.
static class SessionWatch
{
    static volatile bool _locked;
    static int _started;

    public static bool Locked => _locked;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
                _locked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock)
                _locked = false;
        };
    }
}

// Telefondan "Bilgisayarı çaldır": ses en yükseğe çıkar, susturma kalkar, bir dakika alarm çalar.
// Durdurulunca ya da süre bitince ses eski haline döner.
static class ComputerAlarm
{
    static readonly TimeSpan Duration = TimeSpan.FromMinutes(1);
    static readonly Lock Gate = new();
    static MMDeviceEnumerator? _devices;
    static MMDevice? _device;
    static WasapiOut? _player;
    static Timer? _timeout;
    static float _volume;
    static bool _muted;

    // Pencere çalarken bir uyarı gösterir.
    public static event Action<bool>? Changed;

    public static bool Ringing
    {
        get
        {
            lock (Gate)
                return _player != null;
        }
    }

    public static string Start()
    {
        lock (Gate)
        {
            if (_player != null)
                return "Bilgisayar zaten çalıyor.";

            _devices = new MMDeviceEnumerator();
            _device = _devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var volume = _device.AudioEndpointVolume;
            _volume = volume.MasterVolumeLevelScalar;
            _muted = volume.Mute;
            volume.Mute = false;
            volume.MasterVolumeLevelScalar = 1f;

            var format = _device.AudioClient.MixFormat;
            _player = new WasapiOut(_device, AudioClientShareMode.Shared, true, 100);
            _player.Init(new Beeper(format.SampleRate, format.Channels));
            _player.Play();
            _timeout = new Timer(_ => Stop(), null, Duration, Timeout.InfiniteTimeSpan);
        }
        Changed?.Invoke(true);
        return $"Bilgisayar çalıyor: {_device?.FriendlyName}.";
    }

    public static string Stop()
    {
        lock (Gate)
        {
            if (_player == null)
                return "Bilgisayar çalmıyor.";

            _timeout?.Dispose();
            _timeout = null;
            _player.Stop();
            _player.Dispose();
            _player = null;
            try
            {
                var volume = _device!.AudioEndpointVolume;
                volume.MasterVolumeLevelScalar = _volume;
                volume.Mute = _muted;
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                // Ses aygıtı bu arada çıkarılmış olabilir.
            }
            _device?.Dispose();
            _device = null;
            _devices?.Dispose();
            _devices = null;
        }
        Changed?.Invoke(false);
        return "Çalma durduruldu.";
    }

    // İki tonlu, kesik kesik alarm: odanın öbür ucundan da duyulsun.
    sealed class Beeper(int sampleRate, int channels) : ISampleProvider
    {
        const float Level = 0.5f;
        const double OnSeconds = 0.22;
        const double PeriodSeconds = 0.36;
        long _position;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i += channels)
            {
                var time = (double)_position++ / sampleRate;
                var beep = time % PeriodSeconds;
                var pitch = (int)(time / PeriodSeconds) % 2 == 0 ? 880 : 1320;
                var value = beep < OnSeconds ? (float)(Math.Sin(2 * Math.PI * pitch * time) * Level) : 0f;
                for (var channel = 0; channel < channels && i + channel < count; channel++)
                    buffer[offset + i + channel] = value;
            }
            return count;
        }
    }
}

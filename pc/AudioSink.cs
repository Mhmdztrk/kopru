using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

enum AudioLink { WiFi, Bluetooth, Usb, Internet }

readonly record struct SinkStatus(AudioLink? Link, int SampleRate, string? Error);

// Telefondan gelen sesi tek bir çıkışa verir. En son ses gönderen telefon geçerlidir.
sealed class AudioSink(string? deviceName, string? wavPath, VoiceSettings voice) : IDisposable
{
    // Bluetooth ve internette paketler daha düzensiz geldiği için tampon daha büyük tutulur.
    static readonly TimeSpan NetworkDelay = TimeSpan.FromMilliseconds(60);
    static readonly TimeSpan BluetoothDelay = TimeSpan.FromMilliseconds(120);
    static readonly TimeSpan InternetDelay = TimeSpan.FromMilliseconds(200);
    const int ProcessingRate = VoiceProcessor.SampleRate;
    const long IdleLimitMs = 3000;
    const long RetryDelayMs = 2000;

    readonly Lock _gate = new();
    string? _deviceName = deviceName;
    JitterBuffer? _buffer;
    ISampleProvider? _processed;
    IDisposable? _output;
    string? _session;
    AudioLink _link;
    long _lastData;
    long _lastAttempt;
    int _peak;
    volatile string? _error;
    volatile bool _failed;

    public string? DeviceName
    {
        get
        {
            lock (_gate)
                return _deviceName;
        }
    }

    public SinkStatus Status
    {
        get
        {
            lock (_gate)
                return new SinkStatus(_session != null ? _link : null, _buffer?.WaveFormat.SampleRate ?? 0, _error);
        }
    }

    public void Feed(string session, int sampleRate, ReadOnlySpan<byte> pcm, AudioLink link)
    {
        var peak = voice.Muted ? 0 : (int)Math.Min(32768, Peak(pcm) * voice.Gain);
        lock (_gate)
        {
            if (session != _session || _buffer?.WaveFormat.SampleRate != sampleRate)
                Start(session, sampleRate, link);
            else if (NeedsOutput() && Environment.TickCount64 - _lastAttempt > RetryDelayMs)
                OpenOutput();

            _buffer!.Write(pcm);
            _lastData = Environment.TickCount64;
            _peak = Math.Max(_peak, peak);
        }
    }

    public void End(string session)
    {
        lock (_gate)
        {
            if (session == _session)
                Stop();
        }
    }

    public void StopIfIdle()
    {
        lock (_gate)
        {
            if (_session != null && Environment.TickCount64 - _lastData > IdleLimitMs)
                Stop();
        }
    }

    // Telefon bağlıyken değiştirilirse ses hemen yeni aygıta geçer.
    public void SetDevice(string? name)
    {
        lock (_gate)
        {
            if (name == _deviceName)
                return;
            _deviceName = name;
            if (_buffer != null)
                OpenOutput();
        }
    }

    // Son okumadan beri görülen en yüksek ses seviyesi (0-1).
    public double TakeLevel()
    {
        lock (_gate)
        {
            var level = _peak / 32768.0;
            _peak = 0;
            return level;
        }
    }

    public void Dispose()
    {
        lock (_gate)
            CloseOutput();
    }

    bool NeedsOutput() => _failed || (_output == null && (wavPath != null || _deviceName != null));

    void Start(string session, int sampleRate, AudioLink link)
    {
        CloseOutput();
        var delay = link switch
        {
            AudioLink.Bluetooth => BluetoothDelay,
            AudioLink.Internet => InternetDelay,
            _ => NetworkDelay,
        };
        _buffer = new JitterBuffer(sampleRate, delay, delay * 4);

        ISampleProvider samples = new Pcm16BitToSampleProvider(_buffer);
        if (sampleRate != ProcessingRate)
            samples = new WdlResamplingSampleProvider(samples, ProcessingRate);
        _processed = new VoiceProcessor(samples, voice);

        _session = session;
        _link = link;
        OpenOutput();
        Console.WriteLine($"Telefon bağlandı ({sampleRate} Hz).");
    }

    void Stop()
    {
        CloseOutput();
        Console.WriteLine("Telefon bağlantısı kesildi.");
    }

    // Çıkış açılamazsa telefon bağlı kalır, hata arayüzde görünür ve kısa aralıklarla yeniden denenir.
    void OpenOutput()
    {
        _output?.Dispose();
        _output = null;
        _failed = false;
        _error = null;
        _lastAttempt = Environment.TickCount64;

        try
        {
            if (wavPath != null)
                _output = new WavOutput(new SampleToWaveProvider16(_processed!), wavPath);
            else if (_deviceName != null)
                _output = OpenDevice(_processed!, _deviceName);
        }
        catch (Exception e)
        {
            _error = e.Message;
        }
    }

    void CloseOutput()
    {
        _output?.Dispose();
        _output = null;
        _processed = null;
        _buffer = null;
        _session = null;
        _failed = false;
        _error = null;
        _peak = 0;
    }

    IDisposable OpenDevice(ISampleProvider source, string name)
    {
        var device = AudioDevices.Open(name);

        WaveFormat mix;
        using (var client = device.AudioClient)
            mix = client.MixFormat;

        // Aygıtın kendi biçimine burada çeviriyoruz, böylece Windows'un dönüştürücüsüne ihtiyaç kalmıyor.
        var samples = source;
        if (samples.WaveFormat.SampleRate != mix.SampleRate)
            samples = new WdlResamplingSampleProvider(samples, mix.SampleRate);

        var channels = new MultiplexingSampleProvider([samples], mix.Channels);
        for (var i = 0; i < mix.Channels; i++)
            channels.ConnectInputToOutput(0, i);

        var output = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 30);
        // Burada _gate alınmamalı: Dispose oynatma iş parçacığını kilit altında bekliyor.
        output.PlaybackStopped += (_, e) =>
        {
            if (e.Exception == null)
                return;
            _error = e.Exception.Message;
            _failed = true;
        };
        output.Init(new SampleToWaveProvider(channels));
        output.Play();
        return output;
    }

    static int Peak(ReadOnlySpan<byte> pcm)
    {
        var peak = 0;
        foreach (var sample in MemoryMarshal.Cast<byte, short>(pcm))
            peak = Math.Max(peak, Math.Abs((int)sample));
        return peak;
    }
}

// Ses aygıtı yerine dosyaya yazar (test için). Aygıt gibi gerçek zamanlı okur.
sealed class WavOutput : IDisposable
{
    readonly CancellationTokenSource _stop = new();
    readonly Task _pump;

    public WavOutput(IWaveProvider source, string path)
    {
        _pump = Task.Run(() => Pump(source, path, _stop.Token));
    }

    static async Task Pump(IWaveProvider source, string path, CancellationToken cancel)
    {
        using var writer = new WaveFileWriter(path, source.WaveFormat);
        var bytesPerSecond = source.WaveFormat.AverageBytesPerSecond;
        var buffer = new byte[bytesPerSecond / 100 & ~1];
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        var clock = Stopwatch.StartNew();
        long written = 0;

        try
        {
            while (await timer.WaitForNextTickAsync(cancel))
            {
                while (clock.ElapsedMilliseconds * bytesPerSecond / 1000 - written >= buffer.Length)
                {
                    var read = source.Read(buffer, 0, buffer.Length);
                    writer.Write(buffer, 0, read);
                    written += buffer.Length;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _pump.Wait();
        _stop.Dispose();
    }
}

static class AudioDevices
{
    public const string VirtualCable = "CABLE Input";

    public static List<string> ListNames()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Select(d => d.FriendlyName)
            .ToList();
    }

    public static string? FindName(string part) =>
        ListNames().FirstOrDefault(n => n.Contains(part, StringComparison.OrdinalIgnoreCase));

    public static MMDevice Open(string part)
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                   .FirstOrDefault(d => d.FriendlyName.Contains(part, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException($"\"{part}\" ses aygıtı bulunamadı.");
    }
}

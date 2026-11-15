using NAudio.Wave;

// Ses işleme ayarları. Arayüz, telefon ve ses iş parçacığı aynı anda okuyup yazabilir.
sealed class VoiceSettings
{
    volatile bool _muted;
    volatile bool _noiseSuppression;
    volatile float _gain = 1;

    public event Action<bool>? MuteChanged;

    public bool Muted => _muted;

    public bool NoiseSuppression
    {
        get => _noiseSuppression;
        set => _noiseSuppression = value;
    }

    public float Gain
    {
        get => _gain;
        set => _gain = value;
    }

    public void SetMuted(bool muted)
    {
        if (_muted == muted)
            return;
        _muted = muted;
        MuteChanged?.Invoke(muted);
    }

    readonly Lock _recordGate = new();
    WaveFileWriter? _recording;
    string? _recordingPath;

    public string? RecordingPath
    {
        get
        {
            lock (_recordGate)
                return _recordingPath;
        }
    }

    public void StartRecording()
    {
        lock (_recordGate)
        {
            if (_recording != null)
                return;
            // Dosya açılamazsa kayıt başlamış görünmesin diye yol en son yazılır.
            var path = System.IO.Path.Combine(Folders.Music.Prepare(), $"Kayıt {DateTime.Now:yyyy-MM-dd HH-mm-ss}.wav");
            _recording = new WaveFileWriter(path, new WaveFormat(VoiceProcessor.SampleRate, 16, 1));
            _recordingPath = path;
        }
    }

    // Kaydedilen dosyanın yolunu döndürür.
    public string? StopRecording()
    {
        lock (_recordGate)
        {
            _recording?.Dispose();
            _recording = null;
            var path = _recordingPath;
            _recordingPath = null;
            return path;
        }
    }

    // Kamera videosu kaydedilirken mikrofon sesi de ona gider.
    public Action<float[], int, int>? RecordTap { get; set; }

    public void Record(float[] samples, int offset, int count)
    {
        lock (_recordGate)
            _recording?.WriteSamples(samples, offset, count);
        RecordTap?.Invoke(samples, offset, count);
    }
}

// Sesin son işleme adımı: gürültü engelleme, yükseltme ve sessize alma. 48 kHz mono çalışır.
sealed class VoiceProcessor(ISampleProvider source, VoiceSettings settings) : ISampleProvider
{
    public const int SampleRate = 48000;

    readonly NoiseSuppressor _noise = new();
    bool _noiseActive;

    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = source.Read(buffer, offset, count);
        var block = buffer.AsSpan(offset, read);

        // Kapatılıp açılınca eski gürültü ölçümü ve kuyruktaki ses karışmasın.
        if (settings.NoiseSuppression != _noiseActive)
        {
            _noiseActive = settings.NoiseSuppression;
            _noise.Reset();
        }
        if (_noiseActive)
            _noise.Process(block);

        var gain = settings.Muted ? 0f : settings.Gain;
        for (var i = 0; i < block.Length; i++)
            block[i] = Math.Clamp(block[i] * gain, -1f, 1f);

        settings.Record(buffer, offset, read);
        return read;
    }
}

using NAudio.Dsp;

// Sürekli gürültüyü (fan, uğultu, cızırtı) azaltan Wiener filtresi.
// Her frekansta gürültü seviyesini izler, konuşma o seviyenin üstüne çıktığı için korunur.
// Ani sesleri (klavye, kapı) gürültü olarak öğrenemediği için onlarda etkisi sınırlıdır.
sealed class NoiseSuppressor
{
    const int FftSize = 1024;
    const int FftBits = 10;
    const int Hop = FftSize / 2;
    const int Bins = FftSize / 2 + 1;

    const float PowerSmoothing = 0.75f;
    const float NoiseRisePerFrame = 1.003f;
    const float OverSubtraction = 1.6f;
    const float SnrMemory = 0.96f;
    const float MinGain = 0.1f;
    const int LearningFrames = 12;

    static readonly float[] Window = CreateWindow();

    readonly Complex[] _spectrum = new Complex[FftSize];
    readonly float[] _history = new float[FftSize];
    readonly float[] _overlap = new float[FftSize];
    readonly float[] _smoothed = new float[Bins];
    readonly float[] _noise = new float[Bins];
    readonly float[] _lastClean = new float[Bins];
    readonly float[] _gain = new float[Bins];
    readonly Queue<float> _pending = new();
    readonly Queue<float> _ready = new();
    int _frames;

    public NoiseSuppressor() => Reset();

    public void Reset()
    {
        Array.Clear(_history);
        Array.Clear(_overlap);
        Array.Clear(_smoothed);
        Array.Clear(_noise);
        Array.Clear(_lastClean);
        _pending.Clear();
        _ready.Clear();
        _frames = 0;

        // Bir adımlık sessizlik: her okumada çıkacak ses hazır olsun. Gecikmesi yaklaşık 21 ms.
        for (var i = 0; i < Hop; i++)
            _ready.Enqueue(0);
    }

    public void Process(Span<float> block)
    {
        for (var i = 0; i < block.Length; i++)
        {
            _pending.Enqueue(block[i]);
            if (_pending.Count == Hop)
                ProcessFrame();
            block[i] = _ready.Dequeue();
        }
    }

    void ProcessFrame()
    {
        Array.Copy(_history, Hop, _history, 0, FftSize - Hop);
        for (var i = FftSize - Hop; i < FftSize; i++)
            _history[i] = _pending.Dequeue();

        for (var i = 0; i < FftSize; i++)
        {
            _spectrum[i].X = _history[i] * Window[i];
            _spectrum[i].Y = 0;
        }
        FastFourierTransform.FFT(true, FftBits, _spectrum);

        UpdateGains();

        for (var k = 0; k < Bins; k++)
        {
            _spectrum[k].X *= _gain[k];
            _spectrum[k].Y *= _gain[k];
            if (k is > 0 and < Bins - 1)
            {
                _spectrum[FftSize - k].X = _spectrum[k].X;
                _spectrum[FftSize - k].Y = -_spectrum[k].Y;
            }
        }
        FastFourierTransform.FFT(false, FftBits, _spectrum);

        for (var i = 0; i < FftSize; i++)
            _overlap[i] += _spectrum[i].X * Window[i];

        for (var i = 0; i < Hop; i++)
            _ready.Enqueue(_overlap[i]);

        Array.Copy(_overlap, Hop, _overlap, 0, FftSize - Hop);
        Array.Clear(_overlap, FftSize - Hop, Hop);
    }

    void UpdateGains()
    {
        _frames++;
        for (var k = 0; k < Bins; k++)
        {
            var power = _spectrum[k].X * _spectrum[k].X + _spectrum[k].Y * _spectrum[k].Y + 1e-14f;
            _smoothed[k] = _frames == 1 ? power : PowerSmoothing * _smoothed[k] + (1 - PowerSmoothing) * power;

            // İlk çerçevelerde gürültü öğrenilir, sonra en düşük seviye izlenip yavaşça yükseltilir.
            if (_frames <= LearningFrames)
                _noise[k] = _frames == 1 ? _smoothed[k] : Math.Max(_noise[k], _smoothed[k]);
            else
                _noise[k] = Math.Min(_smoothed[k], _noise[k] * NoiseRisePerFrame);

            var noise = _noise[k] * OverSubtraction + 1e-14f;
            var snr = SnrMemory * _lastClean[k] / noise + (1 - SnrMemory) * Math.Max(power / noise - 1, 0);
            var gain = Math.Max(snr / (1 + snr), MinGain);

            _gain[k] = gain;
            _lastClean[k] = gain * gain * power;
        }
    }

    // Kare kök Hann: analiz ve sentezde iki kez uygulanınca toplamı tam olarak 1 eder.
    static float[] CreateWindow()
    {
        var window = new float[FftSize];
        for (var i = 0; i < FftSize; i++)
            window[i] = MathF.Sin(MathF.PI * (i + 0.5f) / FftSize);
        return window;
    }
}

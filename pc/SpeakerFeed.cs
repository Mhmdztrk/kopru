using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

// Bilgisayarda çalan sesi telefona aktarır. Akış: 16 bit PCM, başlık yok.
// Telefon açılışta hızı söyler; 44,1 kHz ve üstü stereo, altı mono gönderilir (Android tarafıyla aynı kural).
static class SpeakerFeed
{
    const int StereoFromRate = 44100;

    public static async Task RunAsync(Stream input, Stream output, int sampleRate, CancellationToken cancel)
    {
        if (sampleRate is < 8000 or > 192000)
            return;

        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var capture = new WasapiLoopbackCapture(device);

        var buffered = new BufferedWaveProvider(capture.WaveFormat)
        {
            BufferDuration = TimeSpan.FromMilliseconds(500),
            DiscardOnBufferOverflow = true,
            ReadFully = false,
        };

        var ready = new SemaphoreSlim(0);
        capture.DataAvailable += (_, e) =>
        {
            buffered.AddSamples(e.Buffer, 0, e.BytesRecorded);
            if (ready.CurrentCount == 0)
                ready.Release();
        };

        var channels = sampleRate >= StereoFromRate ? 2 : 1;
        var pcm = ToPcm(buffered.ToSampleProvider(), sampleRate, channels);
        var chunk = new byte[sampleRate * channels * 2 / 50];

        // Sessizlikte hiç yazma olmaz; telefonun gittiği ancak okuma tarafından anlaşılır.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _ = WatchForCloseAsync(input, stop);

        capture.StartRecording();
        try
        {
            while (true)
            {
                await ready.WaitAsync(stop.Token);
                int read;
                while ((read = pcm.Read(chunk, 0, chunk.Length)) > 0)
                    await output.WriteAsync(chunk.AsMemory(0, read), stop.Token);
                await output.FlushAsync(stop.Token);
            }
        }
        finally
        {
            capture.StopRecording();
        }
    }

    static async Task WatchForCloseAsync(Stream input, CancellationTokenSource stop)
    {
        try
        {
            var one = new byte[1];
            while (await input.ReadAsync(one, stop.Token) > 0)
            {
            }
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Bağlantı zaten kopmuş; aşağıda durduruluyor.
        }

        if (!stop.IsCancellationRequested)
            stop.Cancel();
    }

    static SampleToWaveProvider16 ToPcm(ISampleProvider source, int sampleRate, int channels)
    {
        var samples = source;
        if (samples.WaveFormat.Channels != channels)
        {
            if (samples.WaveFormat.Channels == 2 && channels == 1)
            {
                samples = new StereoToMonoSampleProvider(samples);
            }
            else
            {
                var mapped = new MultiplexingSampleProvider([samples], channels);
                for (var i = 0; i < channels; i++)
                    mapped.ConnectInputToOutput(Math.Min(i, samples.WaveFormat.Channels - 1), i);
                samples = mapped;
            }
        }

        if (samples.WaveFormat.SampleRate != sampleRate)
            samples = new WdlResamplingSampleProvider(samples, sampleRate);

        return new SampleToWaveProvider16(samples);
    }
}

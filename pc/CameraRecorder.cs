using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;
using Buffer = System.Buffer;

// Kamera görüntüsünü MP4 olarak kaydeder. Kodlamayı Windows'un kendi H.264 ve AAC kodlayıcıları yapar.
// Kodlayıcı sıradaki kareyi ve sesi ister; ikisi de gerçek zamanlı geldiği için istek gelene kadar beklenir.
// Mikrofon kapalıysa ses izi sessiz olur. Dosya kayıt bitince tamamlanır, o zamana kadar ".part" uzantılıdır.
sealed class CameraRecorder
{
    const uint AudioRate = 48000;
    const int AudioChunkSamples = 960;
    const int AudioChunkBytes = AudioChunkSamples * 2;
    const int MaxBufferedAudioBytes = 2 * (int)AudioRate * 2;
    const uint HdBitrate = 6_000_000;
    const uint FullHdBitrate = 10_000_000;
    const uint AacBitrate = 128_000;
    const int FramesPerSecond = 30;

    // Görüntü durursa kodlayıcı beklemede kalmasın diye son kare tekrar verilir.
    static readonly TimeSpan MaxFrameWait = TimeSpan.FromMilliseconds(200);
    static readonly TimeSpan AudioChunk = TimeSpan.FromMilliseconds(20);

    readonly Lock _frameGate = new();
    readonly Lock _audioGate = new();
    readonly SemaphoreSlim _newFrame = new(0);
    readonly ConcurrentBag<byte[]> _freeBuffers = [];
    readonly Queue<byte> _audio = new();
    readonly Stopwatch _clock = new();
    readonly byte[] _latest;
    readonly string _partialPath;
    readonly string _finalPath;
    bool _hasFrame;
    TimeSpan _audioPosition;
    IRandomAccessStream? _output;
    Task? _transcode;
    volatile bool _stopping;
    int _framesWritten;

    CameraRecorder(int width, int height, string folder)
    {
        Width = width;
        Height = height;
        _latest = new byte[width * height * 4];
        _finalPath = SaveFolder.UniquePath(folder, $"Video {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mp4");
        _partialPath = _finalPath + ".part";
    }

    public int Width { get; }

    public int Height { get; }

    public static async Task<CameraRecorder> StartAsync(int width, int height, string folder)
    {
        var recorder = new CameraRecorder(width, height, folder);
        await recorder.OpenAsync();
        return recorder;
    }

    // Kamera iş parçacığından çağrılır. Dizi çağıranındır, içeriği kopyalanır.
    public void AddFrame(byte[] pixels)
    {
        lock (_frameGate)
        {
            Buffer.BlockCopy(pixels, 0, _latest, 0, _latest.Length);
            _hasFrame = true;
        }
        if (_newFrame.CurrentCount == 0)
            _newFrame.Release();
    }

    // Ses iş parçacığından çağrılır: 48 kHz mono.
    public void AddAudio(float[] samples, int offset, int count)
    {
        lock (_audioGate)
        {
            for (var i = offset; i < offset + count; i++)
            {
                var value = (short)(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
                _audio.Enqueue((byte)value);
                _audio.Enqueue((byte)(value >> 8));
            }
            while (_audio.Count > MaxBufferedAudioBytes)
                _audio.Dequeue();
        }
    }

    // Dosyayı tamamlar ve yolunu döndürür. Hiç kare gelmediyse dosya kalmaz, boş döner.
    public async Task<string?> StopAsync()
    {
        _stopping = true;
        try
        {
            if (_transcode != null)
                await _transcode;
        }
        catch (COMException)
        {
            // Kare gelmeden durdurulunca kodlayıcı da hata verir, bu beklenen bir durum.
            // Kareler yazıldıysa dosya yarım kalmıştır, açılamaz; bırakılmaz.
            _output?.Dispose();
            File.Delete(_partialPath);
            if (Volatile.Read(ref _framesWritten) == 0)
                return null;
            throw;
        }
        _output?.Dispose();

        if (Volatile.Read(ref _framesWritten) == 0)
        {
            File.Delete(_partialPath);
            return null;
        }

        File.Move(_partialPath, _finalPath);
        return _finalPath;
    }

    async Task OpenAsync()
    {
        var video = new VideoStreamDescriptor(VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)Width, (uint)Height));
        var audio = new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(AudioRate, 1, 16));
        var source = new MediaStreamSource(video, audio) { BufferTime = TimeSpan.Zero, CanSeek = false };
        source.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += OnSampleRequested;

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
        profile.Video.Width = (uint)Width;
        profile.Video.Height = (uint)Height;
        profile.Video.FrameRate.Numerator = FramesPerSecond;
        profile.Video.FrameRate.Denominator = 1;
        profile.Video.Bitrate = Height > 720 ? FullHdBitrate : HdBitrate;
        profile.Audio = AudioEncodingProperties.CreateAac(AudioRate, 1, AacBitrate);

        _output = await FileRandomAccessStream.OpenAsync(_partialPath, FileAccessMode.ReadWrite, StorageOpenOptions.None, FileOpenDisposition.CreateNew);
        var prepared = await new MediaTranscoder().PrepareMediaStreamSourceTranscodeAsync(source, _output, profile);
        if (!prepared.CanTranscode)
        {
            _output.Dispose();
            File.Delete(_partialPath);
            throw new InvalidOperationException($"Windows video kodlayıcısı açılamadı: {prepared.FailureReason}");
        }

        _clock.Start();
        _transcode = prepared.TranscodeAsync().AsTask();
    }

    void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        var request = args.Request;
        var deferral = request.GetDeferral();
        var isVideo = request.StreamDescriptor is VideoStreamDescriptor;
        _ = Task.Run(async () =>
        {
            try
            {
                // Boş örnek "akış bitti" demektir; kodlayıcı dosyayı bununla kapatır.
                request.Sample = isVideo ? await NextFrameAsync() : await NextAudioAsync();
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    async Task<MediaStreamSample?> NextFrameAsync()
    {
        while (!_stopping)
        {
            await _newFrame.WaitAsync(MaxFrameWait);
            if (_stopping)
                return null;

            if (!_freeBuffers.TryTake(out var buffer))
                buffer = new byte[_latest.Length];

            lock (_frameGate)
            {
                if (!_hasFrame)
                {
                    _freeBuffers.Add(buffer);
                    continue;
                }

                // Kodlayıcı ham görüntüyü alttan yukarı bekliyor; kopyalarken satırlar ters çevrilir.
                var stride = Width * 4;
                for (var row = 0; row < Height; row++)
                    Buffer.BlockCopy(_latest, row * stride, buffer, (Height - 1 - row) * stride, stride);
            }

            var sample = MediaStreamSample.CreateFromBuffer(buffer.AsBuffer(), _clock.Elapsed);
            sample.Processed += (_, _) => _freeBuffers.Add(buffer);
            Interlocked.Increment(ref _framesWritten);
            return sample;
        }
        return null;
    }

    async Task<MediaStreamSample?> NextAudioAsync()
    {
        // Ses gerçek zamana göre verilir; o anda mikrofon verisi yoksa sessizlik gider.
        while (_audioPosition + AudioChunk > _clock.Elapsed)
        {
            if (_stopping)
                return null;
            await Task.Delay(AudioChunk / 2);
        }
        if (_stopping)
            return null;

        var chunk = new byte[AudioChunkBytes];
        lock (_audioGate)
        {
            for (var i = 0; i < chunk.Length && _audio.Count > 0; i++)
                chunk[i] = _audio.Dequeue();
        }

        var sample = MediaStreamSample.CreateFromBuffer(chunk.AsBuffer(), _audioPosition);
        sample.Duration = AudioChunk;
        _audioPosition += AudioChunk;
        return sample;
    }
}

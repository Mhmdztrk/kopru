using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

readonly record struct CameraStatus(bool Connected, int FramesPerSecond, int Width, int Height, string? Error);

// Telefondan gelen JPEG kareleri açar, 16:9 tuvale yerleştirir ve OBS sanal kamerasına verir.
// Akış: [4 bayt JPEG uzunluğu][2 bayt saat yönünde döndürme derecesi][2 bayt işaret][JPEG]
// İşaretin 0. biti "bu kareyi fotoğraf olarak kaydet", 1. biti "video kaydını başlat", 2. biti "video kaydını durdur" demektir.
// Yetişemeyen kareler atlanır: görüntü gecikmek yerine akıcılığından kaybeder.
sealed class CameraFeed(VoiceSettings voice) : IDisposable
{
    const int FramesPerSecond = 30;
    const int MaxFrameBytes = 16 * 1024 * 1024;
    const int FullHdFrom = 1600;
    const int PhotoFlag = 1;
    const int RecordStartFlag = 2;
    const int RecordStopFlag = 4;
    static readonly byte[] FrameReceived = [1];

    readonly Lock _gate = new();
    readonly AutoResetEvent _frameReady = new(false);
    Thread? _worker;

    CameraRecorder? _recorder;
    bool _recordStarting;
    bool _stopAfterStart;
    byte[]? _latestJpeg;
    int _latestRotation;
    int _senders;
    int _width = 1280;
    int _height = 720;
    ObsVirtualCamera? _camera;
    string? _error;
    int _framesThisSecond;
    int _framesPerSecond;
    long _secondStart;
    volatile bool _stopping;
    volatile bool _mirror;
    volatile bool _photoRequested;

    // Arayüz önizlemesi için: BGRA piksel, en, boy. Çağıran dizi üzerinde sadece okuma yapabilir.
    public event Action<byte[], int, int>? PreviewReady;

    public event Action<string>? PhotoSaved;

    // Fotoğraf yazılamadı. Değer yazılamayan klasör.
    public event Action<string>? PhotoFailed;

    public event Action<string>? VideoSaved;

    // Video kaydı açılamadı ya da tamamlanamadı. Değer kullanılan klasör.
    public event Action<string>? VideoFailed;

    public void Start()
    {
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "Kamera" };
        _worker.Start();
    }

    public bool IsRecording
    {
        get
        {
            lock (_gate)
                return _recorder != null;
        }
    }

    public async Task StartRecordingAsync()
    {
        int width, height;
        lock (_gate)
        {
            if (_senders == 0 || _recorder != null || _recordStarting)
                return;
            _recordStarting = true;
            _stopAfterStart = false;
            width = _width;
            height = _height;
        }

        CameraRecorder? recorder = null;
        try
        {
            recorder = await CameraRecorder.StartAsync(width, height, Folders.Videos.Prepare());
            voice.RecordTap = recorder.AddAudio;
        }
        catch (Exception e) when (IsRecordingFailure(e))
        {
            ErrorLog.Write(e);
            VideoFailed?.Invoke(Folders.Videos.Current);
        }

        bool stopNow;
        lock (_gate)
        {
            _recorder = recorder;
            _recordStarting = false;
            stopNow = _stopAfterStart || _senders == 0;
        }
        if (stopNow)
            await StopRecordingAsync();
    }

    public async Task StopRecordingAsync()
    {
        CameraRecorder? recorder;
        lock (_gate)
        {
            recorder = _recorder;
            _recorder = null;
            // Açılış bitmeden durdurulduysa açılır açılmaz kapatılır, yoksa istek kaybolurdu.
            _stopAfterStart = _recordStarting;
        }
        if (recorder == null)
            return;

        voice.RecordTap = null;
        try
        {
            // Hiç kare gelmeden durdurulduysa dosya oluşmaz, haber verilecek bir şey de yoktur.
            if (await recorder.StopAsync() is { } path)
                VideoSaved?.Invoke(path);
        }
        catch (Exception e) when (IsRecordingFailure(e))
        {
            ErrorLog.Write(e);
            VideoFailed?.Invoke(Folders.Videos.Current);
        }
    }

    // Çözünürlük değişirse (telefonda 1080p açılıp kapanınca) kayıt yeni bir dosyayla sürer.
    async Task RestartRecordingAsync()
    {
        await StopRecordingAsync();
        await StartRecordingAsync();
    }

    static bool IsRecordingFailure(Exception e) =>
        SaveFolder.IsWriteFailure(e) || e is ExternalException or InvalidOperationException or NotSupportedException;

    public bool Mirror
    {
        get => _mirror;
        set => _mirror = value;
    }

    public CameraStatus Status
    {
        get
        {
            lock (_gate)
                return new CameraStatus(_senders > 0, _senders > 0 ? _framesPerSecond : 0, _width, _height, _error);
        }
    }

    public void TakePhoto() => _photoRequested = true;

    // İnternette her kare alınınca telefona bir bayt gönderilir. Telefon alındısı gelmeyen birkaç kareden fazlasını
    // yollamaz, böylece yoldaki tamponlar dolup görüntü ve kayıt komutları saniyelerce gecikmez.
    public async Task RunAsync(Stream input, bool acknowledge, CancellationToken cancel)
    {
        lock (_gate)
        {
            _senders++;
            _error = null;
        }

        try
        {
            var header = new byte[8];
            while (true)
            {
                await input.ReadExactlyAsync(header, cancel);
                var length = BitConverter.ToInt32(header, 0);
                if (length is <= 0 or > MaxFrameBytes)
                    return;

                var jpeg = new byte[length];
                await input.ReadExactlyAsync(jpeg, cancel);

                if (acknowledge)
                {
                    await input.WriteAsync(FrameReceived, cancel);
                    await input.FlushAsync(cancel);
                }

                var flags = BitConverter.ToUInt16(header, 6);
                if ((flags & PhotoFlag) != 0)
                    _photoRequested = true;
                if ((flags & RecordStartFlag) != 0)
                    _ = StartRecordingAsync();
                if ((flags & RecordStopFlag) != 0)
                    _ = StopRecordingAsync();

                lock (_gate)
                {
                    _latestJpeg = jpeg;
                    _latestRotation = BitConverter.ToUInt16(header, 4);
                }
                _frameReady.Set();
            }
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                last = --_senders == 0;
                if (last)
                {
                    _latestJpeg = null;
                    _framesPerSecond = 0;
                    CloseCamera();
                }
            }

            // Telefon gidince video yarım kalmasın, o ana kadarki kısım kaydedilir.
            if (last)
                await StopRecordingAsync();
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _frameReady.Set();
        _worker?.Join(TimeSpan.FromSeconds(2));
        lock (_gate)
            CloseCamera();
        _frameReady.Dispose();
    }

    void OpenCamera(int width, int height)
    {
        CloseCamera();
        if (!ObsVirtualCamera.IsInstalled)
            return;

        try
        {
            _camera = new ObsVirtualCamera(width, height, FramesPerSecond);
            _error = null;
        }
        catch (IOException)
        {
            _error = "OBS sanal kamerası şu an başka bir program tarafından kullanılıyor.";
        }
    }

    void CloseCamera()
    {
        _camera?.Dispose();
        _camera = null;
    }

    void WorkerLoop()
    {
        Bitmap? canvas = null;
        Graphics? graphics = null;
        byte[] pixels = [];
        byte[] nv12 = [];

        while (true)
        {
            _frameReady.WaitOne();
            if (_stopping)
                break;

            byte[]? jpeg;
            int rotation;
            lock (_gate)
            {
                jpeg = _latestJpeg;
                rotation = _latestRotation;
                _latestJpeg = null;
            }
            if (jpeg == null)
                continue;

            try
            {
                using var memory = new MemoryStream(jpeg);
                using var image = new Bitmap(memory);
                Orient(image, rotation);

                // 1080p gönderiliyorsa çıkış da 1080p olur; sanal kamera bu boyutla yeniden açılır.
                var large = image.Width >= FullHdFrom || image.Height >= FullHdFrom;
                var (width, height) = large ? (1920, 1080) : (1280, 720);
                if (canvas == null || canvas.Width != width)
                {
                    graphics?.Dispose();
                    canvas?.Dispose();
                    canvas = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                    graphics = Graphics.FromImage(canvas);
                    graphics.InterpolationMode = InterpolationMode.Bilinear;
                    pixels = new byte[width * height * 4];
                    nv12 = new byte[width * height * 3 / 2];
                    lock (_gate)
                    {
                        _width = width;
                        _height = height;
                        CloseCamera();
                    }
                }

                DrawFrame(graphics!, image, width, height);
                CopyPixels(canvas, pixels);
                ConvertToNv12(pixels, nv12, width, height);

                CameraRecorder? recorder;
                lock (_gate)
                {
                    if (_senders > 0 && _camera == null && _error == null)
                        OpenCamera(width, height);
                    _camera?.Write(nv12);
                    CountFrame();
                    recorder = _recorder;
                }

                if (recorder != null)
                {
                    if (recorder.Width == width && recorder.Height == height)
                        recorder.AddFrame(pixels);
                    else
                        _ = RestartRecordingAsync();
                }

                if (_photoRequested)
                {
                    _photoRequested = false;
                    SavePhoto(canvas);
                }

                PreviewReady?.Invoke(pixels, width, height);
            }
            catch (Exception e) when (e is ArgumentException or ExternalException)
            {
                // Bozuk kare atlanır, sıradaki kareyle devam edilir.
            }
        }

        graphics?.Dispose();
        canvas?.Dispose();
    }

    void Orient(Bitmap image, int rotation)
    {
        image.RotateFlip(rotation switch
        {
            90 => RotateFlipType.Rotate90FlipNone,
            180 => RotateFlipType.Rotate180FlipNone,
            270 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone,
        });
        if (_mirror)
            image.RotateFlip(RotateFlipType.RotateNoneFlipX);
    }

    static void DrawFrame(Graphics graphics, Bitmap image, int width, int height)
    {
        // Dikey görüntü kırpılmaz, yanları siyah kalır.
        var scale = Math.Min((float)width / image.Width, (float)height / image.Height);
        var drawnWidth = image.Width * scale;
        var drawnHeight = image.Height * scale;
        graphics.Clear(Color.Black);
        graphics.DrawImage(image, (width - drawnWidth) / 2, (height - drawnHeight) / 2, drawnWidth, drawnHeight);
    }

    void SavePhoto(Bitmap canvas)
    {
        try
        {
            var path = SaveFolder.UniquePath(Folders.Pictures.Prepare(), $"Fotoğraf {DateTime.Now:yyyy-MM-dd HH-mm-ss}.jpg");
            canvas.Save(path, ImageFormat.Jpeg);
            PhotoSaved?.Invoke(path);
        }
        catch (Exception e) when (SaveFolder.IsWriteFailure(e) || e is ExternalException)
        {
            PhotoFailed?.Invoke(Folders.Pictures.Current);
        }
    }

    static void CopyPixels(Bitmap canvas, byte[] pixels)
    {
        var data = canvas.LockBits(
            new Rectangle(0, 0, canvas.Width, canvas.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < canvas.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * canvas.Width * 4, canvas.Width * 4);
        }
        finally
        {
            canvas.UnlockBits(data);
        }
    }

    // BT.601 sınırlı aralık. Renk bilgisi her 2x2 piksel için bir kez alınır.
    static void ConvertToNv12(byte[] pixels, byte[] nv12, int width, int height)
    {
        Parallel.For(0, height, y =>
        {
            var source = y * width * 4;
            var luma = y * width;
            var chroma = width * height + y / 2 * width;
            for (var x = 0; x < width; x++, source += 4)
            {
                int b = pixels[source], g = pixels[source + 1], r = pixels[source + 2];
                nv12[luma + x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                if (y % 2 == 0 && x % 2 == 0)
                {
                    nv12[chroma + x] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                    nv12[chroma + x + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                }
            }
        });
    }

    void CountFrame()
    {
        _framesThisSecond++;
        var now = Environment.TickCount64;
        if (now - _secondStart < 1000)
            return;
        _framesPerSecond = _framesThisSecond;
        _framesThisSecond = 0;
        _secondStart = now;
        Console.WriteLine($"Kamera: {_framesPerSecond} kare/sn");
    }
}

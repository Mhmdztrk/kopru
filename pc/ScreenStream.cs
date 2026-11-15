using System.Buffers;
using System.Buffers.Binary;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Forms = System.Windows.Forms;

// Ekran akışı (4.25'te geldi, 4.26'da geliştirildi). Eski akış her 90 ms'de bütün ekranı JPEG olarak, karşı tarafı
// beklemeden gönderiyordu: bağlantı yavaşlayınca kareler yolda birikiyor, görüntü saniyelerce geride kalıyordu. Bu akışta:
// - Karşı taraf her kareyi gösterince bir bayt yollar; bilgisayar yolda en çok birkaç kare tutar. Bağlantı ne kadar
//   yavaş olursa olsun kareler birikmez, gecikme büyümez. (AnyDesk de gönderme tamponunu 8 KB'ta tutuyor.)
// - Ekran 64 piksellik parçalara bölünür, sadece değişen parçalar gider. Değişen parça önce hareket kalitesinde gider,
//   yarım saniye değişmezse yüksek kalitede ve renkleri her pikselde tutularak (4:4:4) yeniden gönderilir: hareket akıcı,
//   duran yazı keskin olur.
// - Ekran ekran kartından yakalanır (DXGI Desktop Duplication); ekran değişmezse hiç iş yapılmaz. Olmazsa GDI.
// - Kalite, onayların ne kadar sürede geldiğine bakılarak kendiliğinden ayarlanır. Görüntü küçültülmez: yerel ağda
//   ekranın kendi çözünürlüğünde gider (4.25'teki küçültme kare başına 32 ms tutuyordu). Bağlantı yavaşsa hareket
//   yarım boyda gider, durunca tam boyda netleşir.
// - Parçalar işlemcinin çekirdeklerinde aynı anda kodlanır.
// 3. sürümde (4.26) ayrıca:
// - İmleç görüntüye çizilmez; şekli ve yeri ayrı gider, istemci kendisi çizer. İmleç ağdan kare beklemeden kımıldar.
// - İstemci ekranlardan birini seçebilir. Telefonda yakınlaştırılan bölge önce ve tam boyda netleşir.
//
// Akış önce imza yazar: 2. sürüm "KSC2", 3. sürüm "KSC3" (eski akış ilk dört baytta kare uzunluğu yazardı; böylece
// istemci hangisi olduğunu anlar). Sonra iletiler gelir: [1 bayt tür][4 bayt uzunluk][içerik], sayılar küçük uçlu.
//   1 boyut: en (2), boy (2). İstemci tuvalini bu boyda yeniden kurar; ardından bütün ekran gelir.
//   2 kare: parça sayısı (2), her parça için x, y, en, boy (2'şer bayt, tuvaldeki yeri), JPEG uzunluğu (4), JPEG.
//      JPEG parçanın yerinden küçük olabilir (yarım boy); istemci onu yerine büyüterek çizer.
//   3 izin yok.  4 canlı tutma (onay beklenmez).
//   5 imleç şekli (3. sürüm): sıcak nokta x, y, en, boy (2'şer bayt), en*boy*4 bayt BGRA (saydamlık ön çarpımsız).
//   6 imleç yeri (3. sürüm): x, y (işaretli 2'şer bayt, tuvale göre; ekran dışında olabilir), görünür (1).
//   7 ekranlar (3. sürüm): sayı (1), seçili (1), bütün ekranların alanı x, y, en, boy (4'er bayt), sonra her ekran için
//      x, y (4'er), en, boy (2'şer), ana ekran (1). Konumlar gerçek piksel.
// İstemci her "kare" iletisini ekrana koyunca 1 yollar. 3. sürümde ayrıca: 2 + x, y, en, boy (2'şer bayt) görünen
// bölge; 3 + sıra (1 bayt) ekran seçimi.
static class ScreenStream
{
    // İstemci bağlanırken selamdaki sayı alanına bunu yazar. 4.25 istemcileri 2 yazar, daha eskiler 0 ve eski akışı alır.
    public const int Version = 3;
    public const int FirstVersion = 2;
    public static readonly byte[] Magic = "KSC2"u8.ToArray();
    public static readonly byte[] Magic3 = "KSC3"u8.ToArray();

    public const byte SizeMessage = 1;
    public const byte FrameMessage = 2;
    public const byte DisabledMessage = 3;
    public const byte KeepAliveMessage = 4;
    public const byte CursorShapeMessage = 5;
    public const byte CursorMessage = 6;
    public const byte ScreensMessage = 7;

    public const byte AckRequest = 1;
    public const byte ViewRequest = 2;
    public const byte ScreenRequest = 3;

    public static async Task RunAsync(Stream stream, int version, Func<bool> allowed, bool overInternet, CancellationToken cancel)
    {
        var extended = version >= 3;
        await stream.WriteAsync(extended ? Magic3 : Magic, cancel);
        if (!allowed())
        {
            await stream.WriteAsync(new byte[] { DisabledMessage, 0, 0, 0, 0 }, cancel);
            await stream.FlushAsync(cancel);
            return;
        }
        await stream.FlushAsync(cancel);

        // Yakalama ve sıkıştırma kendi iş parçacığında, eşzamanlı yazarak: iş parçacığı ekran ölçeği kipinde kalır,
        // havuz iş parçacıkları arasında atlamaz.
        // Oturum, iş parçacığı bitince kapatılır: yakalama sürerken ekran kartı nesneleri bırakılmasın.
        using var session = new Session(stream, extended, allowed, overInternet);
        var worker = new Thread(() => session.Run(cancel)) { IsBackground = true, Name = "ekran-akisi" };
        worker.Start();
        await session.Finished.ConfigureAwait(false);
    }

    sealed class Session(Stream stream, bool extended, Func<bool> allowed, bool overInternet) : IDisposable
    {
        const int Tile = 64;
        const int RefineAfterMs = 450;
        const int ViewRefineAfterMs = 150;
        const int KeepAliveMs = 2000;
        const int FullFrameShare = 2; // değişen parçalar yarıdan fazlaysa bütün kare birden
        const int EvaluateEveryMs = 1000;
        const int MonitorsCheckMs = 2000;
        const int CursorPollMs = 15;
        const int BandPixels = 200_000; // bundan büyük parçalar şeritlere bölünüp aynı anda kodlanır
        const double ZoomedShare = 0.6; // görünen bölge ekranın bundan azıysa yakınlaştırılmış sayılır

        // Seviyeler: hareket yarım boyda mı, hareket kalitesi, netleştirme kalitesi. 0 en hafifi. Netleştirme hep tam boyda.
        static readonly (bool Half, int Motion, int Refine)[] Levels =
        [
            (true, 40, 80),
            (true, 55, 85),
            (false, 50, 85),
            (false, 65, 88),
            (false, 75, 92),
        ];

        readonly record struct Job(Rectangle Area, int Quality, bool Half, bool FullColor);

        readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly SemaphoreSlim _window = new(overInternet ? 3 : 2);
        readonly Lock _gate = new();
        readonly Queue<(long SentAt, int Bytes)> _inFlight = new();
        readonly List<long> _delays = [];
        readonly MemoryStream _message = new();
        readonly int _workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

        ScreenSource? _source;
        List<PhysicalScreens.Monitor> _monitors = [];
        int _screen;
        int _requestedScreen = -1;
        long _monitorsCheckedAt;
        Rectangle _bounds;
        Rectangle _view;
        IntPtr _cursorShape;
        (int X, int Y, bool Visible) _cursor = (int.MinValue, int.MinValue, false);
        byte[] _current = [];
        byte[] _sent = [];
        byte[] _tileQuality = [];
        long[] _tileSentAt = [];
        int _columns;
        int _rows;
        int _width;
        int _height;
        int _level;
        int _calmEvaluations;
        long _evaluatedAt;
        long _waitedMs;
        string? _choice;
        long _refineAt;
        volatile bool _closed;

        public Task Finished => _finished.Task;

        int StartLevel => overInternet ? 1 : 3;

        public void Run(CancellationToken cancel)
        {
            try
            {
                PhysicalScreens.UseOnThisThread();
                var reader = new Thread(ReadRequests) { IsBackground = true, Name = "ekran-onay" };
                reader.Start();
                Loop(cancel);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                // Bağlantı kapandı ya da izin kalktı.
            }
            catch (Exception e)
            {
                ErrorLog.Write(e);
            }
            finally
            {
                _finished.TrySetResult();
            }
        }

        void Loop(CancellationToken cancel)
        {
            _level = StartLevel;
            _evaluatedAt = Environment.TickCount64;
            var minGapMs = overInternet ? 50 : 16;
            var lastSent = Environment.TickCount64;
            var lastFrameAt = 0L;
            CheckMonitors(force: true);

            while (!cancel.IsCancellationRequested && !_closed)
            {
                if (!allowed())
                {
                    WriteMessage(DisabledMessage, []);
                    return;
                }
                ApplyChoice();
                CheckMonitors(force: false);
                PollCursor();

                // Yolda yer yoksa onay beklenir: kareler birikmez. Beklerken izin, bağlantı ve imleç de yoklanır.
                var waitStarted = Environment.TickCount64;
                if (!_window.Wait(extended ? CursorPollMs : 500, cancel))
                {
                    _waitedMs += Environment.TickCount64 - waitStarted;
                    continue;
                }
                _waitedMs += Environment.TickCount64 - waitStarted;
                if (_closed)
                    return;
                Evaluate();

                // Çok sık kare gitmesin (yerel ağda en çok ~60, internette ~20 kare/sn).
                var gap = minGapMs - (int)(Environment.TickCount64 - lastFrameAt);
                if (gap > 0)
                    Thread.Sleep(gap);

                _source ??= ScreenSource.Create(_monitors[_screen], drawCursor: !extended);
                var captured = _source.Next(extended ? 30 : overInternet ? 100 : 50);
                if (_source.Failed)
                {
                    _source.Dispose();
                    _source = null;
                }
                PollCursor();

                // Ekran dursa da hızlı gönderilmiş parçaların net kopyası zamanı gelince gider.
                var refineDue = _refineAt != 0 && Environment.TickCount64 >= _refineAt;
                var sent = _source != null && (captured || refineDue) && PrepareAndSend();
                if (sent)
                {
                    lastSent = lastFrameAt = Environment.TickCount64;
                    continue;
                }

                _window.Release();
                if (Environment.TickCount64 - lastSent > KeepAliveMs)
                {
                    WriteMessage(KeepAliveMessage, []);
                    lastSent = Environment.TickCount64;
                }
                // GDI değişikliği beklemez, hemen döner: ekran dururken boşuna sık çekilmesin.
                if (_source is { WaitsForChanges: false })
                    Thread.Sleep(overInternet ? 100 : 50);
            }
        }

        // Telefondan seçilen kalite: "high" hep en yüksek, "low" en çok 1. seviye, "auto" ölçerek.
        void ApplyChoice()
        {
            var choice = ScreenShare.Choice;
            if (choice == _choice)
                return;
            _choice = choice;
            _level = choice switch
            {
                "high" => Levels.Length - 1,
                "low" => Math.Min(_level, 1),
                _ => StartLevel,
            };
        }

        // Ekranlar arada bir yeniden sayılır (ekran takılıp çıkarılabilir). İstemci başka ekran seçtiyse yakalama o
        // ekrana geçer. Eski istemci hep ana ekranı görür.
        void CheckMonitors(bool force)
        {
            var now = Environment.TickCount64;
            var changed = false;
            if (force || now - _monitorsCheckedAt >= MonitorsCheckMs)
            {
                _monitorsCheckedAt = now;
                var monitors = PhysicalScreens.All();
                if (force || !monitors.SequenceEqual(_monitors))
                {
                    _monitors = monitors;
                    if (_screen >= monitors.Count)
                        _screen = 0;
                    changed = true;
                }
            }

            var requested = Interlocked.Exchange(ref _requestedScreen, -1);
            if (extended && requested >= 0 && requested < _monitors.Count && requested != _screen)
            {
                _screen = requested;
                changed = true;
            }
            if (!extended)
                _screen = 0;
            if (!changed)
                return;

            var bounds = _monitors[_screen].Bounds;
            if (bounds != _bounds || force)
            {
                _source?.Dispose();
                _source = null;
                _bounds = bounds;
                _cursor = (int.MinValue, int.MinValue, false);
                _width = _height = 0; // boyut iletisi yeniden gider, istemci tuvali sıfırdan kurar
            }
            if (extended)
                SendScreens();
        }

        void SendScreens()
        {
            var area = Rectangle.Empty;
            foreach (var monitor in _monitors)
                area = area.IsEmpty ? monitor.Bounds : Rectangle.Union(area, monitor.Bounds);

            var payload = new byte[2 + 16 + _monitors.Count * 13];
            payload[0] = (byte)_monitors.Count;
            payload[1] = (byte)_screen;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(2), area.X);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(6), area.Y);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(10), area.Width);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(14), area.Height);
            var position = 18;
            foreach (var monitor in _monitors)
            {
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(position), monitor.Bounds.X);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(position + 4), monitor.Bounds.Y);
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(position + 8), (ushort)monitor.Bounds.Width);
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(position + 10), (ushort)monitor.Bounds.Height);
                payload[position + 12] = monitor.Primary ? (byte)1 : (byte)0;
                position += 13;
            }
            WriteMessage(ScreensMessage, payload);
        }

        // İmleç görüntüye çizilmez: şekli değişince şekli, yeri değişince yeri gider. İletiler çok küçük, onay beklemez.
        void PollCursor()
        {
            if (!extended)
                return;
            var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
            if (!GetCursorInfo(ref info))
                return;
            // İmleç başka ekrandaysa gizli sayılır; orada gezdikçe ileti gitmesin diye son yeri korunur.
            var visible = (info.Flags & CursorShowing) != 0 && info.Cursor != IntPtr.Zero && _bounds.Contains(info.X, info.Y);
            if (visible && info.Cursor != _cursorShape)
            {
                _cursorShape = info.Cursor;
                if (CursorImage.Render(info.Cursor) is { } shape)
                    WriteMessage(CursorShapeMessage, shape);
            }

            var cursor = visible ? (info.X - _bounds.X, info.Y - _bounds.Y, true) : (_cursor.X, _cursor.Y, false);
            if (cursor == _cursor)
                return;
            _cursor = cursor;
            Span<byte> payload = stackalloc byte[5];
            BinaryPrimitives.WriteInt16LittleEndian(payload, (short)Math.Clamp(cursor.Item1, short.MinValue, short.MaxValue));
            BinaryPrimitives.WriteInt16LittleEndian(payload[2..], (short)Math.Clamp(cursor.Item2, short.MinValue, short.MaxValue));
            payload[4] = visible ? (byte)1 : (byte)0;
            WriteMessage(CursorMessage, payload);
        }

        // Saniyede bir: onaylar yavaş geliyorsa bir seviye düşülür, birkaç saniye hızlı gelirse bir seviye çıkılır.
        void Evaluate()
        {
            var now = Environment.TickCount64;
            if (now - _evaluatedAt < EvaluateEveryMs || _choice == "high")
                return;
            long[] delays;
            lock (_gate)
            {
                delays = [.. _delays];
                _delays.Clear();
            }
            var waited = _waitedMs;
            _waitedMs = 0;
            _evaluatedAt = now;
            if (delays.Length == 0)
                return;

            Array.Sort(delays);
            var median = delays[delays.Length / 2];
            var slow = overInternet ? 700 : 300;
            var quick = overInternet ? 300 : 90;
            var top = _choice == "low" ? 1 : Levels.Length - 1;
            if (median > slow && _level > 0)
            {
                _level--;
                _calmEvaluations = 0;
            }
            else if (median < quick && waited < EvaluateEveryMs / 3)
            {
                if (++_calmEvaluations >= 3 && _level < top)
                {
                    _level++;
                    _calmEvaluations = 0;
                }
            }
            else
            {
                _calmEvaluations = 0;
            }
        }

        // Telefonda yakınlaştırılmış bölge; yakınlaştırma yoksa boş.
        Rectangle ZoomedView()
        {
            Rectangle view;
            lock (_gate)
                view = _view;
            view.Intersect(new Rectangle(0, 0, _width, _height));
            return view.Width * (long)view.Height < ZoomedShare * _width * _height ? view : Rectangle.Empty;
        }

        bool InView(int tile, Rectangle view)
        {
            if (view.IsEmpty)
                return false;
            var x = tile % _columns * Tile;
            var y = tile / _columns * Tile;
            return view.IntersectsWith(new Rectangle(x, y, Tile, Tile));
        }

        // Kare hazırlanır; gönderilecek bir şey varsa gönderilir ve true döner.
        bool PrepareAndSend()
        {
            var frame = _source!.Buffer;
            if (frame.Width != _width || frame.Height != _height)
                Resize(frame.Width, frame.Height);
            Marshal.Copy(frame.Bits, _current, 0, _width * 4 * _height);

            var (half, motion, refine) = Levels[_level];
            half &= extended; // eski istemci parçayı kendi boyunda çizer, büyütmez
            var view = ZoomedView();
            var now = Environment.TickCount64;
            var tiles = _columns * _rows;
            var changed = new bool[tiles];
            var changedCount = 0;
            for (var i = 0; i < tiles; i++)
            {
                if (_tileQuality[i] == 0 || !TileEquals(i))
                {
                    changed[i] = true;
                    changedCount++;
                }
            }

            // Duran ve henüz düşük kalitede gönderilmiş parçalar netleştirilir; yakınlaştırılan bölge önce ve daha
            // çabuk. İnternette bir karede ekranın en çok sekizde biri: büyük bir net kare hareketin önünü tıkamasın.
            // Ekranın çoğu değişirken beklenir.
            var refineTiles = new bool[tiles];
            var refineCount = 0;
            if (changedCount * 10 <= tiles)
            {
                var limit = overInternet ? Math.Max(tiles / 8, 1) : tiles;
                foreach (var inView in new[] { true, false })
                {
                    if (inView && view.IsEmpty)
                        continue;
                    for (var i = 0; i < tiles && refineCount < limit; i++)
                    {
                        if (changed[i] || refineTiles[i] || _tileQuality[i] >= refine || InView(i, view) != inView)
                            continue;
                        if (now - _tileSentAt[i] >= (inView ? ViewRefineAfterMs : RefineAfterMs))
                        {
                            refineTiles[i] = true;
                            refineCount++;
                        }
                    }
                }
            }
            if (changedCount == 0 && refineCount == 0)
            {
                ScheduleRefine(refine, view);
                return false;
            }

            // Yakınlaştırılan bölgede hareket de tam boyda gider.
            var jobs = new List<Job>();
            if (changedCount * FullFrameShare > tiles)
            {
                AddJobs(jobs, new Rectangle(0, 0, _width, _height), motion, half && view.IsEmpty, false);
            }
            else
            {
                foreach (var area in Merge(changed))
                    AddJobs(jobs, area, motion, half && !view.IntersectsWith(area), false);
                foreach (var area in Merge(refineTiles))
                    AddJobs(jobs, area, refine, false, true);
            }

            var encoded = new byte[jobs.Count][];
            if (jobs.Count == 1)
                encoded[0] = Encode(jobs[0]);
            else
                Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = _workers }, i => encoded[i] = Encode(jobs[i]));

            _message.SetLength(0);
            _message.Write(new byte[7]); // tür + uzunluk + parça sayısı, sonra doldurulur
            Span<byte> head = stackalloc byte[12];
            for (var i = 0; i < jobs.Count; i++)
            {
                var area = jobs[i].Area;
                BinaryPrimitives.WriteUInt16LittleEndian(head, (ushort)area.X);
                BinaryPrimitives.WriteUInt16LittleEndian(head[2..], (ushort)area.Y);
                BinaryPrimitives.WriteUInt16LittleEndian(head[4..], (ushort)area.Width);
                BinaryPrimitives.WriteUInt16LittleEndian(head[6..], (ushort)area.Height);
                BinaryPrimitives.WriteInt32LittleEndian(head[8..], encoded[i].Length);
                _message.Write(head);
                _message.Write(encoded[i]);
                MarkSent(area, jobs[i].Quality, now);
            }

            var buffer = _message.GetBuffer();
            buffer[0] = FrameMessage;
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), (int)_message.Length - 5);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(5), (ushort)jobs.Count);

            lock (_gate)
                _inFlight.Enqueue((Environment.TickCount64, (int)_message.Length));
            stream.Write(buffer, 0, (int)_message.Length);
            stream.Flush();
            ScheduleRefine(refine, view);
            return true;
        }

        // Büyük parça yatay şeritlere bölünür, şeritler çekirdeklere dağılır. Şerit sınırları parça sınırlarında kalır.
        void AddJobs(List<Job> jobs, Rectangle area, int quality, bool half, bool fullColor)
        {
            var tileRows = (area.Height + Tile - 1) / Tile;
            var bands = (int)Math.Clamp(area.Width * (long)area.Height / BandPixels, 1, Math.Min(_workers, tileRows));
            var rowsPerBand = (tileRows + bands - 1) / bands;
            for (var top = area.Top; top < area.Bottom; top += rowsPerBand * Tile)
                jobs.Add(new Job(Rectangle.FromLTRB(area.Left, top, area.Right, Math.Min(top + rowsPerBand * Tile, area.Bottom)), quality, half, fullColor));
        }

        unsafe byte[] Encode(Job job)
        {
            var area = job.Area;
            var width = job.Half ? (area.Width + 1) / 2 : area.Width;
            var height = job.Half ? (area.Height + 1) / 2 : area.Height;
            var stride = (width * 3 + 3) & ~3;
            var pixels = ArrayPool<byte>.Shared.Rent(stride * height);
            try
            {
                fixed (byte* source = _current)
                fixed (byte* target = pixels)
                {
                    if (job.Half)
                        Pixels.HalveToBgr(source, _width * 4, area, target, stride);
                    else
                        Pixels.ToBgr(source + area.Y * (long)_width * 4 + area.X * 4, _width * 4, area.Width, area.Height, target, stride);
                }
                return JpegEncoder.Encode(pixels, stride, width, height, job.Quality, job.FullColor);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }

        // Henüz net gönderilmemiş en eski parçanın netleşme zamanı; yoksa 0.
        void ScheduleRefine(int refine, Rectangle view)
        {
            var due = long.MaxValue;
            for (var i = 0; i < _tileQuality.Length; i++)
            {
                if (_tileQuality[i] != 0 && _tileQuality[i] < refine)
                    due = Math.Min(due, _tileSentAt[i] + (InView(i, view) ? ViewRefineAfterMs : RefineAfterMs));
            }
            _refineAt = due == long.MaxValue ? 0 : due;
        }

        void Resize(int width, int height)
        {
            _width = width;
            _height = height;
            _columns = (width + Tile - 1) / Tile;
            _rows = (height + Tile - 1) / Tile;
            var length = width * 4 * height;
            _current = new byte[length];
            _sent = new byte[length];
            _tileQuality = new byte[_columns * _rows];
            _tileSentAt = new long[_columns * _rows];

            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(size, (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(size[2..], (ushort)height);
            WriteMessage(SizeMessage, size);
        }

        bool TileEquals(int index)
        {
            var stride = _width * 4;
            var x = index % _columns * Tile;
            var y = index / _columns * Tile;
            var bytes = Math.Min(Tile, _width - x) * 4;
            var bottom = Math.Min(y + Tile, _height);
            for (var row = y; row < bottom; row++)
            {
                var offset = row * stride + x * 4;
                if (!_current.AsSpan(offset, bytes).SequenceEqual(_sent.AsSpan(offset, bytes)))
                    return false;
            }
            return true;
        }

        void MarkSent(Rectangle area, int quality, long now)
        {
            var stride = _width * 4;
            for (var row = area.Top; row < area.Bottom; row++)
            {
                var offset = row * stride + area.X * 4;
                _current.AsSpan(offset, area.Width * 4).CopyTo(_sent.AsSpan(offset));
            }
            for (var ty = area.Top / Tile; ty * Tile < area.Bottom; ty++)
            {
                for (var tx = area.Left / Tile; tx * Tile < area.Right; tx++)
                {
                    var index = ty * _columns + tx;
                    _tileQuality[index] = (byte)quality;
                    _tileSentAt[index] = now;
                }
            }
        }

        // İşaretli parçalar dikdörtgenlere toplanır: önce satırda yan yana olanlar, sonra aynı genişlikte alt alta
        // gelenler. Az sayıda büyük JPEG, çok sayıda küçükten hem hızlı hem küçük olur.
        List<Rectangle> Merge(bool[] marked)
        {
            var open = new List<Rectangle>();
            var done = new List<Rectangle>();
            for (var ty = 0; ty < _rows; ty++)
            {
                var runs = new List<(int Start, int End)>();
                for (var tx = 0; tx < _columns; tx++)
                {
                    if (!marked[ty * _columns + tx])
                        continue;
                    var start = tx;
                    while (tx + 1 < _columns && marked[ty * _columns + tx + 1])
                        tx++;
                    runs.Add((start, tx));
                }

                var next = new List<Rectangle>();
                foreach (var (start, end) in runs)
                {
                    var x = start * Tile;
                    var right = Math.Min((end + 1) * Tile, _width);
                    var bottom = Math.Min((ty + 1) * Tile, _height);
                    var above = open.FindIndex(r => r.X == x && r.Right == right);
                    if (above >= 0)
                    {
                        var r = open[above];
                        open.RemoveAt(above);
                        next.Add(Rectangle.FromLTRB(r.Left, r.Top, r.Right, bottom));
                    }
                    else
                    {
                        next.Add(Rectangle.FromLTRB(x, ty * Tile, right, bottom));
                    }
                }
                done.AddRange(open);
                open = next;
            }
            done.AddRange(open);
            return done;
        }

        void WriteMessage(byte type, ReadOnlySpan<byte> payload)
        {
            var buffer = new byte[5 + payload.Length];
            buffer[0] = type;
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), payload.Length);
            payload.CopyTo(buffer.AsSpan(5));
            stream.Write(buffer);
            stream.Flush();
        }

        // İstemciden gelenler. Her onay yoldaki en eski kareyi kapatır; gelişine kadar geçen süre kalite ayarına girer.
        // 3. sürümde görünen bölge ve ekran seçimi de gelir. Eski istemci sadece onay yollar.
        void ReadRequests()
        {
            var buffer = new byte[64];
            var pending = new byte[8];
            var kind = 0;
            var need = 0;
            var have = 0;
            try
            {
                while (true)
                {
                    var read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        break;
                    for (var i = 0; i < read; i++)
                    {
                        var value = buffer[i];
                        if (need > 0)
                        {
                            pending[have++] = value;
                            if (have == need)
                            {
                                Handle(kind, pending);
                                need = 0;
                            }
                            continue;
                        }
                        if (!extended || value == AckRequest)
                        {
                            Acknowledge();
                            continue;
                        }
                        (kind, need, have) = value switch
                        {
                            ViewRequest => (ViewRequest, 8, 0),
                            ScreenRequest => (ScreenRequest, 1, 0),
                            _ => (0, 0, 0),
                        };
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Bağlantı kapandı.
            }
            // Gönderen iş parçacığı onay beklerken uyansın ve çıksın.
            _closed = true;
            _window.Release();
        }

        void Acknowledge()
        {
            lock (_gate)
            {
                if (!_inFlight.TryDequeue(out var frame))
                    return;
                _delays.Add(Environment.TickCount64 - frame.SentAt);
            }
            _window.Release();
        }

        void Handle(int kind, byte[] data)
        {
            if (kind == ViewRequest)
            {
                var view = new Rectangle(
                    BinaryPrimitives.ReadUInt16LittleEndian(data), BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2)),
                    BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4)), BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6)));
                lock (_gate)
                    _view = view;
                // Yakınlaştırılan yer hemen netleşsin.
                _refineAt = Environment.TickCount64;
            }
            else if (kind == ScreenRequest)
            {
                Volatile.Write(ref _requestedScreen, data[0]);
            }
        }

        public void Dispose()
        {
            _source?.Dispose();
            _message.Dispose();
        }

        const int CursorShowing = 1;

        [StructLayout(LayoutKind.Sequential)]
        struct CursorInfo
        {
            public int Size;
            public int Flags;
            public IntPtr Cursor;
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        static extern bool GetCursorInfo(ref CursorInfo info);
    }
}

// Satır satır piksel çevirileri: 32 bit BGRA'dan JPEG kodlayıcının istediği 24 bit BGR'ye.
static unsafe class Pixels
{
    public static void ToBgr(byte* source, int sourceStride, int width, int height, byte* target, int targetStride)
    {
        for (var y = 0; y < height; y++)
        {
            var from = source + y * (long)sourceStride;
            var to = target + y * (long)targetStride;
            for (var x = 0; x < width; x++)
            {
                to[0] = from[0];
                to[1] = from[1];
                to[2] = from[2];
                from += 4;
                to += 3;
            }
        }
    }

    // Yarım boy: her 2x2 pikselin ortalaması. Kenarda tek kalan satır ya da sütun kendisiyle ortalanır.
    public static void HalveToBgr(byte* source, int sourceStride, Rectangle area, byte* target, int targetStride)
    {
        var width = (area.Width + 1) / 2;
        var height = (area.Height + 1) / 2;
        for (var oy = 0; oy < height; oy++)
        {
            var y0 = area.Y + oy * 2;
            var y1 = Math.Min(y0 + 1, area.Bottom - 1);
            var row0 = (uint*)(source + y0 * (long)sourceStride);
            var row1 = (uint*)(source + y1 * (long)sourceStride);
            var to = target + oy * (long)targetStride;
            for (var ox = 0; ox < width; ox++)
            {
                var x0 = area.X + ox * 2;
                var x1 = Math.Min(x0 + 1, area.Right - 1);
                uint p0 = row0[x0], p1 = row0[x1], p2 = row1[x0], p3 = row1[x1];
                // Mavi ve kırmızı aynı sayıda toplanır: aralarında 16 bit var, toplamlar birbirine taşmaz.
                var blueRed = (p0 & 0xFF00FF) + (p1 & 0xFF00FF) + (p2 & 0xFF00FF) + (p3 & 0xFF00FF) + 0x20002;
                var green = ((p0 >> 8) & 0xFF) + ((p1 >> 8) & 0xFF) + ((p2 >> 8) & 0xFF) + ((p3 >> 8) & 0xFF) + 2;
                to[0] = (byte)(blueRed >> 2);
                to[1] = (byte)(green >> 2);
                to[2] = (byte)(blueRed >> 18);
                to += 3;
            }
        }
    }
}

// İmlecin şekli: Windows'un imleci önce siyah, sonra beyaz zemine çizilir; iki sonuçtan saydamlık ve renk çıkar.
// Ters çeviren imleçler (yazı imleci gibi) siyah çizilir, çevresine beyaz kenar eklenir: her zeminde görünür.
static class CursorImage
{
    const int MaxSize = 256;
    const int DrawNormal = 3;

    // İleti içeriği: sıcak nokta x, y, en, boy (2'şer bayt) ve BGRA pikseller. Olmazsa null.
    public static unsafe byte[]? Render(IntPtr cursor)
    {
        if (!GetIconInfo(cursor, out var icon))
            return null;
        try
        {
            int width, height;
            if (icon.Color != IntPtr.Zero && GetObject(icon.Color, Marshal.SizeOf<NativeBitmap>(), out var color) != 0)
            {
                width = color.Width;
                height = color.Height;
            }
            else if (icon.Mask != IntPtr.Zero && GetObject(icon.Mask, Marshal.SizeOf<NativeBitmap>(), out var mask) != 0)
            {
                width = mask.Width;
                height = mask.Height / 2; // tek renkli imleçte maske ve görüntü alt alta
            }
            else
            {
                return null;
            }
            if (width <= 0 || height <= 0 || width > MaxSize || height > MaxSize)
                return null;

            using var black = new ScreenBuffer(width, height);
            using var white = new ScreenBuffer(width, height);
            new Span<uint>((void*)white.Bits, width * height).Fill(0xFFFFFFFF);
            if (!DrawIconEx(black.Dc, 0, 0, cursor, width, height, 0, IntPtr.Zero, DrawNormal)
                || !DrawIconEx(white.Dc, 0, 0, cursor, width, height, 0, IntPtr.Zero, DrawNormal))
                return null;
            GdiFlush();

            var payload = new byte[8 + width * height * 4];
            BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)Math.Min(icon.HotspotX, width - 1));
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2), (ushort)Math.Min(icon.HotspotY, height - 1));
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(6), (ushort)height);

            var onBlack = new ReadOnlySpan<byte>((void*)black.Bits, width * height * 4);
            var onWhite = new ReadOnlySpan<byte>((void*)white.Bits, width * height * 4);
            var pixels = payload.AsSpan(8);
            var inverted = new bool[width * height];
            for (var i = 0; i < width * height; i++)
            {
                var o = i * 4;
                int b0 = onBlack[o], g0 = onBlack[o + 1], r0 = onBlack[o + 2];
                int b1 = onWhite[o], g1 = onWhite[o + 1], r1 = onWhite[o + 2];
                // Siyahta açık, beyazda koyu: zemini ters çeviren piksel.
                if (b1 < b0 - 64 || g1 < g0 - 64 || r1 < r0 - 64)
                {
                    inverted[i] = true;
                    pixels[o + 3] = 255;
                    continue;
                }
                var alpha = 255 - Math.Max(b1 - b0, Math.Max(g1 - g0, r1 - r0));
                if (alpha <= 0)
                    continue;
                pixels[o] = (byte)Math.Min(255, b0 * 255 / alpha);
                pixels[o + 1] = (byte)Math.Min(255, g0 * 255 / alpha);
                pixels[o + 2] = (byte)Math.Min(255, r0 * 255 / alpha);
                pixels[o + 3] = (byte)alpha;
            }

            // Ters çeviren parçanın çevresindeki boşluklara beyaz kenar.
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    if (pixels[i * 4 + 3] != 0 || !Touches(inverted, width, height, x, y))
                        continue;
                    pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = pixels[i * 4 + 3] = 255;
                }
            }
            return payload;
        }
        finally
        {
            if (icon.Mask != IntPtr.Zero)
                DeleteObject(icon.Mask);
            if (icon.Color != IntPtr.Zero)
                DeleteObject(icon.Color);
        }
    }

    static bool Touches(bool[] marked, int width, int height, int x, int y)
    {
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx >= 0 && ny >= 0 && nx < width && ny < height && marked[ny * width + nx])
                    return true;
            }
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IconInfo
    {
        public int IsIcon;
        public int HotspotX;
        public int HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public IntPtr Bits;
    }

    [DllImport("user32.dll")]
    static extern bool GetIconInfo(IntPtr icon, out IconInfo info);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    static extern int GetObject(IntPtr item, int size, out NativeBitmap bitmap);

    [DllImport("user32.dll")]
    static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, int step, IntPtr brush, int flags);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr item);

    [DllImport("gdi32.dll")]
    static extern bool GdiFlush();
}

// 32 bitlik, yukarıdan aşağı dizilmiş görüntü belleği: GDI çizer, akış aynı belleği okur.
sealed class ScreenBuffer : IDisposable
{
    const uint SourceCopy = 0x00CC0020;
    readonly IntPtr _bitmap;
    readonly IntPtr _previous;

    public ScreenBuffer(int width, int height)
    {
        Width = width;
        Height = height;
        Stride = width * 4;
        var header = new BitmapInfoHeader { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
        Dc = CreateCompatibleDC(IntPtr.Zero);
        _bitmap = CreateDIBSection(Dc, ref header, 0, out var bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero)
        {
            DeleteDC(Dc);
            throw new OutOfMemoryException("Ekran görüntüsü için bellek ayrılamadı.");
        }
        Bits = bits;
        _previous = SelectObject(Dc, _bitmap);
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public IntPtr Dc { get; }
    public IntPtr Bits { get; }

    // Ekrandan GDI ile kopyalar (DXGI olmazsa). Konum gerçek piksel.
    public bool CopyFromScreen(Rectangle bounds)
    {
        var screen = GetDC(IntPtr.Zero);
        try
        {
            return BitBlt(Dc, 0, 0, Width, Height, screen, bounds.X, bounds.Y, SourceCopy);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screen);
            GdiFlush();
        }
    }

    // Eski istemciler için imleç görüntüye çizilir (DXGI imleci vermez). Nokta bu belleğin içindeki konumdur.
    public void DrawCursor(int x, int y)
    {
        if (x < -32 || y < -32 || x > Width || y > Height)
            return;
        using (var graphics = Graphics.FromHdc(Dc))
            Forms.Cursors.Arrow.Draw(graphics, new Rectangle(x, y, 32, 32));
        GdiFlush();
    }

    public void Dispose()
    {
        SelectObject(Dc, _previous);
        DeleteObject(_bitmap);
        DeleteDC(Dc);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [DllImport("gdi32.dll")]
    static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    static extern IntPtr SelectObject(IntPtr dc, IntPtr item);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr item);

    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);

    [DllImport("gdi32.dll")]
    static extern bool GdiFlush();

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr window, IntPtr dc);
}

// Seçilen ekranın görüntüsü: önce ekran kartından (DXGI Desktop Duplication), olmazsa GDI ile. Eski istemciler için imleç
// görüntüye çizilir. Ekran kilitlenince ya da yönetici onayı penceresi açılınca DXGI erişimi kaybolur: kaynak yeniden
// kurulur, o arada GDI.
abstract class ScreenSource : IDisposable
{
    static long _dxgiRetryAt;
    const int DxgiRetryMs = 5000;

    protected ScreenSource(PhysicalScreens.Monitor monitor, bool drawCursor)
    {
        Monitor = monitor;
        DrawsCursor = drawCursor;
    }

    protected PhysicalScreens.Monitor Monitor { get; }
    protected bool DrawsCursor { get; }

    public abstract ScreenBuffer Buffer { get; }

    // DXGI ekran değişene kadar bekler; GDI hemen döner, onu çağıran yavaşlatır.
    public abstract bool WaitsForChanges { get; }

    // Kaynak bozuldu (erişim kaybı, çözünürlük değişti): kapatılıp yeniden kurulmalı.
    public bool Failed { get; protected set; }

    // Yeni görüntü geldiyse (ya da imleç görüntüye çiziliyorsa ve kımıldadıysa) true. Ekran değişmediyse en çok timeout
    // kadar bekler.
    public abstract bool Next(int timeoutMs);

    public abstract void Dispose();

    public static ScreenSource Create(PhysicalScreens.Monitor monitor, bool drawCursor)
    {
        if (Environment.TickCount64 >= _dxgiRetryAt)
        {
            try
            {
                if (DuplicationSource.TryCreate(monitor, drawCursor) is { } dxgi)
                {
                    Console.WriteLine("Ekran yakalama: DXGI");
                    return dxgi;
                }
            }
            catch (Exception e) when (e is SharpGen.Runtime.SharpGenException or COMException or DllNotFoundException or EntryPointNotFoundException)
            {
                // Uzak masaüstü oturumu, ekran kartı yok ya da sürücü desteklemiyor: GDI kullanılır.
            }
            _dxgiRetryAt = Environment.TickCount64 + DxgiRetryMs;
            Console.WriteLine("Ekran yakalama: GDI");
        }
        return new GdiSource(monitor, drawCursor);
    }

    protected (int X, int Y) CursorIn(Rectangle bounds)
    {
        GetCursorPos(out var point);
        return (point.X - bounds.X, point.Y - bounds.Y);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out NativePoint point);

    sealed class GdiSource : ScreenSource
    {
        readonly Rectangle _bounds;
        readonly ScreenBuffer _buffer;
        long _builtAt = Environment.TickCount64;

        public GdiSource(PhysicalScreens.Monitor monitor, bool drawCursor) : base(monitor, drawCursor)
        {
            _bounds = monitor.Bounds;
            _buffer = new ScreenBuffer(_bounds.Width, _bounds.Height);
        }

        public override ScreenBuffer Buffer => _buffer;

        public override bool WaitsForChanges => false;

        public override bool Next(int timeoutMs)
        {
            // Çözünürlük değiştiyse yeniden kurulur; arada DXGI de yeniden denenir.
            if (Environment.TickCount64 - _builtAt > DxgiRetryMs && PhysicalScreens.BoundsOf(Monitor.Handle) != _bounds)
            {
                Failed = true;
                return false;
            }
            if (!_buffer.CopyFromScreen(_bounds))
                return false;
            if (DrawsCursor)
            {
                var (x, y) = CursorIn(_bounds);
                _buffer.DrawCursor(x, y);
            }
            if (Environment.TickCount64 - _builtAt > DxgiRetryMs && Environment.TickCount64 >= _dxgiRetryAt)
                Failed = true; // bir sonraki turda DXGI yeniden denensin
            return true;
        }

        public override void Dispose() => _buffer.Dispose();
    }

    sealed class DuplicationSource : ScreenSource
    {
        readonly ID3D11Device _device;
        readonly ID3D11DeviceContext _context;
        readonly IDXGIOutputDuplication _duplication;
        readonly ID3D11Texture2D _staging;
        readonly Rectangle _bounds;
        readonly ScreenBuffer _buffer;
        bool _hasImage;
        bool _seeded;
        (int X, int Y) _cursor = (int.MinValue, int.MinValue);

        DuplicationSource(PhysicalScreens.Monitor monitor, bool drawCursor, ID3D11Device device, ID3D11DeviceContext context,
            IDXGIOutputDuplication duplication) : base(monitor, drawCursor)
        {
            _device = device;
            _context = context;
            _duplication = duplication;
            _bounds = monitor.Bounds;
            _staging = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)_bounds.Width,
                Height = (uint)_bounds.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
            });
            _buffer = new ScreenBuffer(_bounds.Width, _bounds.Height);
        }

        public override ScreenBuffer Buffer => _buffer;

        public override bool WaitsForChanges => true;

        // Seçilen ekrana bağlı çıkış aranır. Döndürülmüş ya da boyu tutmayan ekranda GDI kullanılır.
        public static DuplicationSource? TryCreate(PhysicalScreens.Monitor monitor, bool drawCursor)
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                {
                    for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                    {
                        using (output)
                        {
                            var description = output.Description;
                            if (!description.AttachedToDesktop || description.Monitor != monitor.Handle)
                                continue;
                            if (description.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                                return null;

                            var created = D3D11.D3D11CreateDevice(adapter, Vortice.Direct3D.DriverType.Unknown,
                                DeviceCreationFlags.BgraSupport, null!, out ID3D11Device? device, out ID3D11DeviceContext? context);
                            if (created.Failure || device == null || context == null)
                                return null;
                            IDXGIOutputDuplication? duplication = null;
                            try
                            {
                                using var output1 = output.QueryInterface<IDXGIOutput1>();
                                duplication = output1.DuplicateOutput(device);
                                var mode = duplication.Description.ModeDescription;
                                if (mode.Width != monitor.Bounds.Width || mode.Height != monitor.Bounds.Height)
                                {
                                    duplication.Dispose();
                                    context.Dispose();
                                    device.Dispose();
                                    return null;
                                }
                                return new DuplicationSource(monitor, drawCursor, device, context, duplication);
                            }
                            catch
                            {
                                duplication?.Dispose();
                                context.Dispose();
                                device.Dispose();
                                throw;
                            }
                        }
                    }
                }
            }
            return null;
        }

        public override bool Next(int timeoutMs)
        {
            try
            {
                return Acquire(timeoutMs);
            }
            catch (SharpGen.Runtime.SharpGenException)
            {
                // Ekran kartı sıfırlandı ya da sürücü güncellendi: yeniden kurulacak.
                Failed = true;
                return false;
            }
        }

        // DXGI'nin ilk karesi bazen boş (siyah) gelir ve ekran durağansa yenisi gelmez: ilk görüntü GDI ile alınır.
        bool Acquire(int timeoutMs)
        {
            if (!_seeded)
            {
                _seeded = true;
                Seed();
                return true;
            }

            var result = _duplication.AcquireNextFrame((uint)timeoutMs, out var info, out var resource);
            if (result.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                return CursorMoved();
            if (result.Failure)
            {
                // Erişim kaybı (kilit ekranı, onay penceresi, çözünürlük değişikliği): yeniden kurulacak.
                Failed = true;
                return false;
            }

            // LastPresentTime 0 ise masaüstü görüntüsü değişmemiş, sadece imleç kımıldamış.
            var image = info.LastPresentTime != 0;
            try
            {
                if (image)
                {
                    using var texture = resource.QueryInterface<ID3D11Texture2D>();
                    _context.CopyResource(_staging, texture);
                    _hasImage = true;
                }
            }
            finally
            {
                resource.Dispose();
                _duplication.ReleaseFrame();
            }

            if (!image)
                return CursorMoved();
            CopyOut();
            return true;
        }

        void Seed()
        {
            _buffer.CopyFromScreen(_bounds);
            if (DrawsCursor)
            {
                _cursor = CursorIn(_bounds);
                _buffer.DrawCursor(_cursor.X, _cursor.Y);
            }
        }

        // İmleç görüntüye çiziliyorsa ve kımıldadıysa son görüntü yeni imleç yeriyle yeniden hazırlanır.
        bool CursorMoved()
        {
            if (!DrawsCursor)
                return false;
            var cursor = CursorIn(_bounds);
            if (cursor == _cursor)
                return false;
            if (_hasImage)
                CopyOut();
            else
                Seed();
            return true;
        }

        unsafe void CopyOut()
        {
            _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped).CheckError();
            try
            {
                var source = (byte*)mapped.DataPointer;
                var target = (byte*)_buffer.Bits;
                var rowBytes = _buffer.Stride;
                for (var row = 0; row < _buffer.Height; row++)
                    System.Buffer.MemoryCopy(source + row * (long)mapped.RowPitch, target + row * (long)rowBytes, rowBytes, rowBytes);
            }
            finally
            {
                _context.Unmap(_staging, 0);
            }
            if (DrawsCursor)
            {
                _cursor = CursorIn(_bounds);
                _buffer.DrawCursor(_cursor.X, _cursor.Y);
            }
        }

        public override void Dispose()
        {
            _duplication.Dispose();
            _staging.Dispose();
            _context.Dispose();
            _device.Dispose();
            _buffer.Dispose();
        }
    }
}

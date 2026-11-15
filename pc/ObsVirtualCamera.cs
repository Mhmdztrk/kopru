using System.IO;
using System.IO.MemoryMappedFiles;
using System.Diagnostics;
using Microsoft.Win32;

// OBS Virtual Camera'nın okuduğu paylaşımlı bellek kuyruğuna görüntü yazar.
// Biçim OBS'in shared-memory-queue.c dosyasındaki ile aynı olmalı: 3 kareli kuyruk, NV12 piksel.
sealed class ObsVirtualCamera : IDisposable
{
    const string QueueName = "OBSVirtualCamVideo";
    const string FilterKey = @"CLSID\{A3FCE0F5-3493-419F-958A-ABA1250EC20B}";
    const int HeaderSize = 80;
    const int FrameHeaderSize = 32;
    const uint StateStarting = 1;
    const uint StateReady = 2;
    const uint StateStopping = 3;

    readonly MemoryMappedFile _map;
    readonly MemoryMappedViewAccessor _view;
    readonly long[] _offsets = new long[3];
    long _writeIndex;

    public static bool IsInstalled
    {
        get
        {
            using var key = Registry.ClassesRoot.OpenSubKey(FilterKey);
            return key != null;
        }
    }

    public ObsVirtualCamera(int width, int height, int framesPerSecond)
    {
        var frameSize = width * height * 3 / 2;
        var size = Align(HeaderSize);
        for (var i = 0; i < _offsets.Length; i++)
        {
            _offsets[i] = size;
            size = Align(size + frameSize + FrameHeaderSize);
        }

        // Kuyruk zaten varsa OBS'in kendi sanal kamerası ya da başka bir program kullanıyordur.
        _map = MemoryMappedFile.CreateNew(QueueName, size, MemoryMappedFileAccess.ReadWrite);
        _view = _map.CreateViewAccessor();

        _view.Write(0, 0u);
        _view.Write(4, 0u);
        _view.Write(8, StateStarting);
        for (var i = 0; i < _offsets.Length; i++)
            _view.Write(12 + i * 4, (uint)_offsets[i]);
        _view.Write(24, 0u);
        _view.Write(28, (uint)width);
        _view.Write(32, (uint)height);
        _view.Write(40, 10_000_000UL / (ulong)framesPerSecond);
    }

    public void Write(byte[] nv12)
    {
        _writeIndex++;
        _view.Write(0, (uint)_writeIndex);

        var index = (int)(_writeIndex % _offsets.Length);
        var offset = _offsets[index];
        _view.WriteArray(offset + FrameHeaderSize, nv12, 0, nv12.Length);
        _view.Write(offset, (ulong)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency)));

        _view.Write(4, (uint)index);
        _view.Write(8, StateReady);
    }

    public void Dispose()
    {
        _view.Write(8, StateStopping);
        _view.Dispose();
        _map.Dispose();
    }

    static int Align(int size) => (size + 31) & ~31;
}

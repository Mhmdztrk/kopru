using System.Runtime.InteropServices;
using ComTypes = System.Runtime.InteropServices.ComTypes;

// Windows'un kendi JPEG kodlayıcısı (WIC). GDI+'tan farkı renk çözünürlüğünün seçilebilmesi: JPEG renkleri normalde
// dört pikselde bir tutar (4:2:0), renkli yazıların ve ince çizgilerin kenarı bulanıklaşır. Durgun ekranın net kopyası
// renkleri her pikselde tutarak (4:4:4) gönderilir. Kodlayıcı her iş parçacığında ayrı kurulur, parçalar aynı anda
// kodlanabilir.
static class JpegEncoder
{
    static readonly Guid FactoryClass = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    static readonly Guid JpegContainer = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    static readonly Guid Bgr24 = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
    const int EncoderNoCache = 2;
    const ushort VtR4 = 4;
    const ushort VtUi1 = 17;
    const byte Subsampling420 = 1;
    const byte Subsampling444 = 3;
    const int VariantSize = 24;

    // Özellik adları kodlayıcıya bellek adresi olarak gider; program boyunca yaşarlar.
    static readonly IntPtr QualityName = Marshal.StringToCoTaskMemUni("ImageQuality");
    static readonly IntPtr SubsamplingName = Marshal.StringToCoTaskMemUni("JpegYCrCbSubsampling");

    [ThreadStatic]
    static IWICImagingFactory? _factory;

    // pixels: 24 bit BGR satırları. quality 0-100. fullColor: renkler her pikselde (4:4:4).
    public static unsafe byte[] Encode(byte[] pixels, int stride, int width, int height, int quality, bool fullColor)
    {
        _factory ??= (IWICImagingFactory)Activator.CreateInstance(Type.GetTypeFromCLSID(FactoryClass, throwOnError: true)!)!;
        Check(CreateStreamOnHGlobal(IntPtr.Zero, true, out var stream));
        IWICBitmapEncoder? encoder = null;
        IWICBitmapFrameEncode? frame = null;
        IPropertyBag2? options = null;
        try
        {
            var container = JpegContainer;
            Check(_factory.CreateEncoder(ref container, IntPtr.Zero, out encoder));
            Check(encoder.Initialize(stream, EncoderNoCache));
            Check(encoder.CreateNewFrame(out frame, out options));

            var bags = stackalloc PropBag2[2];
            bags[0] = new() { Type = 1, Vt = VtR4, Name = QualityName };
            bags[1] = new() { Type = 1, Vt = VtUi1, Name = SubsamplingName };
            var values = stackalloc byte[VariantSize * 2];
            new Span<byte>(values, VariantSize * 2).Clear();
            *(ushort*)values = VtR4;
            *(float*)(values + 8) = Math.Clamp(quality, 1, 100) / 100f;
            *(ushort*)(values + VariantSize) = VtUi1;
            values[VariantSize + 8] = fullColor ? Subsampling444 : Subsampling420;
            Check(options.Write(2, (IntPtr)bags, (IntPtr)values));

            Check(frame.Initialize(options));
            Check(frame.SetSize((uint)width, (uint)height));
            var format = Bgr24;
            Check(frame.SetPixelFormat(ref format));
            if (format != Bgr24)
                throw new NotSupportedException("JPEG kodlayıcı 24 bit görüntü kabul etmedi.");
            fixed (byte* data = pixels)
                Check(frame.WritePixels((uint)height, (uint)stride, (uint)(stride * height), (IntPtr)data));
            Check(frame.Commit());
            Check(encoder.Commit());

            stream.Stat(out var stat, 1);
            Check(GetHGlobalFromStream(stream, out var memory));
            var length = (int)stat.cbSize;
            var result = new byte[length];
            var locked = GlobalLock(memory);
            try
            {
                Marshal.Copy(locked, result, 0, length);
            }
            finally
            {
                GlobalUnlock(memory);
            }
            return result;
        }
        finally
        {
            Release(options);
            Release(frame);
            Release(encoder);
            Release(stream);
        }
    }

    static void Release(object? item)
    {
        if (item != null)
            Marshal.FinalReleaseComObject(item);
    }

    static void Check(int result)
    {
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropBag2
    {
        public uint Type;
        public ushort Vt;
        public ushort ClipFormat;
        public uint Hint;
        public IntPtr Name;
        public Guid ClassId;
    }

    // Sadece kullanılan yöntemler gerçek imzayla; aradakiler sıra tutsun diye yer tutucu.
    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICImagingFactory
    {
        void CreateDecoderFromFilename();
        void CreateDecoderFromStream();
        void CreateDecoderFromFileHandle();
        void CreateComponentInfo();
        void CreateDecoder();

        [PreserveSig]
        int CreateEncoder(ref Guid container, IntPtr vendor, out IWICBitmapEncoder encoder);
    }

    [ComImport, Guid("00000103-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICBitmapEncoder
    {
        [PreserveSig]
        int Initialize(ComTypes.IStream stream, int cacheOption);

        void GetContainerFormat();
        void GetEncoderInfo();
        void SetColorContexts();
        void SetPalette();
        void SetThumbnail();
        void SetPreview();

        [PreserveSig]
        int CreateNewFrame(out IWICBitmapFrameEncode frame, out IPropertyBag2 options);

        [PreserveSig]
        int Commit();
    }

    [ComImport, Guid("00000105-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICBitmapFrameEncode
    {
        [PreserveSig]
        int Initialize(IPropertyBag2 options);

        [PreserveSig]
        int SetSize(uint width, uint height);

        void SetResolution();

        [PreserveSig]
        int SetPixelFormat(ref Guid format);

        void SetColorContexts();
        void SetPalette();
        void SetThumbnail();

        [PreserveSig]
        int WritePixels(uint lineCount, uint stride, uint bufferSize, IntPtr pixels);

        void WriteSource();

        [PreserveSig]
        int Commit();
    }

    [ComImport, Guid("22F55882-280B-11d0-A8A9-00A0C90C2004"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyBag2
    {
        void Read();

        [PreserveSig]
        int Write(uint count, IntPtr bags, IntPtr values);
    }

    [DllImport("ole32.dll")]
    static extern int CreateStreamOnHGlobal(IntPtr memory, bool deleteOnRelease, out ComTypes.IStream stream);

    [DllImport("ole32.dll")]
    static extern int GetHGlobalFromStream(ComTypes.IStream stream, out IntPtr memory);

    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll")]
    static extern bool GlobalUnlock(IntPtr memory);
}

using System.Runtime.InteropServices;

// Ekran kartının sıcaklığı, Görev Yöneticisi'nin okuduğu yoldan: D3DKMT ile sürücünün başarım bilgisi
// (KMTQAITYPE_ADAPTERPERFDATA). Yönetici izni gerekmez. Sıcaklık bildirmeyen kartlar (Microsoft'un yazılım
// kartı, sanal kartlar) hata ya da 0 döndürür ve atlanır.
static class GpuTemperature
{
    const int AdapterPerfData = 62;
    const double TenthsPerDegree = 10;

    // En sıcak kartın derecesi; hiçbir kart bildirmiyorsa null.
    public static int? Read()
    {
        var list = new EnumAdapters2();
        if (D3DKMTEnumAdapters2(ref list) != 0 || list.NumAdapters == 0)
            return null;

        var size = Marshal.SizeOf<AdapterInfo>();
        list.Adapters = Marshal.AllocHGlobal(size * (int)list.NumAdapters);
        try
        {
            if (D3DKMTEnumAdapters2(ref list) != 0)
                return null;

            int? hottest = null;
            for (var i = 0; i < list.NumAdapters; i++)
            {
                var handle = Marshal.PtrToStructure<AdapterInfo>(list.Adapters + i * size).Handle;
                var degrees = Query(handle);
                var close = new CloseAdapter { Handle = handle };
                D3DKMTCloseAdapter(ref close);
                if (degrees > 0 && (hottest == null || degrees > hottest))
                    hottest = degrees;
            }
            return hottest;
        }
        finally
        {
            Marshal.FreeHGlobal(list.Adapters);
        }
    }

    static int Query(uint adapter)
    {
        var size = Marshal.SizeOf<PerfData>();
        var data = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(new PerfData(), data, false);
            var query = new QueryAdapterInfo { Handle = adapter, Type = AdapterPerfData, Data = data, DataSize = (uint)size };
            if (D3DKMTQueryAdapterInfo(ref query) != 0)
                return 0;
            return (int)Math.Round(Marshal.PtrToStructure<PerfData>(data).Temperature / TenthsPerDegree);
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AdapterInfo
    {
        public uint Handle;
        public uint LuidLow;
        public int LuidHigh;
        public uint NumOfSources;
        public int PrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct EnumAdapters2
    {
        public uint NumAdapters;
        public nint Adapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct QueryAdapterInfo
    {
        public uint Handle;
        public int Type;
        public nint Data;
        public uint DataSize;
    }

    // Sıcaklık onda bir derece.
    [StructLayout(LayoutKind.Sequential)]
    struct PerfData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOC;
        public ulong MemoryBandwidth;
        public ulong PCIEBandwidth;
        public uint FanRpm;
        public uint Power;
        public uint Temperature;
        public byte PowerStateOverride;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CloseAdapter
    {
        public uint Handle;
    }

    [DllImport("gdi32.dll")]
    static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 list);

    [DllImport("gdi32.dll")]
    static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo query);

    [DllImport("gdi32.dll")]
    static extern int D3DKMTCloseAdapter(ref CloseAdapter close);
}

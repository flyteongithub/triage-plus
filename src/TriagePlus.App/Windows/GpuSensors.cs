using System.Runtime.InteropServices;

namespace TriagePlus.App.Windows;

/// <summary>GPU temperature and fan the way Task Manager reads them (D3DKMT adapter performance data). Works for any WDDM 2.4+ GPU.</summary>
internal static unsafe partial class GpuSensors
{
    private const int QueryRegistryInfo = 8;
    private const int QueryPerfData = 62;

    public sealed record Reading(string Name, double? TemperatureC, uint FanRpm);

    public static List<Reading> Read()
    {
        var result = new List<Reading>();
        var enumerate = new EnumAdapters2();
        if (D3DKMTEnumAdapters2(&enumerate) != 0 || enumerate.NumAdapters == 0)
        {
            return result;
        }

        var adapters = new AdapterInfo[enumerate.NumAdapters];
        fixed (AdapterInfo* p = adapters)
        {
            enumerate.Adapters = p;
            if (D3DKMTEnumAdapters2(&enumerate) != 0)
            {
                return result;
            }
        }

        foreach (var a in adapters.Take((int)enumerate.NumAdapters))
        {
            try
            {
                var registry = new RegistryInfo();
                var name = Query(a.Handle, QueryRegistryInfo, &registry, sizeof(RegistryInfo))
                    ? new string(registry.AdapterString).Trim()
                    : "GPU";

                var perf = new PerfData();
                if (Query(a.Handle, QueryPerfData, &perf, sizeof(PerfData)) && !name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(new Reading(name, perf.Temperature is > 0 and < 1500 ? perf.Temperature / 10.0 : null, perf.FanRpm));
                }
            }
            finally
            {
                var close = new CloseAdapter { Handle = a.Handle };
                D3DKMTCloseAdapter(&close);
            }
        }

        return result;
    }

    private static bool Query(uint adapter, int type, void* data, int size)
    {
        var q = new QueryAdapterInfo { Adapter = adapter, Type = type, Data = data, Size = (uint)size };
        return D3DKMTQueryAdapterInfo(&q) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumAdapters2
    {
        public uint NumAdapters;
        public AdapterInfo* Adapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterInfo
    {
        public uint Handle;
        public uint LuidLow;
        public int LuidHigh;
        public uint NumOfSources;
        public int PrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo
    {
        public uint Adapter;
        public int Type;
        public void* Data;
        public uint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CloseAdapter
    {
        public uint Handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RegistryInfo
    {
        public fixed char AdapterString[260];
        public fixed char BiosString[260];
        public fixed char DacType[260];
        public fixed char ChipType[260];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerfData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOc;
        public ulong MemoryBandwidth;
        public ulong PcieBandwidth;
        public uint FanRpm;
        public uint Power;
        public uint Temperature;
        public byte PowerStateOverride;
    }

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTEnumAdapters2(EnumAdapters2* args);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTQueryAdapterInfo(QueryAdapterInfo* args);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTCloseAdapter(CloseAdapter* args);
}

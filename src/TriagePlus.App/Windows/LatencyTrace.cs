using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace TriagePlus.App.Windows;

internal sealed record DriverLatency(string Driver, long DpcCount, double DpcMaxUs, double DpcTotalMs, long IsrCount, double IsrMaxUs, double IsrTotalMs)
{
    public double WorstUs => Math.Max(DpcMaxUs, IsrMaxUs);
}

internal sealed record HardFaults(string Process, long Count, double TotalMs);

internal sealed record LatencyResult(TimeSpan Duration, List<DriverLatency> Drivers, List<HardFaults> Faults, int LostEvents);

/// <summary>
/// What LatencyMon measures: a short kernel trace of DPCs, interrupts (ISRs) and hard page faults,
/// added up per driver and per program. Read-only; the trace session is stopped and removed afterwards.
/// </summary>
internal static partial class LatencyTrace
{
    private const string SessionName = "TriagePlus-Latency";

    public static async Task<LatencyResult> RunAsync(TimeSpan duration, CancellationToken ct)
    {
        var map = DriverMap.Load();
        var dpc = new Dictionary<string, (long Count, double Max, double Total)>(StringComparer.OrdinalIgnoreCase);
        var isr = new Dictionary<string, (long Count, double Max, double Total)>(StringComparer.OrdinalIgnoreCase);
        var faults = new Dictionary<string, (long Count, double Total)>(StringComparer.OrdinalIgnoreCase);

        static void Add(Dictionary<string, (long Count, double Max, double Total)> into, string driver, double ms)
        {
            into.TryGetValue(driver, out var v);
            into[driver] = (v.Count + 1, Math.Max(v.Max, ms * 1000), v.Total + ms);
        }

        using var session = new TraceEventSession(SessionName) { BufferSizeMB = 64, StopOnDispose = true };
        session.EnableKernelProvider(
            KernelTraceEventParser.Keywords.DeferedProcedureCalls
            | KernelTraceEventParser.Keywords.Interrupt
            | KernelTraceEventParser.Keywords.MemoryHardFaults
            | KernelTraceEventParser.Keywords.Process
            | KernelTraceEventParser.Keywords.Thread);

        var kernel = session.Source.Kernel;
        kernel.PerfInfoDPC += d => Add(dpc, map.Find(d.Routine), d.ElapsedTimeMSec);
        kernel.PerfInfoTimerDPC += d => Add(dpc, map.Find(d.Routine), d.ElapsedTimeMSec);
        kernel.PerfInfoThreadedDPC += d => Add(dpc, map.Find(d.Routine), d.ElapsedTimeMSec);
        kernel.PerfInfoISR += i => Add(isr, map.Find(i.Routine), i.ElapsedTimeMSec);
        kernel.MemoryHardFault += h =>
        {
            var name = string.IsNullOrEmpty(h.ProcessName) ? (h.ProcessID > 0 ? $"PID {h.ProcessID}" : "(unknown)") : h.ProcessName;
            faults.TryGetValue(name, out var v);
            faults[name] = (v.Count + 1, v.Total + h.ElapsedTimeMSec);
        };

        var started = DateTime.UtcNow;
        var processing = Task.Run(() => session.Source.Process());
        var lost = 0;
        try
        {
            await Task.Delay(duration, ct);
        }
        finally
        {
            // Ask for the loss count while the session still exists; querying a stopped session fails.
            try
            {
                lost = session.EventsLost;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
            }

            session.Stop(noThrow: true);
            await processing;
        }

        var drivers = dpc.Keys.Union(isr.Keys, StringComparer.OrdinalIgnoreCase)
            .Select(k =>
            {
                dpc.TryGetValue(k, out var d);
                isr.TryGetValue(k, out var i);
                return new DriverLatency(k, d.Count, d.Max, d.Total, i.Count, i.Max, i.Total);
            })
            .OrderByDescending(d => d.WorstUs)
            .ToList();

        var hard = faults.Select(f => new HardFaults(f.Key, f.Value.Count, f.Value.Total)).OrderByDescending(f => f.Count).ToList();
        return new LatencyResult(DateTime.UtcNow - started, drivers, hard, lost);
    }

    /// <summary>Kernel module base addresses → names, so a DPC or ISR routine address can be pinned on a driver.</summary>
    private sealed class DriverMap
    {
        private readonly ulong[] bases;
        private readonly string[] names;

        private DriverMap(ulong[] bases, string[] names)
        {
            this.bases = bases;
            this.names = names;
        }

        public static unsafe DriverMap Load()
        {
            var list = new List<(ulong Base, string Name)>();
            if (EnumDeviceDrivers(null, 0, out var needed) && needed > 0)
            {
                var count = (int)(needed / (uint)IntPtr.Size);
                var addresses = new IntPtr[count + 16];
                fixed (IntPtr* p = addresses)
                {
                    if (EnumDeviceDrivers(p, (uint)(addresses.Length * IntPtr.Size), out needed))
                    {
                        var buffer = stackalloc char[260];
                        foreach (var a in addresses.Take((int)(needed / (uint)IntPtr.Size)))
                        {
                            if (a == IntPtr.Zero)
                            {
                                continue;
                            }

                            var length = GetDeviceDriverBaseNameW(a, buffer, 260);
                            list.Add(((ulong)a.ToInt64(), length > 0 ? new string(buffer, 0, (int)length) : "?"));
                        }
                    }
                }
            }

            list.Sort((x, y) => x.Base.CompareTo(y.Base));
            return new DriverMap([.. list.Select(x => x.Base)], [.. list.Select(x => x.Name)]);
        }

        public string Find(ulong address)
        {
            var i = Array.BinarySearch(bases, address);
            if (i < 0)
            {
                i = ~i - 1;
            }

            return i >= 0 && address - bases[i] < 0x4000000 ? names[i] : "(unknown)";
        }
    }

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDeviceDrivers(IntPtr* imageBases, uint size, out uint needed);

    [LibraryImport("psapi.dll", SetLastError = true)]
    private static unsafe partial uint GetDeviceDriverBaseNameW(IntPtr imageBase, char* name, uint size);
}

using System.Diagnostics;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Health;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class ProcessorMemoryCollector : Collector
{
    public override string Id => "performance";

    public override string Title => "Processor, memory and running programs";

    public override string Summary => "CPU, RAM sticks, page file, current load and the busiest programs";

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;

        // Start the CPU and per-process samples first; they need a couple of seconds to measure.
        var cpuLoad = Native.CpuLoadAsync(TimeSpan.FromSeconds(2), ctx.Token);
        var processes = SampleProcessesAsync(TimeSpan.FromSeconds(2), ctx.Token);

        ctx.Try("Processor", () =>
        {
            var cpus = Wmi.Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, CurrentClockSpeed, L2CacheSize, L3CacheSize, SocketDesignation, VirtualizationFirmwareEnabled FROM Win32_Processor");

            // With Hyper-V or Memory Integrity on, Windows itself runs under a hypervisor and the firmware flag reads false.
            var hypervisor = Wmi.First("SELECT HypervisorPresent FROM Win32_ComputerSystem")?.Bool("HypervisorPresent") == true;
            s.Heading("Processor");
            foreach (var cpu in cpus)
            {
                s.Fields(
                    ("CPU", cpu.Str("Name")),
                    ("Cores / threads", $"{cpu.Int("NumberOfCores")} / {cpu.Int("NumberOfLogicalProcessors")}"),
                    ("Base clock", cpu.Int("MaxClockSpeed") is { } max ? $"{max} MHz" : null),
                    ("L2 / L3 cache", $"{Format.Bytes((cpu.Long("L2CacheSize") ?? 0) * 1024.0)} / {Format.Bytes((cpu.Long("L3CacheSize") ?? 0) * 1024.0)}"),
                    ("Socket", cpu.Str("SocketDesignation")),
                    ("Virtualisation", hypervisor ? "On (Windows is running under Hyper-V / Memory Integrity)" : cpu.Bool("VirtualizationFirmwareEnabled") == true ? "Enabled in firmware" : "Off in firmware"));
            }

            var perf = Wmi.TryQuery("SELECT PercentProcessorPerformance FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'", Wmi.Cimv2, out _).FirstOrDefault();
            var baseClock = cpus.FirstOrDefault()?.Int("MaxClockSpeed");
            if (perf?.Int("PercentProcessorPerformance") is { } pct and > 0 && baseClock is > 0)
            {
                s.Fields(("Current speed", $"{baseClock * pct / 100} MHz ({pct}% of base clock)"));
            }
        });

        ctx.Try("Thermal zones", () =>
        {
            // Not CPU core sensors (those need a kernel driver), but many laptops report a useful board or CPU-area temperature here.
            var zones = Wmi.TryQuery("SELECT InstanceName, CurrentTemperature, CriticalTripPoint FROM MSAcpi_ThermalZoneTemperature", Wmi.RootWmi, out _)
                .Select(z => (Name: z.Str("InstanceName"), Now: Kelvin(z.Long("CurrentTemperature")), Critical: Kelvin(z.Long("CriticalTripPoint"))))
                .Where(z => z.Now is > 0 and < 120)
                .ToList();
            if (zones.Count > 0)
            {
                s.Fields(("ACPI thermal zones (not CPU core sensors)", string.Join("; ", zones.Select(z =>
                    $"{z.Now:0} °C{(z.Critical is > 0 and < 150 ? $" (shuts down at {z.Critical:0} °C)" : string.Empty)}"))));
                var hot = zones.Where(z => z.Critical is > 0 && z.Now >= z.Critical - 10).ToList();
                if (hot.Count > 0)
                {
                    ctx.Finding(Severity.Warning, "Processor", "Running close to its thermal shutdown point",
                        $"An ACPI thermal zone reads {hot[0].Now:0} °C with shutdown at {hot[0].Critical:0} °C. Check fans, vents and thermal paste.");
                }
            }
        });

        await ctx.TryAsync("CPU load", async () =>
        {
            if (await cpuLoad is { } load)
            {
                s.Fields(("CPU load (2 s sample)", Format.Percent(load)));
                if (load >= 0.9)
                {
                    ctx.Finding(Severity.Warning, "Processor", "CPU is maxed out right now", $"{Format.Percent(load)} busy while Triage+ was running. See the busiest programs.");
                }
            }
        });

        ctx.Try("Memory", () =>
        {
            s.Heading("Memory");
            var memory = Native.Memory();
            if (memory is { } m)
            {
                s.Fields(
                    ("Installed (usable)", Format.Bytes(m.Total)),
                    ("In use", $"{Format.Bytes(m.Total - m.Available)} ({m.Load}%)"),
                    ("Available", Format.Bytes(m.Available)),
                    ("Committed", $"{Format.Bytes(m.CommitLimit - m.CommitAvailable)} of {Format.Bytes(m.CommitLimit)} limit"));
                ctx.Finding(Checks.MemoryPressure(m.Total, m.Available));
                ctx.Finding(Checks.LowMemoryInstalled(m.Total));
            }

            var array = Wmi.TryQuery("SELECT MemoryDevices, MaxCapacityEx FROM Win32_PhysicalMemoryArray WHERE Use = 3", Wmi.Cimv2, out _);
            var slots = array.Sum(a => a.Int("MemoryDevices") ?? 0);
            var sticks = Wmi.Query("SELECT BankLabel, DeviceLocator, Capacity, Speed, ConfiguredClockSpeed, Manufacturer, PartNumber, SMBIOSMemoryType, FormFactor FROM Win32_PhysicalMemory");

            s.Fields(("Memory slots", slots > 0 ? $"{sticks.Count} of {slots} used" : $"{sticks.Count} used"));
            s.Table(
                ["Slot", "Size", "Type", "Rated speed", "Running at", "Manufacturer", "Part number"],
                sticks.Select(d => new object?[]
                {
                    string.Join(" ", new[] { d.Str("DeviceLocator"), d.Str("BankLabel") }.Where(x => x is not null)),
                    Format.Bytes(d.Long("Capacity") ?? 0),
                    string.Join(" ", new[] { WindowsNames.MemoryType(d.Int("SMBIOSMemoryType") ?? 0), WindowsNames.FormFactor(d.Int("FormFactor") ?? 0) }.Where(x => x.Length > 0)),
                    d.Int("Speed") is { } sp and > 0 ? $"{sp} MT/s" : null,
                    d.Int("ConfiguredClockSpeed") is { } cs and > 0 ? $"{cs} MT/s" : null,
                    d.Str("Manufacturer"),
                    d.Str("PartNumber"),
                }));

            if (sticks.Count == 1 && slots >= 2)
            {
                ctx.Finding(Severity.Info, "Memory", "Only one memory stick fitted", "Memory is running single-channel, which costs performance (especially with integrated graphics).");
            }

            var parts = sticks.Select(d => (d.Str("PartNumber") ?? string.Empty) + "|" + (d.Long("Capacity") ?? 0)).Distinct().Count();
            if (sticks.Count > 1 && parts > 1)
            {
                ctx.Finding(Severity.Info, "Memory", "Mixed memory sticks", "The sticks have different part numbers or sizes. Mismatched RAM can cause instability; check this if there are crashes.");
            }

            // Soldered LPDDR has no XMP and laptop makers often run it below the chip's rating by design.
            var slow = sticks.Where(d => d.Int("Speed") is > 0 && d.Int("ConfiguredClockSpeed") is > 0 && d.Int("ConfiguredClockSpeed") < d.Int("Speed") * 0.9
                    && !WindowsNames.MemoryType(d.Int("SMBIOSMemoryType") ?? 0).StartsWith("LPDDR", StringComparison.Ordinal))
                .ToList();
            if (slow.Count > 0)
            {
                ctx.Finding(Severity.Info, "Memory", "Memory runs below its rated speed",
                    $"Rated {slow[0].Int("Speed")} MT/s, running at {slow[0].Int("ConfiguredClockSpeed")} MT/s. Usually XMP/EXPO is off in the BIOS, or the CPU or board caps it.");
            }
        });

        ctx.Try("Page file", () =>
        {
            var auto = Wmi.First("SELECT AutomaticManagedPagefile FROM Win32_ComputerSystem")?.Bool("AutomaticManagedPagefile");
            var files = Wmi.Query("SELECT Name, AllocatedBaseSize, CurrentUsage, PeakUsage FROM Win32_PageFileUsage");
            s.Fields(("Page file", files.Count == 0
                ? "None"
                : string.Join("; ", files.Select(f => $"{f.Str("Name")}: {f.Int("AllocatedBaseSize")} MB, {f.Int("CurrentUsage")} MB used, peak {f.Int("PeakUsage")} MB"))
                  + (auto == true ? " (managed by Windows)" : " (set manually)")));

            if (files.Count == 0 && auto != true)
            {
                ctx.Finding(Severity.Warning, "Memory", "Page file is turned off",
                    "Programs can crash with out-of-memory errors and Windows can't save a crash dump after a blue screen.");
            }
        });

        await ctx.TryAsync("Running programs", async () =>
        {
            var sample = await processes;
            s.Heading("Busiest programs right now");
            s.Text($"{sample.Count} programs running ({sample.Sum(p => p.Instances)} processes). Instances of the same program are added together.");
            s.Text("By CPU:");
            s.Table(
                ["Program", "Processes", "CPU", "Memory (working set)", "Private memory"],
                sample.OrderByDescending(p => p.Cpu).Take(12).Select(Row));
            s.Text("By memory:");
            s.Table(
                ["Program", "Processes", "CPU", "Memory (working set)", "Private memory"],
                sample.OrderByDescending(p => p.WorkingSet).Take(12).Select(Row));
        });
    }

    /// <summary>ACPI reports tenths of a kelvin.</summary>
    private static double? Kelvin(long? tenths) => tenths is > 0 ? (tenths.Value / 10.0) - 273.15 : null;

    private static object?[] Row(ProcessSample p) =>
        [p.Name, p.Instances, Format.Percent(p.Cpu), Format.Bytes(p.WorkingSet), Format.Bytes(p.Private)];

    internal sealed record ProcessSample(string Name, int Instances, double Cpu, long WorkingSet, long Private);

    internal static async Task<List<ProcessSample>> SampleProcessesAsync(TimeSpan sample, CancellationToken ct)
    {
        static TimeSpan? CpuTime(Process p)
        {
            try
            {
                return p.TotalProcessorTime;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return null;
            }
        }

        var first = Process.GetProcesses();
        var before = first.ToDictionary(p => p.Id, CpuTime);
        foreach (var p in first)
        {
            p.Dispose();
        }

        var timer = Stopwatch.StartNew();
        await Task.Delay(sample, ct);
        var elapsed = timer.Elapsed.TotalMilliseconds * Environment.ProcessorCount;

        var rows = new List<(string Name, double Cpu, long Ws, long Priv)>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    var cpu = 0.0;
                    if (CpuTime(p) is { } now && before.TryGetValue(p.Id, out var then) && then is { } t)
                    {
                        cpu = (now - t).TotalMilliseconds / elapsed;
                    }

                    var name = p.Id == 0 ? "System Idle Process" : p.ProcessName;
                    if (p.Id == 0)
                    {
                        continue;
                    }

                    rows.Add((name, cpu, p.WorkingSet64, p.PrivateMemorySize64));
                }
                catch (InvalidOperationException)
                {
                    // Exited while sampling.
                }
            }
        }

        return rows
            .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProcessSample(g.Key, g.Count(), Math.Clamp(g.Sum(r => r.Cpu), 0, 1), g.Sum(r => r.Ws), g.Sum(r => r.Priv)))
            .ToList();
    }
}

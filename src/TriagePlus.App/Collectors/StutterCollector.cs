using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

/// <summary>
/// Settings, hardware states and background software that commonly cause stutter, micro-stutter and lag.
/// Read-only like everything else: it reports what to change, it never changes it.
/// </summary>
internal sealed partial class StutterCollector : Collector
{
    private const string NetClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";

    private static readonly string[] StorageProviders = ["stornvme", "storahci", "iaStorAC", "iaStorAVC", "iaStorVD", "iaStorA", "nvme", "disk"];

    /// <summary>Process name (no .exe) → what it is and why it matters.</summary>
    private static readonly Dictionary<string, (string Kind, string Note)> KnownSoftware = new(StringComparer.OrdinalIgnoreCase)
    {
        ["iCUE"] = ("RGB / peripherals", "Corsair iCUE: frequent hardware polling is a known cause of DPC spikes and micro-stutter."),
        ["ArmouryCrate.Service"] = ("RGB / peripherals", "ASUS Armoury Crate: known for background CPU use and DPC spikes."),
        ["ArmourySocketServer"] = ("RGB / peripherals", "Part of ASUS Armoury Crate."),
        ["LightingService"] = ("RGB / peripherals", "ASUS Aura lighting service: polls the RGB controller."),
        ["SignalRgb"] = ("RGB / peripherals", "SignalRGB: constant lighting effects cost CPU and can cause stutter."),
        ["OpenRGB"] = ("RGB / peripherals", "Lighting software polling the RGB controllers."),
        ["SONiXDDRService_x64"] = ("RGB / peripherals", "RAM RGB control service: polls the memory's SMBus."),
        ["RazerAppEngine"] = ("RGB / peripherals", "Razer Synapse."),
        ["RzSynapse"] = ("RGB / peripherals", "Razer Synapse."),
        ["lghub_agent"] = ("RGB / peripherals", "Logitech G HUB."),
        ["SteelSeriesGG"] = ("RGB / peripherals", "SteelSeries GG."),
        ["NZXT CAM"] = ("RGB / peripherals", "NZXT CAM: sensor polling and overlay."),
        ["MSI.CentralServer"] = ("RGB / peripherals", "MSI Center: background services and sensor polling."),
        ["GigabyteControlCenter"] = ("RGB / peripherals", "Gigabyte Control Center."),
        ["HWiNFO64"] = ("Monitoring", "HWiNFO's sensor polling can cause small stutters. Close it while testing."),
        ["aida64"] = ("Monitoring", "AIDA64 sensor polling can cause small stutters."),
        ["HWMonitor"] = ("Monitoring", "Sensor polling can cause small stutters."),
        ["MSIAfterburner"] = ("Overlay / monitoring", "Afterburner's monitoring and RivaTuner overlay hook into games."),
        ["RTSS"] = ("Overlay / monitoring", "RivaTuner Statistics Server: frame limiter and overlay. A badly set limit causes uneven frame pacing."),
        ["Discord"] = ("Overlay", "Discord's in-game overlay and hardware acceleration are a common stutter cause. Try turning the overlay off."),
        ["NVIDIA Overlay"] = ("Overlay", "NVIDIA app overlay. Instant Replay records constantly; turn it off to test."),
        ["nvsphelper64"] = ("Overlay", "NVIDIA ShadowPlay / Instant Replay helper."),
        ["Overwolf"] = ("Overlay", "Overwolf overlays hook into games."),
        ["Medal"] = ("Overlay / recording", "Medal clips recording runs constantly in the background."),
        ["obs64"] = ("Recording", "OBS is running. Recording or streaming while gaming costs GPU and CPU."),
        ["wallpaper64"] = ("Background", "Wallpaper Engine renders behind the game. Set it to pause when a game is running."),
        ["wallpaper32"] = ("Background", "Wallpaper Engine renders behind the game. Set it to pause when a game is running."),
        ["Lively"] = ("Background", "Animated wallpaper renders behind the game."),
        ["mcshield"] = ("Third-party antivirus", "McAfee real-time scanning. Third-party antivirus is a common cause of disk and CPU stutter."),
        ["mfemms"] = ("Third-party antivirus", "McAfee."),
        ["NortonSvc"] = ("Third-party antivirus", "Norton."),
        ["AvastSvc"] = ("Third-party antivirus", "Avast."),
        ["AVGSvc"] = ("Third-party antivirus", "AVG."),
        ["vsserv"] = ("Third-party antivirus", "Bitdefender."),
        ["bdservicehost"] = ("Third-party antivirus", "Bitdefender."),
        ["avp"] = ("Third-party antivirus", "Kaspersky."),
        ["ekrn"] = ("Third-party antivirus", "ESET."),
        ["MBAMService"] = ("Third-party antivirus", "Malwarebytes real-time protection."),
    };

    /// <summary>Programs Triage+ itself starts or keeps busy while collecting, left out of the background CPU check.</summary>
    private static readonly HashSet<string> OwnTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "WmiPrvSE", "dxdiag", "dxdiagn", "powercfg", "netsh", "nvidia-smi", "bcdedit", "fsutil", "wevtutil", "conhost", "msinfo32", "sfc", "dism", "DismHost",
    };

    public override string Id => "stutter";

    public override string Title => "Stutter and lag checks";

    public override string Summary => "Power, timers, display refresh, RAM channels, background apps, DPC load, drives and ping: things that cause stutter";

    public override TimeSpan Timeout(RunOptions options) => TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(options.LatencySeconds);

    private enum Verdict
    {
        Ok,
        Info,
        Check,
        Problem,
    }

    private sealed record Row(string Area, string Check, string Found, Verdict Verdict, string? Advice);

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        var rows = new ConcurrentQueue<Row>();
        void Add(string area, string check, string? found, Verdict verdict, string? advice = null) =>
            rows.Enqueue(new Row(area, check, found ?? "Unknown", verdict, advice));

        var laptop = Wmi.TryQuery("SELECT BatteryStatus FROM Win32_Battery", Wmi.Cimv2, out _);
        var isLaptop = laptop.Count > 0;

        // Slow measurements first, in parallel with everything else. The latency trace runs longest, so it starts first.
        var latencyTask = ctx.Options.LatencySeconds > 0 ? LatencyAsync(ctx, Add, ctx.Options.LatencySeconds) : Task.FromResult<LatencyResult?>(null);
        var dpcTask = SampleDpcAsync(ctx.Token);
        var pingTask = PingTestAsync(ctx.Token);
        var processTask = ProcessorMemoryCollector.SampleProcessesAsync(TimeSpan.FromSeconds(3), ctx.Token);

        await ctx.TryAsync("Power", () => PowerAsync(ctx, Add, isLaptop, laptop));
        ctx.Try("Timers and scheduler", () => Timers(Add));
        await ctx.TryAsync("Boot configuration", () => BootConfigAsync(ctx, Add));
        ctx.Try("Security features", () => Security(Add));
        ctx.Try("Memory", () => Memory(Add));
        ctx.Try("Game settings", () => GameSettings(Add));
        List<DisplayInfo> displays = [];
        ctx.Try("Displays", () => displays = DisplaysCheck(Add, isLaptop));
        string[] smi = [];
        await ctx.TryAsync("NVIDIA GPU", async () => smi = await NvidiaAsync(ctx, Add));
        await ctx.TryAsync("Storage", () => StorageAsync(ctx, Add));
        ctx.Try("Event log", () => Events(ctx, Add));
        ctx.Try("Network adapter", () => NetworkAdapters(Add));
        await ctx.TryAsync("Wi-Fi", () => WifiAsync(ctx, Add));
        ctx.Try("Other settings", () => Other(Add));
        ctx.Try("USB", () => Usb(Add));
        ctx.Try("Modified Windows", () => Tweaks(Add));
        ctx.Try("GPU sensors", () =>
        {
            if (smi.Length > 0)
            {
                return;
            }

            foreach (var g in GpuSensors.Read().Where(g => g.TemperatureC is not null))
            {
                var t = g.TemperatureC!.Value;
                Add("Graphics", $"GPU temperature now ({g.Name})", $"{t:0} °C{(g.FanRpm > 0 ? $", fan {g.FanRpm} RPM" : string.Empty)}",
                    t >= 85 ? Verdict.Problem : t >= 78 ? Verdict.Check : Verdict.Ok,
                    t >= 78 ? "Hot for an idle or light-load reading. Check the fans, case airflow and dust; a hot GPU drops clocks and stutters." : null);
            }
        });

        List<(string Name, string Kind, string Note, int Count)> software = [];
        List<ProcessorMemoryCollector.ProcessSample> busy = [];
        await ctx.TryAsync("Background programs", async () =>
        {
            var sample = await processTask;
            software = sample
                .Where(p => KnownSoftware.ContainsKey(p.Name))
                .Select(p => (p.Name, KnownSoftware[p.Name].Kind, KnownSoftware[p.Name].Note, p.Instances))
                .OrderBy(p => p.Kind)
                .ToList();
            var av = software.Where(p => p.Kind == "Third-party antivirus").Select(p => p.Name).ToList();
            var rgb = software.Where(p => p.Kind == "RGB / peripherals").Select(p => p.Name).ToList();
            var overlays = software.Where(p => p.Kind.Contains("Overlay", StringComparison.Ordinal) || p.Kind.Contains("Recording", StringComparison.Ordinal)).Select(p => p.Name).ToList();
            Add("Background", "Third-party antivirus", av.Count > 0 ? string.Join(", ", av) : "None running", av.Count > 0 ? Verdict.Check : Verdict.Ok,
                av.Count > 0 ? "Real-time scanning of game files causes load stutter. Defender is enough for most people." : null);
            Add("Background", "RGB and peripheral software", rgb.Count > 0 ? string.Join(", ", rgb) : "None running", rgb.Count >= 2 ? Verdict.Check : rgb.Count == 1 ? Verdict.Info : Verdict.Ok,
                rgb.Count > 0 ? "Close or uninstall these one at a time and test. They poll hardware and are a classic micro-stutter cause." : null);
            Add("Background", "Overlays and recording", overlays.Count > 0 ? string.Join(", ", overlays) : "None running", overlays.Count > 0 ? Verdict.Info : Verdict.Ok,
                overlays.Count > 0 ? "Turn off in-game overlays and instant replay to test." : null);

            busy = sample
                .Where(p => p.Cpu >= 0.03 && !p.Name.StartsWith("TriagePlus", StringComparison.OrdinalIgnoreCase) && !OwnTools.Contains(p.Name))
                .OrderByDescending(p => p.Cpu)
                .Take(8)
                .ToList();
            var total = busy.Sum(p => p.Cpu);
            Add("Background", "Programs using CPU in the background", busy.Count == 0 ? "Nothing above 3%" : string.Join(", ", busy.Take(4).Select(p => $"{p.Name} {Format.Percent(p.Cpu)}")),
                total >= 0.40 || busy.Any(p => p.Cpu >= 0.25) ? Verdict.Problem : total >= 0.20 || busy.Any(p => p.Cpu >= 0.12) ? Verdict.Check : Verdict.Ok,
                total >= 0.20 || busy.Any(p => p.Cpu >= 0.12) ? "Something is busy while the PC should be idle. Find out what it is before gaming." : null);
        });

        (double TotalDpc, double TotalIsr, double WorstCore, string WorstName)? dpc = null;
        await ctx.TryAsync("DPC and interrupt load", async () =>
        {
            dpc = await dpcTask;
            if (dpc is { } d)
            {
                var verdict = d.TotalDpc + d.TotalIsr >= 3 || d.WorstCore >= 10 ? Verdict.Problem
                    : d.TotalDpc + d.TotalIsr >= 1 || d.WorstCore >= 5 ? Verdict.Check
                    : Verdict.Ok;
                Add("CPU", "Driver load (DPC + interrupt time, 8 s at idle)",
                    $"{d.TotalDpc:0.00}% DPC, {d.TotalIsr:0.00}% interrupt; busiest core {d.WorstName} at {d.WorstCore:0.0}%",
                    verdict,
                    verdict == Verdict.Ok ? null : "A driver is spending a lot of time in the kernel. Run LatencyMon to see which one (usually network, audio, storage, GPU or RGB drivers).");
            }
        });

        LatencyResult? latency = null;
        await ctx.TryAsync("Driver latency trace", async () => latency = await latencyTask);

        PingResult[] pings = [];
        await ctx.TryAsync("Ping test", async () =>
        {
            pings = await pingTask;
            foreach (var p in pings)
            {
                if (p.Received == 0)
                {
                    Add("Network", $"Ping {p.Label}", $"No replies from {p.Target}", Verdict.Check,
                        "Nothing came back. Some routers and firewalls block ping, so this only matters if the connection itself is failing.");
                    continue;
                }

                var loss = 1.0 - ((double)p.Received / p.Sent);
                var verdict = loss >= 0.03 || p.Jitter >= 15 || p.Max - p.Average >= 80 ? Verdict.Problem
                    : loss > 0 || p.Jitter >= 5 || p.Max - p.Average >= 30 ? Verdict.Check
                    : Verdict.Ok;
                var local = p.Label.Contains("router", StringComparison.Ordinal);
                Add("Network", $"Ping {p.Label} ({p.Sent} pings)",
                    $"avg {p.Average:0} ms, min {p.Min} ms, max {p.Max} ms, jitter {p.Jitter:0.0} ms, {Format.Percent(loss)} lost",
                    verdict,
                    verdict == Verdict.Ok ? null : local
                        ? "Spikes to your own router point at Wi-Fi or the local network, not the internet. Use a cable to compare."
                        : "Spikes or loss to the internet cause in-game lag and rubber-banding. Compare with the router ping to see where it starts.");
            }
        });

        // Report.
        var all = rows.ToList();
        var problems = all.Count(r => r.Verdict == Verdict.Problem);
        var checks = all.Count(r => r.Verdict == Verdict.Check);
        s.Text($"{problems} problem(s) and {checks} thing(s) to check, out of {all.Count} checks. Measured with whatever was running at the time: "
            + "for the most telling DPC, CPU and ping numbers, run this while the stutter is happening (game open in the background).");

        string[] order = ["Power", "CPU", "Memory", "Graphics", "Display", "Games", "USB", "Storage", "Hardware events", "Network", "Background", "Windows"];
        s.Table(
            ["Area", "Check", "Found", "Result", "What to do"],
            all.OrderBy(r => Array.IndexOf(order, r.Area) is var i && i < 0 ? 99 : i)
                .ThenByDescending(r => r.Verdict)
                .Select(r => new object?[] { r.Area, r.Check, r.Found, VerdictText(r.Verdict), r.Advice }));

        if (displays.Count > 0)
        {
            s.Heading("Displays");
            s.Table(
                ["Display", "Monitor", "Connected to", "Running at", "Best at this resolution", "Highest mode"],
                displays.Select(d => new object?[]
                {
                    d.Device + (d.Primary ? " (main)" : string.Empty), d.Monitor, d.Adapter, $"{d.Width}x{d.Height} @ {d.Hz} Hz",
                    $"{d.MaxHzAtThisResolution} Hz", $"{d.MaxWidth}x{d.MaxHeight}, up to {d.MaxHz} Hz",
                }));
        }

        if (latency is not null)
        {
            RenderLatency(ctx, latency);
        }

        if (smi.Length > 0)
        {
            s.Heading("NVIDIA GPU right now (nvidia-smi)");
            s.Code(string.Join('\n', smi));
        }

        if (pings.Length > 0)
        {
            s.Heading("Ping test");
            s.Table(
                ["Target", "Sent", "Received", "Average", "Min", "Max", "Jitter"],
                pings.Select(p => new object?[] { $"{p.Label} ({p.Target})", p.Sent, p.Received, p.Received > 0 ? $"{p.Average:0.0} ms" : null, p.Received > 0 ? $"{p.Min} ms" : null, p.Received > 0 ? $"{p.Max} ms" : null, p.Received > 0 ? $"{p.Jitter:0.0} ms" : null }));
        }

        if (software.Count > 0)
        {
            s.Heading("Running software known to affect stutter");
            s.Table(["Program", "Kind", "Why it matters"], software.Select(p => new object?[] { p.Name, p.Kind, p.Note }));
        }

        if (busy.Count > 0)
        {
            s.Heading("Busiest background programs (3 s sample)");
            s.Table(["Program", "Processes", "CPU"], busy.Select(p => new object?[] { p.Name, p.Instances, Format.Percent(p.Cpu) }));
        }

        foreach (var r in all.Where(r => r.Verdict == Verdict.Problem))
        {
            ctx.Finding(Severity.Warning, "Stutter", $"{r.Check}: {r.Found}", r.Advice);
        }

        foreach (var r in all.Where(r => r.Verdict == Verdict.Check))
        {
            ctx.Finding(Severity.Info, "Stutter", $"{r.Check}: {r.Found}", r.Advice);
        }

        ctx.WriteCsv("stutter-checks.csv", ["Area", "Check", "Found", "Result", "What to do"],
            all.Select(r => new object?[] { r.Area, r.Check, r.Found, VerdictText(r.Verdict), r.Advice }));
    }

    private static string VerdictText(Verdict v) => v switch
    {
        Verdict.Ok => "OK",
        Verdict.Info => "Info",
        Verdict.Check => "CHECK",
        _ => "PROBLEM",
    };

    private delegate void AddRow(string area, string check, string? found, Verdict verdict, string? advice = null);

    // ---------------------------------------------------------------- Power

    private static async Task PowerAsync(CollectorContext ctx, AddRow add, bool isLaptop, List<System.Management.ManagementBaseObject> batteries)
    {
        var scheme = await ctx.RunAsync("powercfg.exe", "/getactivescheme", TimeSpan.FromSeconds(15));
        var plan = Regex.Match(scheme.Output, @"([0-9a-f]{8}-[0-9a-f-]{27})\s*\((.+)\)", RegexOptions.IgnoreCase);
        var planGuid = plan.Success ? plan.Groups[1].Value.ToLowerInvariant() : null;
        var planName = plan.Success ? plan.Groups[2].Value.Trim() : null;
        var saver = planGuid == "a1841308-3541-4fab-bc81-f71556f20b4a";
        add("Power", "Power plan", planName, saver ? Verdict.Problem : Verdict.Ok,
            saver ? "Power saver holds the CPU and GPU back. Switch to Balanced or High performance." : null);

        var overlay = Native.Registry(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", isLaptop && OnBattery(batteries) ? "ActiveOverlayDcPowerScheme" : "ActiveOverlayAcPowerScheme") as string;
        var mode = overlay?.ToLowerInvariant() switch
        {
            null or "" or "00000000-0000-0000-0000-000000000000" => "Balanced",
            "ded574b5-45a0-4f42-8737-46345c09c238" => "Best performance",
            "3af9b8d9-7c97-431d-ad78-34a8bfea439f" => "Better performance",
            "961cc777-2547-4f9d-8174-7d86181b8a7a" => "Best power efficiency",
            _ => overlay,
        };
        add("Power", "Windows power mode", mode, mode == "Best power efficiency" ? Verdict.Problem : Verdict.Ok,
            mode == "Best power efficiency" ? "Settings > System > Power: set Power mode to Best performance while gaming." : null);

        var max = await PowerValueAsync(ctx, "SUB_PROCESSOR PROCTHROTTLEMAX");
        if (max is { } m)
        {
            add("Power", "Maximum processor state (plugged in)", $"{m.Ac}%", m.Ac < 100 ? Verdict.Problem : Verdict.Ok,
                m.Ac < 100 ? "The CPU is capped below full speed. Set it back to 100% in the power plan's advanced settings." : null);
        }

        var min = await PowerValueAsync(ctx, "SUB_PROCESSOR PROCTHROTTLEMIN");
        if (min is { } n)
        {
            add("Power", "Minimum processor state (plugged in)", $"{n.Ac}%", Verdict.Info,
                n.Ac >= 100 ? "Pinned at 100%: fine for a desktop, but it stops the CPU idling down." : null);
        }

        var parking = await PowerValueAsync(ctx, "SUB_PROCESSOR CPMINCORES");
        if (parking is { } p)
        {
            add("Power", "Core parking (minimum unparked cores)", $"{p.Ac}%", Verdict.Info,
                p.Ac < 100 ? "Windows may park cores. Normal on most PCs; on some older CPUs unparking helps frame pacing." : null);
        }

        var aspm = await PowerValueAsync(ctx, "SUB_PCIEXPRESS ASPM");
        if (aspm is { } a)
        {
            var text = a.Ac switch { 0 => "Off", 1 => "Moderate power savings", 2 => "Maximum power savings", _ => a.Ac.ToString() };
            add("Power", "PCI Express link power saving (plugged in)", text, a.Ac == 2 ? Verdict.Check : Verdict.Ok,
                a.Ac == 2 ? "Maximum power saving can add latency when the GPU or SSD wakes its link. Set it to Off in the power plan's PCI Express settings to test." : null);
        }

        var usb = await PowerValueAsync(ctx, "2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226");
        if (usb is { } u)
        {
            add("Power", "USB selective suspend (plugged in)", u.Ac == 1 ? "Enabled" : "Disabled", u.Ac == 1 ? Verdict.Info : Verdict.Ok,
                u.Ac == 1 ? "Can make USB mice, headsets and DACs drop out or hitch. Disable it to test if those devices misbehave." : null);
        }

        if (isLaptop)
        {
            var onBattery = OnBattery(batteries);
            add("Power", "Laptop power source", onBattery ? "On battery" : "Plugged in", onBattery ? Verdict.Check : Verdict.Ok,
                onBattery ? "On battery, Windows and the GPU cut performance hard. Test while plugged in to the original charger." : null);
        }
    }

    private static bool OnBattery(List<System.Management.ManagementBaseObject> batteries) =>
        batteries.Any(b => b.Int("BatteryStatus") is 1 or 4 or 5);

    /// <summary>Reads a power setting's AC and DC values from powercfg (the last two hex values it prints).</summary>
    private static async Task<(int Ac, int Dc)?> PowerValueAsync(CollectorContext ctx, string setting)
    {
        var result = await ctx.RunAsync("powercfg.exe", $"/query SCHEME_CURRENT {setting}", TimeSpan.FromSeconds(15));
        if (!result.Ok)
        {
            return null;
        }

        var values = HexValue().Matches(result.Output).Select(m => Convert.ToInt32(m.Groups[1].Value, 16)).ToList();
        return values.Count >= 2 ? (values[^2], values[^1]) : null;
    }

    [GeneratedRegex(@":\s*0x([0-9a-fA-F]{8})\s*$", RegexOptions.Multiline)]
    private static partial Regex HexValue();

    // ---------------------------------------------------------------- CPU, timers

    private static void Timers(AddRow add)
    {
        if (Displays.TimerResolution() is { } t)
        {
            add("CPU", "System timer resolution", $"{t.Current:0.###} ms now (finest {t.Finest:0.###} ms)", Verdict.Info,
                t.Current > 2 ? "Default 15.6 ms. Games raise it themselves while running, so this is normal at the desktop." : null);
        }

        var priority = Native.RegistryNumber(@"SYSTEM\CurrentControlSet\Control\PriorityControl", "Win32PrioritySeparation");
        add("CPU", "Foreground priority boost (Win32PrioritySeparation)", priority is { } pr ? $"0x{pr:X} ({pr})" : "Default",
            priority is null or 2 or 0x26 ? Verdict.Ok : Verdict.Info,
            priority is null or 2 or 0x26 ? null : "Changed from Windows' default (2 or 0x26), probably by a tweak guide or tool. Set it back to 2 if stutter started after tweaking.");

        const string profile = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
        var responsiveness = Native.RegistryNumber(profile, "SystemResponsiveness");
        var throttling = Native.RegistryNumber(profile, "NetworkThrottlingIndex");
        var tweaked = (responsiveness is not null and not 20) || (throttling is not null and not 10);
        add("CPU", "Multimedia scheduler (SystemResponsiveness / NetworkThrottlingIndex)",
            $"{responsiveness?.ToString() ?? "default"} / {(throttling is { } th ? (th == 0xFFFFFFFF || th == -1 ? "off (0xFFFFFFFF)" : th.ToString()) : "default")}",
            tweaked ? Verdict.Info : Verdict.Ok,
            tweaked ? "Changed from the defaults (20 / 10) by a tweak. Usually harmless, but worth undoing if problems started after tweaking." : null);
    }

    private static async Task BootConfigAsync(CollectorContext ctx, AddRow add)
    {
        if (!ctx.IsAdmin)
        {
            add("CPU", "Boot timer settings (bcdedit)", "Needs administrator", Verdict.Info);
            return;
        }

        var bcd = await ctx.RunAsync("bcdedit.exe", "/enum {current}", TimeSpan.FromSeconds(15));
        if (!bcd.Ok)
        {
            return;
        }

        string? Value(string key)
        {
            var m = Regex.Match(bcd.Output, $@"^{key}\s+(\S+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        var platformClock = Value("useplatformclock");
        add("CPU", "Forced HPET (useplatformclock)", platformClock ?? "Not set (default)", platformClock is null ? Verdict.Ok : Verdict.Problem,
            platformClock is null ? null : "Forcing the HPET timer is a well-known cause of micro-stutter and lower FPS. Remove it: bcdedit /deletevalue useplatformclock, then restart.");

        var tweaks = new[] { "disabledynamictick", "useplatformtick", "tscsyncpolicy" }
            .Select(k => (Key: k, Value: Value(k)))
            .Where(x => x.Value is not null)
            .ToList();
        add("CPU", "Other boot timer tweaks", tweaks.Count == 0 ? "None set (default)" : string.Join(", ", tweaks.Select(t => $"{t.Key} {t.Value}")),
            tweaks.Count == 0 ? Verdict.Ok : Verdict.Check,
            tweaks.Count == 0 ? null : "Set by a tweak guide. These rarely help and can cause stutter; remove them with bcdedit /deletevalue <name> to test.");

        var hypervisor = Value("hypervisorlaunchtype");
        if (hypervisor is not null)
        {
            add("CPU", "Hypervisor at boot", hypervisor, Verdict.Info,
                hypervisor.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? "Hyper-V, WSL2 or Memory Integrity starts a hypervisor. A small cost in some games." : null);
        }
    }

    private static void Security(AddRow add)
    {
        var guard = Wmi.TryQuery("SELECT SecurityServicesRunning, VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard", @"root\Microsoft\Windows\DeviceGuard", out _).FirstOrDefault();
        if (guard is null)
        {
            return;
        }

        var running = guard.Get("SecurityServicesRunning") switch
        {
            uint[] a => a.Select(x => (int)x).ToArray(),
            int[] a => a,
            _ => [],
        };
        var hvci = running.Contains(2);
        add("CPU", "Memory Integrity (core isolation)", hvci ? "On" : "Off", Verdict.Info,
            hvci ? "Costs a few percent in some games and can cause stutter with old drivers. Keep it on unless testing shows it matters." : null);
    }

    // ---------------------------------------------------------------- Memory

    private static void Memory(AddRow add)
    {
        var sticks = Wmi.Query("SELECT BankLabel, DeviceLocator, Capacity, Speed, ConfiguredClockSpeed, PartNumber, SMBIOSMemoryType, FormFactor FROM Win32_PhysicalMemory");
        var soldered = sticks.Any(d => WindowsNames.MemoryType(d.Int("SMBIOSMemoryType") ?? 0).StartsWith("LPDDR", StringComparison.Ordinal));
        var total = sticks.Sum(d => d.Long("Capacity") ?? 0);

        add("Memory", "Installed RAM", Format.Bytes(total), total < 15L * 1024 * 1024 * 1024 ? Verdict.Check : Verdict.Ok,
            total < 15L * 1024 * 1024 * 1024 ? "Under 16 GB: modern games page to disk and stutter. 16 GB is the minimum for gaming, 32 GB comfortable." : null);

        if (!soldered && sticks.Count > 0)
        {
            var channels = sticks
                .Select(d => ChannelOf((d.Str("DeviceLocator") ?? string.Empty) + " " + (d.Str("BankLabel") ?? string.Empty)))
                .ToList();
            if (sticks.Count == 1)
            {
                add("Memory", "Dual channel", "One stick: single channel", Verdict.Problem,
                    "Single-channel RAM halves memory bandwidth and is a classic cause of stutter and 1% low drops. Fit a matching second stick.");
            }
            else if (channels.All(c => c is not null) && channels.Distinct().Count() == 1)
            {
                add("Memory", "Dual channel", $"All {sticks.Count} sticks report channel {channels[0]}", Verdict.Problem,
                    "The sticks look like they're in the same channel, so it runs single channel. Check the manual: two sticks usually go in slots A2 and B2.");
            }
            else
            {
                add("Memory", "Dual channel", $"{sticks.Count} sticks{(channels.All(c => c is not null) ? $" across channels {string.Join(", ", channels.Distinct())}" : string.Empty)}", Verdict.Ok);
            }

            foreach (var d in sticks)
            {
                var running = d.Int("ConfiguredClockSpeed") ?? 0;
                var rated = RatedSpeed(d.Str("PartNumber"));
                if (rated is { } r && running > 0 && running < r * 0.95)
                {
                    add("Memory", "XMP / EXPO", $"{d.Str("PartNumber")?.Trim()} is sold as {r} MT/s but runs at {running} MT/s", Verdict.Check,
                        "XMP (Intel) or EXPO (AMD) looks off in the BIOS. Turning it on gives the RAM its rated speed and smoother frame times.");
                    break;
                }
            }

            if (sticks.All(d => RatedSpeed(d.Str("PartNumber")) is null || (d.Int("ConfiguredClockSpeed") ?? 0) >= RatedSpeed(d.Str("PartNumber"))! * 0.95))
            {
                var speed = sticks.Max(d => d.Int("ConfiguredClockSpeed") ?? 0);
                if (speed > 0)
                {
                    add("Memory", "RAM speed", $"{speed} MT/s", Verdict.Ok);
                }
            }
        }

        if (Native.Memory() is { } m)
        {
            add("Memory", "RAM in use right now", $"{m.Load}% ({Format.Bytes(m.Total - m.Available)} of {Format.Bytes(m.Total)})",
                m.Load >= 90 ? Verdict.Problem : m.Load >= 80 ? Verdict.Check : Verdict.Ok,
                m.Load >= 80 ? "Little free RAM: Windows will page to disk mid-game. Close background programs or add RAM." : null);
        }

        var files = Wmi.Query("SELECT Name FROM Win32_PageFileUsage");
        var auto = Wmi.First("SELECT AutomaticManagedPagefile FROM Win32_ComputerSystem")?.Bool("AutomaticManagedPagefile") == true;
        add("Memory", "Page file", files.Count == 0 && !auto ? "Off" : auto ? "Managed by Windows" : "Set manually",
            files.Count == 0 && !auto ? Verdict.Problem : Verdict.Ok,
            files.Count == 0 && !auto ? "Turning the page file off makes games crash or stutter when RAM fills. Set it back to 'Automatically manage'." : null);
    }

    private static string? ChannelOf(string label)
    {
        var m = Regex.Match(label, @"CHANNEL\s*([A-H])\b|Channel([A-H])-|\bChannel ([A-H])\b", RegexOptions.IgnoreCase);
        return m.Success ? (m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value).ToUpperInvariant() : null;
    }

    /// <summary>The speed in a retail RAM part number ("CMK32GX5M2B6000C30" → 6000, "KF560C36" → 6000).</summary>
    internal static int? RatedSpeed(string? partNumber)
    {
        if (string.IsNullOrWhiteSpace(partNumber))
        {
            return null;
        }

        // Kingston FURY / HyperX: KF + DDR generation + speed in hundreds (KF560C36 = DDR5-6000, KF432C16 = DDR4-3200).
        var kingston = Regex.Match(partNumber, @"^(?:KF|HX)[345](\d{2})C", RegexOptions.IgnoreCase);
        if (kingston.Success)
        {
            return int.Parse(kingston.Groups[1].Value) * 100;
        }

        int[] odd = [2133, 2666, 2933, 3466, 3733, 4266];
        foreach (Match m in Regex.Matches(partNumber, @"(?<!\d)(\d{4})(?!\d)"))
        {
            var n = int.Parse(m.Groups[1].Value);
            if (n is >= 2133 and <= 9600 && (n % 100 == 0 || odd.Contains(n)))
            {
                return n;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- Game settings

    private static void GameSettings(AddRow add)
    {
        var hags = Native.RegistryNumber(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
        add("Graphics", "Hardware-accelerated GPU scheduling", hags switch { 2 => "On", 1 => "Off", _ => "Default" }, Verdict.Info,
            "No right answer for every PC: if a game stutters, try switching it (Settings > Display > Graphics) and restart.");

        var gameMode = Native.RegistryNumber(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", RegistryHive.CurrentUser);
        add("Games", "Game Mode", gameMode == 0 ? "Off" : "On", gameMode == 0 ? Verdict.Check : Verdict.Ok,
            gameMode == 0 ? "Game Mode stops Windows Update and background tasks from interrupting games. Turn it on: Settings > Gaming > Game Mode." : null);

        var capture = Native.RegistryNumber(@"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", RegistryHive.CurrentUser);
        var history = Native.RegistryNumber(@"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", "HistoricalCaptureEnabled", RegistryHive.CurrentUser);
        add("Games", "Xbox Game Bar background recording", history == 1 ? "Recording what happened (always on)" : capture == 0 ? "Captures off" : "Captures allowed, background recording off",
            history == 1 ? Verdict.Check : Verdict.Ok,
            history == 1 ? "Background recording encodes video the whole time you play. Turn off 'Record what happened': Settings > Gaming > Captures." : null);

        var fse = Native.RegistryNumber(@"System\GameConfigStore", "GameDVR_FSEBehaviorMode", RegistryHive.CurrentUser);
        add("Games", "Fullscreen optimisations", fse == 2 ? "Turned off for all games (tweak)" : "Default", fse == 2 ? Verdict.Info : Verdict.Ok,
            fse == 2 ? "Disabled globally by a tweak. Rarely helps on Windows 11; set it back if problems started after tweaking." : null);

        var dx = Native.Registry(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", RegistryHive.CurrentUser) as string ?? string.Empty;
        var windowed = dx.Contains("SwapEffectUpgradeEnable=1", StringComparison.OrdinalIgnoreCase) ? "On"
            : dx.Contains("SwapEffectUpgradeEnable=0", StringComparison.OrdinalIgnoreCase) ? "Off" : "Default";
        add("Games", "Optimisations for windowed games", windowed, Verdict.Info,
            "Usually smoother in borderless games. If a windowed game stutters, try switching it in Settings > Display > Graphics.");

        var mpo = Native.RegistryNumber(@"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode");
        add("Graphics", "Multiplane overlay (MPO)", mpo == 5 ? "Disabled (tweak)" : "Default (on)", Verdict.Info,
            mpo == 5 ? "Disabled with the OverlayTestMode tweak, which fixes flicker on some setups but can add latency. Remove it if it wasn't needed."
                : "If you see flicker or stutter with two monitors or when alt-tabbing, disabling MPO is a known fix to try.");

        var mouse = Native.Registry(@"Control Panel\Mouse", "MouseSpeed", RegistryHive.CurrentUser) as string;
        add("Games", "Enhance pointer precision (mouse acceleration)", mouse == "1" ? "On" : "Off", mouse == "1" ? Verdict.Info : Verdict.Ok,
            mouse == "1" ? "Not stutter, but it makes aim feel inconsistent. Most players turn it off in Mouse settings." : null);
    }

    // ---------------------------------------------------------------- Displays

    private static List<DisplayInfo> DisplaysCheck(AddRow add, bool isLaptop)
    {
        var displays = Displays.Read();
        if (displays.Count == 0)
        {
            add("Display", "Displays", "None reported (remote session or no monitor)", Verdict.Info);
            return displays;
        }

        foreach (var d in displays)
        {
            var name = $"{d.Device}{(d.Monitor is null ? string.Empty : $" ({d.Monitor})")}";
            var low = d.MaxHzAtThisResolution > d.Hz + 2;
            add("Display", $"Refresh rate, {name}", $"{d.Hz} Hz at {d.Width}x{d.Height}; supports {d.MaxHzAtThisResolution} Hz", low ? Verdict.Problem : Verdict.Ok,
                low ? $"Running below what it can do. Settings > System > Display > Advanced display: choose {d.MaxHzAtThisResolution} Hz. Also use DisplayPort or a cable rated for it." : null);

            if ((long)d.Width * d.Height < (long)d.MaxWidth * d.MaxHeight)
            {
                add("Display", $"Resolution, {name}", $"{d.Width}x{d.Height}, highest {d.MaxWidth}x{d.MaxHeight}", Verdict.Info,
                    "Not at the highest resolution. Fine if deliberate; a running game can also change it.");
            }
        }

        var rates = displays.Select(d => d.Hz).Distinct().ToList();
        if (rates.Count > 1)
        {
            add("Display", "Mixed refresh rates", string.Join(" + ", displays.Select(d => $"{d.Hz} Hz")), Verdict.Info,
                "Monitors at different refresh rates can make the faster one stutter, especially with video playing on the other. Test with one monitor.");
        }

        static bool Discrete(string a) => a.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || a.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(a, @"Arc\(TM\) [AB]\d|Arc [AB]\d", RegexOptions.IgnoreCase);

        var gpus = Wmi.TryQuery("SELECT Name FROM Win32_VideoController", Wmi.Cimv2, out _).Select(g => g.Str("Name") ?? string.Empty).ToList();
        var hasDiscrete = gpus.Any(Discrete);
        var onIntegrated = displays.Where(d => !Discrete(d.Adapter)).ToList();
        if (hasDiscrete && onIntegrated.Count > 0 && !isLaptop)
        {
            add("Display", "Monitor cable", $"{string.Join(", ", onIntegrated.Select(d => d.Device))} on {onIntegrated[0].Adapter}", Verdict.Problem,
                "A monitor is plugged into the motherboard, not the graphics card. Move the cable to the graphics card's ports.");
        }
        else if (hasDiscrete && !isLaptop)
        {
            add("Display", "Monitor cable", "All monitors on the graphics card", Verdict.Ok);
        }

        return displays;
    }

    // ---------------------------------------------------------------- NVIDIA

    private static async Task<string[]> NvidiaAsync(CollectorContext ctx, AddRow add)
    {
        var smi = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(smi))
        {
            return [];
        }

        const string fields = "name,driver_version,temperature.gpu,power.draw,power.limit,clocks.gr,clocks.max.gr,pstate,pcie.link.gen.current,pcie.link.gen.max,pcie.link.width.current,pcie.link.width.max,utilization.gpu,fan.speed";
        var r = await ctx.RunAsync(smi, $"--query-gpu={fields} --format=csv,noheader,nounits", TimeSpan.FromSeconds(20));
        if (!r.Ok)
        {
            return [];
        }

        var reasons = await ctx.RunAsync(smi, "--query-gpu=clocks_event_reasons.active --format=csv,noheader", TimeSpan.FromSeconds(20));
        if (!reasons.Ok)
        {
            reasons = await ctx.RunAsync(smi, "--query-gpu=clocks_throttle_reasons.active --format=csv,noheader", TimeSpan.FromSeconds(20));
        }

        var lines = r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var reasonLines = reasons.Ok ? reasons.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        var shown = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            var v = lines[i].Split(',').Select(x => x.Trim()).ToArray();
            if (v.Length < 14)
            {
                continue;
            }

            string Get(int n) => v[n] is "[N/A]" or "[Not Supported]" ? "?" : v[n];
            shown.Add($"{Get(0)}: driver {Get(1)}, {Get(2)} °C, {Get(3)} W of {Get(4)} W, core {Get(5)} of {Get(6)} MHz, {Get(7)}, "
                + $"PCIe gen {Get(8)} of {Get(9)} x{Get(10)} of x{Get(11)}, load {Get(12)}%, fan {Get(13)}%");

            if (int.TryParse(v[2], out var temp))
            {
                add("Graphics", "GPU temperature now", $"{temp} °C", temp >= 85 ? Verdict.Problem : temp >= 78 ? Verdict.Check : Verdict.Ok,
                    temp >= 78 ? "Hot for an idle or light-load reading. Check the fans, case airflow and dust; a hot GPU drops clocks and stutters." : null);
            }

            if (int.TryParse(v[10], out var width) && int.TryParse(v[11], out var maxWidth))
            {
                add("Graphics", "GPU PCIe lanes", $"x{width} of x{maxWidth}", width < maxWidth ? Verdict.Problem : Verdict.Ok,
                    width < maxWidth ? "The card is running on fewer lanes than it supports: wrong slot, a riser cable, or dust/damage in the slot. Reseat it in the top x16 slot." : null);
            }

            if (int.TryParse(v[9], out var gen))
            {
                add("Graphics", "GPU PCIe generation (max for this card and board)", $"Gen {gen}", gen <= 2 ? Verdict.Check : Verdict.Ok,
                    gen <= 2 ? "Limited to PCIe gen 2 or lower: check the BIOS PCIe setting and the slot or riser." : null);
            }

            if (i < reasonLines.Length && TryHex(reasonLines[i], out var mask))
            {
                const long HwSlowdown = 0x8, SwThermal = 0x20, HwThermal = 0x40, PowerBrake = 0x80;
                var bad = new List<string>();
                if ((mask & HwSlowdown) != 0)
                {
                    bad.Add("hardware slowdown");
                }

                if ((mask & (SwThermal | HwThermal)) != 0)
                {
                    bad.Add("thermal");
                }

                if ((mask & PowerBrake) != 0)
                {
                    bad.Add("power brake (PSU / power cable signal)");
                }

                add("Graphics", "GPU clock limits right now", bad.Count == 0 ? $"None serious (0x{mask:X})" : string.Join(", ", bad), bad.Count == 0 ? Verdict.Ok : Verdict.Problem,
                    bad.Count == 0 ? null : "The GPU is being slowed by heat or its power supply. Check temperatures, the PCIe power cables (no splitters) and the PSU.");
                shown.Add($"Clock limit reasons: 0x{mask:X}");
            }
        }

        return [.. shown];
    }

    private static bool TryHex(string text, out long value)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        return long.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out value);
    }

    // ---------------------------------------------------------------- Storage

    private static async Task StorageAsync(CollectorContext ctx, AddRow add)
    {
        var disks = Wmi.TryQuery("SELECT DeviceId, FriendlyName, MediaType, BusType FROM MSFT_PhysicalDisk", Wmi.Storage, out _)
            .ToDictionary(d => d.Str("DeviceId") ?? "?", d => (Name: d.Str("FriendlyName") ?? "?", Media: d.Int("MediaType") ?? 0, Bus: d.Int("BusType") ?? 0));
        var letters = new Dictionary<char, string>();
        foreach (var p in Wmi.TryQuery("SELECT DiskNumber, DriveLetter FROM MSFT_Partition", Wmi.Storage, out _))
        {
            var letter = p.Get("DriveLetter") switch { char c => c, ushort u => (char)u, int i => (char)i, string str when str.Length > 0 => str[0], _ => '\0' };
            if (char.IsLetter(letter))
            {
                letters[char.ToUpperInvariant(letter)] = p.Long("DiskNumber")?.ToString() ?? "?";
            }
        }

        string Describe(char letter, out Verdict verdict)
        {
            verdict = Verdict.Ok;
            if (!letters.TryGetValue(char.ToUpperInvariant(letter), out var number) || !disks.TryGetValue(number, out var d))
            {
                return "unknown drive";
            }

            if (d.Media == 3)
            {
                verdict = Verdict.Problem;
                return $"hard drive ({d.Name})";
            }

            if (d.Bus == 7)
            {
                verdict = Verdict.Check;
                return $"USB drive ({d.Name})";
            }

            return d.Bus == 17 ? $"NVMe SSD ({d.Name})" : d.Media == 4 ? $"SSD ({d.Name})" : d.Name;
        }

        var system = Path.GetPathRoot(Environment.SystemDirectory)?[0] ?? 'C';
        var sysType = Describe(system, out var sysVerdict);
        add("Storage", "Windows drive", $"{system}: {sysType}", sysVerdict,
            sysVerdict == Verdict.Problem ? "Windows on a hard drive stutters constantly. Move to an SSD." : null);

        foreach (var library in GameLibraries())
        {
            var root = Path.GetPathRoot(library);
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }

            var type = Describe(root[0], out var verdict);
            add("Storage", "Game library", $"{library}: {type}", verdict,
                verdict switch
                {
                    Verdict.Problem => "Games on a hard drive stutter when they load textures and new areas. Move them to an SSD.",
                    Verdict.Check => "Games on a USB drive can stutter while streaming data. An internal SSD is better.",
                    _ => null,
                });
        }

        var trim = await ctx.RunAsync("fsutil.exe", "behavior query DisableDeleteNotify", TimeSpan.FromSeconds(15));
        if (trim.Ok)
        {
            var off = Regex.IsMatch(trim.Output, @"NTFS\s+DisableDeleteNotify\s*=\s*1");
            add("Storage", "SSD TRIM", off ? "Disabled" : "Enabled", off ? Verdict.Problem : Verdict.Ok,
                off ? "Without TRIM, SSDs slow down and stall over time. Turn it back on: fsutil behavior set DisableDeleteNotify 0" : null);
        }

        var free = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed).ToList();
        foreach (var d in free)
        {
            var pct = d.TotalSize > 0 ? (double)d.AvailableFreeSpace / d.TotalSize : 1;
            if (pct < 0.1)
            {
                add("Storage", $"Free space on {d.Name.TrimEnd('\\')}", $"{Format.Bytes(d.AvailableFreeSpace)} ({Format.Percent(pct)})", pct < 0.05 ? Verdict.Problem : Verdict.Check,
                    "Nearly full SSDs slow right down and games can't write their caches. Keep at least 10-15% free.");
            }
        }
    }

    private static IEnumerable<string> GameLibraries()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Native.Registry(@"Software\Valve\Steam", "SteamPath", RegistryHive.CurrentUser) is string steam)
            {
                var vdf = Path.Combine(steam.Replace('/', '\\'), "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    {
                        found.Add(m.Groups[1].Value.Replace(@"\\", @"\") + " (Steam)");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        try
        {
            var manifests = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
            if (Directory.Exists(manifests))
            {
                foreach (var item in Directory.EnumerateFiles(manifests, "*.item").Take(200))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(item));
                    if (doc.RootElement.TryGetProperty("InstallLocation", out var loc) && loc.GetString() is { Length: > 3 } path)
                    {
                        var root = Path.GetPathRoot(path);
                        found.Add($"{root} (Epic)");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return found.OrderBy(x => x).Take(10);
    }

    // ---------------------------------------------------------------- Events

    private static void Events(CollectorContext ctx, AddRow add)
    {
        const int days = 7;
        int Count(string[] providers, int[] ids)
        {
            try
            {
                return EventLogs.Read("System", EventLogs.ProviderQuery(providers, ids, days), 1000, ctx.Token, messages: false).Count;
            }
            catch (Exception ex) when (ex is System.Diagnostics.Eventing.Reader.EventLogException or UnauthorizedAccessException)
            {
                return -1;
            }
        }

        void Report(string check, int count, int problemAt, string advice)
        {
            if (count < 0)
            {
                return;
            }

            add("Hardware events", check, count == 0 ? "None in 7 days" : $"{count} in 7 days", count >= problemAt ? Verdict.Problem : count > 0 ? Verdict.Check : Verdict.Ok,
                count > 0 ? advice : null);
        }

        Report("GPU driver timeouts (Display 4101)", Count(["Display"], [4101]), 1,
            "The graphics driver hung and Windows reset it: freezes of a few seconds. Clean-install the GPU driver (DDU), check temperatures and remove any GPU overclock.");
        Report("NVIDIA driver errors (nvlddmkm)", Count(["nvlddmkm"], [13, 14, 153]), 3,
            "The NVIDIA driver logged errors. Clean-install the driver; if it continues, check the PCIe power cables and the PSU.");
        Report("Storage controller resets", Count(StorageProviders, [129, 153]), 1,
            "The drive stopped responding and was reset: each one freezes the PC for seconds. Update the SSD firmware and chipset/storage drivers; replace the drive if it continues.");
        Report("Corrected hardware errors (WHEA)", Count(["Microsoft-Windows-WHEA-Logger"], [17, 19, 47]), 20,
            "The CPU or PCIe bus is correcting errors. A steady stream of these causes micro-stutter: check overclocks, RAM XMP/EXPO stability and reseat the GPU.");
        Report("CPU slowed by firmware", Count(["Microsoft-Windows-Kernel-Processor-Power"], [37]), 5,
            "The CPU was throttled by the firmware, usually heat or power limits. Check cooling and the CPU temperature under load.");
    }

    // ---------------------------------------------------------------- Network

    private static void NetworkAdapters(AddRow add)
    {
        var active = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel
                && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .ToList();

        if (active.Count == 0)
        {
            add("Network", "Connection", "No active connection with a gateway", Verdict.Check);
            return;
        }

        foreach (var n in active)
        {
            var wifi = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            var vpn = Regex.IsMatch(n.Description, "VPN|TAP-|WireGuard|Wintun|OpenVPN|NordLynx|Tailscale|ZeroTier", RegexOptions.IgnoreCase);
            add("Network", "Connection", $"{n.Name}: {n.Description}{(n.Speed > 0 ? $", {Format.Value(n.Speed / 1_000_000)} Mbps link" : string.Empty)}",
                vpn ? Verdict.Check : wifi ? Verdict.Info : Verdict.Ok,
                vpn ? "Traffic goes through a VPN, which adds latency and can add jitter. Turn it off while gaming."
                    : wifi ? "Wi-Fi adds jitter and occasional spikes. A cable is the most reliable fix for online lag." : null);

            if (!wifi && n.Speed is > 0 and < 1_000_000_000 && n.Description.Contains("Ethernet", StringComparison.OrdinalIgnoreCase))
            {
                add("Network", "Ethernet link speed", $"{n.Speed / 1_000_000} Mbps", Verdict.Check, "Linked below 1 Gbps: often a damaged cable or a 4-wire cable. Try another cable.");
            }

            var props = AdapterProperties(n.Id);
            if (props.Count > 0)
            {
                var eee = props.Where(p => p.Key is "*EEE" or "EEE" or "EnableGreenEthernet" or "GigaLite" or "PowerSavingMode" or "AdvancedEEE" && p.Value is "1").Select(p => p.Key).ToList();
                add("Network", $"Adapter power saving ({n.Name})", eee.Count > 0 ? $"On: {string.Join(", ", eee)}" : "Off", eee.Count > 0 ? Verdict.Info : Verdict.Ok,
                    eee.Count > 0 ? "Energy Efficient / Green Ethernet can add small delays when the link wakes. Turn off in Device Manager > adapter > Advanced to test." : null);

                if (props.TryGetValue("PnPCapabilities", out var pnp))
                {
                    add("Network", $"Windows may turn off the adapter ({n.Name})", pnp is "24" or "280" ? "No" : "Yes", Verdict.Info);
                }

                if (props.TryGetValue("*InterruptModeration", out var im))
                {
                    add("Network", $"Interrupt moderation ({n.Name})", im == "1" ? "On" : "Off", Verdict.Info,
                        im == "1" ? "Default and fine for most. Turning it off lowers latency slightly at the cost of more CPU interrupts." : null);
                }
            }
        }
    }

    private static Dictionary<string, string> AdapterProperties(string interfaceId)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var cls = root.OpenSubKey(NetClass);
            if (cls is null)
            {
                return result;
            }

            foreach (var name in cls.GetSubKeyNames())
            {
                if (!Regex.IsMatch(name, @"^\d{4}$"))
                {
                    continue;
                }

                try
                {
                    using var key = cls.OpenSubKey(name);
                    if (key?.GetValue("NetCfgInstanceId") is string id && id.Equals(interfaceId, StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var v in key.GetValueNames())
                        {
                            if (key.GetValue(v) is { } value and (string or int))
                            {
                                result[v] = value.ToString()!;
                            }
                        }

                        break;
                    }
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }

        return result;
    }

    private static async Task WifiAsync(CollectorContext ctx, AddRow add)
    {
        var wifiUp = NetworkInterface.GetAllNetworkInterfaces().Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && n.OperationalStatus == OperationalStatus.Up);
        if (!wifiUp)
        {
            return;
        }

        var r = await ctx.RunAsync("netsh.exe", "wlan show interfaces", TimeSpan.FromSeconds(15));
        if (!r.Ok)
        {
            return;
        }

        var signal = Regex.Match(r.Output, @":\s*(\d{1,3})\s*%");
        if (signal.Success && int.TryParse(signal.Groups[1].Value, out var pct))
        {
            add("Network", "Wi-Fi signal", $"{pct}%", pct < 50 ? Verdict.Problem : pct < 70 ? Verdict.Check : Verdict.Ok,
                pct < 70 ? "Weak signal causes retries and lag spikes. Move closer to the router, use 5 GHz, or use a cable." : null);
        }

        var band = Regex.Match(r.Output, @"\b(2\.4|5|6)\s*GHz");
        var radio = Regex.Match(r.Output, @"802\.11\w+");
        if (band.Success || radio.Success)
        {
            var is24 = band.Success && band.Groups[1].Value == "2.4";
            add("Network", "Wi-Fi band", $"{(band.Success ? band.Value : "?")} {(radio.Success ? radio.Value : string.Empty)}".Trim(), is24 ? Verdict.Check : Verdict.Ok,
                is24 ? "2.4 GHz is crowded and slow. Connect to the router's 5 GHz network if it reaches." : null);
        }

        var saving = await PowerValueAsync(ctx, "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1 12bbebe6-58d6-4636-95bb-3217ef867c1a");
        if (saving is { } sv)
        {
            var text = sv.Ac switch { 0 => "Maximum performance", 1 => "Low power saving", 2 => "Medium power saving", 3 => "Maximum power saving", _ => sv.Ac.ToString() };
            add("Network", "Wi-Fi adapter power saving (plugged in)", text, sv.Ac >= 2 ? Verdict.Check : Verdict.Ok,
                sv.Ac >= 2 ? "Wi-Fi power saving adds latency spikes. Set Wireless Adapter Settings to Maximum performance in the power plan." : null);
        }
    }

    private sealed record PingResult(string Label, string Target, int Sent, int Received, double Average, long Min, long Max, double Jitter);

    private static async Task<PingResult[]> PingTestAsync(CancellationToken ct)
    {
        var gateway = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel)
            .SelectMany(n => n.GetIPProperties().GatewayAddresses)
            .Select(g => g.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));

        var targets = new List<(string Label, IPAddress Address)>();
        if (gateway is not null)
        {
            targets.Add(("your router", gateway));
        }

        targets.Add(("internet (Cloudflare)", IPAddress.Parse("1.1.1.1")));
        var results = await Task.WhenAll(targets.Select(t => PingManyAsync(t.Label, t.Address, 40, ct)));
        return results;
    }

    private static async Task<PingResult> PingManyAsync(string label, IPAddress address, int count, CancellationToken ct)
    {
        using var ping = new Ping();
        var times = new List<long>();
        var sent = 0;
        for (var i = 0; i < count; i++)
        {
            if (i == 5 && times.Count == 0)
            {
                break; // Blocked or down: don't spend 40 s waiting.
            }

            sent++;
            ct.ThrowIfCancellationRequested();
            try
            {
                var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(1000), null, null, ct);
                if (reply.Status == IPStatus.Success)
                {
                    times.Add(reply.RoundtripTime);
                }
            }
            catch (PingException)
            {
            }

            await Task.Delay(100, ct);
        }

        if (times.Count == 0)
        {
            return new PingResult(label, address.ToString(), sent, 0, 0, 0, 0, 0);
        }

        var jitter = times.Count > 1 ? times.Zip(times.Skip(1), (a, b) => Math.Abs(a - b)).Average() : 0;
        return new PingResult(label, address.ToString(), sent, times.Count, times.Average(), times.Min(), times.Max(), jitter);
    }

    // ---------------------------------------------------------------- CPU sampling

    private static async Task<(double TotalDpc, double TotalIsr, double WorstCore, string WorstName)?> SampleDpcAsync(CancellationToken ct)
    {
        var perCore = new Dictionary<string, List<double>>();
        var totalDpc = new List<double>();
        var totalIsr = new List<double>();
        for (var i = 0; i < 9; i++)
        {
            await Task.Delay(1000, ct);
            var rows = Wmi.TryQuery("SELECT Name, PercentDPCTime, PercentInterruptTime FROM Win32_PerfFormattedData_PerfOS_Processor", Wmi.Cimv2, out _);
            if (i == 0)
            {
                continue; // The first formatted sample has no baseline.
            }

            foreach (var r in rows)
            {
                var name = r.Str("Name") ?? "?";
                var dpc = r.Long("PercentDPCTime") ?? 0;
                var isr = r.Long("PercentInterruptTime") ?? 0;
                if (name == "_Total")
                {
                    totalDpc.Add(dpc);
                    totalIsr.Add(isr);
                }
                else
                {
                    (perCore.TryGetValue(name, out var list) ? list : perCore[name] = []).Add(dpc + isr);
                }
            }
        }

        if (totalDpc.Count == 0)
        {
            return null;
        }

        var worst = perCore.Select(p => (Name: p.Key, Avg: p.Value.Average())).OrderByDescending(p => p.Avg).FirstOrDefault();
        return (totalDpc.Average(), totalIsr.Average(), worst.Avg, $"CPU {worst.Name}");
    }

    // ---------------------------------------------------------------- Driver latency (LatencyMon-style)

    private static async Task<LatencyResult?> LatencyAsync(CollectorContext ctx, AddRow add, int seconds)
    {
        if (!ctx.IsAdmin)
        {
            add("CPU", "Driver latency trace", "Needs administrator", Verdict.Info);
            return null;
        }

        var r = await LatencyTrace.RunAsync(TimeSpan.FromSeconds(seconds), ctx.Token);
        var worstDpc = r.Drivers.OrderByDescending(d => d.DpcMaxUs).FirstOrDefault();
        var worstIsr = r.Drivers.OrderByDescending(d => d.IsrMaxUs).FirstOrDefault();

        Verdict Judge(double us) => us >= 2000 ? Verdict.Problem : us >= 1000 ? Verdict.Check : Verdict.Ok;
        if (worstDpc is not null)
        {
            add("CPU", $"Longest DPC ({seconds} s trace)", $"{worstDpc.DpcMaxUs:0} µs in {worstDpc.Driver}", Judge(worstDpc.DpcMaxUs),
                Judge(worstDpc.DpcMaxUs) == Verdict.Ok ? null : $"{worstDpc.Driver} held a CPU core for {worstDpc.DpcMaxUs / 1000:0.0} ms. Over 1 ms can cause audio crackle and frame hitches. Update or reinstall that driver, or disable the device to test.");
        }

        if (worstIsr is not null && worstIsr.IsrCount > 0)
        {
            add("CPU", $"Longest interrupt (ISR, {seconds} s trace)", $"{worstIsr.IsrMaxUs:0} µs in {worstIsr.Driver}", Judge(worstIsr.IsrMaxUs),
                Judge(worstIsr.IsrMaxUs) == Verdict.Ok ? null : $"{worstIsr.Driver} spent too long in its interrupt handler. Update or reinstall that driver, or disable the device to test.");
        }

        var faults = r.Faults.Sum(f => f.Count);
        add("Memory", $"Hard page faults ({seconds} s trace)", faults == 0 ? "None" : $"{faults} ({string.Join(", ", r.Faults.Take(3).Select(f => $"{f.Process} {f.Count}"))})",
            faults >= 5000 ? Verdict.Check : Verdict.Ok,
            faults >= 5000 ? "Programs had to wait for the disk to page memory back in. Normal when programs start; during a game it means RAM is short or something is paging." : null);

        return r;
    }

    private static void RenderLatency(CollectorContext ctx, LatencyResult r)
    {
        var s = ctx.Section;
        var worst = r.Drivers.FirstOrDefault();
        s.Heading($"Driver latency ({r.Duration.TotalSeconds:0} s kernel trace, like LatencyMon)");
        s.Text((worst is null ? "No DPC or interrupt activity was recorded. " : $"Worst single execution: {worst.WorstUs:0} µs ({worst.Driver}). ")
            + "Under 500 µs is good, 1000 µs (1 ms) or more can cause audio crackle and frame hitches, 2000 µs or more is a problem. "
            + "Run this while the game is open and stuttering for the most useful numbers."
            + (r.LostEvents > 0 ? $" {r.LostEvents} events were lost, so counts are slightly low." : string.Empty));
        s.Table(
            ["Driver", "DPCs", "Longest DPC", "DPC total", "Interrupts", "Longest interrupt", "Interrupt total"],
            r.Drivers.Take(15).Select(d => new object?[]
            {
                d.Driver, d.DpcCount, d.DpcCount > 0 ? $"{d.DpcMaxUs:0} µs" : null, d.DpcCount > 0 ? $"{d.DpcTotalMs:0.0} ms" : null,
                d.IsrCount, d.IsrCount > 0 ? $"{d.IsrMaxUs:0} µs" : null, d.IsrCount > 0 ? $"{d.IsrTotalMs:0.0} ms" : null,
            }));

        if (r.Faults.Count > 0)
        {
            s.Text("Hard page faults by program (waits on the disk to page memory in):");
            s.Table(["Program", "Hard faults", "Time waiting"], r.Faults.Take(8).Select(f => new object?[] { f.Process, f.Count, $"{f.TotalMs:0} ms" }));
        }

        ctx.WriteCsv("latency-drivers.csv", ["Driver", "DPCs", "Longest DPC (us)", "DPC total (ms)", "Interrupts", "Longest ISR (us)", "ISR total (ms)"],
            r.Drivers.Select(d => new object?[] { d.Driver, d.DpcCount, Math.Round(d.DpcMaxUs), Math.Round(d.DpcTotalMs, 2), d.IsrCount, Math.Round(d.IsrMaxUs), Math.Round(d.IsrTotalMs, 2) }));
    }

    // ---------------------------------------------------------------- USB

    private static void Usb(AddRow add)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "LiveKernelReports", "USBXHCI");
        var recent = Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.dmp").Select(File.GetLastWriteTime).Where(t => t > DateTime.Now.AddDays(-30)).OrderByDescending(t => t).ToList()
            : [];
        add("USB", "USB controller resets (USBXHCI reports, 30 days)",
            recent.Count == 0 ? "None" : $"{recent.Count}, last {Format.Date(recent[0])}",
            recent.Count >= 3 ? Verdict.Check : recent.Count > 0 ? Verdict.Info : Verdict.Ok,
            recent.Count > 0 ? "A USB controller hung and Windows reset it, pausing every device on it for a moment. A few a month means occasional dropouts, not constant stutter. See 'USB devices by controller' for what is on each one." : null);

        var controllers = UsbTree.Read();
        foreach (var c in controllers.Where(c => c.RootHubError is not 0 and not 22))
        {
            var used = c.Devices.Count > 0;
            add("USB", $"USB controller stopped ({c.Where})", used ? $"Code {c.RootHubError}; affects {string.Join(", ", c.Devices.Select(d => d.Name))}" : $"Code {c.RootHubError}; nothing plugged into it",
                used ? Verdict.Problem : Verdict.Info,
                used
                    ? "Devices on this controller drop out. Restart, then move them to ports on another controller."
                    : "Nothing you use is on it, so it can't cause stutter right now. It usually clears on a restart; a BIOS update is the long-term fix if it keeps coming back.");
        }

        var problems = controllers.SelectMany(c => c.Devices).Where(d => d.ErrorCode is not 0 and not 22).ToList();
        if (problems.Count > 0)
        {
            add("USB", "USB devices with problems", string.Join(", ", problems.Select(d => $"{d.Name} (code {d.ErrorCode})")), Verdict.Check,
                "Try another port and cable; a device that keeps failing can reset its whole controller.");
        }
    }

    // ---------------------------------------------------------------- Tweaks

    private static readonly (string Prefix, string Name, bool Timer)[] CoreDevices =
    [
        (@"ACPI\PNP0103", "High precision event timer (HPET)", true),
        (@"ACPI\PNP0100", "System timer", true),
        (@"ACPI\PNP0B00", "System CMOS / real time clock", true),
        (@"ACPI\PNP0200", "Direct memory access controller", false),
        (@"ACPI\PNP0800", "System speaker", false),
        (@"ROOT\COMPOSITEBUS", "Composite Bus Enumerator", false),
        (@"ROOT\KDNIC", "Kernel Debug Network Adapter", false),
        (@"ROOT\NDISVIRTUALBUS", "NDIS Virtual Network Adapter Enumerator", false),
        (@"ROOT\UMBUS", "UMBus Root Bus Enumerator", false),
        (@"ROOT\VDRVROOT", "Microsoft Virtual Drive Enumerator", false),
    ];

    private static void Tweaks(AddRow add)
    {
        var disabled = Wmi.Query("SELECT PNPDeviceID FROM Win32_PnPEntity WHERE ConfigManagerErrorCode = 22")
            .Select(d => d.Str("PNPDeviceID") ?? string.Empty)
            .SelectMany(id => CoreDevices.Where(c => id.StartsWith(c.Prefix, StringComparison.OrdinalIgnoreCase)))
            .Distinct()
            .ToList();
        add("Windows", "System devices disabled by a tweak", disabled.Count == 0 ? "None" : string.Join(", ", disabled.Select(d => d.Name)),
            disabled.Any(d => d.Timer) ? Verdict.Check : disabled.Count > 0 ? Verdict.Info : Verdict.Ok,
            disabled.Count == 0 ? null : "Disabled by a 'debloat' or latency tweak. Claimed gains are rarely measurable, and disabling the timers or the clock can cause timing problems. Re-enable them in Device Manager (View > Show hidden devices) to rule them out.");

        var markers = new List<string>();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (Directory.Exists(Path.Combine(windows, "AtlasModules")) || Directory.Exists(Path.Combine(windows, "AtlasDesktop")))
        {
            markers.Add("AtlasOS");
        }

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    foreach (var name in uninstall?.GetSubKeyNames() ?? [])
                    {
                        using var key = uninstall!.OpenSubKey(name);
                        var display = key?.GetValue("DisplayName") as string ?? string.Empty;
                        if (Regex.IsMatch(display, @"Atlas Toolbox|ReviOS|Revision Tool|Ghost ?Spectre|Tiny11|WinUtil|Process Lasso|Intelligent standby list cleaner|ISLC|Timer ?Resolution", RegexOptions.IgnoreCase))
                        {
                            markers.Add(display);
                        }
                    }
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                }
            }
        }

        var distinct = markers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        add("Windows", "Modified Windows or tweak tools", distinct.Count == 0 ? "None found" : string.Join(", ", distinct),
            distinct.Count > 0 ? Verdict.Check : Verdict.Ok,
            distinct.Count > 0 ? "This isn't stock Windows, so any setting could have been changed. If nothing else here explains the stutter, compare against a clean Windows install on a spare drive." : null);
    }

    // ---------------------------------------------------------------- Windows

    private static void Other(AddRow add)
    {
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        add("Windows", "Time since last restart", Format.Duration(uptime), uptime.TotalDays >= 7 ? Verdict.Check : Verdict.Ok,
            uptime.TotalDays >= 7 ? "Restart (not Shut down, which keeps running with Fast Startup) and test again. Long uptimes let driver and memory problems build up." : null);

    }
}

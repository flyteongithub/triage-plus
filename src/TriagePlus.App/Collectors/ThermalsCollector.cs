using System.Diagnostics;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

/// <summary>
/// Temperatures, fans and power for every component LibreHardwareMonitor can see, sampled over time.
/// CPU, GPU load is measured alongside, so readings are judged as idle or under load by what was actually running.
/// CPU and motherboard sensors need the signed PawnIO driver; this section only reads it, the window offers to install it.
/// </summary>
internal sealed partial class ThermalsCollector : Collector
{
    public override string Id => "thermals";

    public override string Title => "Temperatures, fans and power";

    public override string Summary => "CPU, GPU, drives, RAM and motherboard temperatures, fan speeds and power, judged against the measured load";

    public override TimeSpan Timeout(RunOptions options) => TimeSpan.FromSeconds(Math.Max(15, options.ThermalSeconds) + 90);

    private enum LoadLevel
    {
        Idle,
        Light,
        Load,
    }

    private sealed class Track
    {
        public required string Component { get; init; }

        public required HardwareType Kind { get; init; }

        public required string Sensor { get; init; }

        public required SensorType Type { get; init; }

        public float Now { get; set; } = float.NaN;

        public float Low { get; set; } = float.MaxValue;

        public float High { get; set; } = float.MinValue;

        public double Sum { get; set; }

        public int Samples { get; set; }

        public double Average => Samples == 0 ? 0 : Sum / Samples;

        public bool IsGpu => Kind is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware)
            {
                sub.Accept(this);
            }
        }

        public void VisitSensor(ISensor sensor)
        {
        }

        public void VisitParameter(IParameter parameter)
        {
        }
    }

    // Sensors that report a configured limit (NVMe warning/critical, DDR5 SPD alarm limits), not a reading.
    [GeneratedRegex(@"Limit|Threshold|^Warning Temperature$|^Critical Temperature$", RegexOptions.IgnoreCase)]
    private static partial Regex LimitSensor();

    // The power figures worth showing: whole-package or whole-card, not per core.
    [GeneratedRegex(@"^(CPU Package|Package|Total Power|GPU Package|GPU Power|Board Power|GPU Board Power|Total Board Power|Power Supply|Total|Input|Output)$", RegexOptions.IgnoreCase)]
    private static partial Regex MainPower();

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        var seconds = Math.Max(5, ctx.Options.ThermalSeconds);
        var pawnIo = PawnIo.IsInstalled();

        var tracks = new Dictionary<string, Track>();
        var log = new List<(DateTime Time, Dictionary<string, float> Values)>();
        var computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
            IsMemoryEnabled = true,
            IsControllerEnabled = true,
            IsPsuEnabled = true,
            IsBatteryEnabled = false,
            IsNetworkEnabled = false,
        };

        var watch = Stopwatch.StartNew();
        await Task.Run(() =>
        {
            computer.Open();
            try
            {
                var visitor = new UpdateVisitor();
                var interval = seconds > 120 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(1);
                var end = DateTime.UtcNow.AddSeconds(seconds);
                do
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    computer.Accept(visitor);
                    var values = new Dictionary<string, float>();
                    foreach (var hardware in computer.Hardware.SelectMany(h => h.SubHardware.Prepend(h)))
                    {
                        foreach (var sensor in hardware.Sensors.Where(x => x.SensorType is SensorType.Temperature or SensorType.Fan or SensorType.Power or SensorType.Load))
                        {
                            if (sensor.Value is not { } v || float.IsNaN(v) || !Plausible(sensor.SensorType, v))
                            {
                                continue;
                            }

                            var key = $"{hardware.Name}|{sensor.SensorType}|{sensor.Name}";
                            if (!tracks.TryGetValue(key, out var t))
                            {
                                var top = hardware.Parent ?? hardware;
                                tracks[key] = t = new Track { Component = hardware.Name, Kind = top.HardwareType, Sensor = sensor.Name, Type = sensor.SensorType };
                            }

                            t.Now = v;
                            t.Low = Math.Min(t.Low, v);
                            t.High = Math.Max(t.High, v);
                            t.Sum += v;
                            t.Samples++;
                            values[key] = v;
                        }
                    }

                    log.Add((DateTime.Now, values));
                    if (DateTime.UtcNow < end)
                    {
                        Task.Delay(interval, ctx.Token).Wait(ctx.Token);
                    }
                }
                while (DateTime.UtcNow < end);
            }
            finally
            {
                computer.Close();
            }
        });

        // What was the PC doing? Measured, not assumed from how long the sample was.
        var cpuLoad = tracks.Values.FirstOrDefault(t => t.Type == SensorType.Load && t.Kind == HardwareType.Cpu && t.Sensor.Equals("CPU Total", StringComparison.OrdinalIgnoreCase));
        var gpuLoad = tracks.Values
            .Where(t => t.Type == SensorType.Load && t.IsGpu && (t.Sensor.Equals("GPU Core", StringComparison.OrdinalIgnoreCase) || t.Sensor.Equals("D3D 3D", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => t.Average)
            .FirstOrDefault();
        var level = Classify(cpuLoad?.Average, gpuLoad?.Average);
        var loadText = string.Join(", ", new[]
        {
            cpuLoad is null ? null : $"CPU {cpuLoad.Average:0}% average (peak {cpuLoad.High:0}%)",
            gpuLoad is null ? null : $"GPU {gpuLoad.Average:0}% average (peak {gpuLoad.High:0}%)",
        }.Where(x => x is not null));
        var levelText = level switch
        {
            LoadLevel.Load => "under load",
            LoadLevel.Light => "at light load",
            _ => "near idle",
        };

        s.Text($"Sampled for {watch.Elapsed.TotalSeconds:0} s{(seconds >= 120 ? $" ({watch.Elapsed.TotalMinutes:0.#} min recording)" : string.Empty)}. "
            + (loadText.Length > 0 ? $"Load during the sample: {loadText}, so these readings are judged as {levelText}. " : "Load couldn't be measured, so readings are judged as near idle. ")
            + "Triage+ itself adds some CPU load while it collects. "
            + (level == LoadLevel.Load
                ? "Short samples catch temperatures still climbing; for sustained load, use the 10-minute recording."
                : "For load temperatures, tick the 10-minute recording and run a game or stress test while Triage+ collects."));

        var cpuTemps = tracks.Values.Any(t => t.Kind == HardwareType.Cpu && t.Type == SensorType.Temperature);
        if (!cpuTemps)
        {
            s.Text(pawnIo
                ? "PawnIO is installed but no CPU temperature was readable; this CPU may not be supported."
                : "No CPU temperature: CPU, motherboard and RAM temperatures need the PawnIO driver, which isn't installed. Install it from the Triage+ window (\"Install PawnIO\") or with: winget install namazso.PawnIO, then run Triage+ again.");
        }

        var allTemps = tracks.Values.Where(t => t.Type == SensorType.Temperature).ToList();
        var limits = allTemps.Where(t => LimitSensor().IsMatch(t.Sensor)).ToList();
        var temps = allTemps.Except(limits).OrderBy(t => Order(t.Kind)).ThenBy(t => t.Component).ThenByDescending(t => t.High).ToList();
        if (temps.Count == 0)
        {
            s.Text("No temperature sensors were readable.");
        }
        else
        {
            s.Heading("Temperatures");
            s.Table(
                ["Component", "Sensor", "Now", "Lowest", "Highest", "Average", "Result"],
                temps.Select(t =>
                {
                    var (verdict, _) = Judge(t, level, limits);
                    return new object?[] { t.Component, t.Sensor, $"{t.Now:0} °C", $"{t.Low:0} °C", $"{t.High:0} °C", $"{t.Average:0} °C", verdict };
                }));

            if (temps.Any(t => t.Kind is HardwareType.Motherboard or HardwareType.SuperIO))
            {
                s.Text("Motherboard sensor names come from the monitoring chip's generic layout and often don't match what the board's maker calls them (HWiNFO uses board-specific names), so they're only flagged when very hot.");
            }

            if (limits.Count > 0)
            {
                s.Text("Limits the devices report (not readings): " + string.Join("; ", limits.Select(l => $"{l.Component} {l.Sensor} {l.Now:0} °C")) + ".");
            }

            // One finding per component, naming its hottest flagged sensor, rather than one per sensor.
            var flagged = temps
                .Select(t => (Track: t, Result: Judge(t, level, limits)))
                .Where(x => x.Result.Verdict is "PROBLEM" or "CHECK")
                .GroupBy(x => x.Track.Component);
            foreach (var group in flagged)
            {
                var worst = group.OrderByDescending(x => x.Result.Verdict == "PROBLEM").ThenByDescending(x => x.Track.High).First();
                var others = group.Where(x => x.Track != worst.Track).Select(x => $"{x.Track.Sensor} {x.Track.High:0} °C").ToList();
                ctx.Finding(worst.Result.Verdict == "PROBLEM" ? Severity.Warning : Severity.Info, "Thermals",
                    $"{group.Key} reached {worst.Track.High:0} °C {levelText} ({worst.Track.Sensor})",
                    worst.Result.Advice + (others.Count > 0 ? $" Also: {string.Join(", ", others)}." : string.Empty));
            }
        }

        var fans = tracks.Values.Where(t => t.Type == SensorType.Fan).OrderBy(t => t.Component).ThenBy(t => t.Sensor).ToList();
        var spinning = fans.Where(f => f.High > 0).ToList();
        if (fans.Count > 0)
        {
            s.Heading("Fans");
            if (spinning.Count > 0)
            {
                s.Table(["Component", "Fan", "Now", "Lowest", "Highest"],
                    spinning.Select(f => new object?[] { f.Component, f.Sensor, $"{f.Now:0} RPM", $"{f.Low:0} RPM", $"{f.High:0} RPM" }));
            }

            var stopped = fans.Except(spinning).ToList();
            if (stopped.Count > 0)
            {
                s.Text("0 RPM the whole time (nothing connected, a pump or fan without a speed wire, or stopped by its fan curve): "
                    + string.Join(", ", stopped.Select(f => f.Sensor)) + ".");
            }

            var cpuFan = fans.FirstOrDefault(f => f.Sensor.Equals("CPU Fan", StringComparison.OrdinalIgnoreCase));
            if (cpuFan is { High: 0 } && !fans.Any(f => f.High > 0 && f.Sensor.Contains("Pump", StringComparison.OrdinalIgnoreCase)))
            {
                ctx.Finding(Severity.Info, "Thermals", "The CPU fan header reads 0 RPM",
                    "Fine if the cooler is plugged into another header or is an AIO pump; otherwise check the CPU cooler fan is connected and spinning.");
            }
        }

        var power = tracks.Values
            .Where(t => t.Type == SensorType.Power && (t.Kind is HardwareType.Cpu or HardwareType.Psu || t.IsGpu) && MainPower().IsMatch(t.Sensor))
            .OrderBy(t => Order(t.Kind))
            .ToList();
        if (power.Count > 0)
        {
            s.Heading("Power draw");
            s.Table(["Component", "Sensor", "Now", "Average", "Highest"], power.Select(p => new object?[] { p.Component, p.Sensor, $"{p.Now:0.#} W", $"{p.Average:0.#} W", $"{p.High:0.#} W" }));
        }

        ctx.WriteCsv("thermals.csv", ["Component", "Type", "Sensor", "Now", "Lowest", "Highest", "Average", "Samples"],
            tracks.Values.Select(t => new object?[] { t.Component, t.Type, t.Sensor, Math.Round(t.Now, 1), Math.Round(t.Low, 1), Math.Round(t.High, 1), Math.Round(t.Average, 1), t.Samples }));

        if (seconds >= 120 && log.Count > 1)
        {
            var keys = tracks.Keys.Where(k => tracks[k].Type is SensorType.Temperature or SensorType.Load && !LimitSensor().IsMatch(tracks[k].Sensor)).ToList();
            ctx.WriteCsv("thermals-log.csv", ["Time", .. keys.Select(k => $"{tracks[k].Component} {tracks[k].Sensor}{(tracks[k].Type == SensorType.Load ? " load %" : string.Empty)}")],
                log.Select(l => new object?[] { l.Time.ToString("HH:mm:ss") }.Concat(keys.Select(k => (object?)(l.Values.TryGetValue(k, out var v) ? Math.Round(v, 1) : null))).ToArray()));
        }
    }

    /// <summary>A game or benchmark shows up as GPU load; a render or stress test as CPU load.</summary>
    private static LoadLevel Classify(double? cpu, double? gpu) =>
        (gpu ?? 0) >= 40 || (cpu ?? 0) >= 50 ? LoadLevel.Load
        : (gpu ?? 0) >= 15 || (cpu ?? 0) >= 20 ? LoadLevel.Light
        : LoadLevel.Idle;

    private static bool Plausible(SensorType type, float v) => type switch
    {
        SensorType.Temperature => v is > 1 and < 125,
        SensorType.Fan => v is >= 0 and < 20000,
        SensorType.Load => v is >= 0 and <= 100,
        _ => v is >= 0 and < 2000,
    };

    private static int Order(HardwareType kind) => kind switch
    {
        HardwareType.Cpu => 0,
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => 1,
        HardwareType.Memory => 2,
        HardwareType.Storage => 3,
        HardwareType.Motherboard or HardwareType.SuperIO or HardwareType.EmbeddedController => 4,
        _ => 5,
    };

    /// <summary>
    /// Limits by component and by measured load. A hot idle points at cooling; the same number in a game can be normal.
    /// Drives are judged against their own reported warning and critical temperatures when they give them.
    /// </summary>
    private static (string Verdict, string? Advice) Judge(Track t, LoadLevel level, List<Track> limits)
    {
        var name = t.Sensor;
        var idle = level == LoadLevel.Idle;
        var light = level == LoadLevel.Light;
        var x3d = t.Component.Contains("X3D", StringComparison.OrdinalIgnoreCase);

        (double check, double problem, string advice) limit = t.Kind switch
        {
            HardwareType.Cpu => (idle ? 65 : light ? 75 : x3d ? 85 : 90, idle ? 80 : x3d ? 89 : 95,
                "Check the cooler is seated and its fan or pump is running, the thermal paste, case airflow and dust. Ryzen X3D chips throttle at 89 °C; most others at 95-100 °C."),
            _ when t.IsGpu && name.Contains("Hot", StringComparison.OrdinalIgnoreCase) => (idle ? 80 : 95, 105,
                "The GPU's hottest spot is high. A big gap between core and hot spot (over ~25 °C) usually means poor cooler contact or dried paste."),
            _ when t.IsGpu && name.Contains("Memory", StringComparison.OrdinalIgnoreCase) => (idle ? 80 : 95, 105,
                "The graphics memory is hot. Check case airflow and the card's fans; worn thermal pads are common on older cards."),
            _ when t.IsGpu => (idle ? 70 : 84, 90,
                "Check the GPU fans spin, clean the heatsink and improve case airflow. Many cards stop their fans at idle, so 50-65 °C idle is normal."),
            HardwareType.Storage => DriveLimits(t, limits),
            HardwareType.Memory => (70, 85, "The RAM is hot. Check airflow over the DIMMs, especially with XMP/EXPO overclocks."),
            _ => (85, 95, "A board sensor is very hot (VRM, chipset or similar). Check case airflow around the CPU socket and chipset."),
        };

        return t.High >= limit.problem ? ("PROBLEM", limit.advice)
            : t.High >= limit.check ? ("CHECK", limit.advice)
            : ("OK", null);
    }

    private static (double, double, string) DriveLimits(Track t, List<Track> limits)
    {
        const string advice = "The drive is near the temperature where it slows itself down. Add airflow or a heatsink; NVMe drives under a GPU often run hot.";
        var warning = limits.FirstOrDefault(l => l.Component == t.Component && l.Sensor.Equals("Warning Temperature", StringComparison.OrdinalIgnoreCase))?.Now;
        var critical = limits.FirstOrDefault(l => l.Component == t.Component && l.Sensor.Equals("Critical Temperature", StringComparison.OrdinalIgnoreCase))?.Now;
        return warning is > 50 and < 100
            ? (warning.Value - 5, critical is > 50 and < 110 ? critical.Value : warning.Value + 5, advice + $" Its own warning point is {warning:0} °C.")
            : (70, 80, advice);
    }
}

using System.Diagnostics;
using LibreHardwareMonitor.Hardware;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

/// <summary>
/// Temperatures, fans and power for every component LibreHardwareMonitor can see, sampled over time.
/// CPU and motherboard sensors need the signed PawnIO driver; Triage+ uses it if it's installed but never installs it.
/// </summary>
internal sealed class ThermalsCollector : Collector
{
    public override string Id => "thermals";

    public override string Title => "Temperatures, fans and power";

    public override string Summary => "CPU, GPU, drives, RAM and motherboard temperatures, fan speeds and power, sampled over time";

    public override TimeSpan Timeout(RunOptions options) => TimeSpan.FromSeconds(Math.Max(15, options.ThermalSeconds) + 90);

    private sealed class Track
    {
        public required string Component { get; init; }

        public required HardwareType Kind { get; init; }

        public required string Sensor { get; init; }

        public required SensorType Type { get; init; }

        public float Now { get; set; } = float.NaN;

        public float Low { get; set; } = float.MaxValue;

        public float High { get; set; } = float.MinValue;

        public int Samples { get; set; }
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

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        var seconds = Math.Max(5, ctx.Options.ThermalSeconds);
        var pawnIo = Native.Registry(@"SYSTEM\CurrentControlSet\Services\PawnIO", "ImagePath") is not null;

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
                        foreach (var sensor in hardware.Sensors.Where(x => x.SensorType is SensorType.Temperature or SensorType.Fan or SensorType.Power))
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

        var idle = seconds < 120;
        s.Text(idle
            ? $"Sampled for {watch.Elapsed.TotalSeconds:0} s with whatever was running. These are near-idle readings; for load temperatures, tick the long temperature recording and run a game or stress test while Triage+ collects."
            : $"Recorded for {watch.Elapsed.TotalMinutes:0.#} min. 'Highest' is the peak during the recording, so run the game or stress test the whole time.");

        var cpuTemps = tracks.Values.Any(t => t.Kind == HardwareType.Cpu && t.Type == SensorType.Temperature);
        if (!cpuTemps)
        {
            s.Text(pawnIo
                ? "PawnIO is installed but no CPU temperature was readable; this CPU may not be supported."
                : "No CPU temperature: CPU, motherboard and RAM temperatures need the PawnIO driver, which Triage+ doesn't install. Install it with: winget install namazso.PawnIO (signed; also used by LibreHardwareMonitor and Fan Control), then run Triage+ again.");
        }

        var temps = tracks.Values.Where(t => t.Type == SensorType.Temperature).OrderBy(t => Order(t.Kind)).ThenBy(t => t.Component).ThenByDescending(t => t.High).ToList();
        if (temps.Count == 0)
        {
            s.Text("No temperature sensors were readable.");
        }
        else
        {
            s.Heading("Temperatures");
            s.Table(
                ["Component", "Sensor", "Now", "Lowest", "Highest", "Result"],
                temps.Select(t =>
                {
                    var (verdict, _) = Judge(t, idle);
                    return new object?[] { t.Component, t.Sensor, $"{t.Now:0} °C", $"{t.Low:0} °C", $"{t.High:0} °C", verdict };
                }));

            foreach (var t in temps)
            {
                var (verdict, advice) = Judge(t, idle);
                if (verdict is "PROBLEM" or "CHECK")
                {
                    ctx.Finding(verdict == "PROBLEM" ? Severity.Warning : Severity.Info, "Thermals",
                        $"{t.Component} {t.Sensor} reached {t.High:0} °C{(idle ? " near idle" : string.Empty)}", advice);
                }
            }
        }

        var fans = tracks.Values.Where(t => t.Type == SensorType.Fan).OrderBy(t => t.Component).ThenBy(t => t.Sensor).ToList();
        if (fans.Count > 0)
        {
            s.Heading("Fans");
            s.Table(["Component", "Fan", "Now", "Lowest", "Highest"],
                fans.Select(f => new object?[] { f.Component, f.Sensor, $"{f.Now:0} RPM", $"{f.Low:0} RPM", $"{f.High:0} RPM" }));
        }

        var power = tracks.Values
            .Where(t => t.Type == SensorType.Power && (t.Kind is HardwareType.Cpu or HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel or HardwareType.Psu)
                && System.Text.RegularExpressions.Regex.IsMatch(t.Sensor, "Package|Total|Board|GPU Power|Core|Input|Output", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .OrderBy(t => Order(t.Kind))
            .ToList();
        if (power.Count > 0)
        {
            s.Heading("Power draw");
            s.Table(["Component", "Sensor", "Now", "Highest"], power.Select(p => new object?[] { p.Component, p.Sensor, $"{p.Now:0.#} W", $"{p.High:0.#} W" }));
        }

        ctx.WriteCsv("thermals.csv", ["Component", "Type", "Sensor", "Now", "Lowest", "Highest", "Samples"],
            tracks.Values.Select(t => new object?[] { t.Component, t.Type, t.Sensor, Math.Round(t.Now, 1), Math.Round(t.Low, 1), Math.Round(t.High, 1), t.Samples }));

        if (!idle && log.Count > 1)
        {
            var keys = tracks.Keys.Where(k => tracks[k].Type == SensorType.Temperature).ToList();
            ctx.WriteCsv("thermals-log.csv", ["Time", .. keys.Select(k => $"{tracks[k].Component} {tracks[k].Sensor}")],
                log.Select(l => new object?[] { l.Time.ToString("HH:mm:ss") }.Concat(keys.Select(k => (object?)(l.Values.TryGetValue(k, out var v) ? Math.Round(v, 1) : null))).ToArray()));
        }
    }

    private static bool Plausible(SensorType type, float v) => type switch
    {
        SensorType.Temperature => v is > 1 and < 125,
        SensorType.Fan => v is >= 0 and < 20000,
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

    /// <summary>Thresholds per component. Near-idle readings get lower limits: a hot idle points at cooling, not load.</summary>
    private static (string Verdict, string? Advice) Judge(Track t, bool idle)
    {
        var name = t.Sensor;
        (double check, double problem, string advice) limits = t.Kind switch
        {
            HardwareType.Cpu => (idle ? 75 : 88, 95,
                "Check the cooler is seated and its fan or pump is running, the thermal paste, case airflow and dust. Ryzen X3D chips throttle at 89 °C; most others at 95-100 °C."),
            HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel when name.Contains("Hot", StringComparison.OrdinalIgnoreCase) => (idle ? 85 : 95, 105,
                "The GPU's hottest spot is high. A big gap between core and hot spot (over ~20 °C) usually means poor cooler contact or dried paste."),
            HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel when name.Contains("Memory", StringComparison.OrdinalIgnoreCase) => (idle ? 85 : 95, 105,
                "The graphics memory is hot. Check case airflow and the card's fans; worn thermal pads are common on older cards."),
            HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => (idle ? 70 : 83, 90,
                "Check the GPU fans spin, clean the heatsink and improve case airflow. Some cards stop their fans at idle, which can read 50-60 °C and is normal."),
            HardwareType.Storage => (60, 75, "The drive is hot enough to slow itself down. Add airflow or a heatsink; NVMe drives under a GPU often run hot."),
            HardwareType.Memory => (idle ? 60 : 70, 85, "The RAM is hot. Check airflow over the DIMMs, especially with XMP/EXPO overclocks."),
            _ => (idle ? 70 : 80, 95, "A board sensor is hot (VRM, chipset or similar). Check case airflow, especially around the CPU socket."),
        };

        return t.High >= limits.problem ? ("PROBLEM", limits.advice)
            : t.High >= limits.check ? ("CHECK", limits.advice)
            : ("OK", null);
    }
}

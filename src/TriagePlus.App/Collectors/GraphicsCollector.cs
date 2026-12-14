using Microsoft.Win32;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class GraphicsCollector : Collector
{
    private const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public override string Id => "graphics";

    public override string Title => "Graphics and displays";

    public override string Summary => "Graphics cards, drivers, VRAM, monitors and connections, dxdiag";

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;

        ctx.Try("Graphics cards", () =>
        {
            var vram = VramByName();

            // Win32_VideoController's DriverDate swaps day and month on non-US locales, so take dates from the driver store.
            var driverDates = Wmi.TryQuery("SELECT DeviceName, DriverDate FROM Win32_PnPSignedDriver WHERE DeviceClass = 'DISPLAY'", Wmi.Cimv2, out _)
                .Where(d => d.Str("DeviceName") is not null && d.Date("DriverDate") is not null)
                .GroupBy(d => d.Str("DeviceName")!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Date("DriverDate")!.Value, StringComparer.OrdinalIgnoreCase);
            DateTime? DriverDate(System.Management.ManagementBaseObject g) =>
                driverDates.TryGetValue(g.Str("Name") ?? "?", out var d) ? d : g.Date("DriverDate");
            List<DisplayInfo>? displays = null;
            try
            {
                displays = Displays.Read();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }

            var gpus = Wmi.Query("SELECT Name, AdapterCompatibility, DriverVersion, DriverDate, VideoProcessor, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate, Status, ConfigManagerErrorCode, AdapterRAM FROM Win32_VideoController");
            s.Heading("Graphics cards");
            s.Table(
                ["Name", "Maker", "Driver version", "Driver date", "VRAM", "Displays driven", "Status"],
                gpus.Select(g =>
                {
                    var name = g.Str("Name") ?? "?";
                    var memory = vram.TryGetValue(name, out var bytes) ? bytes : g.Long("AdapterRAM") ?? 0;
                    // Win32_VideoController copies the main display's mode onto every adapter, so ask which displays each one drives.
                    var mode = displays is null
                        ? (g.Int("CurrentHorizontalResolution") is > 0 ? $"{g.Int("CurrentHorizontalResolution")}x{g.Int("CurrentVerticalResolution")} @ {g.Int("CurrentRefreshRate")} Hz" : null)
                        : string.Join("; ", displays.Where(d => d.Adapter.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(d => $"{d.Width}x{d.Height} @ {d.Hz} Hz")) is { Length: > 0 } m ? m : "No display";
                    var code = g.Int("ConfigManagerErrorCode") ?? 0;
                    return new object?[]
                    {
                        name, g.Str("AdapterCompatibility"), g.Str("DriverVersion"), DriverDate(g)?.ToString("yyyy-MM-dd"),
                        memory > 0 ? Format.Bytes(memory) : null, mode, code == 0 ? g.Str("Status") : DeviceErrors.Describe(code),
                    };
                }));

            foreach (var g in gpus)
            {
                var name = g.Str("Name") ?? string.Empty;
                if (name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) || name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Finding(Severity.Warning, "Graphics", "No proper graphics driver installed",
                        $"\"{name}\" is Windows' fallback driver: no acceleration, wrong resolutions, poor video playback. Install the GPU maker's driver.");
                }
                else if (DriverDate(g) is { } date && date < DateTime.Now.AddYears(-2) && date.Year > 2000
                         && (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                             || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || name.Contains("Intel", StringComparison.OrdinalIgnoreCase)))
                {
                    ctx.Finding(Severity.Info, "Graphics", $"{name} driver is old", $"Driver dated {date:yyyy-MM-dd}. Old graphics drivers are a common cause of freezes and display crashes.");
                }
            }
        });

        ctx.Try("Monitors", () =>
        {
            var ids = Wmi.TryQuery("SELECT InstanceName, ManufacturerName, UserFriendlyName, SerialNumberID, YearOfManufacture, Active FROM WmiMonitorID", Wmi.RootWmi, out var error);
            if (error is not null)
            {
                s.Note($"Monitors: {error}");
                return;
            }

            var sizes = Wmi.TryQuery("SELECT InstanceName, MaxHorizontalImageSize, MaxVerticalImageSize FROM WmiMonitorBasicDisplayParams", Wmi.RootWmi, out _)
                .ToDictionary(m => m.Str("InstanceName") ?? "?", m => m);
            var connections = Wmi.TryQuery("SELECT InstanceName, VideoOutputTechnology FROM WmiMonitorConnectionParams", Wmi.RootWmi, out _)
                .ToDictionary(m => m.Str("InstanceName") ?? "?", m => m);

            s.Heading("Monitors");
            s.Table(
                ["Monitor", "Maker code", "Size", "Connection", "Year made", "Serial"],
                ids.Select(m =>
                {
                    var key = m.Str("InstanceName") ?? "?";
                    string? size = null;
                    if (sizes.TryGetValue(key, out var sz) && sz.Int("MaxHorizontalImageSize") is int w and > 0 && sz.Int("MaxVerticalImageSize") is int h and > 0)
                    {
                        size = $"{Math.Sqrt((w * w) + (h * h)) / 2.54:0.#}\"";
                    }

                    var connection = connections.TryGetValue(key, out var c) && c.Long("VideoOutputTechnology") is { } tech
                        ? WindowsNames.VideoOutput(tech)
                        : null;
                    return new object?[]
                    {
                        m.Chars("UserFriendlyName") ?? "(unnamed)", m.Chars("ManufacturerName"), size, connection,
                        m.Int("YearOfManufacture") is int y and > 0 ? y : null, m.Chars("SerialNumberID"),
                    };
                }));
        });

        if (ctx.Options.Dxdiag)
        {
            await ctx.TryAsync("dxdiag", async () =>
            {
                var path = ctx.RawPath("dxdiag.txt");
                var result = await ctx.RunAsync("dxdiag.exe", $"/t \"{path}\"", TimeSpan.FromSeconds(120));

                // dxdiag can hand off and return before the file is complete, so wait for it to settle.
                long lastSize = -1;
                for (var i = 0; i < 60 && !ctx.Token.IsCancellationRequested; i++)
                {
                    var size = File.Exists(path) ? new FileInfo(path).Length : 0;
                    if (size > 0 && size == lastSize)
                    {
                        break;
                    }

                    lastSize = size;
                    await Task.Delay(1000, ctx.Token);
                }

                if (!File.Exists(path))
                {
                    s.Note($"dxdiag didn't produce a report. {Format.OneLine(result.Output, 200)}");
                    return;
                }

                // The "DxDiag Notes" block has one line per tab, e.g. "Display Tab 1: No problems found."
                var notes = File.ReadLines(path)
                    .Select(l => System.Text.RegularExpressions.Regex.Match(l.Trim(), @"^((Display|Render|Sound|Input) Tab( \d+)?):\s*(.+)$"))
                    .Where(m => m.Success && !m.Groups[4].Value.StartsWith("No problems found", StringComparison.OrdinalIgnoreCase))
                    .Select(m => $"{m.Groups[1].Value}: {m.Groups[4].Value}")
                    .Distinct()
                    .ToList();
                s.Fields(("dxdiag", notes.Count == 0 ? "Full report saved to raw/dxdiag.txt; it noted no problems." : "Full report saved to raw/dxdiag.txt."));
                if (notes.Count > 0)
                {
                    s.Text("Problems dxdiag noted:");
                    s.Code(string.Join('\n', notes), 20);
                }
            });
        }
    }

    /// <summary>Win32_VideoController caps memory at 4 GB, so read the real figure from the driver's registry key.</summary>
    private static Dictionary<string, long> VramByName()
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var display = root.OpenSubKey(DisplayClass);
        if (display is null)
        {
            return result;
        }

        foreach (var name in display.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
        {
            try
            {
                using var key = display.OpenSubKey(name);
                if (key?.GetValue("DriverDesc") is not string desc)
                {
                    continue;
                }

                var bytes = key.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long l => l,
                    byte[] { Length: 8 } b => BitConverter.ToInt64(b, 0),
                    _ => key.GetValue("HardwareInformation.MemorySize") switch
                    {
                        int i => (uint)i,
                        byte[] { Length: >= 4 } b => BitConverter.ToUInt32(b, 0),
                        _ => 0L,
                    },
                };

                if (bytes > 0)
                {
                    result[desc] = Math.Max(bytes, result.GetValueOrDefault(desc));
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                // Some driver keys are locked down; skip them.
            }
        }

        return result;
    }
}

using System.Management;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Health;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class StorageCollector : Collector
{
    /// <summary>SMART attributes worth showing in the report. All of them go to the raw CSV.</summary>
    private static readonly HashSet<int> KeyAttributes = [5, 9, 12, 177, 187, 188, 194, 196, 197, 198, 199, 231, 233, 241];

    public override string Id => "storage";

    public override string Title => "Storage";

    public override string Summary => "Drive health, SMART / NVMe wear and errors, temperatures, free space";

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        var disks = new List<DiskRow>();

        ctx.Try("Physical disks", () =>
        {
            var physical = Wmi.Query("SELECT DeviceId, FriendlyName, SerialNumber, MediaType, BusType, Size, HealthStatus, OperationalStatus, FirmwareVersion FROM MSFT_PhysicalDisk", Wmi.Storage);
            var msftDisks = Wmi.TryQuery("SELECT Number, PartitionStyle, IsBoot, IsSystem FROM MSFT_Disk", Wmi.Storage, out _)
                .ToDictionary(d => d.Int("Number")?.ToString() ?? "?", d => d);
            var counters = Wmi.TryQuery("SELECT DeviceId, Temperature, TemperatureMax, Wear, ReadErrorsTotal, ReadErrorsUncorrected, WriteErrorsTotal, WriteErrorsUncorrected, PowerOnHours FROM MSFT_StorageReliabilityCounter", Wmi.Storage, out var counterError)
                .GroupBy(c => c.Str("DeviceId") ?? "?")
                .ToDictionary(g => g.Key, g => g.First());
            if (counterError is not null)
            {
                s.Note($"Drive reliability counters: {counterError}");
            }

            foreach (var d in physical.OrderBy(d => d.Int("DeviceId") ?? 99))
            {
                var id = d.Str("DeviceId") ?? "?";
                msftDisks.TryGetValue(id, out var disk);
                counters.TryGetValue(id, out var counter);
                disks.Add(new DiskRow(
                    int.TryParse(id, out var n) ? n : -1,
                    d.Str("FriendlyName") ?? "Unknown disk",
                    d.Str("SerialNumber"),
                    d.Int("MediaType") ?? 0,
                    d.Int("BusType") ?? 0,
                    d.Long("Size") ?? 0,
                    d.Int("HealthStatus") ?? 5,
                    d.Get("OperationalStatus") is ushort[] ops ? string.Join(", ", ops.Select(OperationalStatus)) : null,
                    d.Str("FirmwareVersion"),
                    disk?.Bool("IsBoot") == true || disk?.Bool("IsSystem") == true,
                    disk is null ? null : StorageNames.PartitionStyle(disk.Int("PartitionStyle") ?? 0),
                    counter));
            }
        });

        // ATA SMART for SATA drives, joined to disk numbers through Win32_DiskDrive.
        var smart = new Dictionary<int, IReadOnlyList<SmartAttribute>>();
        var predictFail = new HashSet<int>();
        ctx.Try("SMART", () =>
        {
            var drives = Wmi.Query("SELECT Index, PNPDeviceID, Status FROM Win32_DiskDrive");
            int? IndexFor(string? instance) => instance is null
                ? null
                : drives.FirstOrDefault(dd => dd.Str("PNPDeviceID") is { } pnp && instance.StartsWith(pnp, StringComparison.OrdinalIgnoreCase))?.Int("Index");

            foreach (var dd in drives.Where(dd => string.Equals(dd.Str("Status"), "Pred Fail", StringComparison.OrdinalIgnoreCase)))
            {
                predictFail.Add(dd.Int("Index") ?? -1);
            }

            foreach (var status in Wmi.TryQuery("SELECT InstanceName, PredictFailure FROM MSStorageDriver_FailurePredictStatus", Wmi.RootWmi, out _))
            {
                if (status.Bool("PredictFailure") == true && IndexFor(status.Str("InstanceName")) is { } idx)
                {
                    predictFail.Add(idx);
                }
            }

            foreach (var data in Wmi.TryQuery("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData", Wmi.RootWmi, out _))
            {
                if (data.Get("VendorSpecific") is byte[] bytes && IndexFor(data.Str("InstanceName")) is { } idx)
                {
                    smart[idx] = SmartParser.Parse(bytes);
                }
            }
        });

        // Intel RST and some other drivers fake ATA SMART for NVMe drives. The real NVMe log is better, so drop it.
        foreach (var disk in disks.Where(d => d.Bus == 17))
        {
            smart.Remove(disk.Number);
        }

        var nvme = new Dictionary<int, NvmeHealth>();
        foreach (var disk in disks.Where(d => d.Bus == 17 && d.Number >= 0))
        {
            ctx.Try($"NVMe health for disk {disk.Number}", () =>
            {
                if (NvmeHealth.Parse(Native.ReadNvmeHealthLog(disk.Number)) is { } health)
                {
                    nvme[disk.Number] = health;
                }
            });
        }

        if (disks.Count > 0)
        {
            s.Heading("Physical disks");
            s.Table(
                ["Disk", "Model", "Type", "Size", "Health", "Status", "Windows disk", "Temp", "Life used", "Power-on hours", "Firmware", "Serial"],
                disks.Select(d =>
                {
                    nvme.TryGetValue(d.Number, out var n);
                    smart.TryGetValue(d.Number, out var attrs);
                    var temp = n?.TemperatureCelsius is > 0 ? n.TemperatureCelsius
                        : d.Counter?.Int("Temperature") is > 0 ? d.Counter.Int("Temperature")
                        : (int?)attrs?.FirstOrDefault(a => a.Id == 194)?.Raw;
                    var wear = n?.PercentageUsed ?? d.Counter?.Int("Wear");
                    var hours = n?.PowerOnHours ?? (ulong?)d.Counter?.Long("PowerOnHours") ?? (ulong?)attrs?.FirstOrDefault(a => a.Id == 9)?.Raw;
                    return new object?[]
                    {
                        d.Number,
                        d.Model,
                        $"{StorageNames.Media(d.Media)} {StorageNames.Bus(d.Bus)}",
                        Format.Bytes(d.Size),
                        StorageNames.Health(d.Health) + (predictFail.Contains(d.Number) ? ", SMART predicts failure" : string.Empty),
                        d.Operational,
                        d.IsWindowsDisk,
                        temp is > 0 ? $"{temp} °C" : null,
                        wear is { } w ? $"{w}%" : null,
                        hours,
                        d.Firmware,
                        d.Serial,
                    };
                }));
        }

        foreach (var d in disks)
        {
            var label = $"Disk {d.Number} ({d.Model})";
            if (d.Health == 2 || predictFail.Contains(d.Number))
            {
                ctx.Finding(Severity.Critical, "Storage", $"{label} is failing", $"Windows reports health \"{StorageNames.Health(d.Health)}\"{(predictFail.Contains(d.Number) ? " and SMART predicts failure" : string.Empty)}. Back up now.");
            }
            else if (d.Health == 1)
            {
                ctx.Finding(Severity.Warning, "Storage", $"{label} health warning", $"Windows reports health \"Warning\" ({d.Operational}).");
            }

            if (smart.TryGetValue(d.Number, out var attrs))
            {
                foreach (var f in Checks.Smart(label, attrs))
                {
                    ctx.Finding(f);
                }

                if (attrs.FirstOrDefault(a => a.Id == 194) is { Raw: > 0 } t)
                {
                    ctx.Finding(Checks.DriveTemperature(label, (int)t.Raw, d.Media == 4));
                }
            }

            if (nvme.TryGetValue(d.Number, out var n))
            {
                foreach (var f in Checks.Nvme(label, n))
                {
                    ctx.Finding(f);
                }

                ctx.Finding(Checks.DriveTemperature(label, n.TemperatureCelsius, true));
            }
            else if (d.Counter is { } c)
            {
                if (c.Int("Wear") is { } wear)
                {
                    ctx.Finding(Checks.Wear(label, wear));
                }

                if (c.Long("ReadErrorsUncorrected") is > 0 || c.Long("WriteErrorsUncorrected") is > 0)
                {
                    ctx.Finding(Severity.Warning, "Storage", $"{label} has uncorrected read/write errors",
                        $"Read {c.Long("ReadErrorsUncorrected")}, write {c.Long("WriteErrorsUncorrected")} uncorrected errors.");
                }

                if (c.Int("Temperature") is int temp and > 0 && !smart.ContainsKey(d.Number))
                {
                    ctx.Finding(Checks.DriveTemperature(label, temp, d.Media != 3));
                }
            }

            if (d.IsWindowsDisk && d.Media == 3)
            {
                ctx.Finding(Severity.Info, "Storage", "Windows is on a spinning hard drive", $"{label} is an HDD. Expect slow boots and general sluggishness; an SSD upgrade is the fix.");
            }
        }

        if (nvme.Count > 0)
        {
            s.Heading("NVMe health");
            s.Table(
                ["Disk", "Critical warning", "Temp", "Spare", "Life used", "Written", "Read", "Power-on hours", "Power cycles", "Unsafe shutdowns", "Media errors", "Error log entries"],
                nvme.OrderBy(kv => kv.Key).Select(kv =>
                {
                    var h = kv.Value;
                    var warnings = string.Join(", ", h.CriticalWarnings());
                    return new object?[]
                    {
                        kv.Key, warnings.Length == 0 ? "None" : warnings, $"{h.TemperatureCelsius} °C",
                        $"{h.AvailableSpare}% (threshold {h.AvailableSpareThreshold}%)", $"{h.PercentageUsed}%",
                        Format.Bytes(h.BytesWritten), Format.Bytes(h.BytesRead), h.PowerOnHours, h.PowerCycles,
                        h.UnsafeShutdowns, h.MediaErrors, h.ErrorLogEntries,
                    };
                }));
        }

        if (smart.Count > 0)
        {
            s.Heading("SMART attributes (SATA drives)");
            s.Table(
                ["Disk", "ID", "Attribute", "Current", "Worst", "Raw"],
                smart.OrderBy(kv => kv.Key)
                    .SelectMany(kv => kv.Value.Where(a => KeyAttributes.Contains(a.Id)).Select(a => new object?[] { kv.Key, a.Id, a.Name, a.Current, a.Worst, a.Raw })));
            ctx.WriteCsv("smart.csv", ["Disk", "ID", "Attribute", "Current", "Worst", "Raw"],
                smart.SelectMany(kv => kv.Value.Select(a => new object?[] { kv.Key, a.Id, a.Name, a.Current, a.Worst, a.Raw })));
        }

        var counterRows = disks.Where(d => d.Counter is not null).ToList();
        if (counterRows.Count > 0)
        {
            s.Heading("Windows reliability counters");
            s.Table(
                ["Disk", "Temp", "Max temp", "Read errors (total / uncorrected)", "Write errors (total / uncorrected)"],
                counterRows.Select(d =>
                {
                    var c = d.Counter!;
                    return new object?[]
                    {
                        d.Number,
                        c.Int("Temperature") is int t and > 0 ? $"{t} °C" : null,
                        c.Int("TemperatureMax") is int max and > 0 ? $"{max} °C" : null,
                        $"{c.Long("ReadErrorsTotal")} / {c.Long("ReadErrorsUncorrected")}",
                        $"{c.Long("WriteErrorsTotal")} / {c.Long("WriteErrorsUncorrected")}",
                    };
                }));
        }

        ctx.Try("Volumes", () =>
        {
            var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
            var dirty = Wmi.TryQuery("SELECT DriveLetter, DirtyBitSet FROM Win32_Volume WHERE DriveLetter IS NOT NULL", Wmi.Cimv2, out _)
                .Where(v => v.Bool("DirtyBitSet") == true)
                .Select(v => v.Str("DriveLetter"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var volumes = Wmi.Query("SELECT DeviceID, VolumeName, FileSystem, Size, FreeSpace, DriveType FROM Win32_LogicalDisk WHERE DriveType = 2 OR DriveType = 3");

            s.Heading("Volumes");
            s.Table(
                ["Drive", "Label", "File system", "Size", "Free", "Free %", "Type", "Needs chkdsk"],
                volumes.Select(v =>
                {
                    var size = v.Long("Size") ?? 0;
                    var free = v.Long("FreeSpace") ?? 0;
                    return new object?[]
                    {
                        v.Str("DeviceID"), v.Str("VolumeName"), v.Str("FileSystem"), Format.Bytes(size), Format.Bytes(free),
                        size > 0 ? Format.Percent((double)free / size) : null,
                        v.Int("DriveType") == 2 ? "Removable" : "Local",
                        dirty.Contains(v.Str("DeviceID") ?? "?") ? "Yes (dirty bit set)" : "No",
                    };
                }));

            foreach (var v in volumes.Where(v => v.Int("DriveType") == 3))
            {
                var letter = v.Str("DeviceID") ?? "?";
                ctx.Finding(Checks.FreeSpace(letter, v.Long("Size") ?? 0, v.Long("FreeSpace") ?? 0, letter.Equals(systemDrive, StringComparison.OrdinalIgnoreCase)));
                if (dirty.Contains(letter))
                {
                    ctx.Finding(Severity.Warning, "Storage", $"{letter} is marked dirty", "Windows thinks the file system needs checking; chkdsk will run at the next boot.");
                }
            }
        });

        // TRIM keeps SSDs fast; tweak tools sometimes turn it off.
        var trim = await ctx.RunAsync("fsutil.exe", "behavior query DisableDeleteNotify", TimeSpan.FromSeconds(15));
        if (trim.Ok)
        {
            var off = System.Text.RegularExpressions.Regex.IsMatch(trim.Output, @"NTFS\s+DisableDeleteNotify\s*=\s*1");
            s.Text($"- SSD TRIM: {(off ? "Off" : "On")}");
            if (off)
            {
                ctx.Finding(Severity.Warning, "Storage", "SSD TRIM is turned off",
                    "SSDs slow down over time without it. Turn it back on: fsutil behavior set DisableDeleteNotify 0");
            }
        }
    }

    private static string OperationalStatus(ushort code) => code switch
    {
        2 => "OK",
        3 => "Degraded",
        5 => "Predictive failure",
        6 => "Error",
        10 => "Stopped",
        11 => "In service",
        13 => "Lost communication",
        0xD00D => "Transient error",
        0xD00E => "Abnormal latency",
        0xD011 => "Removing from pool",
        0xD012 => "Failed media",
        0xD013 => "Split",
        0xD014 => "Stale metadata",
        0xD016 => "IO error",
        0xD017 => "Unrecognised metadata",
        0xD01A => "Threshold exceeded",
        _ => $"Status {code}",
    };

    private sealed record DiskRow(
        int Number,
        string Model,
        string? Serial,
        int Media,
        int Bus,
        long Size,
        int Health,
        string? Operational,
        string? Firmware,
        bool IsWindowsDisk,
        string? PartitionStyle,
        ManagementBaseObject? Counter);
}

using TriagePlus.Core.Reporting;

namespace TriagePlus.Core.Health;

/// <summary>
/// The automatic checks behind the "Findings" list. Thresholds are deliberately conservative:
/// a finding should be worth a technician's attention, not noise.
/// </summary>
public static class Checks
{
    public static Finding? FreeSpace(string drive, double size, double free, bool isSystemDrive)
    {
        if (size <= 0)
        {
            return null;
        }

        var fraction = free / size;
        var label = isSystemDrive ? $"{drive} (Windows drive)" : drive;
        var detail = $"{Format.Bytes(free)} free of {Format.Bytes(size)} ({Format.Percent(fraction)}).";

        const double GB = 1024.0 * 1024 * 1024;
        if (isSystemDrive)
        {
            if (free < 5 * GB || fraction < 0.02)
            {
                return new Finding(Severity.Critical, "Storage", $"{label} is almost full",
                    detail + " Windows needs free space for updates, the page file and temp files.");
            }

            if (free < 20 * GB || fraction < 0.08)
            {
                return new Finding(Severity.Warning, "Storage", $"{label} is low on space", detail);
            }
        }
        else if (fraction < 0.05)
        {
            return new Finding(Severity.Warning, "Storage", $"{label} is nearly full", detail);
        }

        return null;
    }

    public static Finding? BatteryHealth(double designCapacity, double fullChargeCapacity, int? cycles)
    {
        if (designCapacity <= 0 || fullChargeCapacity <= 0)
        {
            return null;
        }

        var health = fullChargeCapacity / designCapacity;
        var detail = $"Holds {Format.Percent(health)} of its design capacity ({fullChargeCapacity:0} of {designCapacity:0} mWh)"
            + (cycles is > 0 ? $", {cycles} charge cycles." : ".");

        return health switch
        {
            < 0.6 => new Finding(Severity.Critical, "Battery", "Battery is badly worn", detail),
            < 0.8 => new Finding(Severity.Warning, "Battery", "Battery is worn (below 80% health)", detail),
            _ => null,
        };
    }

    public static IEnumerable<Finding> Smart(string disk, IReadOnlyList<SmartAttribute> attributes)
    {
        long Raw(int id) => attributes.FirstOrDefault(a => a.Id == id)?.Raw ?? 0;

        var reallocated = Raw(5);
        var pending = Raw(197);
        var uncorrectable = Raw(198);
        var crc = Raw(199);
        var reported = Raw(187);

        if (pending > 0 || uncorrectable > 0)
        {
            yield return new Finding(Severity.Critical, "Storage", $"{disk} has unreadable sectors",
                $"SMART: {pending} pending, {uncorrectable} uncorrectable sectors. Back up the data; the drive is likely failing.");
        }

        if (reallocated > 0)
        {
            yield return new Finding(reallocated >= 50 ? Severity.Critical : Severity.Warning, "Storage",
                $"{disk} has reallocated sectors", $"SMART attribute 5 = {reallocated}. The drive has already swapped out bad sectors.");
        }

        if (reported > 0)
        {
            yield return new Finding(Severity.Warning, "Storage", $"{disk} reported uncorrectable errors", $"SMART attribute 187 = {reported}.");
        }

        if (crc > 0)
        {
            yield return new Finding(Severity.Info, "Storage", $"{disk} has interface CRC errors",
                $"SMART attribute 199 = {crc}. This counter never resets; if it keeps rising, suspect the SATA cable or port.");
        }
    }

    public static IEnumerable<Finding> Nvme(string disk, NvmeHealth health)
    {
        var warnings = health.CriticalWarnings().ToList();
        if (warnings.Count > 0)
        {
            yield return new Finding(Severity.Critical, "Storage", $"{disk} reports an NVMe critical warning", string.Join(", ", warnings) + ".");
        }

        if (health.MediaErrors > 0)
        {
            yield return new Finding(Severity.Critical, "Storage", $"{disk} has media errors",
                $"{health.MediaErrors} media and data integrity errors. Back up the data.");
        }

        if (health.AvailableSpareThreshold > 0 && health.AvailableSpare <= health.AvailableSpareThreshold)
        {
            yield return new Finding(Severity.Critical, "Storage", $"{disk} is out of spare blocks",
                $"Available spare {health.AvailableSpare}% (threshold {health.AvailableSpareThreshold}%).");
        }

        if (Wear(disk, health.PercentageUsed) is { } wear)
        {
            yield return wear;
        }

        if (health.CriticalTempMinutes > 0)
        {
            yield return new Finding(Severity.Warning, "Storage", $"{disk} has overheated",
                $"{health.CriticalTempMinutes} minutes above its critical temperature over its life.");
        }
    }

    public static Finding? Wear(string disk, int percentageUsed) => percentageUsed switch
    {
        >= 100 => new Finding(Severity.Critical, "Storage", $"{disk} is past its rated endurance", $"{percentageUsed}% of rated life used."),
        >= 80 => new Finding(Severity.Warning, "Storage", $"{disk} is near the end of its rated life", $"{percentageUsed}% of rated life used."),
        _ => null,
    };

    public static Finding? DriveTemperature(string disk, int celsius, bool isSsd) =>
        celsius >= (isSsd ? 70 : 55)
            ? new Finding(Severity.Warning, "Storage", $"{disk} is running hot", $"{celsius} °C right now.")
            : null;

    public static Finding? Uptime(TimeSpan uptime) =>
        uptime.TotalDays >= 14
            ? new Finding(Severity.Info, "System", $"No full restart for {(int)uptime.TotalDays} days",
                "Fast Startup means \"Shut down\" doesn't reset this; a Restart does. Long uptime can hide or cause problems.")
            : null;

    public static Finding? MemoryPressure(double totalBytes, double availableBytes)
    {
        if (totalBytes <= 0)
        {
            return null;
        }

        var used = 1 - (availableBytes / totalBytes);
        return used >= 0.9
            ? new Finding(Severity.Warning, "Memory", "Memory is nearly full right now",
                $"{Format.Percent(used)} of {Format.Bytes(totalBytes)} in use. Check the top processes, or the PC may need more RAM.")
            : null;
    }

    public static Finding? LowMemoryInstalled(double totalBytes) =>
        totalBytes > 0 && totalBytes < 7.5 * 1024 * 1024 * 1024
            ? new Finding(Severity.Info, "Memory", $"Only {Format.Bytes(totalBytes)} of RAM",
                "Windows 10/11 with a browser open regularly needs more than this, so slowness is expected.")
            : null;
}

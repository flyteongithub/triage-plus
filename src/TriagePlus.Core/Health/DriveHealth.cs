using System.Buffers.Binary;

namespace TriagePlus.Core.Health;

public sealed record SmartAttribute(int Id, string Name, int Current, int Worst, long Raw);

/// <summary>
/// Reads ATA SMART attributes from the 512-byte vendor data Windows exposes through
/// MSStorageDriver_FailurePredictData. Same data CrystalDiskInfo shows for SATA drives.
/// </summary>
public static class SmartParser
{
    private static readonly Dictionary<int, string> Names = new()
    {
        [1] = "Read error rate",
        [3] = "Spin-up time",
        [4] = "Start/stop count",
        [5] = "Reallocated sectors",
        [7] = "Seek error rate",
        [9] = "Power-on hours",
        [10] = "Spin retry count",
        [12] = "Power cycle count",
        [170] = "Available reserved space",
        [171] = "Program fail count",
        [172] = "Erase fail count",
        [173] = "Wear levelling count",
        [174] = "Unexpected power loss count",
        [177] = "Wear range delta / wear levelling",
        [180] = "Unused reserved blocks",
        [181] = "Program fail count",
        [182] = "Erase fail count",
        [183] = "Runtime bad blocks",
        [184] = "End-to-end errors",
        [187] = "Reported uncorrectable errors",
        [188] = "Command timeouts",
        [190] = "Airflow temperature",
        [192] = "Power-off retract count",
        [193] = "Load cycle count",
        [194] = "Temperature",
        [195] = "Hardware ECC recovered",
        [196] = "Reallocation events",
        [197] = "Current pending sectors",
        [198] = "Offline uncorrectable sectors",
        [199] = "UltraDMA CRC errors",
        [200] = "Write error rate",
        [231] = "SSD life left",
        [232] = "Available reserved space",
        [233] = "Media wearout indicator",
        [241] = "Total LBAs written",
        [242] = "Total LBAs read",
    };

    public static string NameOf(int id) => Names.TryGetValue(id, out var n) ? n : $"Attribute {id}";

    public static IReadOnlyList<SmartAttribute> Parse(ReadOnlySpan<byte> vendorSpecific)
    {
        var result = new List<SmartAttribute>();

        // Bytes 0-1 are the structure version, then 30 attributes of 12 bytes each.
        for (var i = 0; i < 30; i++)
        {
            var offset = 2 + (i * 12);
            if (offset + 12 > vendorSpecific.Length)
            {
                break;
            }

            var entry = vendorSpecific.Slice(offset, 12);
            int id = entry[0];
            if (id == 0)
            {
                continue;
            }

            long raw = 0;
            for (var b = 5; b >= 0; b--)
            {
                raw = (raw << 8) | entry[5 + b];
            }

            // Temperature attributes pack min/max into the upper bytes, so keep only the current value.
            if (id is 190 or 194)
            {
                raw &= 0xFF;
            }

            result.Add(new SmartAttribute(id, NameOf(id), entry[3], entry[4], raw));
        }

        return result;
    }
}

/// <summary>The NVMe SMART / health information log page (log identifier 02h).</summary>
public sealed record NvmeHealth(
    byte CriticalWarning,
    int TemperatureCelsius,
    int AvailableSpare,
    int AvailableSpareThreshold,
    int PercentageUsed,
    ulong DataUnitsRead,
    ulong DataUnitsWritten,
    ulong PowerCycles,
    ulong PowerOnHours,
    ulong UnsafeShutdowns,
    ulong MediaErrors,
    ulong ErrorLogEntries,
    uint WarningTempMinutes,
    uint CriticalTempMinutes)
{
    /// <summary>One data unit is 1,000 blocks of 512 bytes.</summary>
    public double BytesWritten => DataUnitsWritten * 512_000.0;

    public double BytesRead => DataUnitsRead * 512_000.0;

    public IEnumerable<string> CriticalWarnings()
    {
        if ((CriticalWarning & 0x01) != 0)
        {
            yield return "spare capacity below threshold";
        }

        if ((CriticalWarning & 0x02) != 0)
        {
            yield return "temperature out of range";
        }

        if ((CriticalWarning & 0x04) != 0)
        {
            yield return "reliability degraded by media errors";
        }

        if ((CriticalWarning & 0x08) != 0)
        {
            yield return "drive has switched to read-only";
        }

        if ((CriticalWarning & 0x10) != 0)
        {
            yield return "volatile memory backup failed";
        }
    }

    public static NvmeHealth? Parse(ReadOnlySpan<byte> log)
    {
        if (log.Length < 200)
        {
            return null;
        }

        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log.Slice(1, 2));
        return new NvmeHealth(
            log[0],
            kelvin == 0 ? 0 : kelvin - 273,
            log[3],
            log[4],
            log[5],
            U64(log, 32),
            U64(log, 48),
            U64(log, 112),
            U64(log, 128),
            U64(log, 144),
            U64(log, 160),
            U64(log, 176),
            BinaryPrimitives.ReadUInt32LittleEndian(log.Slice(192, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(log.Slice(196, 4)));
    }

    // 128-bit counters; the low 64 bits are plenty.
    private static ulong U64(ReadOnlySpan<byte> log, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(log.Slice(offset, 8));
}

/// <summary>Decodes SecurityCenter2's productState number for antivirus products.</summary>
public static class AvProductState
{
    public static (bool Enabled, bool UpToDate) Decode(long state) =>
        ((state & 0x1000) != 0, (state & 0x10) == 0);
}

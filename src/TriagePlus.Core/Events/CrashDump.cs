using System.Buffers.Binary;
using TriagePlus.Core.Lookups;

namespace TriagePlus.Core.Events;

/// <summary>Reads the stop code from a Windows crash dump header (minidump or MEMORY.DMP).</summary>
public static class CrashDump
{
    public const int HeaderBytes = 0x60;

    /// <summary>Returns "0x133 DPC_WATCHDOG_VIOLATION (0x0, 0x500, ...)" or null if it isn't a 64-bit dump.</summary>
    public static string? StopCode(ReadOnlySpan<byte> header)
    {
        // DUMP_HEADER64: "PAGE" "DU64", then the bugcheck code at 0x38 and four parameters from 0x40.
        if (header.Length < HeaderBytes || !header[..8].SequenceEqual("PAGEDU64"u8))
        {
            return null;
        }

        var code = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0x38, 4));
        var parameters = new string[4];
        for (var i = 0; i < 4; i++)
        {
            parameters[i] = $"0x{BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(0x40 + (i * 8), 8)):X}";
        }

        var name = BugChecks.Name(code);
        return $"0x{code:X}{(name.Length > 0 ? " " + name : string.Empty)} ({string.Join(", ", parameters)})";
    }
}

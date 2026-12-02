using System.Globalization;
using System.Text.RegularExpressions;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.Core.Events;

/// <summary>A kind of System log event that usually means something on its own.</summary>
/// <summary>One or more events of the same kind logged together.</summary>
public sealed record Incident(LogEvent First, EventRule Rule, int Count)
{
    public string Detail => Count > 1 ? $"{NotableEvents.Describe(First)} (logged {Count} times that minute)" : NotableEvents.Describe(First);
}

public sealed record EventRule(
    string Category,
    Severity Severity,
    string Meaning,
    string[] Providers,
    int[] Ids,
    int? MaxLevel = null)
{
    public bool Matches(LogEvent e) =>
        Providers.Contains(e.Provider, StringComparer.OrdinalIgnoreCase)
        && (Ids.Length == 0 || Ids.Contains(e.EventId))
        && (MaxLevel is null || (e.Level is >= 1 && e.Level <= MaxLevel));
}

public static partial class NotableEvents
{
    /// <summary>How far back crash, power and hardware events are read, whatever the event window is.</summary>
    public const int MinimumDays = 30;

    private static readonly string[] StorageControllers =
        ["storahci", "stornvme", "iaStorA", "iaStorAC", "iaStorAVC", "iaStorV", "iaStorVD", "secnvme", "amdsata"];

    /// <summary>Problem events. Order is the order categories appear in the report.</summary>
    public static readonly IReadOnlyList<EventRule> Problems =
    [
        new("Blue screen", Severity.Critical, "Windows crashed with a stop error (BSOD).",
            ["Microsoft-Windows-WER-SystemErrorReporting", "BugCheck"], [1001]),
        new("Unexpected shutdown", Severity.Warning, "Windows didn't shut down cleanly: power loss, a hard reset, a held power button or a crash that left no dump.",
            ["Microsoft-Windows-Kernel-Power"], [41]),
        new("Hardware error (WHEA)", Severity.Critical, "The CPU, memory, PCIe bus or chipset reported an uncorrected hardware error.",
            ["Microsoft-Windows-WHEA-Logger"], [], MaxLevel: 2),
        new("Hardware error (WHEA)", Severity.Warning, "The CPU, memory, PCIe bus or chipset reported a corrected hardware error.",
            ["Microsoft-Windows-WHEA-Logger"], [17, 19, 47]),
        new("Disk error", Severity.Critical, "A disk has a bad block.",
            ["disk"], [7]),
        new("Disk error", Severity.Warning, "Disk controller error or a paging read/write failed.",
            ["disk"], [11, 51]),
        new("Disk error", Severity.Warning, "Disk I/O had to be retried.",
            ["disk"], [153]),
        new("Disk error", Severity.Info, "A disk was removed without being ejected.",
            ["disk"], [157]),
        new("Storage controller reset", Severity.Warning, "The storage driver had to reset the disk or controller (often cabling, firmware or a failing drive).",
            StorageControllers, [129]),
        // Ntfs 98 is also logged at Information level to say a volume is healthy, so only count warnings and worse.
        new("File system error", Severity.Warning, "NTFS found corruption or couldn't write data.",
            ["Ntfs", "Microsoft-Windows-Ntfs"], [55, 98, 140], MaxLevel: 3),
        new("Display driver crash", Severity.Warning, "The graphics driver stopped responding and Windows restarted it (TDR).",
            ["Display"], [4101]),
        new("Display driver crash", Severity.Warning, "NVIDIA driver error.",
            ["nvlddmkm"], [13, 14, 153]),
        new("CPU throttled", Severity.Info, "Firmware limited the processor speed (heat, power limits or a weak charger).",
            ["Microsoft-Windows-Kernel-Processor-Power"], [37]),
        new("Low memory", Severity.Warning, "Windows ran low on memory and asked to close programs.",
            ["Microsoft-Windows-Resource-Exhaustion-Detector"], [2004]),
        new("Crash dump problem", Severity.Warning, "Windows couldn't set up or write a crash dump, so blue screens may leave no evidence.",
            ["volmgr"], [46, 161]),
        new("Memory test result", Severity.Info, "Result of a Windows Memory Diagnostic run.",
            ["Microsoft-Windows-MemoryDiagnostics-Results"], []),
    ];

    /// <summary>Boot, shutdown and sleep events for the power history timeline.</summary>
    public static readonly IReadOnlyList<EventRule> PowerHistory =
    [
        new("Started", Severity.Info, "Windows started.", ["Microsoft-Windows-Kernel-General"], [12]),
        new("Shut down", Severity.Info, "Windows shut down cleanly.", ["Microsoft-Windows-Kernel-General"], [13]),
        new("Restart/shutdown requested", Severity.Info, "A user or program asked for a restart or shutdown.", ["User32"], [1074]),
        new("Unexpected shutdown", Severity.Warning, "Did not shut down cleanly.", ["Microsoft-Windows-Kernel-Power"], [41]),
        new("Last seen running", Severity.Info, "When Windows was last alive before an unexpected shutdown.", ["EventLog"], [6008]),
        new("Sleep", Severity.Info, "Entered sleep or hibernate.", ["Microsoft-Windows-Kernel-Power"], [42]),
        new("Woke up", Severity.Info, "Woke from sleep.", ["Microsoft-Windows-Power-Troubleshooter"], [1]),
    ];

    public static EventRule? Classify(LogEvent e, IEnumerable<EventRule> rules) =>
        rules.FirstOrDefault(r => r.Matches(e));

    /// <summary>
    /// Folds bursts together: the same kind of event in the same minute is one incident.
    /// Firmware throttling, for example, logs one event per CPU core at every boot.
    /// Input and output are newest first.
    /// </summary>
    public static IReadOnlyList<Incident> Collapse(IEnumerable<(LogEvent Event, EventRule Rule)> events)
    {
        var result = new List<Incident>();
        foreach (var (e, rule) in events)
        {
            var last = result.Count > 0 ? result[^1] : null;
            if (last is not null
                && last.Rule == rule
                && last.First.Provider == e.Provider
                && last.First.EventId == e.EventId
                && Minute(last.First.Time) == Minute(e.Time))
            {
                result[^1] = last with { Count = last.Count + 1 };
            }
            else
            {
                result.Add(new Incident(e, rule, 1));
            }
        }

        return result;
    }

    private static DateTime Minute(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Kind);

    /// <summary>One-line description for the timeline, with the useful bits pulled out of the event.</summary>
    public static string Describe(LogEvent e)
    {
        if (e.Provider.Equals("Microsoft-Windows-Kernel-Power", StringComparison.OrdinalIgnoreCase) && e.EventId == 41)
        {
            var parts = new List<string> { "Kernel-Power 41" };
            if (e.Data.TryGetValue("BugcheckCode", out var code) && long.TryParse(code, out var c) && c != 0)
            {
                var hex = $"0x{c:X}";
                parts.Add($"bugcheck {hex} {BugChecks.Name(c)}".TrimEnd());
            }

            if (e.Data.TryGetValue("PowerButtonTimestamp", out var button) && button is not ("0" or ""))
            {
                parts.Add("power button was held");
            }

            if (e.Data.TryGetValue("SleepInProgress", out var sleep) && sleep is not ("0" or "" or "false"))
            {
                parts.Add("while going to or coming out of sleep");
            }

            if (parts.Count == 1)
            {
                parts.Add("no bugcheck, so Windows froze or lost power before it could log anything (holding the power button to force it off looks the same)");
            }

            return string.Join("; ", parts);
        }

        if (BugCheckFrom(e) is { } bugcheck)
        {
            return $"Stop code 0x{bugcheck:X} {BugChecks.Name(bugcheck)}. {Format.OneLine(e.Message, 260)}".Trim();
        }

        return Format.OneLine(e.Message, 300);
    }

    /// <summary>Pulls the stop code out of a "rebooted from a bugcheck" event.</summary>
    public static long? BugCheckFrom(LogEvent e)
    {
        if (e.EventId != 1001
            || !(e.Provider.Equals("Microsoft-Windows-WER-SystemErrorReporting", StringComparison.OrdinalIgnoreCase)
                 || e.Provider.Equals("BugCheck", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var source = e.Data.TryGetValue("param1", out var p1) && !string.IsNullOrWhiteSpace(p1) ? p1 : e.Message;
        return ParseHexCode(source);
    }

    public static long? ParseHexCode(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var match = HexCode().Match(text);
        return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)
            ? code
            : null;
    }

    [GeneratedRegex(@"0x([0-9a-fA-F]{1,16})")]
    private static partial Regex HexCode();
}

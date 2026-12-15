namespace TriagePlus.App.Collection;

/// <summary>A preset of what to collect, picked from the "Check type" list or with --profile.</summary>
internal sealed record Profile(string Id, string Name, string Description, IReadOnlySet<string> Sections, bool Dxdiag, string Prompt, int LatencySeconds = 0)
{
    /// <summary>Segoe Fluent / MDL2 icon for the check type card.</summary>
    public string Glyph { get; init; } = "\uE9D9";

    public string BestFor { get; init; } = string.Empty;

    /// <summary>Typical run time with default options, in minutes.</summary>
    public int Minutes { get; init; } = 3;

    /// <summary>How long to sample temperatures by default: a short snapshot, or a recording for the temperature check.</summary>
    public int ThermalSeconds { get; init; } = 15;

    public override string ToString() => Name;
}

internal static class Profiles
{
    // The prompt "Copy for AI" puts in front of the report. Shared rules first, then what each check type focuses on.
    private const string Rules =
        "You're helping a computer repair technician with a Windows PC. Below is a read-only diagnostic report collected by Triage+.\n\n"
        + "How to answer:\n"
        + "- Start with a one or two sentence verdict: is something wrong, and what matters most.\n"
        + "- If no symptoms were entered, treat it as a health check: say what needs action and what is fine. Don't invent a fault to explain.\n"
        + "- Group what you find as: Fix now, Worth doing, and Fine or ignore. Rank by impact on the reported symptoms (or on reliability if there are none).\n"
        + "- For every cause, quote the evidence (times, event IDs, stop codes, values) and say how confident you are. Keep fact and inference apart.\n"
        + "- Check that the evidence can explain the symptom: an event that happened 10 times in 10 days can't explain constant stutter; a fault on a device with nothing plugged in can't affect the user.\n"
        + "- Say what the report rules out, and where it can't tell (measured at idle, outside the event window, not run as admin).\n"
        + "- Give exact steps: commands, settings paths and what to look for after. One change at a time where testing matters, with how to test.\n"
        + "- Treat these as normal background noise unless the symptoms point at them: DistributedCOM 10016/10010/10029, Windows Firewall 2042, Downloaded Maps Manager 7023, Perflib warnings, VSS errors during shutdown, and devices disabled on purpose (Code 22).\n"
        + "- The temperatures section states the CPU and GPU load measured while sampling and judges readings against it. A short sample can't show sustained-load temperatures; don't call cooling fine for gaming from an idle or 15-second sample. Missing CPU temperatures mean the PawnIO driver isn't installed, not a fault.\n"
        + "- If the PC runs a modified Windows (AtlasOS and similar) or tweak tools, say which findings may come from that, and don't assume the tool's documentation matches the installed version.\n"
        + "- Only ask for more information if it would change the answer, and say exactly what to collect.\n"
        + "- Be concise: short sections, tables where they help, no filler.\n\n";

    private const string GeneralPrompt =
        Rules + "Focus: crashes, freezes, errors, drive and hardware health, and anything the customer reported.\n\n";

    private const string GamingPrompt =
        Rules + "Focus: as a general check, plus the \"Stutter and lag checks\" section and its driver latency trace. Tie any performance or stutter complaint to specific settings, drivers or hardware states. "
        + "If the trace was taken at idle, say so and that it needs a run with the game open to judge stutter.\n\n";

    private const string StutterPrompt =
        Rules + "Focus: stutter, micro-stutter and lag on a gaming PC. Rank the settings, drivers, hardware states or background software most likely to cause it, "
        + "give the changes to make one at a time with how to test each, and say what to measure next if the report can't tell "
        + "(LatencyMon or the Triage+ latency trace with the game open, PresentMon or CapFrameX for frame times, HWiNFO for temperatures and clocks under load).\n\n";

    private const string ThermalPrompt =
        Rules + "Focus: temperatures and cooling. Say whether each component runs too hot for the load that was measured, how close it gets to throttling, "
        + "whether fans respond, and what to change (cooler mounting, paste, fan curves, airflow, dust), in order of likely impact. "
        + "If the load was too light to judge cooling, say so and how to re-test (the 10-minute recording with a game or stress test such as Cinebench, OCCT or FurMark).\n\n";

    private const string StoragePrompt =
        Rules + "Focus: drives and data. For each drive say whether it's healthy, wearing or failing, with the SMART or NVMe values and disk or file system events that show it. "
        + "Say whether the data is at risk and whether to back up or clone first, what to replace, and what else could cause the symptoms (cable, port, controller driver, full drive, TRIM off, heat).\n\n";

    public static Profile General { get; } = new(
        "general",
        "General PC check",
        "Crashes, freezes, errors, drive and battery health, temperatures, security and scam checks. Everything except the gaming stutter checks.",
        Collectors().Where(id => id != "stutter").ToHashSet(),
        Dxdiag: true,
        GeneralPrompt)
    {
        Glyph = "\uE9D9",
        BestFor = "Customer PCs and laptops, health checks",
        Minutes = 3,
    };

    public static Profile Gaming { get; } = new(
        "gaming",
        "Gaming PC (general + stutter)",
        "The full general check plus about 50 stutter and lag checks and a 60-second driver latency test.",
        Collectors().ToHashSet(),
        Dxdiag: true,
        GamingPrompt,
        LatencySeconds: 60)
    {
        Glyph = "\uE7FC",
        BestFor = "Gaming PCs, new builds before handover",
        Minutes = 4,
    };

    public static Profile Stutter { get; } = new(
        "stutter",
        "Stutter check only",
        "Just the stutter and lag checks with system, graphics and temperature basics. Run it with the game closed, or open for the latency test.",
        new HashSet<string> { "system", "graphics", "thermals", "stutter" },
        Dxdiag: false,
        StutterPrompt,
        LatencySeconds: 60)
    {
        Glyph = "\uEC4A",
        BestFor = "Stutter, micro-stutter or lag complaints",
        Minutes = 2,
    };

    public static Profile Thermal { get; } = new(
        "thermal",
        "Temperature check",
        "Temperatures, fans and power for every component, recorded for 10 minutes. Start a game, benchmark or stress test after pressing Start. Untick the recording for a quick snapshot.",
        new HashSet<string> { "system", "thermals" },
        Dxdiag: false,
        ThermalPrompt)
    {
        Glyph = "\uE9CA",
        BestFor = "Overheating, throttling, loud fans, after a repaste",
        Minutes = 11,
        ThermalSeconds = 600,
    };

    public static Profile Storage { get; } = new(
        "storage",
        "Storage check",
        "Drive health (SMART and NVMe), disk and file system errors, crashes they cause, drive temperatures, free space and TRIM.",
        new HashSet<string> { "system", "storage", "thermals", "stability", "events", "health" },
        Dxdiag: false,
        StoragePrompt)
    {
        Glyph = "\uEDA2",
        BestFor = "Failing, slow or full drives, before data recovery or cloning",
        Minutes = 2,
    };

    public static IReadOnlyList<Profile> All { get; } = [Storage, General, Gaming, Stutter, Thermal];

    public static Profile? Find(string id) => All.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Collectors() => ReportRunner.All.Select(c => c.Id);
}

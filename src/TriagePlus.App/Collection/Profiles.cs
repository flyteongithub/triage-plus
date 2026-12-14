namespace TriagePlus.App.Collection;

/// <summary>A preset of what to collect, picked from the "Check type" list or with --profile.</summary>
internal sealed record Profile(string Id, string Name, string Description, IReadOnlySet<string> Sections, bool Dxdiag, string Prompt, int LatencySeconds = 0)
{
    public override string ToString() => Name;
}

internal static class Profiles
{
    private const string GeneralPrompt =
        "You're helping a computer repair technician diagnose a Windows PC. Below is a diagnostic report collected from it by Triage+. "
        + "Using the reported symptoms and the evidence, give: 1) the most likely causes, ranked, with the specific evidence for each (quote times, event IDs, stop codes, values); "
        + "2) anything in the report that rules causes out; 3) the next diagnostic steps or tests to confirm, in order; 4) the likely fix. "
        + "Say plainly where the evidence is thin, and ask for anything else you need from the PC.\n\n";

    private const string StutterPrompt =
        "You're helping a PC technician fix stutter, micro-stutter or lag on a Windows gaming PC. Below is a Triage+ report focused on stutter and lag. "
        + "Using the reported symptoms and the evidence, give: 1) the settings, hardware states or background software most likely causing it, ranked, with the specific evidence for each; "
        + "2) what is fine and can be ruled out; 3) the exact changes to make, in order, one at a time, with how to test after each; "
        + "4) what to measure next if the report can't tell (for example LatencyMon for driver latency, PresentMon or CapFrameX for frame times, HWiNFO for temperatures and clocks under load). "
        + "Say plainly where the evidence is thin.\n\n";

    public static Profile General { get; } = new(
        "general",
        "General PC check",
        "Customer PCs: crashes, errors, drive health, logs. Everything except the gaming stutter checks.",
        Collectors().Where(id => id != "stutter").ToHashSet(),
        Dxdiag: true,
        GeneralPrompt);

    public static Profile Gaming { get; } = new(
        "gaming",
        "Gaming PC (general + stutter)",
        "The full general check plus the stutter and lag checks.",
        Collectors().ToHashSet(),
        Dxdiag: true,
        GeneralPrompt.TrimEnd() + " This is a gaming PC: also go through the \"Stutter and lag checks\" section, including the driver latency trace, and tie any performance or stutter complaint to specific settings, drivers or hardware states.\n\n",
        LatencySeconds: 60);

    public static Profile Stutter { get; } = new(
        "stutter",
        "Stutter check only",
        "Quick: just the stutter and lag checks, with the system and graphics basics.",
        new HashSet<string> { "system", "graphics", "stutter" },
        Dxdiag: false,
        StutterPrompt,
        LatencySeconds: 60);

    public static IReadOnlyList<Profile> All { get; } = [General, Gaming, Stutter];

    public static Profile? Find(string id) => All.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Collectors() => ReportRunner.All.Select(c => c.Id);
}

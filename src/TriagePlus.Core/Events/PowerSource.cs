namespace TriagePlus.Core.Events;

/// <summary>A "Power source change" event (Kernel-Power 105): charger plugged in or pulled out.</summary>
public sealed record PowerChange(DateTime Time, bool OnAc, int? Percent);

public static class PowerSource
{
    /// <summary>Reads Kernel-Power 105's EventData. Null if the event doesn't carry an AC state.</summary>
    public static PowerChange? FromEvent(LogEvent e)
    {
        if (!e.Data.TryGetValue("AcOnline", out var ac) || !bool.TryParse(ac, out var onAc))
        {
            return null;
        }

        int? percent = null;
        if (e.Data.TryGetValue("RemainingCapacity", out var r) && long.TryParse(r, out var remaining)
            && e.Data.TryGetValue("FullChargeCapacity", out var f) && long.TryParse(f, out var full) && full > 0)
        {
            percent = (int)Math.Clamp(Math.Round(100.0 * remaining / full), 0, 100);
        }

        return new PowerChange(e.Time, onAc, percent);
    }

    /// <summary>The last power state Windows logged before a moment (e.g. before the boot that followed a crash).</summary>
    public static PowerChange? LastBefore(IEnumerable<PowerChange> changes, DateTime moment) =>
        changes.Where(c => c.Time < moment).MaxBy(c => c.Time);

    /// <summary>
    /// Times the PC dropped to battery while plugged in and came back within <paramref name="maxSeconds"/>:
    /// a loose cable or a charger that keeps renegotiating.
    /// </summary>
    public static IReadOnlyList<PowerChange> Blips(IEnumerable<PowerChange> changes, int maxSeconds = 60)
    {
        var ordered = changes.OrderBy(c => c.Time).ToList();
        var blips = new List<PowerChange>();
        for (var i = 1; i < ordered.Count - 1; i++)
        {
            if (ordered[i - 1].OnAc && !ordered[i].OnAc && ordered[i + 1].OnAc
                && (ordered[i + 1].Time - ordered[i].Time).TotalSeconds <= maxSeconds)
            {
                blips.Add(ordered[i]);
            }
        }

        return blips;
    }
}

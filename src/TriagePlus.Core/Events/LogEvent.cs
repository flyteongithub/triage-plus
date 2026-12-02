namespace TriagePlus.Core.Events;

/// <summary>One event read from a Windows event log, flattened to what the report needs.</summary>
public sealed record LogEvent(
    string Log,
    DateTime Time,
    int Level,
    string Provider,
    int EventId,
    string? Message)
{
    /// <summary>Named EventData values (only filled for events we look at closely).</summary>
    public IReadOnlyDictionary<string, string> Data { get; init; } = new Dictionary<string, string>();

    public string LevelName => LevelText(Level);

    public static string LevelText(int level) => level switch
    {
        1 => "Critical",
        2 => "Error",
        3 => "Warning",
        4 or 0 => "Information",
        5 => "Verbose",
        _ => $"Level {level}",
    };

    /// <summary>Lower is worse, matching the Windows level numbers (Critical = 1).</summary>
    public static int SeverityRank(int level) => level is >= 1 and <= 3 ? level : 9;
}

public sealed record EventGroup(
    string Log,
    string Provider,
    int EventId,
    int Level,
    int Count,
    DateTime First,
    DateTime Last,
    string? Message)
{
    public string LevelName => LogEvent.LevelText(Level);
}

public static class EventGrouper
{
    /// <summary>
    /// Folds repeats together so a driver that logged the same error 4,000 times takes one line.
    /// Worst level first, then the most frequent.
    /// </summary>
    public static IReadOnlyList<EventGroup> Group(IEnumerable<LogEvent> events) =>
        events
            .GroupBy(e => (e.Log, e.Provider, e.EventId, e.Level))
            .Select(g =>
            {
                var newest = g.MaxBy(e => e.Time)!;
                var message = g.OrderByDescending(e => e.Time)
                    .Select(e => e.Message)
                    .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));
                return new EventGroup(
                    g.Key.Log,
                    g.Key.Provider,
                    g.Key.EventId,
                    g.Key.Level,
                    g.Count(),
                    g.Min(e => e.Time),
                    newest.Time,
                    message);
            })
            .OrderBy(g => LogEvent.SeverityRank(g.Level))
            .ThenByDescending(g => g.Count)
            .ThenByDescending(g => g.Last)
            .ToList();
}

namespace TriagePlus.Core.Reporting;

public enum Severity
{
    Info,
    Warning,
    Critical,
}

/// <summary>Something an automatic check thinks a technician should look at.</summary>
public sealed record Finding(Severity Severity, string Area, string Title, string? Detail = null);

public abstract record Block;

public sealed record HeadingBlock(string Text) : Block;

public sealed record FieldsBlock(IReadOnlyList<KeyValuePair<string, string>> Fields) : Block;

public sealed record TableBlock(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    int TotalRows) : Block;

public sealed record TextBlock(string Text) : Block;

public sealed record CodeBlock(string Text) : Block;

/// <summary>A note about the collection itself, like "needs admin" or "timed out".</summary>
public sealed record NoteBlock(string Text) : Block;

public sealed class Section
{
    public Section(string id, string title)
    {
        Id = id;
        Title = title;
    }

    public string Id { get; }

    public string Title { get; }

    public List<Block> Blocks { get; } = [];

    public bool IsEmpty => Blocks.Count == 0;

    public Section Heading(string text)
    {
        Blocks.Add(new HeadingBlock(text));
        return this;
    }

    /// <summary>Adds "key: value" lines. Empty values are left out so the report stays short.</summary>
    public Section Fields(params (string Key, object? Value)[] fields)
    {
        var kept = new List<KeyValuePair<string, string>>();
        foreach (var (key, value) in fields)
        {
            var text = Format.Value(value);
            if (!string.IsNullOrWhiteSpace(text))
            {
                kept.Add(new(key, text));
            }
        }

        if (kept.Count > 0)
        {
            Blocks.Add(new FieldsBlock(kept));
        }

        return this;
    }

    /// <summary>Adds a table. Rows past <paramref name="maxRows"/> are counted but not shown.</summary>
    public Section Table(IReadOnlyList<string> columns, IEnumerable<object?[]> rows, int maxRows = int.MaxValue)
    {
        var all = rows.ToList();
        var shown = all.Take(maxRows)
            .Select(r => (IReadOnlyList<string>)r.Select(Format.Value).ToList())
            .ToList();
        Blocks.Add(new TableBlock(columns, shown, all.Count));
        return this;
    }

    public Section Text(string text)
    {
        Blocks.Add(new TextBlock(text));
        return this;
    }

    /// <summary>Adds tool output as a code block, trimmed to <paramref name="maxLines"/> non-empty lines.</summary>
    public Section Code(string text, int maxLines = 80)
    {
        var lines = text.Replace("\r", string.Empty).Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0)
            .ToList();
        var shown = string.Join('\n', lines.Take(maxLines));
        if (lines.Count > maxLines)
        {
            shown += $"\n... {lines.Count - maxLines} more lines";
        }

        if (shown.Length > 0)
        {
            Blocks.Add(new CodeBlock(shown));
        }

        return this;
    }

    public Section Note(string text)
    {
        Blocks.Add(new NoteBlock(text));
        return this;
    }
}

/// <summary>How one collector got on, for the "Collection notes" part of the report.</summary>
public sealed record CollectorOutcome(string Title, TimeSpan Elapsed, string Status, string? Detail);

public sealed class ReportDocument
{
    public required string ComputerName { get; init; }

    public required string ToolVersion { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public TimeSpan Duration { get; set; }

    public bool IsAdministrator { get; init; }

    public string? RunAs { get; init; }

    public int EventDays { get; init; }

    public string? Ticket { get; init; }

    public string? Technician { get; init; }

    public string? Symptoms { get; init; }

    /// <summary>Which profile was run, e.g. "General PC check".</summary>
    public string? CheckType { get; init; }

    public List<Finding> Findings { get; } = [];

    public List<Section> Sections { get; } = [];

    public List<CollectorOutcome> Outcomes { get; } = [];

    public List<string> RawFiles { get; } = [];
}

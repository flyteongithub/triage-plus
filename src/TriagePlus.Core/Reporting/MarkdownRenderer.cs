using System.Text;

namespace TriagePlus.Core.Reporting;

/// <summary>
/// Writes the report as Markdown. The layout is aimed at an AI model reading it first and a
/// person second: short context up top, automatic findings next, then the evidence.
/// </summary>
public static class MarkdownRenderer
{
    public const int MaxCellLength = 220;

    public static string Render(ReportDocument doc)
    {
        var sb = new StringBuilder(64 * 1024);

        sb.Append("# Triage+ diagnostic report: ").AppendLine(doc.ComputerName).AppendLine();

        var offset = doc.StartedAt.Offset;
        var zone = offset == TimeSpan.Zero ? "UTC+00:00" : $"UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset:hh\\:mm}";
        sb.AppendLine($"Collected by Triage+ {doc.ToolVersion} on {Format.Date(doc.StartedAt.DateTime)} (local time, {zone}) in {Format.Duration(doc.Duration)}.");
        sb.AppendLine($"Run as {doc.RunAs ?? "unknown user"}, {(doc.IsAdministrator ? "with" : "WITHOUT")} administrator rights. Collection is read-only; nothing on the PC was changed.");
        sb.AppendLine();
        sb.AppendLine("How to read this report: all times are the PC's local time. \"Findings\" are simple automatic checks, so treat them as leads rather than conclusions. "
            + $"Event log tables group repeated events (same log, source and ID) over the last {doc.EventDays} days and show a count, first and last time and the newest message. "
            + "Crash, power and hardware events cover a longer window. Every event and the full tool output are in the raw folder next to this file.");
        sb.AppendLine();

        sb.AppendLine("## Job").AppendLine();
        AppendField(sb, "Check type", doc.CheckType);
        AppendField(sb, "Ticket / reference", doc.Ticket);
        AppendField(sb, "Technician", doc.Technician);
        if (string.IsNullOrWhiteSpace(doc.Symptoms))
        {
            sb.AppendLine("- Reported symptoms: (none entered)");
        }
        else
        {
            sb.AppendLine("- Reported symptoms:").AppendLine();
            foreach (var line in doc.Symptoms.Trim().Replace("\r", string.Empty).Split('\n'))
            {
                sb.Append("  > ").AppendLine(line);
            }
        }

        sb.AppendLine();

        sb.AppendLine("## Findings").AppendLine();
        if (doc.Findings.Count == 0)
        {
            sb.AppendLine("No automatic check flagged anything. That does not rule out a fault, so read the sections below.");
        }
        else
        {
            var ordered = doc.Findings
                .OrderByDescending(f => f.Severity)
                .ToList();
            sb.AppendLine("| Severity | Area | Finding | Detail |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var f in ordered)
            {
                sb.Append("| ").Append(f.Severity.ToString().ToUpperInvariant())
                    .Append(" | ").Append(Cell(f.Area))
                    .Append(" | ").Append(Cell(f.Title))
                    .Append(" | ").Append(Cell(f.Detail ?? string.Empty, 400))
                    .AppendLine(" |");
            }
        }

        sb.AppendLine();

        foreach (var section in doc.Sections.Where(s => !s.IsEmpty))
        {
            sb.Append("## ").AppendLine(section.Title).AppendLine();
            foreach (var block in section.Blocks)
            {
                RenderBlock(sb, block);
            }
        }

        sb.AppendLine("## Collection notes").AppendLine();
        sb.AppendLine("| Part | Time | Result | Detail |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var o in doc.Outcomes)
        {
            sb.Append("| ").Append(Cell(o.Title))
                .Append(" | ").Append(Format.Duration(o.Elapsed))
                .Append(" | ").Append(Cell(o.Status))
                .Append(" | ").Append(Cell(o.Detail ?? string.Empty))
                .AppendLine(" |");
        }

        if (doc.RawFiles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Raw files saved next to this report: " + string.Join(", ", doc.RawFiles.Order().Select(f => $"`{f}`")) + ".");
        }

        // One line ending throughout, whatever the OS.
        return sb.ToString().Replace("\r\n", "\n");
    }

    internal static void RenderBlock(StringBuilder sb, Block block)
    {
        switch (block)
        {
            case HeadingBlock h:
                sb.Append("### ").AppendLine(h.Text).AppendLine();
                break;

            case FieldsBlock f:
                foreach (var (key, value) in f.Fields)
                {
                    AppendField(sb, key, value);
                }

                sb.AppendLine();
                break;

            case TableBlock t:
                if (t.Rows.Count == 0)
                {
                    sb.AppendLine("(none)").AppendLine();
                    break;
                }

                sb.Append("| ").AppendJoin(" | ", t.Columns.Select(c => Cell(c))).AppendLine(" |");
                sb.Append('|').AppendJoin('|', t.Columns.Select(_ => "---")).AppendLine("|");
                foreach (var row in t.Rows)
                {
                    sb.Append("| ");
                    for (var i = 0; i < t.Columns.Count; i++)
                    {
                        if (i > 0)
                        {
                            sb.Append(" | ");
                        }

                        sb.Append(i < row.Count ? Cell(row[i]) : string.Empty);
                    }

                    sb.AppendLine(" |");
                }

                if (t.TotalRows > t.Rows.Count)
                {
                    sb.AppendLine().AppendLine($"Showing {t.Rows.Count} of {t.TotalRows}.");
                }

                sb.AppendLine();
                break;

            case TextBlock x:
                sb.AppendLine(x.Text).AppendLine();
                break;

            case CodeBlock c:
                sb.AppendLine("```text").AppendLine(c.Text.Replace("```", "'''")).AppendLine("```").AppendLine();
                break;

            case NoteBlock n:
                sb.Append("> Note: ").AppendLine(Format.OneLine(n.Text, 600)).AppendLine();
                break;
        }
    }

    internal static string Cell(string text, int max = MaxCellLength) =>
        Format.OneLine(text, max).Replace("|", "\\|");

    private static void AppendField(StringBuilder sb, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            sb.Append("- ").Append(key).Append(": ").AppendLine(Format.OneLine(value, 1000));
        }
    }
}

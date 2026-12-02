using System.Collections;
using System.Globalization;
using System.Text;

namespace TriagePlus.Core;

public static class Format
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Turns any collected value into the text the report shows.</summary>
    public static string Value(object? value) => value switch
    {
        null => string.Empty,
        string s => s.Trim(),
        bool b => b ? "Yes" : "No",
        DateTime d => Date(d),
        DateTimeOffset d => Date(d.LocalDateTime),
        TimeSpan t => Duration(t),
        double d => d.ToString("0.##", Inv),
        float f => f.ToString("0.##", Inv),
        IFormattable f => f.ToString(null, Inv),
        IEnumerable e => string.Join(", ", e.Cast<object?>().Select(Value).Where(v => v.Length > 0)),
        _ => value.ToString()?.Trim() ?? string.Empty,
    };

    public static string Date(DateTime value) =>
        value == default ? string.Empty : value.ToString("yyyy-MM-dd HH:mm", Inv);

    /// <summary>Sizes the way Windows shows them: powers of 1024, labelled KB/MB/GB/TB.</summary>
    public static string Bytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var unit = 0;
        while (Math.Abs(bytes) >= 1024 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes.ToString("0", Inv)} B"
            : $"{bytes.ToString(bytes >= 100 ? "0" : "0.#", Inv)} {units[unit]}";
    }

    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = span.Negate();
        }

        if (span.TotalSeconds < 1)
        {
            return $"{span.TotalMilliseconds.ToString("0", Inv)} ms";
        }

        if (span.TotalMinutes < 1)
        {
            return $"{span.TotalSeconds.ToString("0.#", Inv)} s";
        }

        var parts = new List<string>();
        if (span.Days > 0)
        {
            parts.Add($"{span.Days}d");
        }

        if (span.Hours > 0)
        {
            parts.Add($"{span.Hours}h");
        }

        if (span.Minutes > 0 && span.Days == 0)
        {
            parts.Add($"{span.Minutes}m");
        }

        if (span.TotalMinutes < 10 && span.Seconds > 0)
        {
            parts.Add($"{span.Seconds}s");
        }

        return string.Join(' ', parts);
    }

    public static string Percent(double fraction) => $"{(fraction * 100).ToString("0", Inv)}%";

    /// <summary>Squashes an event message onto one line and cuts it to a sensible length.</summary>
    public static string OneLine(string? text, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(text.Length, maxLength + 1));
        var lastWasSpace = false;
        foreach (var c in text)
        {
            // Windows puts invisible left-to-right marks around dates in some messages.
            if (c is '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }

            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (!lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                }

                lastWasSpace = true;
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }

            if (sb.Length > maxLength)
            {
                break;
            }
        }

        var result = sb.ToString().TrimEnd();
        return result.Length > maxLength ? result[..(maxLength - 1)].TrimEnd() + "…" : result;
    }

    /// <summary>Safe file name part, e.g. for the computer name in the report folder.</summary>
    public static string FileSafe(string text)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat([' ', '\\', '/', ':']).ToHashSet();
        var safe = new string(text.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim('-', '.');
        return safe.Length == 0 ? "PC" : safe;
    }
}

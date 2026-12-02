using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;
using TriagePlus.Core.Events;

namespace TriagePlus.App.Windows;

internal static class EventLogs
{
    public static string Within(int days) =>
        $"TimeCreated[timediff(@SystemTime) <= {days * 86_400_000L}]";

    public static string ProblemsQuery(int days) =>
        $"*[System[(Level=1 or Level=2 or Level=3) and {Within(days)}]]";

    public static string ProviderQuery(string[] providers, int[] ids, int days)
    {
        var providerPart = string.Join(" or ", providers.Select(p => $"@Name='{p}'"));
        var idPart = ids.Length == 0 ? string.Empty : " and (" + string.Join(" or ", ids.Select(i => $"EventID={i}")) + ")";
        return $"*[System[Provider[{providerPart}]{idPart} and {Within(days)}]]";
    }

    public static bool Exists(string log)
    {
        try
        {
            using var config = new EventLogConfiguration(log);
            return config.IsEnabled;
        }
        catch (Exception ex) when (ex is EventLogNotFoundException or EventLogException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads events newest first.</summary>
    public static List<LogEvent> Read(
        string log,
        string xpath,
        int max,
        CancellationToken ct,
        bool messages = true,
        bool data = false)
    {
        var result = new List<LogEvent>();
        var query = new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true };
        using var reader = new EventLogReader(query) { BatchSize = 128 };

        while (result.Count < max)
        {
            ct.ThrowIfCancellationRequested();
            using var record = reader.ReadEvent();
            if (record is null)
            {
                break;
            }

            result.Add(Convert(record, log, messages, data));
        }

        return result;
    }

    private static LogEvent Convert(EventRecord record, string log, bool messages, bool data)
    {
        var values = data ? EventData(record) : new Dictionary<string, string>();
        return new LogEvent(
            ShortLogName(log),
            record.TimeCreated ?? DateTime.MinValue,
            record.Level ?? 0,
            record.ProviderName ?? "(unknown)",
            record.Id,
            messages ? Message(record, values) : null)
        {
            Data = values,
        };
    }

    private static string ShortLogName(string log)
    {
        var slash = log.IndexOf('/');
        var name = slash > 0 ? log[..slash] : log;
        return name.StartsWith("Microsoft-Windows-", StringComparison.Ordinal) ? name["Microsoft-Windows-".Length..] : name;
    }

    private static string? Message(EventRecord record, Dictionary<string, string> data)
    {
        try
        {
            var text = record.FormatDescription();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }
        catch (Exception ex) when (ex is EventLogException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Provider's message file is missing; fall back to the raw values below.
        }

        IEnumerable<string> raw = data.Count > 0
            ? data.Select(kv => $"{kv.Key}={kv.Value}")
            : record.Properties.Select(p => p.Value?.ToString() ?? string.Empty);
        var joined = string.Join("; ", raw.Where(v => v.Length > 0));
        return joined.Length == 0 ? null : $"(no message text) {joined}";
    }

    /// <summary>EventData values by name, or by position ("0", "1"...) when the provider doesn't name them.</summary>
    private static Dictionary<string, string> EventData(EventRecord record)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var xml = XDocument.Parse(record.ToXml());
            var container = xml.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "EventData")
                ?? xml.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "UserData")?.Elements().FirstOrDefault();
            if (container is null)
            {
                return values;
            }

            var index = 0;
            foreach (var element in container.Elements())
            {
                var name = element.Attribute("Name")?.Value;
                if (string.IsNullOrEmpty(name))
                {
                    name = element.Name.LocalName == "Data" ? index.ToString(CultureInfo.InvariantCulture) : element.Name.LocalName;
                }

                values.TryAdd(name, element.Value.Trim());
                index++;
            }
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or EventLogException)
        {
            // Leave whatever we have.
        }

        return values;
    }
}

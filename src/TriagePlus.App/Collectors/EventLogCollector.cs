using System.Globalization;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Events;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class EventLogCollector : Collector
{
    private const int MaxEventsPerLog = 4000;
    private const int GroupsShown = 40;
    private const string BootLog = "Microsoft-Windows-Diagnostics-Performance/Operational";

    public override string Id => "events";

    public override string Title => "Event logs";

    public override string Summary => "Errors and warnings from System, Application and Setup, boot times, .evtx exports";

    public override TimeSpan Timeout(RunOptions options) => TimeSpan.FromMinutes(5);

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        var days = ctx.Options.EventDays;
        s.Text($"Critical, Error and Warning events from the last {days} days, grouped. The newest {MaxEventsPerLog} per log are read; every one is in the raw CSV.");

        foreach (var log in new[] { "System", "Application" })
        {
            ctx.Try($"{log} log", () =>
            {
                var events = EventLogs.Read(log, EventLogs.ProblemsQuery(days), MaxEventsPerLog, ctx.Token);
                WriteCsv(ctx, $"events-{log.ToLowerInvariant()}.csv", events);
                var groups = EventGrouper.Group(events);

                s.Heading($"{log} log");
                s.Text($"{events.Count(e => e.Level == 1)} critical, {events.Count(e => e.Level == 2)} errors, {events.Count(e => e.Level == 3)} warnings ({groups.Count} distinct).");
                s.Table(
                    ["Level", "Source", "ID", "Count", "First", "Last", "Newest message"],
                    groups.Select(g => new object?[] { g.LevelName, g.Provider, g.EventId, g.Count, g.First, g.Last, Format.OneLine(g.Message, 220) }),
                    maxRows: GroupsShown);
            });
        }

        ctx.Try("Setup log", () =>
        {
            var events = EventLogs.Read("Setup", EventLogs.ProblemsQuery(Math.Max(days, 90)), 300, ctx.Token);
            if (events.Count > 0)
            {
                s.Heading("Setup log (Windows upgrades and feature installs, 90 days)");
                s.Table(
                    ["Level", "Source", "ID", "Count", "Last", "Newest message"],
                    EventGrouper.Group(events).Select(g => new object?[] { g.LevelName, g.Provider, g.EventId, g.Count, g.Last, Format.OneLine(g.Message, 220) }),
                    maxRows: 15);
            }
        });

        ctx.Try("Boot performance", () => BootPerformance(ctx, Math.Max(days, 30)));

        if (ctx.Options.ExportEvtx && ctx.IsAdmin)
        {
            var exported = new List<string>();
            var ms = Math.Max(days, NotableEvents.MinimumDays) * 86_400_000L;
            foreach (var (log, file, filtered) in new[]
            {
                ("System", "System.evtx", true),
                ("Application", "Application.evtx", true),
                ("Setup", "Setup.evtx", false),
                (BootLog, "Diagnostics-Performance.evtx", false),
            })
            {
                await ctx.TryAsync($"Export {log}", async () =>
                {
                    if (!EventLogs.Exists(log))
                    {
                        return;
                    }

                    var path = ctx.RawPath(Path.Combine("evtx", file));
                    var query = filtered ? $" /q:\"*[System[TimeCreated[timediff(@SystemTime) <= {ms}]]]\"" : string.Empty;
                    var result = await ctx.RunAsync("wevtutil.exe", $"epl \"{log}\" \"{path}\"{query} /ow:true", TimeSpan.FromMinutes(2));
                    if (!File.Exists(path))
                    {
                        throw new InvalidOperationException(Format.OneLine(result.Output, 200));
                    }

                    // Bundle the message text so the export reads properly in Event Viewer on another PC.
                    await ctx.RunAsync("wevtutil.exe", $"al \"{path}\" /l:{CultureInfo.InstalledUICulture.Name}", TimeSpan.FromMinutes(1));
                    exported.Add(file);
                });
            }

            if (exported.Count > 0)
            {
                s.Text($"Full logs exported to raw/evtx for Event Viewer: {string.Join(", ", exported)} (System and Application cover {Math.Max(days, NotableEvents.MinimumDays)} days).");
            }
        }
    }

    private static void BootPerformance(CollectorContext ctx, int days)
    {
        if (!EventLogs.Exists(BootLog))
        {
            return;
        }

        // The log is small and wraps, so read all of it rather than a time window.
        var events = EventLogs.Read(BootLog, "*[System[(EventID>=100 and EventID<=110)]]", 400, ctx.Token, messages: false, data: true);
        var boots = events.Where(e => e.EventId == 100).Take(10).ToList();
        if (events.Count == 0)
        {
            return;
        }

        static long Ms(LogEvent e, string key) =>
            e.Data.TryGetValue(key, out var v) && long.TryParse(v, out var ms) ? ms : 0;

        var s = ctx.Section;
        s.Heading("Boot performance (Windows' own measurements)");
        if (boots.Count == 0)
        {
            s.Text("No full-boot timings logged (normal with Fast Startup on).");
        }
        else
        {
            s.Table(
                ["Boot", "Total boot time", "Until desktop", "Desktop settling"],
                boots.Select(b => new object?[]
                {
                    b.Time,
                    Format.Duration(TimeSpan.FromMilliseconds(Ms(b, "BootTime"))),
                    Format.Duration(TimeSpan.FromMilliseconds(Ms(b, "MainPathBootTime"))),
                    Format.Duration(TimeSpan.FromMilliseconds(Ms(b, "BootPostBootTime"))),
                }));
        }

        // Events 101-110 name the apps, drivers and services that slowed a boot down.
        var slow = events
            .Where(e => e.EventId is >= 101 and <= 110)
            .Select(e => (Name: e.Data.GetValueOrDefault("FriendlyName") is { Length: > 0 } f ? f : e.Data.GetValueOrDefault("Name") ?? "?", Delay: Ms(e, "DegradationTime"), e.EventId))
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Count: g.Count(), Worst: g.Max(x => x.Delay)))
            .OrderByDescending(x => x.Worst)
            .ToList();
        if (slow.Count > 0)
        {
            s.Text("Things Windows says slowed boot down:");
            s.Table(["Item", "Times", "Worst delay"], slow.Select(x => new object?[] { x.Name, x.Count, Format.Duration(TimeSpan.FromMilliseconds(x.Worst)) }), maxRows: 15);
        }

        var average = boots.Count == 0 ? 0 : boots.Average(b => Ms(b, "BootTime"));
        if (average > 120_000)
        {
            ctx.Finding(Severity.Info, "Performance", "Slow boots", $"Average boot takes {Format.Duration(TimeSpan.FromMilliseconds(average))} over the last {boots.Count} boots.");
        }
    }

    private static void WriteCsv(CollectorContext ctx, string name, List<LogEvent> events) =>
        ctx.WriteCsv(name, ["Time", "Level", "Source", "EventId", "Message"],
            events.Select(e => new object?[] { e.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), e.LevelName, e.Provider, e.EventId, e.Message }));
}

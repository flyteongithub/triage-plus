using System.Text.RegularExpressions;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Events;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed partial class StabilityCollector : Collector
{
    public override string Id => "stability";

    public override string Title => "Crashes and stability";

    public override string Summary => "Blue screens, unexpected shutdowns, hardware (WHEA) and disk errors, app crashes, crash dumps, recent changes";

    public override Task CollectAsync(CollectorContext ctx)
    {
        var days = Math.Max(ctx.Options.EventDays, NotableEvents.MinimumDays);
        var s = ctx.Section;
        s.Text($"Covers the last {days} days.");

        var events = ReadSystemEvents(ctx, days);
        Problems(ctx, events, days);
        PowerAtCrashes(ctx, events, days);
        PowerHistory(ctx, events);
        CrashDumps(ctx);
        AppCrashes(ctx, days);
        Reliability(ctx, days);
        return Task.CompletedTask;
    }

    private static List<LogEvent> ReadSystemEvents(CollectorContext ctx, int days)
    {
        var events = new List<LogEvent>();
        var queries = NotableEvents.Problems.Concat(NotableEvents.PowerHistory)
            .GroupBy(r => string.Join('|', r.Providers.Order()))
            .Select(g => (Providers: g.First().Providers, Ids: g.Any(r => r.Ids.Length == 0) ? [] : g.SelectMany(r => r.Ids).Distinct().Order().ToArray()));

        foreach (var (providers, ids) in queries)
        {
            ctx.Try($"System log ({string.Join(", ", providers.Take(2))})", () =>
                events.AddRange(EventLogs.Read("System", EventLogs.ProviderQuery(providers, ids, days), 500, ctx.Token, messages: true, data: true)));
        }

        return events.OrderByDescending(e => e.Time).ToList();
    }

    private static void Problems(CollectorContext ctx, List<LogEvent> events, int days)
    {
        var s = ctx.Section;
        var problems = events
            .Select(e => (Event: e, Rule: NotableEvents.Classify(e, NotableEvents.Problems)))
            .Where(x => x.Rule is not null)
            .Select(x => (x.Event, Rule: x.Rule!))
            .ToList();
        var incidents = NotableEvents.Collapse(problems);

        ctx.WriteCsv("stability-events.csv", ["Time", "Problem", "Source", "EventId", "Message"],
            problems.Select(p => new object?[] { p.Event.Time.ToString("yyyy-MM-dd HH:mm:ss"), p.Rule.Category, p.Event.Provider, p.Event.EventId, p.Event.Message }));

        s.Heading("Problem summary");
        var categories = NotableEvents.Problems.Select(r => r.Category).Distinct().ToList();
        var byCategory = incidents.GroupBy(i => i.Rule.Category).OrderBy(g => categories.IndexOf(g.Key)).ToList();
        if (byCategory.Count == 0)
        {
            s.Text("No blue screens, unexpected shutdowns, hardware errors, disk errors or driver crashes were logged.");
        }
        else
        {
            s.Table(
                ["Problem", "Times", "First", "Last", "What it means"],
                byCategory.Select(g => new object?[] { g.Key, g.Count(), g.Last().First.Time, g.First().First.Time, g.First().Rule.Meaning }));
        }

        foreach (var g in byCategory)
        {
            var items = g.ToList();
            var severity = items.Max(i => i.Rule.Severity);
            var last = items[0].First;
            switch (g.Key)
            {
                case "Blue screen":
                    var codes = items.Select(i => NotableEvents.BugCheckFrom(i.First)).Where(c => c is not null)
                        .GroupBy(c => c!.Value)
                        .Select(c => $"0x{c.Key:X} {BugChecks.Name(c.Key)} ({c.Count()})".Replace("  ", " "));
                    ctx.Finding(Severity.Critical, "Stability", $"{items.Count} blue screen(s) in the last {days} days",
                        $"Stop codes: {string.Join(", ", codes)}. Last on {Format.Date(last.Time)}.");
                    break;

                case "Unexpected shutdown":
                    var withBugcheck = items.Count(i => i.First.Data.TryGetValue("BugcheckCode", out var c) && c is not ("0" or ""));
                    var button = items.Count(i => i.First.Data.TryGetValue("PowerButtonTimestamp", out var b) && b is not ("0" or ""));
                    var parts = new List<string>();
                    if (withBugcheck > 0)
                    {
                        parts.Add($"{withBugcheck} were blue screens");
                    }

                    if (button > 0)
                    {
                        parts.Add($"{button} logged a power button press");
                    }

                    parts.Add($"{items.Count - withBugcheck - button} left nothing: a hard freeze, power loss or forced power-off (holding the button isn't usually recorded)");
                    ctx.Finding(Severity.Warning, "Stability", $"{items.Count} unexpected shutdown(s) in the last {days} days",
                        $"{string.Join("; ", parts)}. First {Format.Date(items[^1].First.Time)}, last {Format.Date(last.Time)}.");
                    break;

                case "CPU throttled":
                    ctx.Finding(Severity.Info, "Stability", $"Firmware limited CPU speed on {items.Count} occasion(s)",
                        "Very common at boot on laptops and usually harmless. Worth a look only if slowness or heat is the complaint.");
                    break;

                case "Crash dump problem":
                    ctx.Finding(severity, "Stability", $"Windows couldn't set up crash dumps ({items.Count} time(s))",
                        "If this keeps happening, a blue screen may leave no dump to analyse. " + Format.OneLine(last.Message, 160));
                    break;

                default:
                    var title = g.Key == "Memory test result"
                        ? "Windows Memory Diagnostic has been run"
                        : $"{g.Key}: {items.Count} in the last {days} days";
                    ctx.Finding(severity, "Stability", title, $"{items[0].Rule.Meaning} Latest ({Format.Date(last.Time)}): {Format.OneLine(last.Message, 220)}");
                    break;
            }
        }

        var bluescreens = incidents.Where(i => i.Rule.Category == "Blue screen").ToList();
        if (bluescreens.Count > 0)
        {
            s.Heading("Blue screens");
            s.Table(
                ["Time", "Stop code", "Name", "Details"],
                bluescreens.Select(b =>
                {
                    var code = NotableEvents.BugCheckFrom(b.First);
                    return new object?[] { b.First.Time, code is null ? null : $"0x{code:X}", code is null ? null : BugChecks.Name(code.Value), Format.OneLine(b.First.Message, 260) };
                }));
        }

        if (incidents.Count > 0)
        {
            s.Heading("Problem timeline (newest first)");
            s.Table(
                ["Time", "Problem", "Source", "Details"],
                incidents.Select(i => new object?[] { i.First.Time, i.Rule.Category, $"{ShortProvider(i.First.Provider)} {i.First.EventId}", i.Detail }),
                maxRows: 60);
        }
    }

    /// <summary>
    /// Was it on the charger or on battery when each unexpected shutdown happened? Settles "is it the charger?"
    /// using Kernel-Power 105 (power source change), which laptops log on every plug and unplug.
    /// </summary>
    private static void PowerAtCrashes(CollectorContext ctx, List<LogEvent> events, int days)
    {
        var crashes = events
            .Where(e => e.EventId == 41 && e.Provider.Equals("Microsoft-Windows-Kernel-Power", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (crashes.Count == 0)
        {
            return;
        }

        List<PowerChange> changes = [];
        ctx.Try("Power source changes", () =>
            changes = EventLogs.Read("System", EventLogs.ProviderQuery(["Microsoft-Windows-Kernel-Power"], [105], days), 5000, ctx.Token, messages: false, data: true)
                .Select(PowerSource.FromEvent)
                .OfType<PowerChange>()
                .ToList());
        if (changes.Count == 0)
        {
            return; // Desktop, or nothing logged.
        }

        var boots = events
            .Where(e => e.EventId == 12 && e.Provider.Equals("Microsoft-Windows-Kernel-General", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Time)
            .ToList();

        // Kernel-Power 41 is written during the boot after the crash, so look at what was logged before that boot started.
        var rows = crashes.Select(kp41 =>
        {
            var bootStart = boots.Where(b => b <= kp41.Time).DefaultIfEmpty(kp41.Time).Max();
            var state = PowerSource.LastBefore(changes, bootStart);
            return (Crash: kp41, State: state);
        }).ToList();

        var onBattery = rows.Count(r => r.State is { OnAc: false });
        var onAc = rows.Count(r => r.State is { OnAc: true });
        var unknown = rows.Count - onBattery - onAc;

        var s = ctx.Section;
        s.Heading("Charger or battery when it crashed");
        s.Text($"Based on the last plug/unplug Windows logged before each unexpected shutdown: {onAc} on the charger, {onBattery} on battery{(unknown > 0 ? $", {unknown} unknown" : string.Empty)}.");
        s.Table(
            ["Crash (logged at next boot)", "What happened", "Power source", "Battery then", "Since"],
            rows.Select(r => new object?[]
            {
                r.Crash.Time,
                NotableEvents.Describe(r.Crash).Replace("Kernel-Power 41; ", string.Empty),
                r.State is null ? "Unknown" : r.State.OnAc ? "Charger" : "Battery",
                r.State?.Percent is { } p ? $"{p}%" : null,
                r.State?.Time,
            }),
            maxRows: 40);

        var blips = PowerSource.Blips(changes);
        if (blips.Count > 0)
        {
            s.Text($"The charger dropped out for under a minute {blips.Count} time(s) in {days} days (last {Format.Date(blips[^1].Time)}).");
        }

        if (onAc + onBattery >= 3)
        {
            if (onBattery > 0 && onAc > 0)
            {
                ctx.Finding(Severity.Info, "Power", $"Crashes happen on battery too ({onBattery} of {onAc + onBattery})",
                    "So the charger can't be the only cause, though it may still be contributing.");
            }
            else if (onAc > 0)
            {
                ctx.Finding(Severity.Warning, "Power", $"Every crash happened on the charger ({onAc} of {onAc})",
                    "None on battery. Test on battery alone and with the correct charger before blaming anything else.");
            }
            else
            {
                ctx.Finding(Severity.Info, "Power", $"Every crash happened on battery ({onBattery} of {onBattery})",
                    "The charger wasn't connected, so it isn't the cause.");
            }
        }

        if (blips.Count >= 5)
        {
            ctx.Finding(Severity.Warning, "Power", $"Charger keeps dropping out ({blips.Count} times)",
                "It switched to battery for under a minute while plugged in. Try another cable and the correct charger; a weak or non-compliant USB-C charger can do this.");
        }
    }

    private static void PowerHistory(CollectorContext ctx, List<LogEvent> events)
    {
        var power = events
            .Select(e => (Event: e, Rule: NotableEvents.Classify(e, NotableEvents.PowerHistory)))
            .Where(x => x.Rule is not null)
            .ToList();

        if (power.Count == 0)
        {
            return;
        }

        ctx.WriteCsv("power-history.csv", ["Time", "Event", "Source", "EventId", "Message"],
            power.Select(p => new object?[] { p.Event.Time.ToString("yyyy-MM-dd HH:mm:ss"), p.Rule!.Category, p.Event.Provider, p.Event.EventId, p.Event.Message }));

        ctx.Section.Heading("Power history (newest first)");
        ctx.Section.Table(
            ["Time", "Event", "Details"],
            power.Select(p => new object?[]
            {
                p.Event.Time,
                p.Rule!.Category,
                p.Event.EventId is 12 or 13 or 42 ? null : NotableEvents.Describe(p.Event),
            }),
            maxRows: 40);
    }

    private static void CrashDumps(CollectorContext ctx)
    {
        ctx.Try("Crash dumps", () =>
        {
            var s = ctx.Section;
            const string key = @"SYSTEM\CurrentControlSet\Control\CrashControl";
            var type = Native.RegistryNumber(key, "CrashDumpEnabled");
            var dumpFile = Environment.ExpandEnvironmentVariables(Native.Registry(key, "DumpFile") as string ?? @"%SystemRoot%\MEMORY.DMP");
            var miniDir = Environment.ExpandEnvironmentVariables(Native.Registry(key, "MinidumpDir") as string ?? @"%SystemRoot%\Minidump");
            var autoReboot = Native.RegistryNumber(key, "AutoReboot");

            s.Heading("Crash dumps");
            s.Fields(
                ("Dump type", type is null ? null : WindowsNames.CrashDumpType((int)type)),
                ("Restart automatically after a blue screen", autoReboot is null ? null : autoReboot != 0));

            if (type == 0)
            {
                ctx.Finding(Severity.Warning, "Stability", "Crash dumps are turned off", "Blue screens won't leave a dump to analyse. Set Startup and Recovery to \"Automatic memory dump\".");
            }

            var dumps = Directory.Exists(miniDir)
                ? new DirectoryInfo(miniDir).GetFiles("*.dmp").OrderByDescending(f => f.LastWriteTime).ToList()
                : [];
            var full = File.Exists(dumpFile) ? new FileInfo(dumpFile) : null;

            var files = (full is null ? dumps : dumps.Prepend(full)).ToList();
            var withCodes = files.Select(f => (File: f, Code: ReadStopCode(f))).ToList();

            if (withCodes.Count == 0)
            {
                s.Text("No crash dump files found.");
            }
            else
            {
                s.Table(
                    ["Dump file", "Time", "Size", "Stop code (from the dump)"],
                    withCodes.Select(d => new object?[] { d.File == full ? d.File.FullName : d.File.Name, d.File.LastWriteTime, Format.Bytes(d.File.Length), d.Code }),
                    maxRows: 20);

                var recent = withCodes.Where(d => d.Code is not null && d.File.LastWriteTime > DateTime.Now.AddDays(-180)).ToList();
                if (recent.Count > 0)
                {
                    ctx.Finding(Severity.Warning, "Stability", $"{recent.Count} crash dump(s) from the last 6 months",
                        string.Join("; ", recent.Take(5).Select(d => $"{Format.Date(d.File.LastWriteTime)}: {d.Code}")) + ".");
                }
            }

            if (ctx.Options.CopyDumps && dumps.Count > 0)
            {
                var copied = 0;
                foreach (var dump in dumps.Take(5))
                {
                    try
                    {
                        File.Copy(dump.FullName, ctx.RawPath(Path.Combine("minidumps", dump.Name)), overwrite: true);
                        copied++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        s.Note($"Couldn't copy {dump.Name}: {ex.Message}");
                    }
                }

                if (copied > 0)
                {
                    s.Text($"The newest {copied} minidump(s) are copied to raw/minidumps for WinDbg or BlueScreenView.");
                }
            }

            var live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "LiveKernelReports");
            if (Directory.Exists(live))
            {
                var reports = new DirectoryInfo(live).GetFiles("*.dmp", SearchOption.AllDirectories)
                    .OrderByDescending(f => f.LastWriteTime)
                    .ToList();
                if (reports.Count > 0)
                {
                    s.Text("Live kernel reports (Windows recovered without a blue screen, often from a GPU, USB or Wi-Fi driver hang):");
                    s.Table(
                        ["Report", "Folder", "Time", "Size"],
                        reports.Select(f => new object?[] { f.Name, f.Directory?.Name, f.LastWriteTime, Format.Bytes(f.Length) }),
                        maxRows: 15);
                }
            }
        });
    }

    private static void AppCrashes(CollectorContext ctx, int days)
    {
        ctx.Try("App crashes", () =>
        {
            // Each source only counts for its own crash ID: .NET apps also log ordinary messages as ".NET Runtime" 1000.
            var query = "*[System[((Provider[@Name='Application Error'] and EventID=1000)"
                + " or (Provider[@Name='Application Hang'] and EventID=1002)"
                + $" or (Provider[@Name='.NET Runtime'] and EventID=1026)) and {EventLogs.Within(days)}]]";
            var events = EventLogs.Read(
                "Application",
                query,
                3000,
                ctx.Token,
                messages: true,
                data: true);

            var crashes = events.Select(e =>
            {
                string? D(params string[] keys) => keys.Select(k => e.Data.TryGetValue(k, out var v) ? v : null).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
                return e.EventId switch
                {
                    1000 => new AppCrash(D("AppName", "0") ?? "?", "Crash", D("ModuleName", "3"), ExceptionCodes.Describe(D("ExceptionCode", "6")), e.Time),
                    1002 => new AppCrash(D("AppName", "0") ?? "?", "Hang (stopped responding)", null, null, e.Time),
                    _ => new AppCrash(
                        DotNetApp().Match(e.Message ?? string.Empty) is { Success: true } a ? a.Groups[1].Value.Trim() : "?",
                        ".NET crash",
                        null,
                        DotNetException().Match(e.Message ?? string.Empty) is { Success: true } x ? x.Groups[1].Value.Trim() : null,
                        e.Time),
                };
            }).ToList();

            // A .NET crash logs both ".NET Runtime" 1026 and "Application Error" 1000. Count it once,
            // keeping the module from 1000 and the .NET exception from 1026.
            var merged = new List<AppCrash>();
            var used = new HashSet<AppCrash>();
            foreach (var c in crashes.Where(c => c.Kind == "Crash"))
            {
                var net = crashes.FirstOrDefault(n => n.Kind == ".NET crash" && !used.Contains(n)
                    && string.Equals(n.App, c.App, StringComparison.OrdinalIgnoreCase)
                    && Math.Abs((n.Time - c.Time).TotalSeconds) <= 10);
                if (net is not null)
                {
                    used.Add(net);
                    merged.Add(c with { Kind = ".NET crash", Exception = net.Exception ?? c.Exception });
                }
                else
                {
                    merged.Add(c);
                }
            }

            merged.AddRange(crashes.Where(c => c.Kind != "Crash" && !used.Contains(c)));
            crashes = merged;

            var groups = crashes
                .GroupBy(c => (App: c.App.ToLowerInvariant(), c.Kind, Module: c.Module?.ToLowerInvariant(), c.Exception))
                .Select(g => (g.First(), Count: g.Count(), Last: g.Max(c => c.Time)))
                .OrderByDescending(g => g.Count)
                .ToList();

            ctx.Section.Heading("Program crashes and hangs");
            if (groups.Count == 0)
            {
                ctx.Section.Text("None logged.");
                return;
            }

            ctx.Section.Table(
                ["Program", "What happened", "Faulting module", "Exception", "Count", "Last seen"],
                groups.Select(g => new object?[] { g.Item1.App, g.Item1.Kind, g.Item1.Module, g.Item1.Exception, g.Count, g.Last }),
                maxRows: 30);

            var top = crashes.GroupBy(c => c.App, StringComparer.OrdinalIgnoreCase)
                .Select(g => (App: g.Key, Count: g.Count()))
                .Where(g => g.Count >= 3)
                .OrderByDescending(g => g.Count)
                .Take(4)
                .ToList();
            if (top.Count > 0)
            {
                ctx.Finding(Severity.Info, "Stability", "Programs crashing repeatedly",
                    string.Join(", ", top.Select(t => $"{t.App} ({t.Count})")) + $" in the last {days} days.");
            }

            var hardwareLike = crashes
                .Where(c => c.Exception is { } x && (x.StartsWith("0xc000001d", StringComparison.Ordinal) || x.StartsWith("0xc0000006", StringComparison.Ordinal)))
                .Select(c => c.App.ToLowerInvariant())
                .Distinct()
                .Count();
            if (hardwareLike >= 2)
            {
                ctx.Finding(Severity.Warning, "Stability", "Several programs crashed with hardware-type exceptions",
                    $"{hardwareLike} different programs crashed with illegal-instruction or in-page errors. Suspect CPU/RAM instability (overclock, XMP) or a failing disk.");
            }
        });
    }

    private static void Reliability(CollectorContext ctx, int days)
    {
        var since = Wmi.ToDmtf(DateTime.Now.AddDays(-days));

        ctx.Try("Reliability Monitor", () =>
        {
            var metrics = Wmi.Query($"SELECT SystemStabilityIndex, TimeGenerated FROM Win32_ReliabilityStabilityMetrics WHERE TimeGenerated >= '{since}'")
                .Select(m => (Index: m.Get("SystemStabilityIndex") is { } v ? Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) : (double?)null, Time: m.Date("TimeGenerated")))
                .Where(m => m.Index is not null && m.Time is not null)
                .OrderBy(m => m.Time)
                .ToList();

            if (metrics.Count > 0)
            {
                var lowest = metrics.MinBy(m => m.Index)!;
                ctx.Section.Heading("Reliability Monitor");
                ctx.Section.Fields(
                    ("Stability index now (1-10)", metrics[^1].Index!.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)),
                    ("Lowest in this period", $"{lowest.Index!.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} on {Format.Date(lowest.Time!.Value)}"));
            }

            var changes = Wmi.Query($"SELECT SourceName, EventIdentifier, ProductName, Message, TimeGenerated FROM Win32_ReliabilityRecords WHERE TimeGenerated >= '{since}'")
                .Select(r =>
                {
                    var source = r.Str("SourceName") ?? string.Empty;
                    var id = r.Int("EventIdentifier") ?? 0;
                    var kind = (source, id) switch
                    {
                        ("MsiInstaller", 11707 or 1033) => "Program installed",
                        ("MsiInstaller", 11724 or 1034) => "Program removed",
                        ("Microsoft-Windows-WindowsUpdateClient", 19) => "Update installed",
                        ("Microsoft-Windows-UserPnp", 20001) => "Driver installed",
                        _ => null,
                    };
                    var detail = source == "MsiInstaller" && r.Str("ProductName") is { } product ? product : Format.OneLine(r.Str("Message"), 200);
                    return (Kind: kind, Time: r.Date("TimeGenerated"), Detail: detail);
                })
                .Where(c => c.Kind is not null && !IsDefinitionUpdate(c.Detail))
                .OrderByDescending(c => c.Time)
                .GroupBy(c => (c.Kind, c.Detail, Minute: c.Time?.ToString("yyyy-MM-dd HH:mm")))
                .Select(g => (g.First().Kind, g.First().Time, Detail: g.Count() > 1 ? $"{g.First().Detail} (x{g.Count()})" : g.First().Detail))
                .ToList();

            if (changes.Count > 0)
            {
                ctx.Section.Heading("Recent changes (from Reliability Monitor, newest first)");
                ctx.Section.Text("Useful for \"it started after...\" problems.");
                ctx.Section.Table(["Time", "Change", "Details"], changes.Select(c => new object?[] { c.Time, c.Kind, c.Detail }), maxRows: 40);
            }
        });
    }

    internal static bool IsDefinitionUpdate(string? text) =>
        text is not null
        && (text.Contains("Security Intelligence Update", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Definition Update", StringComparison.OrdinalIgnoreCase));

    private static string? ReadStopCode(FileInfo file)
    {
        try
        {
            using var stream = file.OpenRead();
            var header = new byte[CrashDump.HeaderBytes];
            return stream.Read(header, 0, header.Length) == header.Length ? CrashDump.StopCode(header) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ShortProvider(string provider) =>
        provider.StartsWith("Microsoft-Windows-", StringComparison.Ordinal) ? provider["Microsoft-Windows-".Length..] : provider;

    private sealed record AppCrash(string App, string Kind, string? Module, string? Exception, DateTime Time);

    [GeneratedRegex(@"Application:\s*(\S+)")]
    private static partial Regex DotNetApp();

    [GeneratedRegex(@"Exception Info:\s*([^\r\n]+)")]
    private static partial Regex DotNetException();
}

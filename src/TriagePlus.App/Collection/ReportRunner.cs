using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using TriagePlus.App.Collectors;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collection;

internal enum CollectorState
{
    Waiting,
    Running,
    Done,
    Problems,
    Failed,
    TimedOut,
}

internal sealed record CollectorProgress(string Id, CollectorState State, TimeSpan Elapsed, string? Detail);

internal sealed record RunResult(ReportDocument Document, string Folder, string ReportPath, string? ZipPath, string Markdown);

internal static class ReportRunner
{
    private const int Parallelism = 4;

    public static string Version { get; } =
        typeof(ReportRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    /// <summary>Every area, in the order it appears in the report.</summary>
    public static IReadOnlyList<Collector> All { get; } =
    [
        new SystemCollector(),
        new ProcessorMemoryCollector(),
        new StorageCollector(),
        new GraphicsCollector(),
        new ThermalsCollector(),
        new StutterCollector(),
        new BatteryPowerCollector(),
        new DevicesCollector(),
        new StabilityCollector(),
        new EventLogCollector(),
        new NetworkCollector(),
        new SecurityCollector(),
        new RisksCollector(),
        new SoftwareCollector(),
        new HealthChecksCollector(),
    ];

    public static async Task<RunResult> RunAsync(RunOptions options, IProgress<CollectorProgress>? progress, CancellationToken ct)
    {
        var started = DateTimeOffset.Now;
        var clock = Stopwatch.StartNew();
        var computer = Environment.MachineName;

        var folder = Path.Combine(options.OutputRoot, $"{Format.FileSafe(computer)}_{started:yyyyMMdd-HHmmss}");
        var raw = Path.Combine(folder, "raw");
        Directory.CreateDirectory(raw);

        var doc = new ReportDocument
        {
            ComputerName = computer,
            ToolVersion = Version,
            StartedAt = started,
            IsAdministrator = Native.IsAdministrator(),
            RunAs = Native.CurrentUser(),
            EventDays = options.EventDays,
            Ticket = options.Ticket,
            Technician = options.Technician,
            Symptoms = options.Symptoms,
            CheckType = options.Profile,
        };

        var selected = All.Where(c => options.Sections is null || options.Sections.Contains(c.Id)).ToList();
        var findings = selected.ToDictionary(c => c.Id, _ => new ConcurrentQueue<Finding>());
        var rawFiles = new ConcurrentBag<string>();
        var sections = new Section?[selected.Count];
        var outcomes = new CollectorOutcome?[selected.Count];
        using var throttle = new SemaphoreSlim(Parallelism);

        var tasks = selected.Select(async (collector, index) =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                (sections[index], outcomes[index]) = await RunOne(collector, options, raw, findings[collector.Id], rawFiles, progress, ct);
            }
            finally
            {
                throttle.Release();
            }
        });

        await Task.WhenAll(tasks);

        foreach (var (collector, index) in selected.Select((c, i) => (c, i)))
        {
            doc.Sections.Add(sections[index]!);
            doc.Outcomes.Add(outcomes[index]!);
            doc.Findings.AddRange(Merge(findings[collector.Id]));
        }

        if (!doc.IsAdministrator)
        {
            doc.Findings.Insert(0, new Finding(Severity.Warning, "Triage+", "Not run as administrator",
                "Event log exports, drive health, TPM, BitLocker, Defender and DISM need admin rights, so some of this report is missing."));
        }

        doc.RawFiles.AddRange(rawFiles.Distinct());
        doc.Duration = clock.Elapsed;

        var markdown = MarkdownRenderer.Render(doc);
        var reportPath = Path.Combine(folder, "report.md");
        await File.WriteAllTextAsync(reportPath, markdown, new UTF8Encoding(false), ct);

        string? zip = null;
        try
        {
            zip = folder + ".zip";
            if (File.Exists(zip))
            {
                File.Delete(zip);
            }

            ZipFile.CreateFromDirectory(folder, zip, CompressionLevel.Optimal, includeBaseDirectory: true);
        }
        catch (IOException)
        {
            // A timed-out tool may still hold a file. The folder is still there.
            zip = null;
        }

        return new RunResult(doc, folder, reportPath, zip, markdown);
    }

    private static async Task<(Section, CollectorOutcome)> RunOne(
        Collector collector,
        RunOptions options,
        string raw,
        ConcurrentQueue<Finding> findings,
        ConcurrentBag<string> rawFiles,
        IProgress<CollectorProgress>? progress,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ctx = new CollectorContext(collector, options, raw, findings, rawFiles, cts.Token);
        var timer = Stopwatch.StartNew();
        progress?.Report(new CollectorProgress(collector.Id, CollectorState.Running, TimeSpan.Zero, null));

        var timeout = collector.Timeout(options);
        var work = Task.Run(() => collector.CollectAsync(ctx), cts.Token);
        var finished = await Task.WhenAny(work, Task.Delay(timeout, ct));
        ct.ThrowIfCancellationRequested();

        CollectorState state;
        string? detail = null;
        Section section;

        if (finished != work)
        {
            ctx.Abandon();
            cts.Cancel();
            state = CollectorState.TimedOut;
            detail = $"Stopped after {Format.Duration(timeout)}; what it had collected is kept.";
            section = Snapshot(ctx.Section);
            section.Note($"This area timed out after {Format.Duration(timeout)}, so it may be incomplete.");
        }
        else
        {
            try
            {
                await work;
                section = ctx.Section;
                var notes = section.Blocks.OfType<NoteBlock>().Count();
                state = notes > 0 ? CollectorState.Problems : CollectorState.Done;
                detail = notes > 0 ? $"{notes} item(s) couldn't be read; see the notes in that section." : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                state = CollectorState.Failed;
                detail = Wmi.Describe(ex);
                section = ctx.Section;
                section.Note($"This area failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        progress?.Report(new CollectorProgress(collector.Id, state, timer.Elapsed, detail));
        var status = state switch
        {
            CollectorState.Done => "OK",
            CollectorState.Problems => "Partial",
            CollectorState.TimedOut => "Timed out",
            _ => "Failed",
        };

        return (section, new CollectorOutcome(collector.Title, timer.Elapsed, status, detail));
    }

    private static Section Snapshot(Section live)
    {
        var copy = new Section(live.Id, live.Title);
        Block[] blocks;
        try
        {
            blocks = live.Blocks.ToArray();
        }
        catch (ArgumentException)
        {
            blocks = [];
        }

        copy.Blocks.AddRange(blocks);
        return copy;
    }

    /// <summary>One finding per problem: the same advice for several devices (two RAM sticks, two drives) becomes one line.</summary>
    internal static IEnumerable<Finding> Merge(IEnumerable<Finding> findings) =>
        findings
            .GroupBy(f => (f.Severity, f.Area, Detail: string.IsNullOrWhiteSpace(f.Detail) ? f.Title : f.Detail))
            .Select(g => g.Count() == 1
                ? g.First()
                : g.First() with
                {
                    Title = string.Join("; ", g.Select(f => f.Title).Distinct()) is var joined && joined.Length <= 220
                        ? joined
                        : $"{g.First().Title} (and {g.Count() - 1} similar)",
                });
}

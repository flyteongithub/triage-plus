using System.IO;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App;

/// <summary>
/// "TriagePlus.exe --cli" collects without opening a window, for scripts, remote sessions and CI.
/// </summary>
internal static class Cli
{
    public const string Flag = "--cli";

    private const string Usage = """
        Triage+ command line

          TriagePlus.exe --cli [options]

          --out <folder>        Where to save the report (default: "Triage+ Reports" next to the exe)
          --days <n>            Event log window in days (default 7)
          --ticket <text>       Ticket or job reference
          --technician <name>   Technician name
          --symptoms <text>     What the customer reported
          --sections <a,b,...>  Only these areas: system, performance, storage, graphics, thermals,
                                power, devices, stability, events, network, security, risks, software,
                                health, stutter
          --profile <name>      general  General PC check (default): everything except stutter checks
                                gaming   General check plus the stutter and lag checks
                                stutter  Stutter check only: system, graphics, temperatures and stutter checks
                                storage  Storage check: drives, disk errors, related crashes
                                thermal  Temperature check: system and temperatures, 10-minute recording
          --latency <seconds>   Driver latency trace length (LatencyMon-style; default 60 for
                                gaming and stutter, 0 to skip)
          --thermal <seconds>   How long to record temperatures (default 15, or 600 for the
                                thermal check; run a game or stress test meanwhile)
          --no-evtx             Don't export .evtx logs
          --no-dumps            Don't copy crash minidumps
          --no-dxdiag           Skip dxdiag
          --sfc                 Also run sfc /verifyonly (slow)
          --msinfo              Also save a full msinfo32 report (slow)

        Exit code 0 when the report was written, 1 if it failed, 2 for bad options.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        // Show output when started from a terminal. Started from Explorer there's no console; that's fine.
        Native.AttachParentConsoleIfNeeded();
        Console.WriteLine();

        if (args.Any(a => a is "--help" or "-h" or "/?"))
        {
            Console.WriteLine(Usage);
            return 0;
        }

        RunOptions options;
        try
        {
            options = Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.WriteLine(Usage);
            return 2;
        }

        Console.WriteLine($"Triage+ {ReportRunner.Version} on {Environment.MachineName}{(Native.IsAdministrator() ? string.Empty : " (NOT administrator: some areas will be missing)")}");
        var titles = ReportRunner.All.ToDictionary(c => c.Id, c => c.Title);
        var progress = new SyncProgress<CollectorProgress>(p =>
        {
            if (p.State != CollectorState.Running)
            {
                Console.WriteLine($"  {titles[p.Id],-42} {p.State,-9} {Format.Duration(p.Elapsed),8}{(p.Detail is null ? string.Empty : "  " + p.Detail)}");
            }
        });

        try
        {
            Directory.CreateDirectory(options.OutputRoot);
            var result = await ReportRunner.RunAsync(options, progress, CancellationToken.None);
            var findings = result.Document.Findings;
            Console.WriteLine();
            Console.WriteLine($"Findings: {findings.Count(f => f.Severity == Severity.Critical)} critical, {findings.Count(f => f.Severity == Severity.Warning)} warnings, {findings.Count(f => f.Severity == Severity.Info)} info");
            foreach (var f in findings.OrderByDescending(f => f.Severity))
            {
                Console.WriteLine($"  [{f.Severity}] {f.Area}: {f.Title}");
            }

            Console.WriteLine();
            Console.WriteLine($"Report: {result.ReportPath}");
            if (result.ZipPath is not null)
            {
                Console.WriteLine($"Zip:    {result.ZipPath}");
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed: {ex}");
            return 1;
        }
    }

    internal static RunOptions Parse(string[] args)
    {
        string? output = null;
        int days = 7;
        string? ticket = null, technician = null, symptoms = null;
        HashSet<string>? sections = null;
        var profile = Profiles.General;
        int? latency = null;
        int? thermal = null;
        bool evtx = true, dumps = true, dxdiag = true, sfc = false, msinfo = false;

        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");

            switch (args[i].ToLowerInvariant())
            {
                case Flag:
                    break;
                case "--out":
                    output = Next();
                    break;
                case "--days":
                    days = int.TryParse(Next(), out var d) && d is >= 1 and <= 365 ? d : throw new ArgumentException("--days must be 1 to 365.");
                    break;
                case "--ticket":
                    ticket = Next();
                    break;
                case "--technician":
                    technician = Next();
                    break;
                case "--symptoms":
                    symptoms = Next();
                    break;
                case "--sections":
                    sections = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var unknown = sections.Where(s => ReportRunner.All.All(c => c.Id != s)).ToList();
                    if (unknown.Count > 0)
                    {
                        throw new ArgumentException($"Unknown section(s): {string.Join(", ", unknown)}");
                    }

                    break;
                case "--profile":
                    var name = Next();
                    profile = Profiles.Find(name) ?? throw new ArgumentException($"Unknown profile: {name}. Use general, gaming or stutter.");
                    break;
                case "--thermal":
                    thermal = int.TryParse(Next(), out var th) && th is >= 5 and <= 3600 ? th : throw new ArgumentException("--thermal must be 5 to 3600 seconds.");
                    break;
                case "--latency":
                    latency = int.TryParse(Next(), out var l) && l is >= 0 and <= 600 ? l : throw new ArgumentException("--latency must be 0 to 600 seconds.");
                    break;
                case "--no-evtx":
                    evtx = false;
                    break;
                case "--no-dumps":
                    dumps = false;
                    break;
                case "--no-dxdiag":
                    dxdiag = false;
                    break;
                case "--sfc":
                    sfc = true;
                    break;
                case "--msinfo":
                    msinfo = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown option {args[i]}");
            }
        }

        return new RunOptions
        {
            OutputRoot = Path.GetFullPath(output ?? MainViewModel.DefaultOutputRoot()),
            EventDays = days,
            Ticket = ticket,
            Technician = technician,
            Symptoms = symptoms,
            Sections = sections ?? profile.Sections.ToHashSet(StringComparer.OrdinalIgnoreCase),
            Profile = sections is null ? profile.Name : "Custom selection",
            ExportEvtx = evtx,
            CopyDumps = dumps,
            Dxdiag = dxdiag && profile.Dxdiag,
            Sfc = sfc,
            Msinfo = msinfo,
            LatencySeconds = latency ?? profile.LatencySeconds,
            ThermalSeconds = thermal ?? profile.ThermalSeconds,
        };
    }

    /// <summary>Reports straight away on the calling thread, unlike Progress&lt;T&gt;.</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        private readonly object gate = new();

        public void Report(T value)
        {
            lock (gate)
            {
                handler(value);
            }
        }
    }
}

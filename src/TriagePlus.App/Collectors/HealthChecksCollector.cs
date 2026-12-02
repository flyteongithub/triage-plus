using System.Text;
using TriagePlus.App.Collection;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class HealthChecksCollector : Collector
{
    public override string Id => "health";

    public override string Title => "Windows health checks";

    public override string Summary => "DISM component store check, recovery environment, time sync (optional SFC verify, msinfo32)";

    public override TimeSpan Timeout(RunOptions options) =>
        options.Sfc ? TimeSpan.FromMinutes(40) : options.Msinfo ? TimeSpan.FromMinutes(8) : TimeSpan.FromMinutes(5);

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        s.Text("All checks here only read. Nothing is repaired.");

        if (ctx.IsAdmin)
        {
            await ctx.TryAsync("DISM", async () =>
            {
                var dism = await ctx.RunAsync("dism.exe", "/Online /Cleanup-Image /CheckHealth /English", TimeSpan.FromMinutes(4));
                var verdict = dism.Output switch
                {
                    var o when o.Contains("No component store corruption detected", StringComparison.OrdinalIgnoreCase) => "Healthy: no corruption detected",
                    var o when o.Contains("not repairable", StringComparison.OrdinalIgnoreCase) => "CORRUPT and not repairable",
                    var o when o.Contains("repairable", StringComparison.OrdinalIgnoreCase) => "Corrupt but repairable",
                    _ => dism.TimedOut ? "Timed out" : "Unclear (see output)",
                };
                s.Fields(("Component store (DISM /CheckHealth)", verdict));
                ctx.WriteRaw("dism-checkhealth.txt", dism.Output);

                if (verdict.StartsWith("Corrupt", StringComparison.Ordinal))
                {
                    ctx.Finding(Severity.Warning, "Windows", "Windows system image is corrupted", "DISM reports the component store is repairable. Fix with DISM /Online /Cleanup-Image /RestoreHealth, then sfc /scannow.");
                }
                else if (verdict.StartsWith("CORRUPT", StringComparison.Ordinal))
                {
                    ctx.Finding(Severity.Critical, "Windows", "Windows system image is badly corrupted", "DISM says it can't be repaired. An in-place upgrade repair (or reinstall) is likely needed.");
                }
            });

            if (ctx.Options.Sfc)
            {
                await ctx.TryAsync("SFC", async () =>
                {
                    // sfc writes UTF-16 even when redirected.
                    var sfc = await ctx.RunAsync("sfc.exe", "/VERIFYONLY", TimeSpan.FromMinutes(35), Encoding.Unicode);
                    var verdict = sfc.Output switch
                    {
                        var o when o.Contains("did not find any integrity violations", StringComparison.OrdinalIgnoreCase) => "No integrity violations",
                        var o when o.Contains("found integrity violations", StringComparison.OrdinalIgnoreCase) => "Integrity violations found",
                        _ => sfc.TimedOut ? "Timed out" : "See output",
                    };
                    s.Fields(("System files (sfc /verifyonly)", verdict));
                    s.Code(sfc.Output, 12);
                    if (verdict == "Integrity violations found")
                    {
                        ctx.Finding(Severity.Warning, "Windows", "Damaged Windows system files", "sfc /verifyonly found integrity violations. Run DISM /RestoreHealth then sfc /scannow.");
                    }
                });
            }

            await ctx.TryAsync("Recovery environment", async () =>
            {
                var re = await ctx.RunAsync("reagentc.exe", "/info", TimeSpan.FromSeconds(60));
                var enabled = re.Output.Contains("Enabled", StringComparison.OrdinalIgnoreCase);
                var disabled = re.Output.Contains("Disabled", StringComparison.OrdinalIgnoreCase);
                s.Fields(("Windows Recovery Environment", enabled ? "Enabled" : disabled ? "Disabled" : "See raw output"));
                ctx.WriteRaw("reagentc-info.txt", re.Output);
                if (disabled && !enabled)
                {
                    ctx.Finding(Severity.Info, "Windows", "Windows Recovery Environment is disabled", "Startup Repair and Reset this PC from the boot menu won't be available.");
                }
            });
        }
        else
        {
            s.Note("DISM and the recovery environment check need administrator rights.");
        }

        await ctx.TryAsync("Time sync", async () =>
        {
            var w32 = await ctx.RunAsync("w32tm.exe", "/query /status", TimeSpan.FromSeconds(20));
            s.Text("Time sync (w32tm /query /status):");
            s.Code(w32.Output, 15);
        });

        if (ctx.Options.Msinfo)
        {
            await ctx.TryAsync("msinfo32", async () =>
            {
                var path = ctx.RawPath("msinfo32.txt");
                var result = await ctx.RunAsync("msinfo32.exe", $"/report \"{path}\"", TimeSpan.FromMinutes(7));
                s.Fields(("System Information report", File.Exists(path) ? "Saved to raw/msinfo32.txt" : $"Not produced ({(result.TimedOut ? "timed out" : $"exit {result.ExitCode}")})"));
            });
        }
    }
}

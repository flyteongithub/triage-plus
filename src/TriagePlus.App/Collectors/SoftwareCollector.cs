using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class SoftwareCollector : Collector
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Uninstall32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Software that security vendors commonly flag as potentially unwanted.</summary>
    private static readonly string[] OftenUnwanted =
    [
        "OneLaunch", "Wave Browser", "WaveBrowser", "Shift Browser", "Web Companion", "Segurazo", "SAntivirus", "ByteFence",
        "Driver Booster", "DriverEasy", "Driver Easy", "Driver Support", "Advanced SystemCare", "Reimage Repair", "Restoro",
        "Fortect", "PC Accelerate", "PC Optimizer Pro", "Advanced PC Cleaner", "WinZip Driver Updater", "SlimCleaner",
        "Search Protect", "Conduit", "MyWebSearch", "Ask Toolbar", "PC Cleaner Pro", "Total PC Cleaner", "Smart PC Fixer",
    ];

    /// <summary>Services Windows really needs. If one of these is set to start automatically but isn't running, it's worth a look.</summary>
    private static readonly string[] CoreServices =
    [
        "Audiosrv", "AudioEndpointBuilder", "BFE", "CryptSvc", "Dhcp", "Dnscache", "EventLog", "LanmanWorkstation", "mpssvc",
        "nsi", "PlugPlay", "Power", "ProfSvc", "RpcSs", "Schedule", "SENS", "Themes", "Winmgmt", "Wcmsvc", "WlanSvc", "Spooler",
    ];

    public override string Id => "software";

    public override string Title => "Software, startup and updates";

    public override string Summary => "Installed programs, recent installs, startup items, scheduled tasks, services, Windows Update history";

    public override async Task CollectAsync(CollectorContext ctx)
    {
        await ctx.TryAsync("Windows Update history", () => WindowsUpdate(ctx));
        ctx.Try("Installed programs", () => Programs(ctx));
        ctx.Try("Startup items", () => Startup(ctx));
        await ctx.TryAsync("Scheduled tasks", () => Tasks(ctx));
        ctx.Try("Services", () => Services(ctx));
    }

    private static async Task WindowsUpdate(CollectorContext ctx)
    {
        // A broken Windows Update can hang this API, so give up on it rather than lose the whole section.
        var query = Sta.Run(() =>
        {
            var type = Type.GetTypeFromProgID("Microsoft.Update.Session") ?? throw new InvalidOperationException("Windows Update API not available");
            dynamic session = Activator.CreateInstance(type)!;
            session.ClientApplicationID = "Triage+";
            dynamic searcher = session.CreateUpdateSearcher();
            int total = searcher.GetTotalHistoryCount();
            var list = new List<(DateTime Date, string Title, int Result, int HResult, int Operation)>();
            if (total > 0)
            {
                dynamic entries = searcher.QueryHistory(0, Math.Min(total, 80));
                int count = entries.Count;
                for (var i = 0; i < count; i++)
                {
                    dynamic entry = entries.Item(i);
                    list.Add((((DateTime)entry.Date).ToLocalTime(), (string)(entry.Title ?? string.Empty), (int)entry.ResultCode, (int)entry.HResult, (int)entry.Operation));
                }
            }

            return list;
        });

        var s = ctx.Section;
        s.Heading("Windows Update history (newest first)");
        if (await Task.WhenAny(query, Task.Delay(TimeSpan.FromSeconds(45), ctx.Token)) != query)
        {
            s.Note("Windows Update didn't answer within 45 seconds. That on its own suggests Windows Update is stuck or broken.");
            ctx.Finding(Severity.Warning, "Updates", "Windows Update isn't responding", "Its history couldn't be read within 45 seconds.");
            return;
        }

        var history = await query;
        var shown = history.Where(h => h.Title.Length > 0).OrderByDescending(h => h.Date).ToList();
        ctx.WriteCsv("windows-update-history.csv", ["Date", "Update", "Result", "Error"],
            shown.Select(h => new object?[] { h.Date.ToString("yyyy-MM-dd HH:mm:ss"), h.Title, WindowsNames.UpdateResult(h.Result), h.Result is 4 or 5 ? $"0x{h.HResult:X8}" : null }));

        // Defender definitions install several times a day and Store apps repeat, so hide those and fold repeats.
        var definitions = shown.Count(h => IsDefinitionUpdate(h.Title));
        var rows = shown
            .Where(h => !IsDefinitionUpdate(h.Title))
            .GroupBy(h => (h.Title, h.Result, Minute: h.Date.ToString("yyyy-MM-dd HH:mm")))
            .Select(g => (Item: g.First(), Count: g.Count()))
            .ToList();
        s.Table(
            ["Date", "Update", "Result", "Error"],
            rows.Select(r => new object?[]
            {
                r.Item.Date, r.Count > 1 ? $"{r.Item.Title} (x{r.Count})" : r.Item.Title,
                (r.Item.Operation == 2 ? "Uninstall " : string.Empty) + WindowsNames.UpdateResult(r.Item.Result),
                r.Item.Result is 4 or 5 ? $"0x{r.Item.HResult:X8}" : null,
            }),
            maxRows: 25);
        if (definitions > 0)
        {
            var lastDefinition = shown.Where(h => IsDefinitionUpdate(h.Title) && h.Result is 2 or 3).Select(h => h.Date).DefaultIfEmpty().Max();
            s.Text($"Plus {definitions} Defender definition updates (last successful {Format.Date(lastDefinition)}). Full list in raw/windows-update-history.csv.");
        }

        // Windows Update retries failed installs; only count ones that never went in (or definitions with no newer success).
        var succeeded = shown.Where(h => h.Result is 2 or 3).Select(h => h.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lastDefinitionOk = shown.Where(h => h.Result is 2 or 3 && IsDefinitionUpdate(h.Title)).Select(h => h.Date).DefaultIfEmpty().Max();
        var failed = shown
            .Where(h => h.Result == 4 && h.Date > DateTime.Now.AddDays(-30) && !succeeded.Contains(h.Title) && !(IsDefinitionUpdate(h.Title) && lastDefinitionOk > h.Date))
            .Select(h => h.Title)
            .Distinct()
            .ToList();
        if (failed.Count > 0)
        {
            ctx.Finding(Severity.Warning, "Updates", $"{failed.Count} update(s) failed in the last 30 days", string.Join("; ", failed.Take(4)));
        }

        // Defender definitions install almost daily and would hide a stuck Windows Update.
        var lastReal = shown.Where(h => h.Result is 2 or 3 && !IsDefinitionUpdate(h.Title)).Select(h => h.Date).DefaultIfEmpty().Max();
        if (shown.Count > 0)
        {
            if (lastReal == default)
            {
                ctx.Finding(Severity.Warning, "Updates", "No successful Windows updates in the history", "Only definition updates (or nothing) installed.");
            }
            else if (lastReal < DateTime.Now.AddDays(-60))
            {
                ctx.Finding(Severity.Warning, "Updates", $"No Windows updates installed for {(int)(DateTime.Now - lastReal).TotalDays} days", $"Last on {Format.Date(lastReal)}. Windows Update may be stuck or paused.");
            }
        }
    }

    private static bool IsDefinitionUpdate(string title) =>
        title.Contains("Security Intelligence Update", StringComparison.OrdinalIgnoreCase)
        || title.Contains("Definition Update", StringComparison.OrdinalIgnoreCase)
        || title.Contains("Antimalware Platform", StringComparison.OrdinalIgnoreCase);

    private static void Programs(CollectorContext ctx)
    {
        var programs = new Dictionary<string, Program>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, path) in new[] { (RegistryHive.LocalMachine, Uninstall), (RegistryHive.LocalMachine, Uninstall32), (RegistryHive.CurrentUser, Uninstall) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            if (key is null)
            {
                continue;
            }

            foreach (var name in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(name);
                if (sub?.GetValue("DisplayName") is not string display || string.IsNullOrWhiteSpace(display)
                    || sub.GetValue("SystemComponent") is 1 || sub.GetValue("ParentKeyName") is string)
                {
                    continue;
                }

                var version = sub.GetValue("DisplayVersion") as string;
                var installed = sub.GetValue("InstallDate") is string d && DateTime.TryParseExact(d.Trim(), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : (DateTime?)null;
                var size = sub.GetValue("EstimatedSize") is int kb && kb > 0 ? kb * 1024.0 : 0;
                programs.TryAdd($"{display}|{version}", new Program(display.Trim(), version, sub.GetValue("Publisher") as string, installed, size, hive == RegistryHive.CurrentUser));
            }
        }

        var list = programs.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var s = ctx.Section;

        var recent = list.Where(p => p.Installed >= DateTime.Today.AddDays(-30)).OrderByDescending(p => p.Installed).ToList();
        s.Heading("Installed in the last 30 days");
        s.Table(["Installed", "Program", "Version", "Publisher"], recent.Select(p => new object?[] { p.Installed?.ToString("yyyy-MM-dd"), p.Name, p.Version, p.Publisher }));

        s.Heading($"All installed programs ({list.Count})");
        s.Table(
            ["Program", "Version", "Publisher", "Installed", "Size"],
            list.Select(p => new object?[] { p.Name + (p.PerUser ? " (this user only)" : string.Empty), p.Version, p.Publisher, p.Installed?.ToString("yyyy-MM-dd"), p.Size > 0 ? Format.Bytes(p.Size) : null }),
            maxRows: 400);
        ctx.WriteCsv("installed-programs.csv", ["Program", "Version", "Publisher", "Installed", "SizeBytes", "PerUser"],
            list.Select(p => new object?[] { p.Name, p.Version, p.Publisher, p.Installed?.ToString("yyyy-MM-dd"), (long)p.Size, p.PerUser }));

        var unwanted = list.Where(p => OftenUnwanted.Any(u => p.Name.Contains(u, StringComparison.OrdinalIgnoreCase))).Select(p => p.Name).Distinct().ToList();
        if (unwanted.Count > 0)
        {
            ctx.Finding(Severity.Info, "Software", "Programs often flagged as potentially unwanted", string.Join(", ", unwanted));
        }
    }

    private static void Startup(CollectorContext ctx)
    {
        var approved = StartupApproval();
        var items = new List<object?[]>();

        foreach (var (hive, path, scope) in new[]
        {
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "All users"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "All users (32-bit)"),
            (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "This user"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "All users, once"),
            (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "This user, once"),
        })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            if (key is null)
            {
                continue;
            }

            foreach (var name in key.GetValueNames().Where(n => n.Length > 0))
            {
                items.Add([name, approved.TryGetValue(name, out var on) ? (on ? "Enabled" : "Disabled") : "Enabled", scope, Format.OneLine(key.GetValue(name)?.ToString(), 200)]);
            }
        }

        foreach (var (folder, scope) in new[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "All users (Startup folder)"),
            (Environment.GetFolderPath(Environment.SpecialFolder.Startup), "This user (Startup folder)"),
        })
        {
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (var file in Directory.GetFiles(folder).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)))
            {
                var name = Path.GetFileName(file);
                items.Add([name, approved.TryGetValue(name, out var on) ? (on ? "Enabled" : "Disabled") : "Enabled", scope, file]);
            }
        }

        var s = ctx.Section;
        s.Heading("Startup programs");
        s.Table(["Name", "State", "Where", "Command"], items);
        var enabled = items.Count(i => (string?)i[1] == "Enabled");
        if (enabled >= 15)
        {
            ctx.Finding(Severity.Info, "Performance", $"{enabled} programs start with Windows", "A long startup list slows boot and login. Disable the ones the customer doesn't need.");
        }
    }

    /// <summary>Task Manager's Startup tab on/off switches. An odd first byte means disabled.</summary>
    private static Dictionary<string, bool> StartupApproval()
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var sub in new[] { "Run", "Run32", "StartupFolder" })
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\{sub}");
                if (key is null)
                {
                    continue;
                }

                foreach (var name in key.GetValueNames())
                {
                    if (key.GetValue(name) is byte[] { Length: > 0 } bytes)
                    {
                        result[name] = bytes[0] % 2 == 0;
                    }
                }
            }
        }

        return result;
    }

    private static async Task Tasks(CollectorContext ctx)
    {
        var tasks = await Sta.Run(() =>
        {
            var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler API not available");
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            var list = new List<object?[]>();

            void Walk(object folderObject)
            {
                dynamic folder = folderObject;
                string path = folder.Path;
                if (path.StartsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\SoftLanding", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // Task Scheduler collections are 1-based.
                dynamic folderTasks = folder.GetTasks(1); // 1 = include hidden
                int taskCount = folderTasks.Count;
                for (var t = 1; t <= taskCount; t++)
                {
                    dynamic task = folderTasks.Item(t);
                    string? action = null;
                    try
                    {
                        dynamic actions = task.Definition.Actions;
                        int actionCount = actions.Count;
                        for (var a = 1; a <= actionCount; a++)
                        {
                            dynamic item = actions.Item(a);
                            if ((int)item.Type == 0)
                            {
                                action = $"{item.Path} {item.Arguments}".Trim();
                                break;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Some tasks can't be read even as admin.
                    }

                    DateTime last = task.LastRunTime;
                    list.Add([
                        (string)task.Path,
                        TaskState((int)task.State),
                        last.Year > 2000 ? last : null,
                        last.Year > 2000 ? $"0x{(int)task.LastTaskResult:X}" : null,
                        Format.OneLine(action, 200),
                    ]);
                }

                dynamic children = folder.GetFolders(0);
                int childCount = children.Count;
                for (var c = 1; c <= childCount; c++)
                {
                    Walk((object)children.Item(c));
                }
            }

            Walk((object)service.GetFolder(@"\"));
            return list;
        });

        ctx.Section.Heading("Scheduled tasks (not from Microsoft)");
        ctx.Section.Table(["Task", "State", "Last run", "Last result", "Runs"], tasks, maxRows: 60);
    }

    private static string TaskState(int state) => state switch
    {
        1 => "Disabled",
        2 => "Queued",
        3 => "Ready",
        4 => "Running",
        _ => "Unknown",
    };

    private static void Services(CollectorContext ctx)
    {
        var services = Wmi.Query("SELECT Name, DisplayName, State, StartMode, PathName, DelayedAutoStart FROM Win32_Service");
        var companyCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        string? Company(string? pathName)
        {
            var exe = ExecutablePath(pathName);
            if (exe is null)
            {
                return null;
            }

            if (!companyCache.TryGetValue(exe, out var company))
            {
                try
                {
                    company = File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).CompanyName : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    company = null;
                }

                companyCache[exe] = company;
            }

            return company;
        }

        var thirdParty = services
            .Select(svc => (Service: svc, Company: Company(svc.Str("PathName"))))
            .Where(x => !(x.Company ?? string.Empty).Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                        && !(x.Service.Str("PathName") ?? string.Empty).Contains(@"\svchost.exe", StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Service.Str("DisplayName"))
            .ToList();

        var s = ctx.Section;
        s.Heading("Services not from Microsoft");
        s.Table(
            ["Service", "Name", "State", "Start", "Company", "Program"],
            thirdParty.Select(x => new object?[]
            {
                x.Service.Str("DisplayName"), x.Service.Str("Name"), x.Service.Str("State"), StartMode(x.Service), x.Company, Format.OneLine(x.Service.Str("PathName"), 160),
            }),
            maxRows: 80);

        var stopped = services
            .Where(svc => svc.Str("StartMode") == "Auto" && svc.Str("State") != "Running")
            .OrderBy(svc => svc.Str("DisplayName"))
            .ToList();
        s.Heading("Set to start automatically but not running");
        s.Text("Some delayed or trigger-start services stop by design once their work is done, so read this as a list of leads.");
        s.Table(["Service", "Name", "State", "Start"], stopped.Select(svc => new object?[] { svc.Str("DisplayName"), svc.Str("Name"), svc.Str("State"), StartMode(svc) }), maxRows: 40);

        var broken = stopped.Where(svc => CoreServices.Contains(svc.Str("Name"), StringComparer.OrdinalIgnoreCase)).Select(svc => svc.Str("DisplayName")).ToList();
        if (broken.Count > 0)
        {
            ctx.Finding(Severity.Warning, "Software", "Core Windows services aren't running", string.Join(", ", broken) + ". These normally always run.");
        }
    }

    private static string? StartMode(System.Management.ManagementBaseObject svc) =>
        svc.Str("StartMode") == "Auto" && svc.Bool("DelayedAutoStart") == true ? "Auto (delayed)" : svc.Str("StartMode");

    /// <summary>Pulls the .exe out of a service command line like "C:\Program Files\X\x.exe" -service.</summary>
    internal static string? ExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var text = Environment.ExpandEnvironmentVariables(commandLine.Trim());
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        var path = exe > 0 ? text[..(exe + 4)] : text.Split(' ')[0];
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path[@"\SystemRoot\".Length..]);
        }

        return path;
    }

    private sealed record Program(string Name, string? Version, string? Publisher, DateTime? Installed, double Size, bool PerUser);
}

using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

/// <summary>
/// Things a shop should spot before handing a PC back: remote access tools (common in scams), antivirus exclusions,
/// cleared logs, suspicious scheduled tasks, adware, paused updates, unsupported Windows and missing restore points.
/// </summary>
internal sealed class RisksCollector : Collector
{
    private static readonly (string Pattern, string Name)[] RemoteTools =
    [
        ("AnyDesk", "AnyDesk"), ("TeamViewer", "TeamViewer"), ("UltraViewer", "UltraViewer"), ("ScreenConnect|ConnectWise Control", "ScreenConnect"),
        ("LogMeIn", "LogMeIn"), ("GoTo ?Assist|GoTo Resolve|GoToMyPC", "GoTo"), ("RustDesk", "RustDesk"), ("Splashtop", "Splashtop"),
        ("Supremo", "Supremo"), ("RemotePC", "RemotePC"), ("Zoho Assist", "Zoho Assist"), ("AeroAdmin", "AeroAdmin"), ("Ammyy", "Ammyy Admin"),
        ("Action1", "Action1"), ("Atera", "Atera"), ("NinjaRMM|NinjaOne", "NinjaOne"), ("Remote Utilities", "Remote Utilities"), ("DWService", "DWService"),
        ("Chrome Remote Desktop", "Chrome Remote Desktop"), ("HopToDesk", "HopToDesk"), ("NetSupport", "NetSupport"),
    ];

    private static readonly string AdwarePattern =
        @"OneLaunch|Wave Browser|WebCompanion|Web Companion|ByteFence|PC Accelerate|Reimage|Restoro|Fortect|Segurazo|SAntivirus|Shift Browser|"
        + @"PDFast|Search Protect|Conduit|MyPC Backup|Advanced SystemCare|PC Cleaner|PC App Store|Driver Support|DriverFix|Outbyte|"
        + @"Smart PC Care|WinZip Driver Updater|Systweak|Auslogics BoostSpeed|CCleaner Browser|Avast Secure Browser|AVG Secure Browser|Opera GX Browser Assistant|"
        + @"Norton Safe Search|McAfee WebAdvisor|Yahoo.*Search|Bing Bar|Ask Toolbar";

    public override string Id => "risks";

    public override string Title => "Remote access, tampering and support status";

    public override string Summary => "Remote access tools, antivirus exclusions, cleared logs, odd scheduled tasks, adware, paused updates, Windows support, restore points";

    public override Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        var programs = InstalledPrograms();

        ctx.Try("Remote access tools", () =>
        {
            var processes = Process.GetProcesses().Select(p => { using (p) { return p.ProcessName; } }).ToList();
            var services = Wmi.TryQuery("SELECT Name, DisplayName, State, StartMode FROM Win32_Service", Wmi.Cimv2, out _);
            var rows = new List<object?[]>();
            foreach (var (pattern, name) in RemoteTools)
            {
                var installed = programs.FirstOrDefault(p => Regex.IsMatch(p.Name, pattern, RegexOptions.IgnoreCase));
                var service = services.FirstOrDefault(v => Regex.IsMatch((v.Str("DisplayName") ?? string.Empty) + " " + (v.Str("Name") ?? string.Empty), pattern, RegexOptions.IgnoreCase));
                var running = processes.Any(p => Regex.IsMatch(p, pattern.Replace(" ", string.Empty), RegexOptions.IgnoreCase));
                if (installed.Name is not null || service is not null || running)
                {
                    rows.Add([name, installed.Name is null ? "No (portable or leftover)" : $"Yes{(installed.Date is { } d ? $", {d:yyyy-MM-dd}" : string.Empty)}",
                        service is null ? null : $"{service.Str("State")}, {service.Str("StartMode")}", running ? "Yes" : "No"]);
                }
            }

            s.Heading("Remote access tools");
            if (rows.Count == 0)
            {
                s.Text("None found.");
                return;
            }

            s.Table(["Tool", "Installed", "Service", "Running now"], rows);
            ctx.Finding(Severity.Info, "Security", $"Remote access software: {string.Join(", ", rows.Select(r => r[0]))}",
                "Check the customer knows about each one. Scammers posing as tech support often install AnyDesk, TeamViewer or UltraViewer and leave them running. Unattended access (a service set to start automatically) is the bigger risk.");
        });

        ctx.Try("Antivirus exclusions", () =>
        {
            var pref = Wmi.TryQuery("SELECT ExclusionPath, ExclusionProcess, ExclusionExtension FROM MSFT_MpPreference", Wmi.Defender, out var error).FirstOrDefault();
            if (pref is null)
            {
                return;
            }

            var exclusions = pref.Strings("ExclusionPath").Select(x => $"folder {x}")
                .Concat(pref.Strings("ExclusionProcess").Select(x => $"program {x}"))
                .Concat(pref.Strings("ExclusionExtension").Select(x => $"extension {x}"))
                .Where(x => !x.Contains("N/A", StringComparison.OrdinalIgnoreCase))
                .ToList();
            s.Fields(("Defender exclusions", exclusions.Count == 0 ? "None" : string.Join("; ", exclusions)));
            if (exclusions.Count > 0)
            {
                var risky = exclusions.Any(x => Regex.IsMatch(x, @"^folder [A-Z]:\\?$|\\(AppData|Temp|Users\\Public|ProgramData)\b|extension \.?(exe|dll|ps1|bat|vbs)$", RegexOptions.IgnoreCase));
                ctx.Finding(risky ? Severity.Warning : Severity.Info, "Security", $"Defender has {exclusions.Count} exclusion(s)",
                    (risky ? "Some cover whole drives, user/temp folders or program file types, a trick malware uses to hide. " : "Check they were added on purpose (games and dev tools sometimes need them). ")
                    + string.Join("; ", exclusions.Take(6)));
            }
        });

        ctx.Try("Cleared event logs", () =>
        {
            var cleared = new List<string>();
            try
            {
                cleared.AddRange(EventLogs.Read("Security", $"*[System[EventID=1102 and {EventLogs.Within(30)}]]", 20, ctx.Token, messages: false).Select(e => $"Security log {Format.Date(e.Time)}"));
            }
            catch (Exception ex) when (ex is System.Diagnostics.Eventing.Reader.EventLogException or UnauthorizedAccessException)
            {
            }

            cleared.AddRange(EventLogs.Read("System", $"*[System[Provider[@Name='Microsoft-Windows-Eventlog'] and EventID=104 and {EventLogs.Within(30)}]]", 20, ctx.Token, messages: false)
                .Select(e => $"a log {Format.Date(e.Time)}"));
            s.Fields(("Event logs cleared (30 days)", cleared.Count == 0 ? "No" : string.Join(", ", cleared)));
            if (cleared.Count > 0)
            {
                ctx.Finding(Severity.Warning, "Security", "Event logs were cleared recently", $"{string.Join(", ", cleared.Take(4))}. Clean-up tools do this, but so do scammers and malware covering their tracks. Ask the customer.");
            }
        });

        ctx.Try("Scheduled tasks", () =>
        {
            var suspicious = new List<(string Task, string Action)>();
            var tasksRoot = Path.Combine(Environment.SystemDirectory, "Tasks");
            foreach (var file in Directory.EnumerateFiles(tasksRoot, "*", SearchOption.AllDirectories).Take(3000))
            {
                string text;
                try
                {
                    text = File.ReadAllText(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (Match m in Regex.Matches(text, @"<Command>([^<]+)</Command>\s*(?:<Arguments>([^<]*)</Arguments>)?", RegexOptions.IgnoreCase))
                {
                    var action = (m.Groups[1].Value + " " + System.Net.WebUtility.HtmlDecode(m.Groups[2].Value)).Trim();
                    if (Regex.IsMatch(action, @"\\AppData\\(Local\\Temp|Roaming)\\[^\\]+\.(exe|bat|cmd|vbs|js|ps1)|\\Users\\Public\\|\\Windows\\Temp\\|-enc(odedcommand)?\s|FromBase64String|mshta|regsvr32.+http|bitsadmin|certutil.+-urlcache|wscript.+\\AppData", RegexOptions.IgnoreCase))
                    {
                        suspicious.Add((file[(tasksRoot.Length + 1)..], action.Length > 160 ? action[..160] + "…" : action));
                    }
                }
            }

            s.Heading("Scheduled tasks that look suspicious");
            if (suspicious.Count == 0)
            {
                s.Text("None: no tasks run scripts from temp folders, encoded PowerShell or download tools.");
                return;
            }

            s.Table(["Task", "Runs"], suspicious.Select(t => new object?[] { t.Task, t.Action }));
            ctx.Finding(Severity.Warning, "Security", $"{suspicious.Count} scheduled task(s) look suspicious",
                "They run scripts from temp/AppData folders, encoded PowerShell or download tools, which is how a lot of malware stays on a PC. Check them with an on-demand scanner (Malwarebytes, Defender offline scan).");
        });

        ctx.Try("Adware", () =>
        {
            var adware = programs.Where(p => Regex.IsMatch(p.Name, AdwarePattern, RegexOptions.IgnoreCase)).Select(p => p.Name).Distinct().ToList();
            s.Fields(("Adware / unwanted programs", adware.Count == 0 ? "None recognised" : string.Join(", ", adware)));
            if (adware.Count > 0)
            {
                ctx.Finding(Severity.Info, "Software", $"Likely unwanted programs: {string.Join(", ", adware.Take(5))}",
                    "Bundled adware, fake optimisers or browser hijackers. Offer to remove them; they slow the PC and change browser settings.");
            }
        });

        ctx.Try("Windows Update", () =>
        {
            var pausedUntil = Native.Registry(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "PauseUpdatesExpiryTime") as string;
            var noAuto = Native.RegistryNumber(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate");
            var service = Wmi.First("SELECT StartMode FROM Win32_Service WHERE Name='wuauserv'")?.Str("StartMode");
            var paused = DateTime.TryParse(pausedUntil, out var until) && until > DateTime.Now;
            var text = service == "Disabled" ? "Service disabled" : noAuto == 1 ? "Automatic updates turned off by policy" : paused ? $"Paused until {until:yyyy-MM-dd}" : "Normal";
            s.Fields(("Windows Update", text));
            if (text != "Normal")
            {
                ctx.Finding(service == "Disabled" ? Severity.Warning : Severity.Info, "Updates", $"Windows Update: {text}",
                    "The PC won't get security fixes like this. Fine if deliberate (some tweaked or gaming setups), otherwise turn updates back on.");
            }
        });

        ctx.Try("Windows support", () =>
        {
            var os = Wmi.First("SELECT Caption, BuildNumber FROM Win32_OperatingSystem");
            var caption = os?.Str("Caption") ?? string.Empty;
            var build = int.TryParse(os?.Str("BuildNumber"), out var b) ? b : 0;
            var display = Native.Registry(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion") as string;
            var consumer = Regex.IsMatch(caption, "Home|Pro", RegexOptions.IgnoreCase) && !caption.Contains("Education", StringComparison.OrdinalIgnoreCase);
            string? problem = null;
            if (build is > 0 and < 22000)
            {
                problem = "Windows 10 reached end of support on 14 October 2025 (unless enrolled in Extended Security Updates).";
            }
            else if (consumer && build is > 0 and < 26200)
            {
                problem = $"Windows 11 {display} no longer gets security updates for Home and Pro. Update to the current version.";
            }

            s.Fields(("Windows support", problem ?? "Supported version"));
            if (problem is not null)
            {
                ctx.Finding(Severity.Warning, "Windows", "Windows version out of support", problem);
            }
        });

        ctx.Try("Restore points", () =>
        {
            var points = Wmi.TryQuery("SELECT CreationTime, Description FROM SystemRestore", @"root\default", out _)
                .Select(p => (Time: ManagementDate(p.Str("CreationTime")), Description: p.Str("Description")))
                .Where(p => p.Time is not null)
                .OrderByDescending(p => p.Time)
                .ToList();
            s.Fields(("Restore points", points.Count == 0 ? "None" : $"{points.Count}, newest {Format.Date(points[0].Time!.Value)} ({points[0].Description})"));
            if (points.Count == 0)
            {
                ctx.Finding(Severity.Info, "Windows", "No restore points",
                    "System Protection is off or has never made a point. Turn it on and create one before driver or registry work, so changes can be rolled back.");
            }
        });

        ctx.Try("Account", () =>
        {
            var user = Environment.UserName;
            var account = Wmi.First($"SELECT PasswordRequired FROM Win32_UserAccount WHERE LocalAccount=True AND Name='{user.Replace("'", "''")}'");
            if (account?.Bool("PasswordRequired") == false)
            {
                ctx.Finding(Severity.Info, "Security", $"The account {user} has no password",
                    "Anyone with the PC can sign in, and some remote tools allow access without a prompt. Suggest a password or PIN.");
            }
        });

        return Task.CompletedTask;
    }

    private static DateTime? ManagementDate(string? dmtf)
    {
        try
        {
            return dmtf is null ? null : System.Management.ManagementDateTimeConverter.ToDateTime(dmtf);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static List<(string Name, DateTime? Date)> InstalledPrograms()
    {
        var list = new List<(string, DateTime?)>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    foreach (var name in uninstall?.GetSubKeyNames() ?? [])
                    {
                        using var key = uninstall!.OpenSubKey(name);
                        if (key?.GetValue("DisplayName") is string display && display.Length > 0)
                        {
                            DateTime? date = key.GetValue("InstallDate") is string d && DateTime.TryParseExact(d, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var parsed) ? parsed : null;
                            list.Add((display, date));
                        }
                    }
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                }
            }
        }

        return list;
    }
}

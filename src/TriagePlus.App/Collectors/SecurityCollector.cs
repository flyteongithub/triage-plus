using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Health;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class SecurityCollector : Collector
{
    public override string Id => "security";

    public override string Title => "Security";

    public override string Summary => "Antivirus and Defender status, recent threats, firewall, UAC, TPM, BitLocker, accounts";

    public override Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;

        ctx.Try("Antivirus", () =>
        {
            var products = Wmi.TryQuery("SELECT displayName, productState, pathToSignedProductExe FROM AntiVirusProduct", Wmi.SecurityCenter, out var error);
            s.Heading("Antivirus");
            if (error is not null)
            {
                s.Note($"Security Center: {error}");
                return;
            }

            var decoded = products.Select(p =>
            {
                var (enabled, upToDate) = AvProductState.Decode(p.Long("productState") ?? 0);
                return (Name: p.Str("displayName") ?? "?", Enabled: enabled, UpToDate: upToDate);
            }).ToList();

            if (decoded.Count == 0)
            {
                s.Text("Windows Security Center lists no antivirus products (normal on Windows Server; see Defender below).");
            }
            else
            {
                s.Table(["Product", "Real-time protection", "Definitions"], decoded.Select(p => new object?[] { p.Name, p.Enabled ? "On" : "Off", p.UpToDate ? "Up to date" : "Out of date" }));
            }

            var active = decoded.Where(p => p.Enabled).ToList();
            if (decoded.Count > 0 && active.Count == 0)
            {
                ctx.Finding(Severity.Critical, "Security", "No antivirus is switched on", string.Join(", ", decoded.Select(p => p.Name)) + " registered but all off.");
            }

            if (active.Count > 1)
            {
                ctx.Finding(Severity.Warning, "Security", "More than one antivirus is active", string.Join(", ", active.Select(p => p.Name)) + ". Two real-time scanners slow the PC down and can conflict.");
            }

            foreach (var p in active.Where(p => !p.UpToDate))
            {
                ctx.Finding(Severity.Warning, "Security", $"{p.Name} definitions are out of date");
            }

            var firewalls = Wmi.TryQuery("SELECT displayName FROM FirewallProduct", Wmi.SecurityCenter, out _).Select(f => f.Str("displayName")).ToList();
            if (firewalls.Count > 0)
            {
                s.Fields(("Third-party firewall", string.Join(", ", firewalls)));
            }
        });

        ctx.Try("Microsoft Defender", () =>
        {
            var status = Wmi.TryQuery("SELECT * FROM MSFT_MpComputerStatus", Wmi.Defender, out var error).FirstOrDefault();
            if (status is null)
            {
                if (error is not null)
                {
                    s.Note($"Microsoft Defender: {error}");
                }

                return;
            }

            s.Heading("Microsoft Defender");
            s.Fields(
                ("Mode", status.Str("AMRunningMode")),
                ("Antivirus enabled", status.Bool("AntivirusEnabled")),
                ("Real-time protection", status.Bool("RealTimeProtectionEnabled")),
                ("Tamper protection", status.Bool("IsTamperProtected")),
                ("Definitions updated", status.Date("AntivirusSignatureLastUpdated")),
                ("Definitions version", status.Str("AntivirusSignatureVersion")),
                ("Last quick scan", status.Date("QuickScanEndTime")),
                ("Last full scan", status.Date("FullScanEndTime")),
                ("Engine version", status.Str("AMEngineVersion")));

            var mode = status.Str("AMRunningMode") ?? string.Empty;
            var age = status.Int("AntivirusSignatureAge");
            if (mode.Equals("Normal", StringComparison.OrdinalIgnoreCase) && age is > 7 and < 3650)
            {
                ctx.Finding(Severity.Warning, "Security", $"Defender definitions are {age} days old", "Windows Update or Defender updates may be failing.");
            }

            if (mode.Equals("Normal", StringComparison.OrdinalIgnoreCase) && status.Bool("RealTimeProtectionEnabled") == false)
            {
                ctx.Finding(Severity.Warning, "Security", "Defender real-time protection is off");
            }

            // Detections from the last 90 days, with names joined from MSFT_MpThreat.
            var threats = Wmi.TryQuery("SELECT ThreatID, ThreatName, SeverityID, IsActive FROM MSFT_MpThreat", Wmi.Defender, out _)
                .GroupBy(t => t.Long("ThreatID") ?? 0)
                .ToDictionary(g => g.Key, g => g.First());
            var since = DateTime.Now.AddDays(-90);
            var detections = Wmi.TryQuery("SELECT ThreatID, InitialDetectionTime, ThreatStatusID, ActionSuccess, Resources, ProcessName FROM MSFT_MpThreatDetection", Wmi.Defender, out _)
                .Where(d => d.Date("InitialDetectionTime") is { } t && t >= since)
                .OrderByDescending(d => d.Date("InitialDetectionTime"))
                .ToList();

            if (detections.Count > 0)
            {
                s.Text("Threats detected in the last 90 days:");
                s.Table(
                    ["Detected", "Threat", "Severity", "Outcome", "File / resource"],
                    detections.Select(d =>
                    {
                        threats.TryGetValue(d.Long("ThreatID") ?? 0, out var threat);
                        return new object?[]
                        {
                            d.Date("InitialDetectionTime"), threat?.Str("ThreatName") ?? $"Threat {d.Long("ThreatID")}",
                            ThreatSeverity(threat?.Int("SeverityID")), ThreatStatus(d.Int("ThreatStatusID")),
                            Format.OneLine(d.Strings("Resources").FirstOrDefault(), 160),
                        };
                    }),
                    maxRows: 20);

                var active = threats.Values.Where(t => t.Bool("IsActive") == true).Select(t => t.Str("ThreatName")).ToList();
                ctx.Finding(active.Count > 0 ? Severity.Critical : Severity.Warning, "Security",
                    active.Count > 0 ? "Defender reports active threats" : $"Defender found {detections.Count} threat(s) in the last 90 days",
                    active.Count > 0 ? string.Join(", ", active) : "Check they were removed and how they got in.");
            }
        });

        ctx.Try("Firewall and UAC", () =>
        {
            const string policy = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";
            var profiles = new[] { ("Domain", "DomainProfile"), ("Private", "StandardProfile"), ("Public", "PublicProfile") }
                .Select(p => (Name: p.Item1, On: Native.RegistryNumber($@"{policy}\{p.Item2}", "EnableFirewall")))
                .ToList();
            var uac = Native.RegistryNumber(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA");

            s.Heading("Firewall, UAC and encryption");
            s.Fields(
                ("Windows Firewall", string.Join(", ", profiles.Select(p => $"{p.Name} {(p.On switch { 1 => "on", 0 => "OFF", _ => "?" })}"))),
                ("User Account Control", uac switch { 0 => "OFF", 1 => "On", _ => null }));

            var off = profiles.Where(p => p.On == 0).Select(p => p.Name).ToList();
            if (off.Count > 0)
            {
                ctx.Finding(Severity.Warning, "Security", $"Windows Firewall is off ({string.Join(", ", off)})", "Fine only if another firewall is installed (see Antivirus).");
            }

            if (uac == 0)
            {
                ctx.Finding(Severity.Warning, "Security", "User Account Control is disabled", "Every program runs with full admin rights.");
            }
        });

        ctx.Try("TPM", () =>
        {
            var tpm = Wmi.TryQuery("SELECT IsEnabled_InitialValue, IsActivated_InitialValue, SpecVersion, ManufacturerIdTxt, ManufacturerVersion FROM Win32_Tpm", Wmi.Tpm, out var error).FirstOrDefault();
            if (tpm is null)
            {
                s.Fields(("TPM", error is null ? "None found (or turned off in the BIOS)" : $"Couldn't read: {error}"));
                if (error is null)
                {
                    ctx.Finding(Severity.Info, "Security", "No TPM found", "Windows 11 needs TPM 2.0; it may just be disabled in the BIOS (PTT / fTPM).");
                }

                return;
            }

            var spec = tpm.Str("SpecVersion")?.Split(',')[0].Trim();
            s.Fields(("TPM", $"Version {spec}, {(tpm.Bool("IsEnabled_InitialValue") == true ? "enabled" : "disabled")}, {tpm.Str("ManufacturerIdTxt")} firmware {tpm.Str("ManufacturerVersion")}"));
        });

        ctx.Try("BitLocker", () =>
        {
            var volumes = Wmi.TryQuery("SELECT DriveLetter, ProtectionStatus, ConversionStatus, EncryptionMethod, VolumeType FROM Win32_EncryptableVolume", Wmi.BitLocker, out var error);
            if (error is not null)
            {
                s.Note($"BitLocker: {error}");
                return;
            }

            var lettered = volumes.Where(v => v.Str("DriveLetter") is not null).ToList();
            s.Table(
                ["Drive", "BitLocker protection", "Encryption"],
                lettered.Select(v => new object?[] { v.Str("DriveLetter"), WindowsNames.BitLockerProtection(v.Int("ProtectionStatus") ?? 2), WindowsNames.BitLockerConversion(v.Int("ConversionStatus") ?? -1) }));

            // Encrypted but protection off = suspended or a clear key: anyone who takes the drive can read it.
            var clearKey = lettered.Where(v => v.Int("ProtectionStatus") == 0 && v.Int("ConversionStatus") is 1 or 2 or 3).Select(v => v.Str("DriveLetter")).ToList();
            if (clearKey.Count > 0)
            {
                ctx.Finding(Severity.Warning, "Security", $"Drive encrypted but BitLocker protection is off ({string.Join(", ", clearKey)})",
                    "The key is stored unprotected on the drive, so the encryption protects nothing and Windows may log BitLocker errors at boot. Either turn protection back on (manage-bde -protectors -enable C:) or decrypt (manage-bde -off C:).");
            }

            var protectedDrives = lettered.Where(v => v.Int("ProtectionStatus") == 1).Select(v => v.Str("DriveLetter")).ToList();
            if (protectedDrives.Count > 0)
            {
                ctx.Finding(Severity.Info, "Security", $"BitLocker is on ({string.Join(", ", protectedDrives)})",
                    "Get the recovery key (the customer's Microsoft account: aka.ms/myrecoverykey) before BIOS updates, board work or moving the drive.");
            }
        });

        ctx.Try("Accounts", () =>
        {
            var admins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var group = Wmi.First("SELECT Name, Domain FROM Win32_Group WHERE SID = 'S-1-5-32-544'");
            if (group is not null)
            {
                foreach (var member in Wmi.Query($"ASSOCIATORS OF {{Win32_Group.Domain='{group.Str("Domain")}',Name='{group.Str("Name")}'}} WHERE AssocClass = Win32_GroupUser ResultRole = PartComponent"))
                {
                    if (member.Str("Name") is { } name)
                    {
                        admins.Add(name);
                    }
                }
            }

            var users = Wmi.Query("SELECT Name, FullName, Disabled, Lockout, PasswordRequired FROM Win32_UserAccount WHERE LocalAccount = TRUE");
            s.Heading("Local accounts");
            s.Table(
                ["Account", "Full name", "Administrator", "Enabled", "Password required"],
                users.Select(u => new object?[] { u.Str("Name"), u.Str("FullName"), admins.Contains(u.Str("Name") ?? "?"), u.Bool("Disabled") == false, u.Bool("PasswordRequired") }));
            var others = admins.Where(a => users.All(u => !string.Equals(u.Str("Name"), a, StringComparison.OrdinalIgnoreCase))).ToList();
            if (others.Count > 0)
            {
                s.Fields(("Other administrators (Microsoft/domain accounts or groups)", string.Join(", ", others)));
            }
        });

        return Task.CompletedTask;
    }

    private static string? ThreatSeverity(int? id) => id switch
    {
        1 => "Low",
        2 => "Moderate",
        4 => "High",
        5 => "Severe",
        null => null,
        _ => $"Level {id}",
    };

    private static string? ThreatStatus(int? id) => id switch
    {
        1 => "Detected",
        2 => "Cleaned",
        3 => "Quarantined",
        4 => "Removed",
        5 => "Allowed",
        6 => "Blocked",
        102 => "Quarantine failed",
        103 => "Remove failed",
        104 => "Allow failed",
        105 => "Abandoned",
        107 => "Block failed",
        null => null,
        _ => $"Status {id}",
    };
}

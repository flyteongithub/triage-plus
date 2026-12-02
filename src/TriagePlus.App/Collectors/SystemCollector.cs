using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Health;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class SystemCollector : Collector
{
    private const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public override string Id => "system";

    public override string Title => "System";

    public override string Summary => "Make, model, serial, Windows version, BIOS, uptime, activation";

    public override Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;

        ctx.Try("Computer", () =>
        {
            var cs = Wmi.First("SELECT Name, Domain, PartOfDomain, Workgroup, Manufacturer, Model, SystemFamily, SystemSKUNumber, UserName, HypervisorPresent FROM Win32_ComputerSystem");
            var product = Wmi.First("SELECT IdentifyingNumber, UUID FROM Win32_ComputerSystemProduct");
            var enclosure = Wmi.First("SELECT ChassisTypes, SerialNumber FROM Win32_SystemEnclosure");
            var chassis = enclosure?.Get("ChassisTypes") is ushort[] types
                ? string.Join(", ", types.Select(t => WindowsNames.Chassis(t)).Where(t => t.Length > 0))
                : null;

            s.Heading("Computer").Fields(
                ("Computer name", cs?.Str("Name")),
                ("Manufacturer", cs?.Str("Manufacturer")),
                ("Model", cs?.Str("Model")),
                ("Family", cs?.Str("SystemFamily")),
                ("SKU", cs?.Str("SystemSKUNumber")),
                ("Serial number", product?.Str("IdentifyingNumber") ?? enclosure?.Str("SerialNumber")),
                ("Chassis", chassis),
                ("Domain / workgroup", cs?.Bool("PartOfDomain") == true ? $"Domain: {cs.Str("Domain")}" : $"Workgroup: {cs?.Str("Workgroup") ?? cs?.Str("Domain")}"),
                ("Signed-in user", cs?.Str("UserName")),
                ("Running in a virtual machine", (cs?.Str("Model") ?? string.Empty).Contains("Virtual", StringComparison.OrdinalIgnoreCase) ? "Yes" : null));
        });

        ctx.Try("Windows", () =>
        {
            var os = Wmi.First("SELECT Caption, Version, BuildNumber, OSArchitecture, InstallDate, LastBootUpTime, SystemDrive, MUILanguages, Locale FROM Win32_OperatingSystem");
            var build = os?.Str("BuildNumber");
            var ubr = Native.RegistryNumber(CurrentVersion, "UBR");
            var lastBoot = os?.Date("LastBootUpTime");
            var uptime = lastBoot is { } boot ? DateTime.Now - boot : (TimeSpan?)null;
            var fastStartup = Native.RegistryNumber(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled");

            s.Heading("Windows").Fields(
                ("Edition", os?.Str("Caption")),
                ("Version", Native.Registry(CurrentVersion, "DisplayVersion") as string),
                ("Build", build is null ? null : ubr is null ? build : $"{build}.{ubr}"),
                ("Architecture", os?.Str("OSArchitecture")),
                ("Installed", os?.Date("InstallDate")),
                ("Last full boot", lastBoot),
                ("Uptime", uptime),
                ("Fast Startup", fastStartup switch { 1 => "On", 0 => "Off", _ => null }),
                ("Language", string.Join(", ", os?.Strings("MUILanguages") ?? [])),
                ("Time zone", TimeZoneInfo.Local.DisplayName));

            if (uptime is { } up)
            {
                ctx.Finding(Checks.Uptime(up));
            }
        });

        ctx.Try("Activation", () =>
        {
            var licences = Wmi.Query("SELECT Name, LicenseStatus FROM SoftwareLicensingProduct WHERE PartialProductKey IS NOT NULL AND ApplicationID='55c92734-d682-4d71-983e-d6ec3f16059f'");
            var windows = licences.FirstOrDefault(l => l.Int("LicenseStatus") == 1) ?? licences.FirstOrDefault();
            if (windows is null)
            {
                s.Fields(("Activation", "No Windows product key found"));
                ctx.Finding(Severity.Warning, "System", "Windows has no product key installed");
                return;
            }

            var status = windows.Int("LicenseStatus") switch
            {
                1 => "Activated",
                0 => "Unlicensed",
                2 => "Initial grace period",
                3 => "Additional grace period",
                4 => "Non-genuine grace period",
                5 => "Notification mode (not activated)",
                6 => "Extended grace period",
                var x => $"Status {x}",
            };
            s.Fields(("Activation", $"{status} ({windows.Str("Name")})"));
            if (windows.Int("LicenseStatus") != 1)
            {
                ctx.Finding(Severity.Warning, "System", "Windows isn't activated", status);
            }
        });

        ctx.Try("Firmware", () =>
        {
            var bios = Wmi.First("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS");
            var board = Wmi.First("SELECT Manufacturer, Product, Version FROM Win32_BaseBoard");
            var firmware = Native.FirmwareType();
            var secureBoot = Native.RegistryNumber(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled");
            var biosDate = bios?.Date("ReleaseDate");

            s.Heading("Firmware and motherboard").Fields(
                ("BIOS", $"{bios?.Str("Manufacturer")} {bios?.Str("SMBIOSBIOSVersion")}".Trim()),
                ("BIOS date", biosDate?.ToString("yyyy-MM-dd")),
                ("Boot mode", firmware),
                ("Secure Boot", secureBoot switch { 1 => "On", 0 => "Off", _ => firmware == "Legacy BIOS" ? "Not available (legacy BIOS mode)" : null }),
                ("Motherboard", $"{board?.Str("Manufacturer")} {board?.Str("Product")} {board?.Str("Version")}".Trim()));

            if (firmware == "Legacy BIOS")
            {
                ctx.Finding(Severity.Info, "System", "Windows boots in legacy BIOS mode", "Windows 11 needs UEFI with Secure Boot; converting the disk to GPT (mbr2gpt) is needed first.");
            }
            else if (secureBoot == 0)
            {
                ctx.Finding(Severity.Info, "System", "Secure Boot is off");
            }
        });

        ctx.Try("Pending restart", () =>
        {
            var reasons = new List<string>();
            if (Native.RegistryKeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
            {
                reasons.Add("Windows servicing");
            }

            if (Native.RegistryKeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
            {
                reasons.Add("Windows Update");
            }

            if (Native.Registry(@"SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations") is string[] { Length: > 0 })
            {
                reasons.Add("file operations waiting for a restart");
            }

            s.Fields(("Restart pending", reasons.Count == 0 ? "No" : "Yes: " + string.Join(", ", reasons)));
            if (reasons.Contains("Windows servicing") || reasons.Contains("Windows Update"))
            {
                ctx.Finding(Severity.Warning, "System", "A restart is pending", "Updates are waiting for a restart: " + string.Join(", ", reasons) + ". Restart before deeper diagnosis.");
            }
        });

        return Task.CompletedTask;
    }
}

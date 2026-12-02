using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class DevicesCollector : Collector
{
    public override string Id => "devices";

    public override string Title => "Devices and drivers";

    public override string Summary => "Device Manager problems (yellow bangs), third-party drivers";

    /// <summary>Intel dates its INF-only chipset drivers 1968-07-18 on purpose; that isn't a real date.</summary>
    private static string? DriverDate(System.Management.ManagementBaseObject d) =>
        d.Date("DriverDate") is { } date ? (date.Year < 1990 ? "(placeholder)" : date.ToString("yyyy-MM-dd")) : null;

    public override Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;

        ctx.Try("Problem devices", () =>
        {
            var problems = Wmi.Query("SELECT Name, PNPClass, DeviceID, ConfigManagerErrorCode, Manufacturer FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0")
                .OrderBy(d => DeviceErrors.IsBenign(d.Int("ConfigManagerErrorCode") ?? 0))
                .ThenBy(d => d.Str("PNPClass"))
                .ToList();

            s.Heading("Devices with problems (Device Manager)");
            s.Table(
                ["Device", "Class", "Problem", "Maker", "Hardware ID"],
                problems.Select(d => new object?[]
                {
                    d.Str("Name") ?? "(unknown device)", d.Str("PNPClass"), DeviceErrors.Describe(d.Int("ConfigManagerErrorCode") ?? 0),
                    d.Str("Manufacturer"), d.Str("DeviceID"),
                }));

            foreach (var d in problems.Where(d => !DeviceErrors.IsBenign(d.Int("ConfigManagerErrorCode") ?? 0)))
            {
                var code = d.Int("ConfigManagerErrorCode") ?? 0;
                ctx.Finding(Severity.Warning, "Devices", $"{d.Str("Name") ?? "Unknown device"}: {DeviceErrors.Describe(code)}",
                    $"Class {d.Str("PNPClass") ?? "unknown"}, hardware ID {d.Str("DeviceID")}.");
            }
        });

        ctx.Try("Drivers", () =>
        {
            var drivers = Wmi.Query("SELECT DeviceName, DeviceClass, DriverProviderName, DriverVersion, DriverDate, IsSigned, InfName FROM Win32_PnPSignedDriver", timeoutSeconds: 120)
                .Where(d => d.Str("DeviceName") is not null)
                .ToList();

            ctx.WriteCsv("drivers.csv", ["Device", "Class", "Provider", "Version", "Date", "Signed", "INF"],
                drivers.OrderBy(d => d.Str("DeviceClass")).ThenBy(d => d.Str("DeviceName")).Select(d => new object?[]
                {
                    d.Str("DeviceName"), d.Str("DeviceClass"), d.Str("DriverProviderName"), d.Str("DriverVersion"),
                    DriverDate(d), d.Bool("IsSigned"), d.Str("InfName"),
                }));

            var thirdParty = drivers
                .Where(d => d.Str("DriverProviderName") is { } p && !p.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
                .GroupBy(d => (d.Str("DeviceName"), d.Str("DriverVersion")))
                .Select(g => g.First())
                .OrderBy(d => d.Str("DeviceClass"))
                .ThenBy(d => d.Str("DeviceName"))
                .ToList();

            s.Heading("Third-party drivers");
            s.Text($"{drivers.Count} devices have drivers; {thirdParty.Count} use drivers not from Microsoft. Full list in raw/drivers.csv.");
            s.Table(
                ["Device", "Class", "Provider", "Version", "Date", "Signed"],
                thirdParty.Select(d => new object?[]
                {
                    d.Str("DeviceName"), d.Str("DeviceClass"), d.Str("DriverProviderName"), d.Str("DriverVersion"),
                    DriverDate(d), d.Bool("IsSigned"),
                }),
                maxRows: 120);

            var unsigned = drivers.Where(d => d.Bool("IsSigned") == false).Select(d => d.Str("DeviceName")).Distinct().ToList();
            if (unsigned.Count > 0)
            {
                ctx.Finding(Severity.Info, "Devices", $"{unsigned.Count} unsigned driver(s)", string.Join(", ", unsigned.Take(8)));
            }
        });

        return Task.CompletedTask;
    }
}

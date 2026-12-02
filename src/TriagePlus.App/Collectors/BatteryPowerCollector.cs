using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Health;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed class BatteryPowerCollector : Collector
{
    public override string Id => "power";

    public override string Title => "Battery and power";

    public override string Summary => "Battery wear and cycles, charger, power plan, what's keeping the PC awake";

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        var hasBattery = false;

        ctx.Try("Battery", () =>
        {
            var batteries = Wmi.Query("SELECT Name, EstimatedChargeRemaining, BatteryStatus, EstimatedRunTime FROM Win32_Battery");
            if (batteries.Count == 0)
            {
                s.Fields(("Battery", "None (desktop, or the battery isn't detected)"));
                return;
            }

            hasBattery = true;
            var design = Wmi.TryQuery("SELECT InstanceName, DesignedCapacity, DeviceName, ManufactureName, SerialNumber FROM BatteryStaticData", Wmi.RootWmi, out _);
            var full = Wmi.TryQuery("SELECT InstanceName, FullChargedCapacity FROM BatteryFullChargedCapacity", Wmi.RootWmi, out _);
            var cycles = Wmi.TryQuery("SELECT InstanceName, CycleCount FROM BatteryCycleCount", Wmi.RootWmi, out _);
            var status = Wmi.TryQuery("SELECT InstanceName, RemainingCapacity, PowerOnline, Charging, Discharging, Voltage, ChargeRate, DischargeRate FROM BatteryStatus", Wmi.RootWmi, out _);

            s.Heading("Battery");
            for (var i = 0; i < Math.Max(batteries.Count, design.Count); i++)
            {
                var basic = batteries.ElementAtOrDefault(i);
                var d = design.ElementAtOrDefault(i);
                var key = d?.Str("InstanceName");
                var f = full.FirstOrDefault(x => x.Str("InstanceName") == key) ?? full.ElementAtOrDefault(i);
                var c = cycles.FirstOrDefault(x => x.Str("InstanceName") == key) ?? cycles.ElementAtOrDefault(i);
                var st = status.FirstOrDefault(x => x.Str("InstanceName") == key) ?? status.ElementAtOrDefault(i);

                var designCap = d?.Long("DesignedCapacity") ?? 0;
                var fullCap = f?.Long("FullChargedCapacity") ?? 0;
                var cycleCount = c?.Int("CycleCount");
                var runtime = basic?.Int("EstimatedRunTime");

                s.Fields(
                    ("Battery", $"{d?.Str("ManufactureName")} {d?.Str("DeviceName") ?? basic?.Str("Name")}".Trim()),
                    ("Charge", basic?.Int("EstimatedChargeRemaining") is { } pct ? $"{pct}%" : null),
                    ("Design capacity", designCap > 0 ? $"{designCap} mWh" : null),
                    ("Full charge capacity", fullCap > 0 ? $"{fullCap} mWh" : null),
                    ("Health", designCap > 0 && fullCap > 0 ? Format.Percent((double)fullCap / designCap) + " of design capacity" : null),
                    ("Charge cycles", cycleCount is > 0 ? cycleCount : null),
                    ("Charger connected", st?.Bool("PowerOnline")),
                    ("Charging", st?.Bool("Charging")),
                    ("Charge / discharge rate", st is null ? null : $"{st.Long("ChargeRate")} / {st.Long("DischargeRate")} mW"),
                    ("Estimated runtime", runtime is > 0 and < 71582788 ? TimeSpan.FromMinutes(runtime.Value) : null),
                    ("Serial", d?.Str("SerialNumber")));

                ctx.Finding(Checks.BatteryHealth(designCap, fullCap, cycleCount));
                if (st?.Bool("PowerOnline") == true && st.Bool("Charging") == false && basic?.Int("EstimatedChargeRemaining") is < 80)
                {
                    ctx.Finding(Severity.Info, "Battery", "Plugged in but not charging",
                        $"At {basic.Int("EstimatedChargeRemaining")}% with the charger connected. Could be a charge limit setting, a low-wattage charger or a battery/charging fault.");
                }
            }
        });

        await ctx.TryAsync("Power settings", async () =>
        {
            s.Heading("Power settings");
            var plan = await ctx.RunAsync("powercfg.exe", "/getactivescheme", TimeSpan.FromSeconds(20));
            s.Fields(("Power plan", plan.Output.Contains(':') ? plan.Output[(plan.Output.IndexOf(':') + 1)..].Trim() : plan.Output));

            var states = await ctx.RunAsync("powercfg.exe", "/a", TimeSpan.FromSeconds(20));
            s.Text("Sleep states (powercfg /a):");
            s.Code(states.Output, 25);

            var requests = await ctx.RunAsync("powercfg.exe", "/requests", TimeSpan.FromSeconds(20));
            s.Text("What is keeping the PC awake right now (powercfg /requests):");
            s.Code(requests.Output, 30);

            var wake = await ctx.RunAsync("powercfg.exe", "/lastwake", TimeSpan.FromSeconds(20));
            s.Text("Last wake source (powercfg /lastwake):");
            s.Code(wake.Output, 15);

            var timers = await ctx.RunAsync("powercfg.exe", "/waketimers", TimeSpan.FromSeconds(20));
            ctx.WriteRaw("powercfg-waketimers.txt", timers.Output);
        });

        if (hasBattery)
        {
            await ctx.TryAsync("Battery report", async () =>
            {
                var path = ctx.RawPath("battery-report.html");
                var result = await ctx.RunAsync("powercfg.exe", $"/batteryreport /output \"{path}\"", TimeSpan.FromSeconds(60));
                if (!File.Exists(path))
                {
                    s.Note($"Battery report: {Format.OneLine(result.Output, 200)}");
                }
                else
                {
                    s.Fields(("Battery report", "Saved to raw/battery-report.html (capacity history and usage)"));
                }
            });
        }
    }
}

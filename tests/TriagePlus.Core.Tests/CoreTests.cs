using TriagePlus.Core;
using TriagePlus.Core.Events;
using TriagePlus.Core.Health;
using TriagePlus.Core.Lookups;
using TriagePlus.Core.Reporting;

namespace TriagePlus.Core.Tests;

public class FormatTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(512110190592, "477 GB")]
    [InlineData(17179869184, "16 GB")]
    public void Bytes_use_windows_units(double bytes, string expected) =>
        Assert.Equal(expected, Format.Bytes(bytes));

    [Fact]
    public void Duration_is_short_and_readable()
    {
        Assert.Equal("3d 4h", Format.Duration(new TimeSpan(3, 4, 12, 0)));
        Assert.Equal("2h 5m", Format.Duration(new TimeSpan(2, 5, 0)));
        Assert.Equal("4.5 s", Format.Duration(TimeSpan.FromSeconds(4.5)));
        Assert.Equal("1m 30s", Format.Duration(TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public void OneLine_collapses_whitespace_and_truncates()
    {
        Assert.Equal("a b c", Format.OneLine("  a\r\n\tb   c "));
        var cut = Format.OneLine(new string('x', 500), 50);
        Assert.Equal(50, cut.Length);
        Assert.EndsWith("…", cut);
    }

    [Fact]
    public void Values_format_consistently()
    {
        Assert.Equal("Yes", Format.Value(true));
        Assert.Equal("2026-12-02 10:15", Format.Value(new DateTime(2026, 12, 2, 10, 15, 0)));
        Assert.Equal("a, b", Format.Value(new[] { "a", "", "b" }));
        Assert.Equal(string.Empty, Format.Value(null));
    }

    [Fact]
    public void FileSafe_strips_bad_characters() =>
        Assert.Equal("DESKTOP-AB-C", Format.FileSafe("DESKTOP AB:C"));
}

public class MarkdownTests
{
    private static ReportDocument Doc() => new()
    {
        ComputerName = "TEST-PC",
        ToolVersion = "0.1.0",
        StartedAt = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero),
        IsAdministrator = true,
        RunAs = "TEST-PC\\emile",
        EventDays = 7,
        Symptoms = "Random restarts\nwhile gaming",
    };

    [Fact]
    public void Report_has_job_findings_sections_and_notes()
    {
        var doc = Doc();
        doc.Findings.Add(new Finding(Severity.Info, "System", "Info one"));
        doc.Findings.Add(new Finding(Severity.Critical, "Storage", "Disk failing", "5 pending"));
        var section = new Section("system", "System");
        section.Fields(("Model", "XPS 15"), ("Empty", ""), ("Missing", null));
        section.Table(["A", "B"], [["1", "x|y"], ["2", null]]);
        doc.Sections.Add(section);
        doc.Sections.Add(new Section("empty", "Nothing here"));
        doc.Outcomes.Add(new CollectorOutcome("System", TimeSpan.FromSeconds(2), "OK", null));

        var md = MarkdownRenderer.Render(doc);

        Assert.Contains("# Triage+ diagnostic report: TEST-PC", md);
        Assert.Contains("  > Random restarts", md);
        Assert.Contains("  > while gaming", md);
        Assert.True(md.IndexOf("CRITICAL", StringComparison.Ordinal) < md.IndexOf("| INFO", StringComparison.Ordinal), "worst findings first");
        Assert.Contains("- Model: XPS 15", md);
        Assert.DoesNotContain("Empty:", md);
        Assert.DoesNotContain("Missing", md);
        Assert.Contains("x\\|y", md);
        Assert.DoesNotContain("## Nothing here", md);
        Assert.Contains("## Collection notes", md);
    }

    [Fact]
    public void Long_tables_say_how_many_were_left_out()
    {
        var section = new Section("s", "S").Table(["N"], Enumerable.Range(0, 10).Select(i => new object?[] { i }), maxRows: 3);
        var table = Assert.IsType<TableBlock>(section.Blocks.Single());
        Assert.Equal(3, table.Rows.Count);
        Assert.Equal(10, table.TotalRows);
    }

    [Fact]
    public void Code_blocks_are_trimmed()
    {
        var text = string.Join("\r\n", Enumerable.Range(0, 100).Select(i => $"line {i}")) + "\r\n\r\n";
        var section = new Section("s", "S").Code(text, maxLines: 10);
        var code = Assert.IsType<CodeBlock>(section.Blocks.Single());
        Assert.StartsWith("line 0\nline 1", code.Text);
        Assert.Contains("90 more lines", code.Text);
    }
}

public class EventTests
{
    private static LogEvent E(int minutes, int level, string provider, int id, string? message = null) =>
        new("System", new DateTime(2026, 12, 1).AddMinutes(minutes), level, provider, id, message);

    [Fact]
    public void Grouping_folds_repeats_and_puts_worst_first()
    {
        var groups = EventGrouper.Group(
        [
            E(1, 3, "Service Control Manager", 7031, "old"),
            E(2, 3, "Service Control Manager", 7031, "new"),
            E(3, 3, "Service Control Manager", 7031, null),
            E(4, 2, "disk", 7, "bad block"),
            E(5, 1, "Microsoft-Windows-Kernel-Power", 41),
        ]);

        Assert.Equal(3, groups.Count);
        Assert.Equal(41, groups[0].EventId);
        Assert.Equal(7, groups[1].EventId);
        var scm = groups[2];
        Assert.Equal(3, scm.Count);
        Assert.Equal("new", scm.Message);
        Assert.Equal(new DateTime(2026, 12, 1).AddMinutes(1), scm.First);
        Assert.Equal(new DateTime(2026, 12, 1).AddMinutes(3), scm.Last);
    }

    [Fact]
    public void Bugcheck_codes_come_out_of_the_event()
    {
        var e = E(0, 2, "Microsoft-Windows-WER-SystemErrorReporting", 1001,
            "The computer has rebooted from a bugcheck.  The bugcheck was: 0x0000009f (0xffffd30c, 0x2). A dump was saved in: C:\\Windows\\MEMORY.DMP.");
        Assert.Equal(0x9F, NotableEvents.BugCheckFrom(e));
        Assert.Equal("DRIVER_POWER_STATE_FAILURE", BugChecks.Name(0x9F));
        Assert.Contains("Stop code 0x9F DRIVER_POWER_STATE_FAILURE", NotableEvents.Describe(e));
    }

    [Fact]
    public void Kernel_power_41_explains_itself()
    {
        var withBugcheck = E(0, 1, "Microsoft-Windows-Kernel-Power", 41) with
        {
            Data = new Dictionary<string, string> { ["BugcheckCode"] = "278", ["PowerButtonTimestamp"] = "0" },
        };
        Assert.Contains("bugcheck 0x116 VIDEO_TDR_FAILURE", NotableEvents.Describe(withBugcheck));

        var powerLoss = E(0, 1, "Microsoft-Windows-Kernel-Power", 41) with
        {
            Data = new Dictionary<string, string> { ["BugcheckCode"] = "0", ["PowerButtonTimestamp"] = "0" },
        };
        Assert.Contains("lost power", NotableEvents.Describe(powerLoss));
    }

    [Fact]
    public void Rules_classify_by_provider_id_and_level()
    {
        var uncorrected = E(0, 2, "Microsoft-Windows-WHEA-Logger", 18);
        var corrected = E(0, 3, "Microsoft-Windows-WHEA-Logger", 17);
        Assert.Equal(Severity.Critical, NotableEvents.Classify(uncorrected, NotableEvents.Problems)!.Severity);
        Assert.Equal(Severity.Warning, NotableEvents.Classify(corrected, NotableEvents.Problems)!.Severity);
        Assert.Equal("Storage controller reset", NotableEvents.Classify(E(0, 3, "stornvme", 129), NotableEvents.Problems)!.Category);
        Assert.Null(NotableEvents.Classify(E(0, 2, "disk", 999), NotableEvents.Problems));
    }
}

public class HealthTests
{
    [Fact]
    public void Smart_attributes_parse_from_vendor_data()
    {
        var data = new byte[512];
        void Put(int slot, byte id, byte current, long raw)
        {
            var o = 2 + (slot * 12);
            data[o] = id;
            data[o + 3] = current;
            data[o + 4] = current;
            for (var b = 0; b < 6; b++)
            {
                data[o + 5 + b] = (byte)(raw >> (8 * b));
            }
        }

        Put(0, 5, 100, 12);
        Put(1, 9, 95, 20_000);
        Put(2, 194, 70, 0x00_28_14_00_00_1E); // 30 °C with min/max packed above it
        Put(3, 197, 100, 2);

        var attributes = SmartParser.Parse(data);

        Assert.Equal(4, attributes.Count);
        Assert.Equal(12, attributes.Single(a => a.Id == 5).Raw);
        Assert.Equal(20_000, attributes.Single(a => a.Id == 9).Raw);
        Assert.Equal(30, attributes.Single(a => a.Id == 194).Raw);
        Assert.Equal("Current pending sectors", attributes.Single(a => a.Id == 197).Name);

        var findings = Checks.Smart("Disk 0", attributes).ToList();
        Assert.Contains(findings, f => f.Severity == Severity.Critical && f.Title.Contains("unreadable"));
        Assert.Contains(findings, f => f.Severity == Severity.Warning && f.Title.Contains("reallocated"));
    }

    [Fact]
    public void Nvme_health_log_parses()
    {
        var log = new byte[512];
        log[0] = 0x04;
        BitConverter.GetBytes((ushort)(273 + 41)).CopyTo(log, 1);
        log[3] = 100;
        log[4] = 10;
        log[5] = 3;
        BitConverter.GetBytes(1_000_000UL).CopyTo(log, 48);
        BitConverter.GetBytes(1234UL).CopyTo(log, 128);
        BitConverter.GetBytes(56UL).CopyTo(log, 144);
        BitConverter.GetBytes(2UL).CopyTo(log, 160);

        var h = NvmeHealth.Parse(log)!;

        Assert.Equal(41, h.TemperatureCelsius);
        Assert.Equal(3, h.PercentageUsed);
        Assert.Equal(1234UL, h.PowerOnHours);
        Assert.Equal(56UL, h.UnsafeShutdowns);
        Assert.Equal(512_000_000_000.0, h.BytesWritten);
        Assert.Equal(["reliability degraded by media errors"], h.CriticalWarnings());

        var findings = Checks.Nvme("Disk 1", h).ToList();
        Assert.Equal(2, findings.Count(f => f.Severity == Severity.Critical));
    }

    [Theory]
    [InlineData(397568, true, true)]   // Defender on, up to date
    [InlineData(393472, false, true)]  // off
    [InlineData(397584, true, false)]  // on, out of date
    public void Av_product_state_decodes(long state, bool enabled, bool upToDate) =>
        Assert.Equal((enabled, upToDate), AvProductState.Decode(state));

    [Fact]
    public void Free_space_thresholds()
    {
        const double GB = 1024.0 * 1024 * 1024;
        Assert.Null(Checks.FreeSpace("D:", 1000 * GB, 200 * GB, false));
        Assert.Equal(Severity.Warning, Checks.FreeSpace("C:", 500 * GB, 12 * GB, true)!.Severity);
        Assert.Equal(Severity.Critical, Checks.FreeSpace("C:", 500 * GB, 3 * GB, true)!.Severity);
        Assert.Null(Checks.FreeSpace("D:", 2000 * GB, 150 * GB, false));
        Assert.Equal(Severity.Warning, Checks.FreeSpace("D:", 2000 * GB, 50 * GB, false)!.Severity);
    }

    [Fact]
    public void Battery_health_thresholds()
    {
        Assert.Null(Checks.BatteryHealth(50000, 45000, 100));
        Assert.Equal(Severity.Warning, Checks.BatteryHealth(50000, 35000, null)!.Severity);
        Assert.Equal(Severity.Critical, Checks.BatteryHealth(50000, 20000, 900)!.Severity);
        Assert.Null(Checks.BatteryHealth(0, 20000, null));
    }

    [Fact]
    public void Device_error_codes_have_meanings()
    {
        Assert.Contains("Code 43", DeviceErrors.Describe(43));
        Assert.True(DeviceErrors.IsBenign(22));
        Assert.False(DeviceErrors.IsBenign(28));
    }
}

public class RealDataTests
{
    private static LogEvent E(DateTime t, string provider, int id, string? message = null) =>
        new("System", t, 3, provider, id, message);

    [Fact]
    public void Throttling_bursts_collapse_to_one_incident_per_minute()
    {
        var rule = NotableEvents.Problems.Single(r => r.Category == "CPU throttled");
        var boot1 = new DateTime(2026, 12, 1, 0, 25, 10);
        var boot2 = new DateTime(2026, 11, 30, 23, 4, 5);
        var events = Enumerable.Range(0, 8).Select(i => (E(boot1.AddSeconds(i % 3), "Microsoft-Windows-Kernel-Processor-Power", 37, $"processor {12 + i}"), rule))
            .Concat(Enumerable.Range(0, 8).Select(i => (E(boot2, "Microsoft-Windows-Kernel-Processor-Power", 37), rule)));

        var incidents = NotableEvents.Collapse(events);

        Assert.Equal(2, incidents.Count);
        Assert.Equal(8, incidents[0].Count);
        Assert.Contains("logged 8 times", incidents[0].Detail);
    }

    [Fact]
    public void Unexpected_shutdowns_are_not_counted_twice()
    {
        var kp41 = E(DateTime.Now, "Microsoft-Windows-Kernel-Power", 41);
        var e6008 = E(DateTime.Now, "EventLog", 6008, "The previous system shutdown at 00:03:47 on 01/12/2026 was unexpected.");
        Assert.NotNull(NotableEvents.Classify(kp41, NotableEvents.Problems));
        Assert.Null(NotableEvents.Classify(e6008, NotableEvents.Problems));
        Assert.Equal("Last seen running", NotableEvents.Classify(e6008, NotableEvents.PowerHistory)!.Category);
    }

    [Fact]
    public void Healthy_ntfs_98_is_not_a_problem()
    {
        var healthy = new LogEvent("System", DateTime.Now, 4, "Ntfs", 98, "Volume C: is healthy. No action is needed.");
        Assert.Null(NotableEvents.Classify(healthy, NotableEvents.Problems));
    }

    [Fact]
    public void Invisible_direction_marks_are_removed() =>
        Assert.Equal("at 00:03:47 on 01/12/2026", Format.OneLine("at 00:03:47 on ‎01/‎12/‎2026"));

    [Fact]
    public void Dump_header_gives_the_stop_code()
    {
        var header = new byte[CrashDump.HeaderBytes];
        "PAGEDU64"u8.CopyTo(header);
        BitConverter.GetBytes(0x133u).CopyTo(header, 0x38);
        BitConverter.GetBytes(0x500UL).CopyTo(header, 0x48);
        Assert.Equal("0x133 DPC_WATCHDOG_VIOLATION (0x0, 0x500, 0x0, 0x0)", CrashDump.StopCode(header));
        Assert.Null(CrashDump.StopCode(new byte[CrashDump.HeaderBytes]));
    }
}

public class PowerSourceTests
{
    private static LogEvent E(DateTime t, string ac, string? remaining = null, string? full = null)
    {
        var data = new Dictionary<string, string> { ["AcOnline"] = ac };
        if (remaining is not null)
        {
            data["RemainingCapacity"] = remaining;
            data["FullChargeCapacity"] = full!;
        }

        return new LogEvent("System", t, 4, "Microsoft-Windows-Kernel-Power", 105, null) { Data = data };
    }

    [Fact]
    public void Reads_ac_state_and_charge()
    {
        var c = PowerSource.FromEvent(E(new DateTime(2026, 12, 3, 11, 0, 0), "false", "64560", "68640"))!;
        Assert.False(c.OnAc);
        Assert.Equal(94, c.Percent);
        Assert.Null(PowerSource.FromEvent(new LogEvent("System", DateTime.Now, 4, "Microsoft-Windows-Kernel-Power", 105, null)));
    }

    [Fact]
    public void Finds_the_state_before_a_crash_and_short_drop_outs()
    {
        var day = new DateTime(2026, 11, 30, 20, 0, 0);
        var changes = new[]
        {
            new PowerChange(day.AddMinutes(44), true, 89),
            new PowerChange(day.AddMinutes(49), false, 91),
            new PowerChange(day.AddMinutes(49).AddSeconds(8), true, 91),
            new PowerChange(day.AddMinutes(72), false, 97),
        };

        Assert.True(PowerSource.LastBefore(changes, day.AddMinutes(60))!.OnAc);
        Assert.False(PowerSource.LastBefore(changes, day.AddMinutes(90))!.OnAc);
        Assert.Null(PowerSource.LastBefore(changes, day));
        var blip = Assert.Single(PowerSource.Blips(changes));
        Assert.Equal(day.AddMinutes(49), blip.Time);
    }
}

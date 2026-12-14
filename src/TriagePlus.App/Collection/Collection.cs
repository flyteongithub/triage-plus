using System.Collections.Concurrent;
using System.Text;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collection;

internal sealed class RunOptions
{
    public required string OutputRoot { get; init; }

    public int EventDays { get; init; } = 7;

    public bool ExportEvtx { get; init; } = true;

    public bool CopyDumps { get; init; } = true;

    public bool Dxdiag { get; init; } = true;

    public bool Sfc { get; init; }

    public bool Msinfo { get; init; }

    /// <summary>Length of the LatencyMon-style driver latency trace in the stutter checks; 0 skips it.</summary>
    public int LatencySeconds { get; init; }

    /// <summary>How long to sample temperatures. Short = a near-idle snapshot; minutes = a recording while the user games or stress-tests.</summary>
    public int ThermalSeconds { get; init; } = 15;

    public string? Ticket { get; init; }

    public string? Technician { get; init; }

    public string? Symptoms { get; init; }

    /// <summary>The profile's name, shown in the report's Job section.</summary>
    public string? Profile { get; init; }

    /// <summary>Collector ids to run; null runs everything.</summary>
    public IReadOnlySet<string>? Sections { get; init; }
}

internal abstract class Collector
{
    public abstract string Id { get; }

    public abstract string Title { get; }

    /// <summary>What the checkbox in the window says this part collects.</summary>
    public abstract string Summary { get; }

    public virtual TimeSpan Timeout(RunOptions options) => TimeSpan.FromMinutes(3);

    public abstract Task CollectAsync(CollectorContext ctx);
}

/// <summary>Everything a collector needs: its section, the raw folder and a way to raise findings.</summary>
internal sealed class CollectorContext
{
    private readonly ConcurrentQueue<Finding> findings;
    private readonly ConcurrentBag<string> rawFiles;
    private volatile bool abandoned;

    public CollectorContext(
        Collector collector,
        RunOptions options,
        string rawFolder,
        ConcurrentQueue<Finding> findings,
        ConcurrentBag<string> rawFiles,
        CancellationToken token)
    {
        Options = options;
        RawFolder = rawFolder;
        this.findings = findings;
        this.rawFiles = rawFiles;
        Token = token;
        Section = new Section(collector.Id, collector.Title);
    }

    public RunOptions Options { get; }

    public string RawFolder { get; }

    public Section Section { get; }

    public CancellationToken Token { get; }

    public bool IsAdmin { get; } = Native.IsAdministrator();

    /// <summary>Stops a timed-out collector from changing the report after it's been written.</summary>
    public void Abandon() => abandoned = true;

    public void Finding(Severity severity, string area, string title, string? detail = null)
    {
        if (!abandoned)
        {
            findings.Enqueue(new Finding(severity, area, title, detail));
        }
    }

    public void Finding(Finding? finding)
    {
        if (finding is not null && !abandoned)
        {
            findings.Enqueue(finding);
        }
    }

    /// <summary>Path for a raw file, creating any sub folder. Records it for the report's file list.</summary>
    public string RawPath(string name)
    {
        var path = Path.Combine(RawFolder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!abandoned)
        {
            rawFiles.Add("raw/" + name.Replace('\\', '/'));
        }

        return path;
    }

    public void WriteRaw(string name, string content)
    {
        if (!abandoned && !string.IsNullOrWhiteSpace(content))
        {
            File.WriteAllText(RawPath(name), content, new UTF8Encoding(false));
        }
    }

    public void WriteCsv(string name, IReadOnlyList<string> columns, IEnumerable<IEnumerable<object?>> rows)
    {
        if (abandoned)
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine(string.Join(',', columns.Select(Csv)));
        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(',', row.Select(v => Csv(Format.Value(v)))));
        }

        File.WriteAllText(RawPath(name), sb.ToString(), new UTF8Encoding(true));
    }

    public Task<ToolResult> RunAsync(string exe, string arguments, TimeSpan timeout, Encoding? encoding = null) =>
        Tool.RunAsync(exe, arguments, timeout, Token, encoding);

    /// <summary>Runs one part of a collector; if it fails, the reason goes in the report and the rest carries on.</summary>
    public void Try(string what, Action action)
    {
        try
        {
            Token.ThrowIfCancellationRequested();
            action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Section.Note($"{what}: {Wmi.Describe(ex)}");
        }
    }

    public async Task TryAsync(string what, Func<Task> action)
    {
        try
        {
            Token.ThrowIfCancellationRequested();
            await action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Section.Note($"{what}: {Wmi.Describe(ex)}");
        }
    }

    private static string Csv(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
}

/// <summary>Runs COM calls (Windows Update, Task Scheduler) on their own STA thread.</summary>
internal static class Sta
{
    public static Task<T> Run<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(work());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Triage+ COM",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}

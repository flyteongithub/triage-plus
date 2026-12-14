using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using TriagePlus.App.Collection;
using TriagePlus.App.Mvvm;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App;

internal sealed class SectionOption(Collector collector) : ObservableObject
{
    private bool isSelected = true;

    public Collector Collector { get; } = collector;

    public string Title => Collector.Title;

    public string Summary => Collector.Summary;

    public bool IsSelected
    {
        get => isSelected;
        set => SetProperty(ref isSelected, value);
    }
}

internal sealed class ProgressItem(Collector collector) : ObservableObject
{
    private CollectorState state = CollectorState.Waiting;
    private string? elapsed;
    private string? detail;

    public string Id { get; } = collector.Id;

    public string Title { get; } = collector.Title;

    public CollectorState State
    {
        get => state;
        set
        {
            if (SetProperty(ref state, value))
            {
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(StateBrush));
                OnPropertyChanged(nameof(IsRunning));
            }
        }
    }

    public bool IsRunning => State == CollectorState.Running;

    public string StateText => State switch
    {
        CollectorState.Waiting => "Waiting",
        CollectorState.Running => "Collecting…",
        CollectorState.Done => "Done",
        CollectorState.Problems => "Done, with gaps",
        CollectorState.TimedOut => "Timed out",
        _ => "Failed",
    };

    public Brush StateBrush => (Brush)Application.Current.Resources[State switch
    {
        CollectorState.Done => "GoodBrush",
        CollectorState.Problems or CollectorState.TimedOut => "WarningBrush",
        CollectorState.Failed => "CriticalBrush",
        CollectorState.Running => "InfoBrush",
        _ => "MutedBrush",
    }];

    public string? Elapsed
    {
        get => elapsed;
        set => SetProperty(ref elapsed, value);
    }

    public string? Detail
    {
        get => detail;
        set => SetProperty(ref detail, value);
    }
}

internal sealed class FindingItem(Finding finding)
{
    public string Severity { get; } = finding.Severity.ToString().ToUpperInvariant();

    public string Title { get; } = $"{finding.Area}: {finding.Title}";

    public string? Detail { get; } = finding.Detail;

    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    public Brush Brush { get; } = (Brush)Application.Current.Resources[finding.Severity switch
    {
        Core.Reporting.Severity.Critical => "CriticalBrush",
        Core.Reporting.Severity.Warning => "WarningBrush",
        _ => "InfoBrush",
    }];
}

internal sealed class MainViewModel : ObservableObject
{
    private Profile selectedProfile = Profiles.General;
    private Profile? runProfile;

    private string? ticket;
    private string? technician;
    private string? symptoms;
    private int eventDays = 7;
    private bool exportEvtx = true;
    private bool copyDumps = true;
    private bool dxdiag = true;
    private bool sfc;
    private bool msinfo;
    private bool latencyTest;
    private bool longThermal;
    private string outputFolder = DefaultOutputRoot();
    private bool isRunning;
    private string status = "Ready. Nothing on this PC is changed: Triage+ only reads.";
    private double progressValue;
    private RunResult? result;
    private CancellationTokenSource? cancel;

    public MainViewModel()
    {
        Sections = new(ReportRunner.All.Select(c => new SectionOption(c)));
        ApplyProfile(selectedProfile);
        RunCommand = new AsyncCommand(RunAsync, () => !IsRunning && Sections.Any(s => s.IsSelected));
        CancelCommand = new RelayCommand(() => cancel?.Cancel(), () => IsRunning);
        BrowseCommand = new RelayCommand(Browse, () => !IsRunning);
        CopyCommand = new RelayCommand(CopyForClaude, () => Result is not null);
        OpenReportCommand = new RelayCommand(() => Open(Result!.ReportPath), () => Result is not null);
        OpenFolderCommand = new RelayCommand(() => Open(Result!.Folder), () => Result is not null);
        SelectAllCommand = new RelayCommand(() => SetAll(true), () => !IsRunning);
        SelectNoneCommand = new RelayCommand(() => SetAll(false), () => !IsRunning);
    }

    public string ComputerName { get; } = Environment.MachineName;

    public string VersionText { get; } = "v" + ReportRunner.Version;

    public bool IsAdministrator { get; } = Native.IsAdministrator();

    public ObservableCollection<SectionOption> Sections { get; }

    public ObservableCollection<ProgressItem> Progress { get; } = [];

    public ObservableCollection<FindingItem> Findings { get; } = [];

    public int[] DayChoices { get; } = [1, 3, 7, 14, 30, 90];

    public ICommand RunCommand { get; }

    public ICommand CancelCommand { get; }

    public ICommand BrowseCommand { get; }

    public ICommand CopyCommand { get; }

    public ICommand OpenReportCommand { get; }

    public ICommand OpenFolderCommand { get; }

    public ICommand SelectAllCommand { get; }

    public ICommand SelectNoneCommand { get; }

    public IReadOnlyList<Profile> ProfileChoices { get; } = Profiles.All;

    /// <summary>The "Check type": picking one ticks that profile's parts. The boxes can still be changed by hand afterwards.</summary>
    public Profile SelectedProfile
    {
        get => selectedProfile;
        set
        {
            if (value is not null && SetProperty(ref selectedProfile, value))
            {
                ApplyProfile(value);
                OnPropertyChanged(nameof(ProfileDescription));
            }
        }
    }

    public string ProfileDescription => SelectedProfile.Description;

    public string? Ticket { get => ticket; set => SetProperty(ref ticket, value); }

    public string? Technician { get => technician; set => SetProperty(ref technician, value); }

    public string? Symptoms { get => symptoms; set => SetProperty(ref symptoms, value); }

    public int EventDays { get => eventDays; set => SetProperty(ref eventDays, value); }

    public bool ExportEvtx { get => exportEvtx; set => SetProperty(ref exportEvtx, value); }

    public bool CopyDumps { get => copyDumps; set => SetProperty(ref copyDumps, value); }

    public bool Dxdiag { get => dxdiag; set => SetProperty(ref dxdiag, value); }

    public bool Sfc { get => sfc; set => SetProperty(ref sfc, value); }

    public bool Msinfo { get => msinfo; set => SetProperty(ref msinfo, value); }

    public bool LatencyTest { get => latencyTest; set => SetProperty(ref latencyTest, value); }

    public bool LongThermal { get => longThermal; set => SetProperty(ref longThermal, value); }

    public string OutputFolder { get => outputFolder; set => SetProperty(ref outputFolder, value); }

    public bool IsRunning
    {
        get => isRunning;
        private set
        {
            if (SetProperty(ref isRunning, value))
            {
                OnPropertyChanged(nameof(IsIdle));
            }
        }
    }

    public bool IsIdle => !IsRunning;

    public string Status { get => status; private set => SetProperty(ref status, value); }

    public double ProgressValue { get => progressValue; private set => SetProperty(ref progressValue, value); }

    public RunResult? Result
    {
        get => result;
        private set
        {
            if (SetProperty(ref result, value))
            {
                OnPropertyChanged(nameof(HasResult));
                OnPropertyChanged(nameof(ShowIntro));
            }
        }
    }

    public bool HasResult => Result is not null;

    public bool ShowIntro => Progress.Count == 0;

    public bool HasFindings => Findings.Count > 0;

    public string FindingsHeader => Findings.Count == 0 ? "Findings" : $"Findings ({Findings.Count})";

    public async Task RunAsync()
    {
        var selected = Sections.Where(s => s.IsSelected).Select(s => s.Collector).ToList();
        Result = null;
        Findings.Clear();
        Progress.Clear();
        foreach (var c in selected)
        {
            Progress.Add(new ProgressItem(c));
        }

        OnPropertyChanged(nameof(ShowIntro));
        OnPropertyChanged(nameof(HasFindings));
        OnPropertyChanged(nameof(FindingsHeader));
        ProgressValue = 0;
        IsRunning = true;
        Status = "Collecting… this usually takes one to three minutes.";
        cancel = new CancellationTokenSource();

        var options = new RunOptions
        {
            OutputRoot = OutputFolder,
            EventDays = EventDays,
            ExportEvtx = ExportEvtx,
            CopyDumps = CopyDumps,
            Dxdiag = Dxdiag,
            Sfc = Sfc,
            Msinfo = Msinfo,
            LatencySeconds = LatencyTest && selected.Any(c => c.Id == "stutter") ? 60 : 0,
            ThermalSeconds = LongThermal ? 600 : 15,
            Ticket = Ticket,
            Technician = Technician,
            Symptoms = Symptoms,
            Sections = selected.Select(c => c.Id).ToHashSet(),
            Profile = selected.Select(c => c.Id).ToHashSet().SetEquals(SelectedProfile.Sections) ? SelectedProfile.Name : $"{SelectedProfile.Name} (changed)",
        };
        runProfile = SelectedProfile;

        var finished = 0;
        var progress = new Progress<CollectorProgress>(p =>
        {
            var item = Progress.FirstOrDefault(i => i.Id == p.Id);
            if (item is null)
            {
                return;
            }

            item.State = p.State;
            item.Detail = p.Detail;
            if (p.State != CollectorState.Running)
            {
                item.Elapsed = Format.Duration(p.Elapsed);
                finished++;
                ProgressValue = 100.0 * finished / selected.Count;
            }
        });

        try
        {
            Directory.CreateDirectory(OutputFolder);
            Result = await ReportRunner.RunAsync(options, progress, cancel.Token);
            foreach (var f in Result.Document.Findings.OrderByDescending(f => f.Severity))
            {
                Findings.Add(new FindingItem(f));
            }

            OnPropertyChanged(nameof(HasFindings));
            OnPropertyChanged(nameof(FindingsHeader));
            ProgressValue = 100;
            var critical = Result.Document.Findings.Count(f => f.Severity == Severity.Critical);
            var warnings = Result.Document.Findings.Count(f => f.Severity == Severity.Warning);
            Status = $"Done in {Format.Duration(Result.Document.Duration)}: {critical} critical, {warnings} warning{(warnings == 1 ? string.Empty : "s")}. Report saved to {Result.Folder}";
        }
        catch (OperationCanceledException)
        {
            Status = "Cancelled.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Couldn't save the report: {ex.Message}";
        }
        finally
        {
            IsRunning = false;
            cancel.Dispose();
            cancel = null;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void CopyForClaude()
    {
        if (Result is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText((runProfile ?? SelectedProfile).Prompt + Result.Markdown);
            Status = $"Copied the report ({Format.Bytes(Result.Markdown.Length)}) with an analysis prompt. Paste it into Claude. The zip in the report folder has the raw logs too.";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            Status = "The clipboard is busy; try again.";
        }
    }

    private void Browse()
    {
        var dialog = new OpenFolderDialog { Title = "Where should reports be saved?", InitialDirectory = Directory.Exists(OutputFolder) ? OutputFolder : null };
        if (dialog.ShowDialog() == true)
        {
            OutputFolder = dialog.FolderName;
        }
    }

    private void ApplyProfile(Profile profile)
    {
        foreach (var s in Sections)
        {
            s.IsSelected = profile.Sections.Contains(s.Collector.Id);
        }

        Dxdiag = profile.Dxdiag;
        LatencyTest = profile.LatencySeconds > 0;
    }

    private void SetAll(bool value)
    {
        foreach (var s in Sections)
        {
            s.IsSelected = value;
        }
    }

    private static void Open(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    /// <summary>Next to the .exe when that's writable (a USB stick), otherwise Documents.</summary>
    public static string DefaultOutputRoot()
    {
        const string name = "Triage+ Reports";
        var exeFolder = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var beside = Path.Combine(exeFolder, name);
        try
        {
            Directory.CreateDirectory(beside);
            var probe = Path.Combine(beside, ".write-test");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return beside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), name);
        }
    }
}

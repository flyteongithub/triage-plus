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
    public Severity Level { get; } = finding.Severity;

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
    private bool pawnIoInstalled = PawnIo.IsInstalled();
    private bool pawnIoBusy;
    private UpdateInfo? update;
    private bool updating;

    public MainViewModel()
    {
        Sections = new(ReportRunner.All.Select(c => new SectionOption(c)));
        foreach (var s in Sections)
        {
            s.PropertyChanged += (_, _) => RefreshOverview();
        }

        ApplyProfile(selectedProfile);
        RunCommand = new AsyncCommand(RunAsync, () => !IsRunning && Sections.Any(s => s.IsSelected));
        CancelCommand = new RelayCommand(() => cancel?.Cancel(), () => IsRunning);
        BrowseCommand = new RelayCommand(Browse, () => !IsRunning);
        CopyCommand = new RelayCommand(CopyForAi, () => Result is not null);
        OpenReportCommand = new RelayCommand(() => Open(Result!.ReportPath), () => Result is not null);
        OpenFolderCommand = new RelayCommand(() => Open(Result!.Folder), () => Result is not null);
        SelectAllCommand = new RelayCommand(() => SetAll(true), () => !IsRunning);
        SelectNoneCommand = new RelayCommand(() => SetAll(false), () => !IsRunning);
        ResetProfileCommand = new RelayCommand(() => ApplyProfile(SelectedProfile), () => !IsRunning);
        InstallPawnIoCommand = new AsyncCommand(() => InstallPawnIoAsync(null), () => !PawnIoInstalled && !pawnIoBusy);
        UpdateCommand = new AsyncCommand(ApplyUpdateAsync, () => update is not null && !updating && !IsRunning);
        NewCheckCommand = new RelayCommand(NewCheck, () => !IsRunning);
    }

    public ICommand ResetProfileCommand { get; }

    public ICommand InstallPawnIoCommand { get; }

    public ICommand UpdateCommand { get; }

    public ICommand NewCheckCommand { get; }

    // ---- Overview of the chosen check ----

    public IReadOnlyList<string> IncludedSections => Sections.Where(s => s.IsSelected).Select(s => s.Title).ToList();

    public bool IsCustom => !Sections.Where(s => s.IsSelected).Select(s => s.Collector.Id).ToHashSet().SetEquals(SelectedProfile.Sections);

    public string SelectionText =>
        $"{Sections.Count(s => s.IsSelected)} of {Sections.Count} areas" + (IsCustom ? " (changed by hand)" : string.Empty);

    public string EstimateText
    {
        get
        {
            var minutes = IsCustom ? Math.Max(1, (int)Math.Ceiling(Sections.Count(s => s.IsSelected) / 5.0)) : SelectedProfile.Minutes;
            if (LongThermal && Sections.Any(s => s.IsSelected && s.Collector.Id == "thermals"))
            {
                minutes = Math.Max(minutes, 11);
            }

            if (Sfc)
            {
                minutes = Math.Max(minutes, 5) + 10;
            }

            if (Msinfo)
            {
                minutes += 2;
            }

            return $"About {minutes} min";
        }
    }

    public IReadOnlyList<string> ExtrasSummary
    {
        get
        {
            var list = new List<string>();
            var ids = Sections.Where(s => s.IsSelected).Select(s => s.Collector.Id).ToHashSet();
            if (ids.Contains("stutter"))
            {
                list.Add(LatencyTest ? "60-second driver latency test (like LatencyMon)" : "Latency test off");
            }

            if (ids.Contains("thermals"))
            {
                list.Add(LongThermal ? "10-minute temperature recording: start a game or stress test after pressing Start" : "15-second temperature snapshot (near idle)");
            }

            list.Add($"Event logs from the last {EventDays} day{(EventDays == 1 ? string.Empty : "s")}" + (ExportEvtx ? ", with .evtx exports" : string.Empty));
            if (Dxdiag)
            {
                list.Add("DirectX diagnostics");
            }

            if (Sfc)
            {
                list.Add("System file check (sfc /verifyonly)");
            }

            if (Msinfo)
            {
                list.Add("Full msinfo32 report");
            }

            return list;
        }
    }

    public bool ShowPawnIoHint => !PawnIoInstalled && Sections.Any(s => s.IsSelected && s.Collector.Id == "thermals");

    public bool PawnIoInstalled
    {
        get => pawnIoInstalled;
        private set
        {
            if (SetProperty(ref pawnIoInstalled, value))
            {
                OnPropertyChanged(nameof(ShowPawnIoHint));
            }
        }
    }

    private void RefreshOverview()
    {
        OnPropertyChanged(nameof(IncludedSections));
        OnPropertyChanged(nameof(IsCustom));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(EstimateText));
        OnPropertyChanged(nameof(ExtrasSummary));
        OnPropertyChanged(nameof(ShowPawnIoHint));
    }

    private bool SetOption<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (!SetProperty(ref field, value, name))
        {
            return false;
        }

        RefreshOverview();
        return true;
    }

    // ---- Results overview ----

    public int CriticalCount => Findings.Count(f => f.Level == Severity.Critical);

    public int WarningCount => Findings.Count(f => f.Level == Severity.Warning);

    public int InfoCount => Findings.Count(f => f.Level == Severity.Info);

    public int GapCount => Progress.Count(p => p.State is not CollectorState.Done);

    public string DurationText => Result is null ? string.Empty : Format.Duration(Result.Document.Duration);

    public string Verdict => Result is null ? string.Empty
        : CriticalCount > 0 ? "Needs attention"
        : WarningCount > 0 ? "Some things to check"
        : "Nothing flagged";

    public string VerdictDetail => Result is null ? string.Empty
        : CriticalCount > 0 ? "Critical findings below. Copy for AI for a full diagnosis."
        : WarningCount > 0 ? "Warnings below are leads, not conclusions. Copy for AI to weigh them."
        : "The automatic checks found nothing. Copy for AI for a second look at the full report.";

    public Brush VerdictBrush => (Brush)Application.Current.Resources[CriticalCount > 0 ? "CriticalBrush" : WarningCount > 0 ? "WarningBrush" : "GoodBrush"];

    public bool ShowReady => !IsRunning && Result is null;

    public bool ShowResults => !IsRunning && Result is not null;

    private void RefreshResults()
    {
        foreach (var name in new[] { nameof(CriticalCount), nameof(WarningCount), nameof(InfoCount), nameof(GapCount), nameof(DurationText), nameof(Verdict), nameof(VerdictDetail), nameof(VerdictBrush), nameof(ShowReady), nameof(ShowResults), nameof(HasFindings), nameof(FindingsHeader) })
        {
            OnPropertyChanged(name);
        }
    }

    private void NewCheck()
    {
        Result = null;
        Findings.Clear();
        Progress.Clear();
        ProgressValue = 0;
        Status = "Ready. Nothing on this PC is changed: Triage+ only reads.";
        RefreshResults();
    }

    // ---- PawnIO and updates ----

    /// <summary>After the window opens: look for a newer release. The installer already offered PawnIO.</summary>
    public async Task StartupChecksAsync(Window owner)
    {
        if (!Updater.CheckOnLaunch)
        {
            return;
        }

        var found = await Updater.CheckAsync();
        if (found is null)
        {
            return;
        }

        update = found;
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(UpdateText));
        CommandManager.InvalidateRequerySuggested();

        if (IsRunning)
        {
            return;
        }

        if (Updater.IsInstalled && found.InstallerUrl is not null)
        {
            if (MessageBox.Show(owner, $"Triage+ {found.Version} is available (this is {Updater.Current}).\n\nUpdate now? Triage+ closes, updates and opens again.",
                    "Triage+ update", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                await ApplyUpdateAsync();
            }
        }
        else
        {
            Status = $"Triage+ {found.Version} is out. Use the button at the top to get it.";
        }
    }

    public bool HasUpdate => update is not null;

    public string UpdateText => update is null ? string.Empty
        : Updater.IsInstalled && update.InstallerUrl is not null ? $"Update to {update.Version}" : $"Get {update.Version}";

    private async Task ApplyUpdateAsync()
    {
        if (update is null || IsRunning)
        {
            return;
        }

        if (!Updater.IsInstalled || update.InstallerUrl is null)
        {
            Process.Start(new ProcessStartInfo(update.PageUrl) { UseShellExecute = true });
            return;
        }

        updating = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var version = update.Version;
            Status = $"Downloading Triage+ {version}…";
            await Updater.InstallAsync(update, p => Application.Current.Dispatcher.Invoke(() => Status = $"Downloading Triage+ {version}… {p}%"));
            Status = $"Installing Triage+ {version}…";
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Status = $"The update failed: {ex.Message}";
        }
        finally
        {
            updating = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task InstallPawnIoAsync(Window? owner, bool confirmed = false)
    {
        owner ??= Application.Current.MainWindow;
        if (!confirmed && MessageBox.Show(owner, "Install PawnIO?\n\n" + PawnIo.Explanation, "Triage+: CPU temperatures", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        pawnIoBusy = true;
        CommandManager.InvalidateRequerySuggested();
        Status = "Installing PawnIO…";
        var error = await PawnIo.InstallAsync();
        pawnIoBusy = false;
        PawnIoInstalled = PawnIo.IsInstalled();
        Status = error is null && PawnIoInstalled ? "PawnIO is installed. CPU, motherboard and RAM temperatures will be in the next report." : $"PawnIO wasn't installed. {error}";
        CommandManager.InvalidateRequerySuggested();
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

    /// <summary>The "Check type": picking one ticks that profile's areas. The boxes can still be changed by hand afterwards.</summary>
    public Profile SelectedProfile
    {
        get => selectedProfile;
        set
        {
            if (value is not null && SetProperty(ref selectedProfile, value))
            {
                ApplyProfile(value);
                OnPropertyChanged(nameof(ProfileDescription));
                RefreshOverview();
            }
        }
    }

    public string ProfileDescription => SelectedProfile.Description;

    public string? Ticket { get => ticket; set => SetProperty(ref ticket, value); }

    public string? Technician { get => technician; set => SetProperty(ref technician, value); }

    public string? Symptoms { get => symptoms; set => SetProperty(ref symptoms, value); }

    public int EventDays { get => eventDays; set => SetOption(ref eventDays, value); }

    public bool ExportEvtx { get => exportEvtx; set => SetOption(ref exportEvtx, value); }

    public bool CopyDumps { get => copyDumps; set => SetProperty(ref copyDumps, value); }

    public bool Dxdiag { get => dxdiag; set => SetOption(ref dxdiag, value); }

    public bool Sfc { get => sfc; set => SetOption(ref sfc, value); }

    public bool Msinfo { get => msinfo; set => SetOption(ref msinfo, value); }

    public bool LatencyTest { get => latencyTest; set => SetOption(ref latencyTest, value); }

    public bool LongThermal { get => longThermal; set => SetOption(ref longThermal, value); }

    public string OutputFolder { get => outputFolder; set => SetProperty(ref outputFolder, value); }

    public bool IsRunning
    {
        get => isRunning;
        private set
        {
            if (SetProperty(ref isRunning, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                OnPropertyChanged(nameof(ShowReady));
                OnPropertyChanged(nameof(ShowResults));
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
                RefreshResults();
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

            RefreshResults();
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

    private void CopyForAi()
    {
        if (Result is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText((runProfile ?? SelectedProfile).Prompt + Result.Markdown);
            Status = $"Copied the report ({Format.Bytes(Result.Markdown.Length)}) with an analysis prompt. Paste it into the AI chat of your choice (Claude, ChatGPT, Gemini, Copilot). The zip in the report folder has the raw logs too.";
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
        LongThermal = profile.ThermalSeconds >= 120;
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

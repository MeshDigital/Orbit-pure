using System;
using System.ComponentModel;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using ReactiveUI;

namespace SLSKDONET.ViewModels;

/// <summary>The Analysis page's four tabs.</summary>
public enum AnalysisTab
{
    /// <summary>What the library looks like and what is wrong with it: counts, file health, coverage, metadata.</summary>
    Insights,
    /// <summary>One row per thing worth doing now, each with the button that does it.</summary>
    ToDo,
    /// <summary>Work in progress: the analysis queue and the background jobs (scan, loudness, enrichment).</summary>
    Queue,
    /// <summary>The library list to pick tracks for analysis.</summary>
    Tracks,
}

/// <summary>Tabs, the To do list and the Queue tab's background jobs.</summary>
public partial class AnalysisPageViewModel
{
    private AnalysisTab _activeTab = AnalysisTab.Insights;

    public AnalysisTab ActiveTab
    {
        get => _activeTab;
        set
        {
            if (_activeTab == value) return;
            this.RaiseAndSetIfChanged(ref _activeTab, value);
            this.RaisePropertyChanged(nameof(IsInsightsTab));
            this.RaisePropertyChanged(nameof(IsToDoTab));
            this.RaisePropertyChanged(nameof(IsQueueTab));
            this.RaisePropertyChanged(nameof(IsTracksTab));
        }
    }

    // Two-way for the tab chips: checking one selects its tab; unchecking (another chip took over) does nothing.
    public bool IsInsightsTab { get => ActiveTab == AnalysisTab.Insights; set { if (value) ActiveTab = AnalysisTab.Insights; } }
    public bool IsToDoTab { get => ActiveTab == AnalysisTab.ToDo; set { if (value) ActiveTab = AnalysisTab.ToDo; } }
    public bool IsQueueTab { get => ActiveTab == AnalysisTab.Queue; set { if (value) ActiveTab = AnalysisTab.Queue; } }
    public bool IsTracksTab { get => ActiveTab == AnalysisTab.Tracks; set { if (value) ActiveTab = AnalysisTab.Tracks; } }

    /// <summary>Switches tab, for buttons that point elsewhere ("Review" on a To do row).</summary>
    public ReactiveCommand<AnalysisTab, Unit> ShowTabCommand { get; private set; } = null!;

    /// <summary>Queues every track with no analysis (the whole library, not the search) and starts the run.</summary>
    public ReactiveCommand<Unit, Unit> AnalyseUnanalysedCommand { get; private set; } = null!;

    // ── To do ────────────────────────────────────────────────────────────────

    /// <summary>Tracks with no analysis that aren't queued yet: what "Analyse" would add.</summary>
    public int UnqueuedUnanalysedCount => LibraryTracks.Count(t => !t.HasAnalysis && !t.IsInQueue);

    public bool ShowAnalyseToDo => UnqueuedUnanalysedCount > 0;
    public bool ShowIncompleteToDo => HasIncompleteAnalysisTracks;
    public bool ShowCorruptToDo => CorruptIssueCount > 0;
    public bool ShowMissingToDo => MissingIssueCount > 0;
    public bool ShowGlitchToDo => GlitchIssueCount > 0;
    public bool ShowLoudnessToDo => LoudnessBackfill is { IsIdle: true, CandidateCount: > 0 };
    public bool ShowEnrichToDo => Enrichment?.CanStart == true;

    public int ToDoCount =>
        (ShowAnalyseToDo ? 1 : 0) + (ShowIncompleteToDo ? 1 : 0) + (ShowCorruptToDo ? 1 : 0) +
        (ShowMissingToDo ? 1 : 0) + (ShowGlitchToDo ? 1 : 0) + (ShowLoudnessToDo ? 1 : 0) +
        (ShowEnrichToDo ? 1 : 0) + (ShowOptionalModelsBanner ? 1 : 0);

    public bool HasToDo => ToDoCount > 0;

    public string AnalyseToDoText => UnqueuedUnanalysedCount == 1
        ? "1 track has no analysis yet"
        : $"{SLSKDONET.Utils.CountFormat.N(UnqueuedUnanalysedCount)} tracks have no analysis yet";

    public string CorruptToDoText => CorruptIssueCount == 1 ? "1 file is damaged" : $"{CorruptIssueCount} files are damaged";
    public string MissingToDoText => MissingIssueCount == 1 ? "1 file is missing from disk" : $"{MissingIssueCount} files are missing from disk";
    public string GlitchToDoText => GlitchIssueCount == 1 ? "1 file has glitches" : $"{GlitchIssueCount} files have glitches";

    // ── Queue tab: background jobs ───────────────────────────────────────────

    public bool IsLoudnessRunning => LoudnessBackfill?.IsRunning == true;
    public bool IsEnrichmentActive => Enrichment?.ShowProgress == true;

    /// <summary>Any background job besides the analysis queue: shown at the top of the Queue tab.</summary>
    public bool HasBackgroundJobs => IsIntegrityScanRunning || IsRemediating || IsLoudnessRunning || IsEnrichmentActive;

    /// <summary>Something is working right now: the dot on the Queue tab.</summary>
    public bool IsAnyWorkRunning => IsProcessing || HasBackgroundJobs;

    /// <summary>Insights' file-health card: always shown, with a resting state when nothing is known to be wrong.</summary>
    public bool HasFileProblems => HasScanIssues || HasIncompleteAnalysisTracks;

    internal void RaiseTabState()
    {
        this.RaisePropertyChanged(nameof(UnqueuedUnanalysedCount));
        this.RaisePropertyChanged(nameof(ShowAnalyseToDo));
        this.RaisePropertyChanged(nameof(AnalyseToDoText));
        this.RaisePropertyChanged(nameof(ShowIncompleteToDo));
        this.RaisePropertyChanged(nameof(ShowCorruptToDo));
        this.RaisePropertyChanged(nameof(CorruptToDoText));
        this.RaisePropertyChanged(nameof(ShowMissingToDo));
        this.RaisePropertyChanged(nameof(MissingToDoText));
        this.RaisePropertyChanged(nameof(ShowGlitchToDo));
        this.RaisePropertyChanged(nameof(GlitchToDoText));
        this.RaisePropertyChanged(nameof(ShowLoudnessToDo));
        this.RaisePropertyChanged(nameof(ShowEnrichToDo));
        this.RaisePropertyChanged(nameof(ToDoCount));
        this.RaisePropertyChanged(nameof(HasToDo));
        this.RaisePropertyChanged(nameof(IsLoudnessRunning));
        this.RaisePropertyChanged(nameof(IsEnrichmentActive));
        this.RaisePropertyChanged(nameof(HasBackgroundJobs));
        this.RaisePropertyChanged(nameof(IsAnyWorkRunning));
        this.RaisePropertyChanged(nameof(HasFileProblems));
    }

    private void InitTabs()
    {
        ShowTabCommand = ReactiveCommand.Create<AnalysisTab>(tab => ActiveTab = tab);
        AnalyseUnanalysedCommand = ReactiveCommand.CreateFromTask(AnalyseUnanalysedAsync);

        // The loudness and enrichment view models are shared singletons: listen, and stop in Dispose.
        if (LoudnessBackfill is not null) LoudnessBackfill.PropertyChanged += OnBackgroundJobChanged;
        if (Enrichment is not null) Enrichment.PropertyChanged += OnBackgroundJobChanged;
    }

    private void DisposeTabs()
    {
        if (LoudnessBackfill is not null) LoudnessBackfill.PropertyChanged -= OnBackgroundJobChanged;
        if (Enrichment is not null) Enrichment.PropertyChanged -= OnBackgroundJobChanged;
    }

    private void OnBackgroundJobChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            Avalonia.Threading.Dispatcher.UIThread.Post(RaiseTabState);
        else
            RaiseTabState();
    }

    internal async Task AnalyseUnanalysedAsync()
    {
        foreach (var track in LibraryTracks.Where(t => !t.HasAnalysis && !t.IsInQueue).ToList())
            AddToQueueCore(track, refreshState: false);
        // CanStartAnalysis reads the queue directly, so the run can start before the throttled refresh.
        RefreshComputedState();
        await StartAnalysisAsync();
    }
}

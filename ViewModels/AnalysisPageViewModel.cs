using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ReactiveUI;
using SLSKDONET.Configuration;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Library;
using SLSKDONET.Utils;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Processing state for the analysis queue.
/// </summary>
public enum AnalysisProcessingState
{
    Idle,
    Processing,
    Completed,
    Error
}


/// <summary>
/// ViewModel for the Analysis page.
/// Manages the library track list, the analysis queue and processing state. Sample data is only
/// used when no library service exists (designer/tests), never as a stand-in for a failed load.
/// </summary>
public partial class AnalysisPageViewModel : ReactiveObject, IDisposable
{
    private readonly IEventBus _eventBus;
    private readonly ILibraryService? _libraryService;
    private readonly ILifecycleProjectionService _lifecycleProjectionService;
    private readonly IClipboardService? _clipboardService;
    private readonly ILibraryCorruptionScanService? _corruptionScanService;
    private readonly ICorruptFileRemediationService? _remediationService;
    private readonly IDialogService? _dialogService;
    private readonly AnalyzeTrackStructureJob? _cueStructureJob;
    private readonly AppConfig? _config;
    private readonly ConfigManager? _configManager;
    private readonly CompositeDisposable _disposables = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _analysisSessionStopwatch = new();
    private readonly Dictionary<string, DateTime> _trackAnalysisStartedAtUtc = new(StringComparer.Ordinal);
    // Hashes whose library entry is being looked up after a TrackAnalysisRequestedEvent for a
    // track this page hasn't loaded yet (see OnTrackAnalysisRequested) — dedupes repeat requests.
    private readonly HashSet<string> _pendingQueueResolutions = new(StringComparer.Ordinal);
    private readonly System.Reactive.Subjects.Subject<System.Reactive.Unit> _refreshRequestSubject = new();
    private readonly System.Reactive.Subjects.Subject<string?> _filterRequestSubject = new();

    private AnalysisProcessingState _processingState = AnalysisProcessingState.Idle;
    private string? _currentProcessingTrackId;
    private string _searchText = string.Empty;
    private int _completedAnalysisRuns;
    private double _totalAnalysisSeconds;
    private double _lastFilterMilliseconds;
    private double _averageFilterMilliseconds;
    private int _filterSampleCount;
    private int _filteredTrackCount;
    private double _lastQueueMutationMilliseconds;
    private string? _performanceProbeSummary;
    private int _indexedCatalogCount;
    private int _staleIndexedCount;
    private int _desiredDownloadCount;
    private int _ingestionBacklogCount;
    private int _onDiskIndexedTrackCount;
    private bool _isIntegrityScanRunning;
    private int _integrityScanProgress;
    private string _integrityScanStatusText = string.Empty;
    private bool _isRemediating;
    private string _remediationStatusText = string.Empty;
    private IReadOnlyList<CorruptFileScanEntry> _scanIssues = Array.Empty<CorruptFileScanEntry>();
    private bool _derivedStatsDirty = true;
    private int _analyzedTrackCount;
    private int _pendingTrackCount;
    private int _incompleteAnalysisCount;
    private bool _hasIncompleteCorruptTracks;
    private int _stemsReadyCount;
    private IReadOnlyList<AnalysisTrackItem> _incompleteAnalysisTracks = Array.Empty<AnalysisTrackItem>();
    private bool _isViewActive = true;

    // ── Collections ─────────────────────────────────────────────────────────────

    /// <summary>All tracks available in the library (source-of-truth list).</summary>
    public ObservableCollection<AnalysisTrackItem> LibraryTracks { get; } = new();

    /// <summary>Filtered view of LibraryTracks based on the search box.</summary>
    public ObservableCollection<AnalysisTrackItem> FilteredLibraryTracks { get; } = new();

    /// <summary>Tracks staged for analysis by the user.</summary>
    public ObservableCollection<AnalysisTrackItem> AnalysisQueue { get; } = new();
    public ObservableCollection<PerformanceProbeRun> PerformanceProbeRuns { get; } = new();
    public ObservableCollection<AnalysisTrackItem> PlaylistTracks { get; } = new();
    public AutomixConstraints AutomixConstraints { get; } = new();

    /// <summary>Audio analysis backend (in-process since #700).</summary>
    public static string[] AvailableAnalysisAudioEngines { get; } = { "InProcess" };

    /// <summary>Audio analysis backend (always InProcess since #700).</summary>
    public string AnalysisAudioEngine
    {
        get => "InProcess";
        set
        {
            if (_config is not null && !string.Equals(_config.AnalysisAudioEngine, "InProcess", StringComparison.Ordinal))
            {
                _config.AnalysisAudioEngine = "InProcess";
                this.RaisePropertyChanged();
                _configManager?.Save(_config);
            }
        }
    }

    // ── State ────────────────────────────────────────────────────────────────────

    public AnalysisProcessingState ProcessingState
    {
        get => _processingState;
        private set
        {
            this.RaiseAndSetIfChanged(ref _processingState, value);
            this.RaisePropertyChanged(nameof(IsIdle));
            this.RaisePropertyChanged(nameof(IsProcessing));
            this.RaisePropertyChanged(nameof(CanStartAnalysis));
            this.RaisePropertyChanged(nameof(IsAnyWorkRunning));
        }
    }

    public string? CurrentProcessingTrackId
    {
        get => _currentProcessingTrackId;
        private set => this.RaiseAndSetIfChanged(ref _currentProcessingTrackId, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            this.RaiseAndSetIfChanged(ref _searchText, value);
        }
    }

    private string? _libraryLoadErrorMessage;
    /// <summary>Set when the real library fails to load and the page falls back to demo data, so that fallback is never silent — the sample tracks look identical to real ones otherwise.</summary>
    public string? LibraryLoadErrorMessage
    {
        get => _libraryLoadErrorMessage;
        private set
        {
            this.RaiseAndSetIfChanged(ref _libraryLoadErrorMessage, value);
            this.RaisePropertyChanged(nameof(HasLibraryLoadError));
            this.RaisePropertyChanged(nameof(ShowNoLibraryTracks));
        }
    }

    private bool _isLibraryLoading;

    /// <summary>True while the library snapshot is being read; drives the pane's loading state.</summary>
    public bool IsLibraryLoading
    {
        get => _isLibraryLoading;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isLibraryLoading, value);
            this.RaisePropertyChanged(nameof(ShowNoLibraryTracks));
            this.RaisePropertyChanged(nameof(ShowNoSearchMatches));
        }
    }

    public bool HasLibraryLoadError => !string.IsNullOrEmpty(LibraryLoadErrorMessage);

    /// <summary>Library loaded fine but holds no tracks at all.</summary>
    public bool ShowNoLibraryTracks => !IsLibraryLoading && !HasLibraryLoadError && LibraryTracks.Count == 0;

    /// <summary>The library has tracks but the current search hides all of them.</summary>
    public bool ShowNoSearchMatches => !IsLibraryLoading && LibraryTracks.Count > 0 && FilteredLibraryTracks.Count == 0;

    /// <summary>Re-reads the library after a failed load (the error state's Retry button).</summary>
    public ReactiveCommand<Unit, Unit> RetryLoadLibraryCommand { get; private set; } = null!;

    public bool IsIdle => ProcessingState == AnalysisProcessingState.Idle;
    public bool IsProcessing => ProcessingState == AnalysisProcessingState.Processing;
    public bool CanStartAnalysis => !IsProcessing && (HasQueuedWork || UnqueuedUnanalysedCount > 0);
    private bool HasQueuedWork => AnalysisQueue.Any(t => t.AnalysisStatus is not (AnalysisRunStatus.Completed or AnalysisRunStatus.Failed));
    /// <summary>True when the filtered library list is empty (e.g. search returned no results).</summary>
    public bool IsLibraryEmpty => FilteredLibraryTracks.Count == 0;

    /// <summary>True when no tracks have been staged for analysis yet.</summary>
    public bool IsQueueEmpty => AnalysisQueue.Count == 0;

    public int TotalTrackCount => LibraryTracks.Count;
    public int OnDiskIndexedTrackCount => _onDiskIndexedTrackCount;
    public int IndexedCatalogCount => _indexedCatalogCount;
    public int StaleIndexedCount => _staleIndexedCount;
    public int DesiredDownloadCount => _desiredDownloadCount;
    public int IngestionBacklogCount => _ingestionBacklogCount;
    public int AnalyzedTrackCount { get { EnsureDerivedStats(); return _analyzedTrackCount; } }
    public int PendingTrackCount { get { EnsureDerivedStats(); return _pendingTrackCount; } }
    public int QueueTrackCount => AnalysisQueue.Count;
    public int IncompleteAnalysisTrackCount { get { EnsureDerivedStats(); return _incompleteAnalysisCount; } }
    public bool HasIncompleteAnalysisTracks => IncompleteAnalysisTrackCount > 0;
    public bool HasIncompleteCorruptTracks { get { EnsureDerivedStats(); return _hasIncompleteCorruptTracks; } }
    public IReadOnlyList<AnalysisTrackItem> IncompleteAnalysisTracks
    {
        get { EnsureDerivedStats(); return _incompleteAnalysisTracks; }
    }
    public int StemsReadyCount { get { EnsureDerivedStats(); return _stemsReadyCount; } }

    /// <summary>Recomputes every library-derived counter once per data change, not once per binding.</summary>
    private void EnsureDerivedStats()
    {
        if (!_derivedStatsDirty) return;
        int analyzed = 0, pending = 0, incomplete = 0, stems = 0;
        bool corrupt = false;
        var incompleteItems = new List<AnalysisTrackItem>();
        foreach (var track in LibraryTracks)
        {
            if (track.HasAnalysis) analyzed++; else pending++;
            if (track.HasIncompleteAnalysis)
            {
                incomplete++;
                incompleteItems.Add(track);
                if (track.IsLikelyCorruptFile) corrupt = true;
            }
            if (track.StemsReady) stems++;
        }
        _analyzedTrackCount = analyzed;
        _pendingTrackCount = pending;
        _incompleteAnalysisCount = incomplete;
        _hasIncompleteCorruptTracks = corrupt;
        _stemsReadyCount = stems;
        _incompleteAnalysisTracks = incompleteItems.Count == 0
            ? Array.Empty<AnalysisTrackItem>()
            : incompleteItems.OrderBy(t => t.Artist).ThenBy(t => t.Title).ToList();
        _derivedStatsDirty = false;
    }

    /// <summary>Called by AnalysisPage when its cached control enters or leaves the visual tree.</summary>
    public void OnViewActivated()
    {
        _isViewActive = true;
        RefreshComputedState();
    }

    public void OnViewDeactivated() => _isViewActive = false;
    public bool HasQueueMetrics => QueueTrackCount > 0 || _completedAnalysisRuns > 0 || IsProcessing;
    public bool IsDeveloperMode => Debugger.IsAttached || string.Equals(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase);
    public string AvgAnalysisTimeDisplay => _completedAnalysisRuns == 0 ? "—" : NumFormat.Ui($"{_totalAnalysisSeconds / _completedAnalysisRuns:F1}s");
    public string ThroughputDisplay => _completedAnalysisRuns == 0 ? "—" : NumFormat.Ui($"{_completedAnalysisRuns / Math.Max(_analysisSessionStopwatch.Elapsed.TotalMinutes, 1.0 / 60.0):F1}/min");
    public string FilterPerformanceDisplay => NumFormat.Ui($"Filter {_lastFilterMilliseconds:F1} ms (avg {_averageFilterMilliseconds:F1} ms)");
    public string InteractionPerformanceDisplay => _lastQueueMutationMilliseconds <= 0
        ? "Queue update —"
        : NumFormat.Ui($"Queue update {_lastQueueMutationMilliseconds:F1} ms");
    public string PerformanceDiagnosticsSummary => $"{_filteredTrackCount}/{LibraryTracks.Count} visible • {FilterPerformanceDisplay} • {InteractionPerformanceDisplay}";
    public string? PerformanceProbeSummary
    {
        get => _performanceProbeSummary;
        private set => this.RaiseAndSetIfChanged(ref _performanceProbeSummary, value);
    }
    public bool HasPerformanceProbeRuns => PerformanceProbeRuns.Count > 0;
    public string ElapsedTimeDisplay => _analysisSessionStopwatch.Elapsed == TimeSpan.Zero
        ? "—"
        : NumFormat.Duration(_analysisSessionStopwatch.Elapsed);
    public string QueueMetricsSummary => $"{QueueTrackCount} queued • {AnalyzedTrackCount} analysed • {PendingTrackCount} remaining";
    public string IncompleteAnalysisSummary => IncompleteAnalysisTrackCount == 0
        ? "All tracks have sufficient analysis coverage."
        : $"{CountFormat.Of(IncompleteAnalysisTrackCount, "track")} {(IncompleteAnalysisTrackCount == 1 ? "has" : "have")} incomplete analysis";
    /// <summary>What the counters above leave out, in plain words; empty (and hidden) when there is nothing to say.</summary>
    public string LibraryCountNotes => DescribeLibraryCounts(IngestionBacklogCount, StaleIndexedCount);

    internal static string DescribeLibraryCounts(int waitingToBeAdded, int missingFiles)
    {
        static string Files(int n) => n == 1 ? "1 file" : $"{CountFormat.N(n)} files";
        var notes = new List<string>(2);
        if (waitingToBeAdded > 0) notes.Add($"{Files(waitingToBeAdded)} downloaded but not in the library yet");
        if (missingFiles > 0) notes.Add($"{Files(missingFiles)} in the library can't be found on disk");
        return string.Join(" · ", notes);
    }
    public string CompletionRateDisplay => TotalTrackCount == 0 ? "0%" : $"{(AnalyzedTrackCount * 100.0 / TotalTrackCount):F0}%";

    // ── Commands ─────────────────────────────────────────────────────────────

    /// <summary>Adds a track from the library to the analysis queue.</summary>
    public ReactiveCommand<AnalysisTrackItem, Unit> AddToQueueCommand { get; }

    /// <summary>Removes a track from the analysis queue.</summary>
    public ReactiveCommand<AnalysisTrackItem, Unit> RemoveFromQueueCommand { get; }

    /// <summary>Adds every unanalyzed, un-queued visible track to the analysis queue.</summary>
    public ReactiveCommand<Unit, Unit> QueueAllUnanalyzedCommand { get; }

    /// <summary>Starts sequential analysis of all queued tracks.</summary>
    public ReactiveCommand<Unit, Unit> StartAnalysisCommand { get; }
    public ReactiveCommand<Unit, Unit> RunPerformanceProbeCommand { get; }

    /// <summary>Re-queues a completed track and clears cached output.</summary>
    public ReactiveCommand<AnalysisTrackItem, Unit> ReanalyzeCommand { get; }

    /// <summary>Queues all tracks that currently have incomplete analysis data.</summary>
    public ReactiveCommand<Unit, Unit> ReanalyzeAllIncompleteCommand { get; }

    /// <summary>
    /// Queues every track in the library for re-analysis, regardless of current status.
    /// "Incomplete" only catches tracks missing BPM/key/cues/waveform — it has no way to know
    /// a track's stored analysis predates a pipeline improvement (e.g. better drop/phrase
    /// detection), since that track still looks perfectly "complete" by those checks. This is
    /// the deliberate override for "the detection got better, redo everything."
    /// </summary>
    public ReactiveCommand<Unit, Unit> ReanalyzeAllTracksCommand { get; }

    /// <summary>Force-queues every track in the selected playlist for a fresh analysis pass.</summary>
    public ReactiveCommand<Unit, Unit> ReanalyzePlaylistCommand { get; }

    /// <summary>
    /// Re-maps cue points for every already-analysed track in the library, without touching
    /// BPM/key/energy/vocal/embedding data — for picking up a CueGenerationService logic change
    /// across the whole library without paying for a full re-analysis pass on every track.
    /// </summary>
    public ReactiveCommand<Unit, Unit> RegenerateAllCuesCommand { get; }

    /// <summary>Copies the full analysis JSON for a track to the clipboard.</summary>
    public ReactiveCommand<AnalysisTrackItem, Unit> CopyAnalysisJsonCommand { get; }
    public ReactiveCommand<Unit, Unit> CopyPerformanceSnapshotCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearPerformanceProbeHistoryCommand { get; }

    /// <summary>Runs a full library corruption scan using FFmpeg probe + NAudio frame scan.</summary>
    public ReactiveCommand<Unit, Unit> ScanLibraryIntegrityCommand { get; }

    public bool IsIntegrityScanRunning
    {
        get => _isIntegrityScanRunning;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isIntegrityScanRunning, value);
            this.RaisePropertyChanged(nameof(CanScanIntegrity));
            this.RaisePropertyChanged(nameof(ShowIntegrityPanel));
            RaiseTabState();
        }
    }

    public int IntegrityScanProgress
    {
        get => _integrityScanProgress;
        private set => this.RaiseAndSetIfChanged(ref _integrityScanProgress, value);
    }

    public string IntegrityScanStatusText
    {
        get => _integrityScanStatusText;
        private set
        {
            this.RaiseAndSetIfChanged(ref _integrityScanStatusText, value);
            this.RaisePropertyChanged(nameof(ShowIntegrityPanel));
        }
    }

    /// <summary>
    /// The integrity card only appears once a scan or remediation has something to say; the scan
    /// itself is started from the page's overflow menu, so a resting page has no empty panel.
    /// </summary>
    public bool ShowIntegrityPanel => IsIntegrityScanRunning
        || !string.IsNullOrEmpty(IntegrityScanStatusText)
        || !string.IsNullOrEmpty(RemediationStatusText)
        || HasScanIssues;

    public bool CanScanIntegrity => !_isIntegrityScanRunning && _corruptionScanService is not null;

    // ── Optional AI models recommendation banner ─────────────────────────────
    private readonly SLSKDONET.Services.Components.ComponentManager? _componentManager;
    private bool _disposed;
    private bool _optionalModelsBannerDismissed;
    private string? _optionalModelsBannerText;
    internal Func<string?> OptionalModelsRecommendationProvider { get; set; } =
        () => SLSKDONET.Services.Components.OptionalModelsAdvisor.BuildAnalysisRecommendation();

    public string? OptionalModelsBannerText
    {
        get => _optionalModelsBannerText;
        private set
        {
            this.RaiseAndSetIfChanged(ref _optionalModelsBannerText, value);
            this.RaisePropertyChanged(nameof(ShowOptionalModelsBanner));
            RaiseTabState();
        }
    }

    public bool ShowOptionalModelsBanner => !_optionalModelsBannerDismissed
        && _componentManager?.IsModelsHintDismissed != true
        && !string.IsNullOrEmpty(_optionalModelsBannerText);
    public ReactiveCommand<Unit, Unit> OpenComponentsSettingsCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> DismissOptionalModelsBannerCommand { get; private set; } = null!;

    // ── Remediation state ────────────────────────────────────────────────────
    public ReactiveCommand<Unit, Unit> FixCorruptCommand   { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> FixMissingCommand   { get; private set; } = null!;

    /// <summary>Replaces every file with glitches at once, after a confirmation that lists them.</summary>
    public ReactiveCommand<Unit, Unit> FixGlitchesCommand  { get; private set; } = null!;

    /// <summary>
    /// Deletes one track already flagged corrupt in the "Incomplete Analysis" list and resets it
    /// to Missing so the download queue re-acquires a clean copy — the same remediation the
    /// "Scan Library Integrity" flow performs, just reachable directly from a track this session's
    /// own analysis pass already flagged, instead of requiring a separate full-library rescan.
    /// </summary>
    public ReactiveCommand<AnalysisTrackItem, Unit> RemediateTrackCommand { get; private set; } = null!;

    /// <summary>Replaces one file from the integrity list, including playable ones with glitches.</summary>
    public ReactiveCommand<CorruptFileScanEntry, Unit> RedownloadIssueCommand { get; private set; } = null!;

    /// <summary>Plays a file with glitches in the player, to hear whether the damage is audible.</summary>
    public ReactiveCommand<CorruptFileScanEntry, Unit> PlayIssueCommand { get; private set; } = null!;

    /// <summary>Keeps a file with glitches that sounds fine: it leaves the list, and later scans leave it off.</summary>
    public ReactiveCommand<CorruptFileScanEntry, Unit> KeepIssueCommand { get; private set; } = null!;

    /// <summary>Same as <see cref="RemediateTrackCommand"/>, applied to every currently-flagged corrupt track at once.</summary>
    public ReactiveCommand<Unit, Unit> RemediateAllIncompleteCorruptCommand { get; private set; } = null!;

    public bool IsRemediating
    {
        get => _isRemediating;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isRemediating, value);
            this.RaisePropertyChanged(nameof(CanRemediate));
            this.RaisePropertyChanged(nameof(CanRemediateFlaggedTrack));
            RaiseTabState();
        }
    }

    public string RemediationStatusText
    {
        get => _remediationStatusText;
        private set
        {
            this.RaiseAndSetIfChanged(ref _remediationStatusText, value);
            this.RaisePropertyChanged(nameof(ShowIntegrityPanel));
        }
    }

    public IReadOnlyList<CorruptFileScanEntry> ScanIssues
    {
        get => _scanIssues;
        private set
        {
            _scanIssues = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasScanIssues));
            this.RaisePropertyChanged(nameof(ShowIntegrityPanel));
            this.RaisePropertyChanged(nameof(CorruptIssueCount));
            this.RaisePropertyChanged(nameof(MissingIssueCount));
            this.RaisePropertyChanged(nameof(GlitchIssueCount));
            this.RaisePropertyChanged(nameof(CanRemediate));
            RaiseTabState();
        }
    }

    public bool HasScanIssues   => _scanIssues.Count > 0;
    public int  CorruptIssueCount  => _scanIssues.Count(e => e.IsCorrupt);
    /// <summary>Playable files with a few bad frames. Never part of the corrupt/missing fixes: replaced one by one or with their own "Replace all".</summary>
    public int  GlitchIssueCount   => _scanIssues.Count(e => e.IsWarning);
    public int  MissingIssueCount  => _scanIssues.Count(e => e.IsMissing);
    public bool CanRemediate    => HasScanIssues && !_isRemediating && _remediationService is not null;

    /// <summary>
    /// Gate for <see cref="RemediateTrackCommand"/>/<see cref="RemediateAllIncompleteCorruptCommand"/> —
    /// deliberately doesn't require <see cref="HasScanIssues"/>, since those act on tracks this
    /// session's own analysis pass flagged (<see cref="AnalysisTrackItem.IsLikelyCorruptFile"/>),
    /// a separate detection path from the "Scan Library Integrity" issue list.
    /// </summary>
    public bool CanRemediateFlaggedTrack => !_isRemediating && _remediationService is not null;

    private string? _automixStatusMessage;

    /// <summary>Success / error message from the last automix generation attempt.</summary>
    public string? AutomixStatusMessage
    {
        get => _automixStatusMessage;
        private set => this.RaiseAndSetIfChanged(ref _automixStatusMessage, value);
    }

    public string? AnalysisStatusMessage => AutomixStatusMessage;

    // ── Constructor ──────────────────────────────────────────────────────────────

    /// <summary>"N tracks need a loudness measurement" card. A DI singleton shared with the Library
    /// tools menu, so it is not disposed here. Null in design/test construction (card hidden).</summary>
    public LoudnessBackfillViewModel? LoudnessBackfill { get; }

    /// <summary>Library metadata enrichment card (shared DI singleton, not disposed here). Null in tests.</summary>
    public EnrichmentViewModel? Enrichment { get; }
    public bool HasEnrichment => Enrichment != null;

    public AnalysisPageViewModel(
        IEventBus eventBus,
        ILifecycleProjectionService lifecycleProjectionService,
        ILibraryService? libraryService = null,
        IClipboardService? clipboardService = null,
        ILibraryCorruptionScanService? corruptionScanService = null,
        ICorruptFileRemediationService? remediationService = null,
        AnalyzeTrackStructureJob? cueStructureJob = null,
        AppConfig? config = null,
        ConfigManager? configManager = null,
        LoudnessBackfillViewModel? loudnessBackfill = null,
        EnrichmentViewModel? enrichment = null,
        AnalysisCoverageService? coverageService = null,
        IDialogService? dialogService = null,
        SLSKDONET.Services.Components.ComponentManager? componentManager = null)
    {
        _eventBus = eventBus;
        LoudnessBackfill = loudnessBackfill;
        Enrichment = enrichment;
        _coverageService = coverageService;
        _libraryService = libraryService;
        _clipboardService = clipboardService;
        _lifecycleProjectionService = lifecycleProjectionService;
        _corruptionScanService = corruptionScanService;
        _remediationService = remediationService;
        _dialogService = dialogService;
        _cueStructureJob = cueStructureJob;
        _config = config;
        _configManager = configManager;
        _componentManager = componentManager;

        if (_libraryService is not null)
            _ = LoadLibraryAsync();

        // Throttled UI refresh logic
        _refreshRequestSubject
            .Throttle(TimeSpan.FromMilliseconds(100), RxApp.MainThreadScheduler)
            .Subscribe(_ => RefreshComputedStateInternal())
            .DisposeWith(_disposables);

        _filterRequestSubject
            .Throttle(TimeSpan.FromMilliseconds(150), RxApp.MainThreadScheduler)
            .Subscribe(query => ApplyFilterDirect(query))
            .DisposeWith(_disposables);

        ApplyFilterDirect();
        RefreshComputedStateInternal();

        // ── Wire up commands ──────────────────────────────────────────────────
        AddToQueueCommand = ReactiveCommand.Create<AnalysisTrackItem>(AddToQueue);
        RemoveFromQueueCommand = ReactiveCommand.Create<AnalysisTrackItem>(RemoveFromQueue);
        QueueAllUnanalyzedCommand = ReactiveCommand.CreateFromTask(QueueAllUnanalyzedAsync);

        var canStart = this.WhenAnyValue(x => x.CanStartAnalysis);
        // With nothing queued, the button does what "Analyse" on the To do tab does.
        StartAnalysisCommand = ReactiveCommand.CreateFromTask(() => HasQueuedWork ? StartAnalysisAsync() : AnalyseUnanalysedAsync(), canStart);
        RunPerformanceProbeCommand = ReactiveCommand.Create(RunPerformanceProbe);
        ReanalyzeCommand = ReactiveCommand.Create<AnalysisTrackItem>(Reanalyze);
        ReanalyzeAllIncompleteCommand = ReactiveCommand.CreateFromTask(ReanalyzeAllIncompleteAsync);
        ReanalyzeAllTracksCommand = ReactiveCommand.CreateFromTask(ReanalyzeAllTracksAsync);
        ReanalyzePlaylistCommand = ReactiveCommand.CreateFromTask(ReanalyzePlaylistAsync);
        RegenerateAllCuesCommand = ReactiveCommand.CreateFromTask(RegenerateAllCuesAsync);
        CopyAnalysisJsonCommand = ReactiveCommand.CreateFromTask<AnalysisTrackItem>(CopyAnalysisJsonAsync);
        CopyPerformanceSnapshotCommand = ReactiveCommand.CreateFromTask(CopyPerformanceSnapshotAsync);
        ClearPerformanceProbeHistoryCommand = ReactiveCommand.Create(ClearPerformanceProbeHistory);
        RetryLoadLibraryCommand = ReactiveCommand.CreateFromTask(LoadLibraryAsync);
        OpenComponentsSettingsCommand = ReactiveCommand.Create(() => { _eventBus?.Publish(new NavigateToPageEvent("Settings")); });
        DismissOptionalModelsBannerCommand = ReactiveCommand.Create(() =>
        {
            _optionalModelsBannerDismissed = true;
            this.RaisePropertyChanged(nameof(ShowOptionalModelsBanner));
            RaiseTabState();
            _componentManager?.DismissModelsHint();
        });
        OptionalModelsBannerText = OptionalModelsRecommendationProvider();
        if (_componentManager is not null)
        {
            _componentManager.Changed += OnComponentChanged;
            _componentManager.ModelsHintDismissed += OnModelsHintDismissed;
        }

        var canScan = this.WhenAnyValue(x => x.CanScanIntegrity);
        ScanLibraryIntegrityCommand = ReactiveCommand.CreateFromTask(ScanLibraryIntegrityAsync, canScan);

        var canRemediate = this.WhenAnyValue(x => x.CanRemediate);
        FixCorruptCommand = ReactiveCommand.CreateFromTask(
            () => ConfirmAndRemediateAsync(_scanIssues.Where(e => e.IsCorrupt).ToList()), canRemediate);
        FixMissingCommand = ReactiveCommand.CreateFromTask(
            () => ConfirmAndRemediateAsync(_scanIssues.Where(e => e.IsMissing).ToList()), canRemediate);
        FixGlitchesCommand = ReactiveCommand.CreateFromTask(
            () => ConfirmAndRemediateAsync(_scanIssues.Where(e => e.IsWarning).ToList()), canRemediate);
        RedownloadIssueCommand = ReactiveCommand.CreateFromTask<CorruptFileScanEntry>(
            entry => ConfirmAndRemediateAsync(new[] { entry }), canRemediate);
        PlayIssueCommand = ReactiveCommand.Create<CorruptFileScanEntry>(PlayIssue);
        KeepIssueCommand = ReactiveCommand.CreateFromTask<CorruptFileScanEntry>(KeepIssueAsync);

        var canRemediateFlaggedTrack = this.WhenAnyValue(x => x.CanRemediateFlaggedTrack);
        RemediateTrackCommand = ReactiveCommand.CreateFromTask<AnalysisTrackItem>(
            track => ConfirmAndRemediateAsync(new[] { BuildScanEntry(track) }), canRemediateFlaggedTrack);
        RemediateAllIncompleteCorruptCommand = ReactiveCommand.CreateFromTask(
            () => ConfirmAndRemediateAsync(IncompleteAnalysisTracks.Where(t => t.IsLikelyCorruptFile).Select(BuildScanEntry).ToList()),
            canRemediateFlaggedTrack);

        // Keep all computed dashboard metrics in sync as the collections change.
        LibraryTracks.CollectionChanged += (_, _) => RefreshComputedState();
        AnalysisQueue.CollectionChanged += (_, _) => RefreshComputedState();
        PerformanceProbeRuns.CollectionChanged += (_, _) => this.RaisePropertyChanged(nameof(HasPerformanceProbeRuns));

        // ── Playlist coverage ────────────────────────────────────────────────
        RefreshCoverageCommand = ReactiveCommand.CreateFromTask(RefreshCoverageAsync);
        RunMissingForPlaylistCommand = ReactiveCommand.CreateFromTask(RunMissingForPlaylistAsync);
        RunMissingForTrackCommand = ReactiveCommand.Create<AnalysisTrackItem>(
            item => QueueEngines(new[] { item }, item.RunnableMissingEngines));
        RunEngineForPlaylistCommand = ReactiveCommand.Create<EngineCoverageRow>(
            row => QueueCoverageRequests(Coverage?.GetRequests(row.Engine) ?? Array.Empty<TrackCoverageRequest>()));

        _coverageRefreshSubject
            .Throttle(TimeSpan.FromMilliseconds(500), RxApp.MainThreadScheduler)
            .Subscribe(unit => { _ = RefreshCoverageAsync(); })
            .DisposeWith(_disposables);

        if (_coverageService is not null)
            _ = LoadCoveragePlaylistsAsync();

        // React to per-track progress events
        _eventBus.GetEvent<AnalysisProgressEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(OnAnalysisProgress)
            .DisposeWith(_disposables);

        _eventBus.GetEvent<TrackAnalysisStartedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(OnTrackAnalysisStarted)
            .DisposeWith(_disposables);

        _eventBus.GetEvent<TrackAnalysisFailedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(evt =>
            {
                _ = OnTrackAnalysisFailedAsync(evt);
            })
            .DisposeWith(_disposables);

        _eventBus.GetEvent<TrackAnalysisCompletedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(evt =>
            {
                _ = OnTrackAnalysisCompletedAsync(evt);
            })
            .DisposeWith(_disposables);

        _eventBus.GetEvent<AnalysisQueueStatusChangedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(OnAnalysisQueueStatusChanged)
            .DisposeWith(_disposables);

        _eventBus.GetEvent<TrackAnalysisRequestedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(OnTrackAnalysisRequested)
            .DisposeWith(_disposables);

        _eventBus.GetEvent<FileIngestionQueuedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(OnFileIngestionQueued)
            .DisposeWith(_disposables);

        _eventBus.GetEvent<FileIngestionCompletedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(OnFileIngestionCompleted)
            .DisposeWith(_disposables);

        // A folder import adds tracks in one go and publishes one completion event: reload the
        // page's library once, so "Analyse N new tracks" finds them here instead of doing one
        // library lookup per requested track (OnTrackAnalysisRequested).
        _eventBus.GetEvent<LibraryImportCompletedEvent>()
            .Where(evt => evt.Result.ChangedLibrary && _libraryService is not null)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(evt => { _ = LoadLibraryAsync(); })
            .DisposeWith(_disposables);

        _eventBus.GetEvent<FileMissingDetectedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(OnFileMissingDetected)
            .DisposeWith(_disposables);

        _eventBus.GetEvent<LibraryEntryDeletedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(OnLibraryEntryDeleted)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SearchText)
            .Throttle(TimeSpan.FromMilliseconds(220), RxApp.MainThreadScheduler)
            .Subscribe(_ => ApplyFilter())
            .DisposeWith(_disposables);

        InitTabs();
    }


    private void OnComponentChanged(string _) => RefreshOptionalModelsBanner();

    private void OnModelsHintDismissed() => RefreshOptionalModelsBanner();

    internal void RefreshOptionalModelsBanner()
    {
        void Apply()
        {
            OptionalModelsBannerText = OptionalModelsRecommendationProvider();
            this.RaisePropertyChanged(nameof(ShowOptionalModelsBanner));
        }

        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
        else
            Apply();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_componentManager is not null)
        {
            _componentManager.Changed -= OnComponentChanged;
            _componentManager.ModelsHintDismissed -= OnModelsHintDismissed;
        }
        DisposeTabs();
        _cts.Cancel();
        _disposables.Dispose();
        _cts.Dispose();
    }

}

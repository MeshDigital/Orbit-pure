using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Services;
using SLSKDONET.Services.Models;
using SLSKDONET.Models;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using SLSKDONET.Views;
using System.Reactive.Linq;
using System.Collections.Generic;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels;

public class HomeViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly ILogger<HomeViewModel> _logger;
    private readonly DashboardService _dashboardService;
    private readonly INavigationService _navigationService;
    private readonly ConnectionViewModel _connectionViewModel;
    private readonly DatabaseService _databaseService;
    private readonly LibraryViewModel _libraryViewModel;
    private readonly SpotifyAuthService _spotifyAuth;
    private readonly SpotifyEnrichmentService _spotifyEnrichment;
    private readonly DownloadManager _downloadManager;
    private readonly Downloads.DownloadCenterViewModel _downloadCenter; // Inject for stats
    private readonly CrashRecoveryJournal _crashJournal; // Phase 3A: Transparency
    private readonly INotificationService _notificationService;
    private readonly IEventBus _eventBus;
    private readonly SearchViewModel _searchViewModel;
    private readonly ArtworkCacheService _artworkCacheService;
    private readonly PlaylistMosaicService _mosaicService;
    private readonly AnalysisPageViewModel _analysisPageViewModel;
    private readonly PeerReliabilityService _peerReliabilityService;
    private IDisposable? _eventSubscription;
    private PropertyChangedEventHandler? _connectionChangedHandler;
    private bool _isDisposed;


    public event PropertyChangedEventHandler? PropertyChanged;

    private LibraryHealthEntity? _libraryHealth;
    public LibraryHealthEntity? LibraryHealth
    {
        get => _libraryHealth;
        set 
        {
            if (SetProperty(ref _libraryHealth, value))
            {
                OnPropertyChanged(nameof(PurityPercent));
                OnPropertyChanged(nameof(PurityStatus));
                OnPropertyChanged(nameof(LibraryFooterText));
            }
        }
    }

    public double PurityPercent
    {
        get
        {
            if (LibraryHealth == null || LibraryHealth.TotalTracks == 0) return 0;
            return (double)LibraryHealth.GoldCount / LibraryHealth.TotalTracks * 100;
        }
    }

    public string PurityStatus => PurityPercent switch
    {
        >= 90 => "Audiophile",
        >= 70 => "Excellent",
        >= 50 => "Good",
        _ => "Needs Upgrades"
    };

    public ObservableCollection<PlaylistCardViewModel> RecentPlaylists { get; } = new();
    public ObservableCollection<RecentDownloadedTrackCardViewModel> RecentDownloads { get; } = new();
    public ObservableCollection<SpotifyTrackViewModel> SpotifyRecommendations { get; } = new();

    /// <summary>
    /// Top peers by reliability score — data PeerReliabilityService already aggregates
    /// swarm-wide, but which previously only ever reached the Users page's per-user detail.
    /// </summary>
    public ObservableCollection<PeerLeaderboardEntry> TopPeers { get; } = new();
    public bool HasTopPeers => TopPeers.Count > 0;

    private DownloadTrendSummary _downloadTrend = new(7, 0, 0, 0.0);
    public DownloadTrendSummary DownloadTrend
    {
        get => _downloadTrend;
        private set => SetProperty(ref _downloadTrend, value);
    }

    // --- Library Intelligence ---
    private int _intelligenceTotalTracks;
    private int _intelligenceAnalyzedTracks;
    private int _intelligenceFlacCount;
    private int _intelligenceMp3HqCount;
    private int _intelligenceLowQualityCount;

    public double IntelligenceAnalyzedPercent => _intelligenceTotalTracks > 0
        ? Math.Round((double)_intelligenceAnalyzedTracks / _intelligenceTotalTracks * 100, 1) : 0;
    public string IntelligenceAnalyzedText => $"{SLSKDONET.Utils.CountFormat.N(_intelligenceAnalyzedTracks)} of {SLSKDONET.Utils.CountFormat.N(_intelligenceTotalTracks)} tracks";
    public double IntelligenceFlacPercent => _intelligenceTotalTracks > 0
        ? (double)_intelligenceFlacCount / _intelligenceTotalTracks * 100 : 0;
    public double IntelligenceMp3Percent => _intelligenceTotalTracks > 0
        ? (double)_intelligenceMp3HqCount / _intelligenceTotalTracks * 100 : 0;
    public double IntelligenceLowPercent => _intelligenceTotalTracks > 0
        ? (double)_intelligenceLowQualityCount / _intelligenceTotalTracks * 100 : 0;
    public int IntelligenceFlacCount => _intelligenceFlacCount;
    public int IntelligenceMp3HqCount => _intelligenceMp3HqCount;
    public int IntelligenceLowQualityCount => _intelligenceLowQualityCount;

    public ObservableCollection<KeyBarViewModel> KeyDistributionBars { get; } = new();
    public ObservableCollection<EnergyBucketViewModel> EnergyBucketBars { get; } = new();

    private bool _isLoadingHealth = true;
    public bool IsLoadingHealth
    {
        get => _isLoadingHealth;
        set => SetProperty(ref _isLoadingHealth, value);
    }
    
    // Commands
    public ICommand RefreshDashboardCommand { get; }
    public ICommand NavigateToSearchCommand { get; }
    public ICommand NavigateToAnalysisCommand { get; }
    /// <summary>System Status → "Show failed downloads": Download Center with the Failed filter on.</summary>
    public ICommand ShowFailedDownloadsCommand { get; }

    /// <summary>
    /// Real failed downloads: the Download Center's own Failed/Cancelled/Stalled count (what its
    /// Failed filter shows). The card used to show the crash journal's dead-letter rows, which
    /// were mostly downloads interrupted by closing ORBIT and already re-queued (358 on the
    /// owner's machine), not failures.
    /// </summary>
    public int FailedDownloadCount => _downloadCenter?.TotalFailedCount ?? 0;
    public bool HasFailedDownloads => FailedDownloadCount > 0;
    public ICommand NavigateLibraryCommand { get; }
    public ICommand ViewPlaylistCommand { get; }
    public ICommand RunMissionCommand { get; }
    public ICommand SelectGenreCommand { get; }
    public ICommand SelectDiscoverTabCommand { get; }

    private string _selectedDiscoverTab = "RecentlyAdded";
    public string SelectedDiscoverTab
    {
        get => _selectedDiscoverTab;
        set
        {
            if (SetProperty(ref _selectedDiscoverTab, value))
            {
                OnPropertyChanged(nameof(IsRecentlyAddedTabActive));
                OnPropertyChanged(nameof(IsDownloadedTabActive));
                OnPropertyChanged(nameof(IsForYouTabActive));
            }
        }
    }

    public bool IsRecentlyAddedTabActive => SelectedDiscoverTab == "RecentlyAdded";
    public bool IsDownloadedTabActive => SelectedDiscoverTab == "Downloaded";
    public bool IsForYouTabActive => SelectedDiscoverTab == "ForYou";


    public ObservableCollection<GenrePlanetViewModel> TopGenres { get; } = new();
    public bool HasTopGenres => TopGenres.Count > 0;

    private DashboardSnapshot _currentSnapshot = new();

    public DashboardSnapshot CurrentSnapshot
    {
        get => _currentSnapshot;
        set => SetProperty(ref _currentSnapshot, value);
    }

    public ObservableCollection<string> ResilienceLog { get; } = new();



    private bool _isLoadingRecent;
    public bool IsLoadingRecent
    {
        get => _isLoadingRecent;
        set
        {
            if (SetProperty(ref _isLoadingRecent, value))
                OnPropertyChanged(nameof(ShowRecentPlaylistsEmptyState));
        }
    }

    private bool _isLoadingRecentDownloads;
    public bool IsLoadingRecentDownloads
    {
        get => _isLoadingRecentDownloads;
        set
        {
            if (SetProperty(ref _isLoadingRecentDownloads, value))
                OnPropertyChanged(nameof(ShowRecentDownloadsEmptyState));
        }
    }

    // Both empty-state borders used to show purely off RecentPlaylists/RecentDownloads.Count,
    // with no regard for whether the async load was still in flight — on every app launch, the
    // brief window before that first load resolves showed "No recent playlists"/"No completed
    // downloads yet" as if the library were genuinely empty, when it just hadn't loaded yet.
    public bool ShowRecentPlaylistsEmptyState => !IsLoadingRecent && RecentPlaylists.Count == 0;
    public bool ShowRecentDownloadsEmptyState => !IsLoadingRecentDownloads && RecentDownloads.Count == 0;

    // Only Recent Playlists/Downloads (above) had a loading story — every other dashboard section
    // (Library Health, System Status, Analysis Coverage, Format Split, Key Distribution, Energy
    // Profile, Genre Galaxy, ...) has no concept of "still loading" at all, so on launch each one
    // just sat at its zero/default value until RefreshDashboardCoreAsync's six parallel loaders
    // happened to land — all around the same moment, right as the window becomes visible — which
    // reads as "blank, then everything pops in at once." One shared flag (rather than a dozen
    // per-section ones) is enough since these all come from the same Task.WhenAll batch: gate the
    // whole stats grid behind it, so every refresh shows one clean loading state and then one
    // coordinated reveal instead of a scattered pop-in.
    //
    // This used to be gated to only the *first-ever* load (a "_hasLoadedDashboardOnce" flag), on
    // the theory that re-hiding the whole dashboard on every later refresh would be worse UX than
    // a one-time launch flash. In practice that meant every refresh AFTER the first — the Refresh
    // button, the dead-letter-retry flow, and simply navigating away and back — got zero loading-
    // state coverage, so the exact scattered-pop-in bug this flag exists to prevent came right
    // back on the second (and every later) visit. Toggling it on every refresh, not just the
    // first, is what actually keeps the "one clean reveal" promise.
    private bool _isLoadingDashboard = true;
    public bool IsLoadingDashboard
    {
        get => _isLoadingDashboard;
        set => SetProperty(ref _isLoadingDashboard, value);
    }

    private bool _isLoadingSpotify;
    public bool IsLoadingSpotify
    {
        get => _isLoadingSpotify;
        set => SetProperty(ref _isLoadingSpotify, value);
    }

    public bool IsSpotifyConnected => _spotifyAuth.IsAuthenticated;

    private int _incompleteAnalysisCount;
    public int IncompleteAnalysisCount
    {
        get => _incompleteAnalysisCount;
        private set
        {
            if (SetProperty(ref _incompleteAnalysisCount, value))
            {
                OnPropertyChanged(nameof(HasIncompleteAnalysisTracks));
                OnPropertyChanged(nameof(IncompleteAnalysisSummary));
            }
        }
    }

    public bool HasIncompleteAnalysisTracks => IncompleteAnalysisCount > 0;
    public string IncompleteAnalysisSummary => HasIncompleteAnalysisTracks
        ? $"{IncompleteAnalysisCount} tracks need reanalysis"
        : "Analysis coverage is healthy";
    
    public ObservableCollection<MissionOperation> ActiveMissions { get; } = new();

    public HomeViewModel(
        ILogger<HomeViewModel> logger,
        DashboardService dashboardService,
        INavigationService navigationService,
        ConnectionViewModel connectionViewModel,
        DatabaseService databaseService,
        SpotifyAuthService spotifyAuth,
        SpotifyEnrichmentService spotifyEnrichment,
        DownloadManager downloadManager,
        Downloads.DownloadCenterViewModel downloadCenter,
        CrashRecoveryJournal crashJournal,
        INotificationService notificationService,
        IEventBus eventBus,
        LibraryViewModel libraryViewModel,
        SearchViewModel searchViewModel,
        ArtworkCacheService artworkCacheService,
        PlaylistMosaicService mosaicService,
        AnalysisPageViewModel analysisPageViewModel,
        PeerReliabilityService peerReliabilityService)
    {
        _logger = logger;
        _dashboardService = dashboardService;
        _navigationService = navigationService;
        _connectionViewModel = connectionViewModel;
        _artworkCacheService = artworkCacheService;
        _mosaicService = mosaicService;
        _databaseService = databaseService;
        _spotifyAuth = spotifyAuth;
        _spotifyEnrichment = spotifyEnrichment;
        _downloadManager = downloadManager;
        _downloadCenter = downloadCenter;
        _crashJournal = crashJournal;
        _notificationService = notificationService;
        _eventBus = eventBus;
        _libraryViewModel = libraryViewModel;
        _searchViewModel = searchViewModel;
        _analysisPageViewModel = analysisPageViewModel;
        _peerReliabilityService = peerReliabilityService;

        RecentPlaylists.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowRecentPlaylistsEmptyState));
        RecentDownloads.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowRecentDownloadsEmptyState));

        // Subscribe to Mission Control Updates (Smart Throttled & IEquatable)
        _eventSubscription = _eventBus.GetEvent<DashboardSnapshot>().Subscribe(snapshot =>
        {
            // The constraint: Use DashboardSnapshot.Equals (from IEquatable)
            if (snapshot.Equals(CurrentSnapshot)) return;

            Dispatcher.UIThread.Post(() =>
            {
                CurrentSnapshot = snapshot;
                SLSKDONET.Services.Diagnostics.StartupTelemetry.MarkOnce("Dashboard snapshot shown");
                
                // Update UI Collections
                UpdateResilienceLog(snapshot.ResilienceLog);
                
                // Update Library Health visuals from Snapshot data
                if (snapshot.LibraryHealth != null)
                {
                    LibraryHealth = snapshot.LibraryHealth;
                    UpdateTopGenres(snapshot.LibraryHealth.TopGenresJson);
                }
                
                // Refresh dynamic properties
                OnPropertyChanged(nameof(SessionStatus));
                OnPropertyChanged(nameof(IsSoulseekConnected));
                OnPropertyChanged(nameof(PurityPercent));
                OnPropertyChanged(nameof(PurityStatus));
                OnPropertyChanged(nameof(CurrentCpuLoad));
                OnPropertyChanged(nameof(IsHealthWarning));
                OnPropertyChanged(nameof(IsHealthCritical));
                OnPropertyChanged(nameof(EngineStatusText));
                OnPropertyChanged(nameof(LibraryFooterText));
                // DownloadSpeed was computed but never bound anywhere in the XAML, and had no
                // change notification wired up at all — refresh it on the same tick as the rest
                // of this snapshot-driven block now that it's actually displayed.
                OnPropertyChanged(nameof(DownloadSpeed));
                OnPropertyChanged(nameof(FailedDownloadCount));
                OnPropertyChanged(nameof(HasFailedDownloads));
            });
        });

        // Commands
        RefreshDashboardCommand = new AsyncRelayCommand(RefreshDashboardAsync);
        NavigateToSearchCommand = new RelayCommand(() => _navigationService.NavigateTo("Search"));
        NavigateToAnalysisCommand = new RelayCommand(() => _navigationService.NavigateTo("Analysis"));
        // Accepts an optional "Gold"/"Silver"/"Bronze" CommandParameter — sets the Library's
        // quality-tier filter (and clears any selected playlist, to force the "All Tracks" view)
        // before navigating, so each badge actually lands on a correctly-filtered view instead of
        // the same generic unfiltered Library for all three.
        NavigateLibraryCommand = new RelayCommand<string>(tier =>
        {
            _libraryViewModel.Tracks.QualityTierFilter = string.IsNullOrEmpty(tier) ? null : tier;
            if (!string.IsNullOrEmpty(tier))
            {
                // SelectedProject = null does NOT mean "All Tracks" in this codebase — it means
                // "nothing selected yet", which LibraryPage.OnLoaded interprets as "pick something"
                // and eagerly auto-selects the first project (a deliberate perf optimization),
                // silently stomping the tier filter's intended scope. LoadAllTracksCommand is the
                // real "All Tracks" mechanism (sets SelectedProject to the dedicated sentinel job).
                if (_libraryViewModel.Projects.LoadAllTracksCommand.CanExecute(null))
                    _libraryViewModel.Projects.LoadAllTracksCommand.Execute(null);
            }
            _navigationService.NavigateTo("Library");
        });
        ViewPlaylistCommand = new RelayCommand<PlaylistCardViewModel>(ExecuteViewPlaylist);
        ShowFailedDownloadsCommand = new RelayCommand(ShowFailedDownloads);
        RunMissionCommand = new AsyncRelayCommand<MissionOperation>(ExecuteRunMissionAsync);
        SelectGenreCommand = new RelayCommand<GenrePlanetViewModel>(ExecuteSelectGenre);
        SelectDiscoverTabCommand = new RelayCommand<string>(tab =>
        {
            if (!string.IsNullOrEmpty(tab)) SelectedDiscoverTab = tab;
        });


        _connectionChangedHandler = (s, e) =>
        {
            if (e.PropertyName == nameof(ConnectionViewModel.StatusText) || 
                e.PropertyName == nameof(ConnectionViewModel.IsConnected))
            {
                OnPropertyChanged(nameof(SessionStatus));
                OnPropertyChanged(nameof(IsSoulseekConnected));
            }
        };
        _connectionViewModel.PropertyChanged += _connectionChangedHandler;

        // Initial load — see RefreshDashboardAsync's doc comment for why this is safe to fire
        // directly from the constructor (which itself runs on the UI thread) without blocking it.
        _ = RefreshDashboardAsync();
        
        // Listen for Spotify changes
        _spotifyAuth.AuthenticationChanged += (_, _) => OnPropertyChanged(nameof(IsSpotifyConnected));
    }


    public string SessionStatus => _connectionViewModel.StatusText;
    public bool IsSoulseekConnected => _connectionViewModel.IsConnected;
    public string DownloadSpeed => _downloadCenter?.GlobalSpeedDisplay ?? "0 KB/s";

    public double CurrentCpuLoad => CurrentSnapshot.CurrentCpuLoad;

    /// <summary>
    /// Combines two real, already-computed values that were never shown anywhere on the
    /// dashboard: LibraryHealth.HealthStatus (from crash-journal data — "Requires Attention",
    /// "Recovering (N)", etc., set in LoadLibraryHealthAsync) and available disk space
    /// (DashboardService.GetStorageInsight, piped into CurrentSnapshot.AvailableFreeSpaceBytes).
    /// Kept to one compact line deliberately — this tile's row height was tuned tightly in an
    /// earlier compaction pass, and a second line risks the same overflow regression documented
    /// there.
    /// </summary>
    public string LibraryFooterText =>
        $"{LibraryHealth?.HealthStatus ?? "Healthy"} · {Utils.FileFormattingUtils.FormatBytes(CurrentSnapshot.AvailableFreeSpaceBytes)} free";

    /// <summary>
    /// Real system-status badge, replacing a badge that was previously bound to
    /// "!IsLockdownActive" — a dead-code flag (IsForensicLockdownActive) that was always false,
    /// making the badge permanently read "OPTIMAL" regardless of actual health.
    /// </summary>
    public string EngineStatusText => CurrentSnapshot.SystemHealth switch
    {
        SystemHealth.Warning => "Needs attention",
        SystemHealth.Critical => "Critical",
        _ => "All good"
    };

    public bool IsHealthWarning => CurrentSnapshot.SystemHealth == SystemHealth.Warning;
    public bool IsHealthCritical => CurrentSnapshot.SystemHealth == SystemHealth.Critical;

    private async Task LoadDownloadTrendAsync()
    {
        try
        {
            var trend = await _dashboardService.GetDownloadTrendAsync(7);
            Dispatcher.UIThread.Post(() => DownloadTrend = trend);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load download trend summary");
        }
    }

    private const int MinAttemptsForLeaderboard = 3;
    private const int TopPeersCount = 5;

    private void RefreshTopPeers()
    {
        try
        {
            var top = _peerReliabilityService.GetKnownUsernames()
                .Select(u => _peerReliabilityService.GetSnapshot(u))
                .Where(s => s.HasValue && s.Value.DownloadStarts >= MinAttemptsForLeaderboard)
                .Select(s => s!.Value)
                .Select(s => new PeerLeaderboardEntry(s.Username, _peerReliabilityService.GetReliabilityScore(s.Username), s.DownloadStarts))
                .OrderByDescending(p => p.Score)
                .Take(TopPeersCount)
                .ToList();

            Dispatcher.UIThread.Post(() =>
            {
                TopPeers.Clear();
                foreach (var p in top) TopPeers.Add(p);
                OnPropertyChanged(nameof(HasTopPeers));
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh top-peers leaderboard");
        }
    }

    private void UpdateResilienceLog(List<string> newLog)
    {
        if (ResilienceLog.SequenceEqual(newLog)) return;
        
        ResilienceLog.Clear();
        foreach (var l in newLog) ResilienceLog.Add(l);
    }

    private DateTime? _lastRefreshedAtUtc;
    /// <summary>
    /// Replaces the previous static "Bridge Operations Active" filler text, which was decorative
    /// and didn't correspond to anything real.
    /// </summary>
    public string LastRefreshedText => _lastRefreshedAtUtc is null
        ? "Not yet refreshed"
        : $"Updated {FormatRelativeTime(DateTime.UtcNow - _lastRefreshedAtUtc.Value)}";

    private static string FormatRelativeTime(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 60) return "just now";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes} min ago";
        if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours} hr ago";
        return $"{(int)elapsed.TotalDays} days ago";
    }

    /// <summary>
    /// Safe to call from the UI thread (the Refresh button's command does exactly that) — the real
    /// work always runs on a thread-pool thread via <see cref="RefreshDashboardCoreAsync"/>, since
    /// Microsoft.Data.Sqlite's "async" queries underneath actually run synchronously to completion
    /// on whichever thread calls them (SQLite's C library has no real async I/O), and this method
    /// runs six of them. Without this indirection, calling it directly from the UI thread — as the
    /// constructor, the Refresh button, and the dead-letter-retry flow all do — would freeze the
    /// whole app for as long as those queries take against the full library.
    /// </summary>
    public Task RefreshDashboardAsync() => Task.Run(RefreshDashboardCoreAsync);

    private int _refreshInFlight;

    /// <summary>How old Home's numbers may be before showing the page refreshes them.</summary>
    internal static readonly TimeSpan RefreshOnShowAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Called when the Home page is shown. Home is a singleton loaded at start-up, so before this
    /// its counts stayed as they were at launch for the whole session: a live run showed
    /// "0 lossless" and "0 of 0 tracks" right after a FLAC had been downloaded and analysed.
    /// </summary>
    public void OnShown()
    {
        OnPropertyChanged(nameof(LastRefreshedText));
        if (ShouldRefreshOnShow(_lastRefreshedAtUtc, DateTime.UtcNow, Volatile.Read(ref _refreshInFlight) == 1))
            _ = RefreshDashboardAsync();
    }

    /// <summary>
    /// Refresh when the last refresh is older than <see cref="RefreshOnShowAfter"/>, or never
    /// finished, unless one is already running.
    /// </summary>
    internal static bool ShouldRefreshOnShow(DateTime? lastRefreshedUtc, DateTime nowUtc, bool refreshing)
        => !refreshing && (lastRefreshedUtc is null || nowUtc - lastRefreshedUtc.Value >= RefreshOnShowAfter);

    private async Task RefreshDashboardCoreAsync()
    {
        // One refresh at a time: start-up, the Refresh button and showing the page can overlap.
        if (Interlocked.Exchange(ref _refreshInFlight, 1) == 1) return;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogDebug("[Dashboard] Refresh started");
        // A revisit refreshes in place. Only the very first load has no content to preserve; hiding
        // populated stats behind a spinner made every Home return after 30 s feel like a cold open.
        bool showLoading = _lastRefreshedAtUtc is null;
        if (showLoading) Dispatcher.UIThread.Post(() => IsLoadingDashboard = true);
        try
        {
            // Each loader gets its own thread-pool hop: Sqlite's "async" queries and File.Exists
            // calls run synchronously on whichever thread calls them, so without this a loader
            // that's slow before its first real await blocks every loader started after it.
            async Task Timed(string name, Func<Task> load)
            {
                var t = System.Diagnostics.Stopwatch.StartNew();
                await Task.Run(load);
                _logger.LogDebug("[Dashboard] {Loader} finished in {Ms}ms", name, t.ElapsedMilliseconds);
            }

            _ = Task.Run(LoadIncompleteAnalysisCountAsync);

            var healthTask = Timed("LibraryHealth", LoadLibraryHealthAsync);
            var recentTask = Timed("RecentPlaylists", LoadRecentPlaylistsAsync);
            var recentDownloadsTask = Timed("RecentDownloads", LoadRecentDownloadsAsync);
            var intelligenceTask = Timed("Intelligence", LoadIntelligenceStatsAsync);
            var trendTask = Timed("DownloadTrend", LoadDownloadTrendAsync);

            await Task.WhenAll(healthTask, recentTask, recentDownloadsTask, intelligenceTask, trendTask);
            _logger.LogInformation("[Dashboard] Refresh completed in {Ms}ms", sw.ElapsedMilliseconds);

            RefreshTopPeers();

            Dispatcher.UIThread.Post(() =>
            {
                _lastRefreshedAtUtc = DateTime.UtcNow;
                OnPropertyChanged(nameof(LastRefreshedText));
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh dashboard");
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInFlight, 0);
            if (showLoading) Dispatcher.UIThread.Post(() => IsLoadingDashboard = false);
        }
    }

    private async Task LoadIntelligenceStatsAsync()
    {
        try
        {
            var stats = await _dashboardService.GetLibraryIntelligenceStatsAsync();

            var camelotPositions = new[]
            {
                "1A","2A","3A","4A","5A","6A","7A","8A","9A","10A","11A","12A",
                "1B","2B","3B","4B","5B","6B","7B","8B","9B","10B","11B","12B"
            };

            var bucketLabels = new[] { "Low", "Med-", "Med", "Med+", "High" };

            int maxKey = camelotPositions.Select(k => stats.KeyCounts.GetValueOrDefault(k, 0)).DefaultIfEmpty(1).Max();
            if (maxKey == 0) maxKey = 1;
            int maxBucket = stats.EnergyBuckets.DefaultIfEmpty(1).Max();
            if (maxBucket == 0) maxBucket = 1;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _intelligenceTotalTracks = stats.TotalCount;
                _intelligenceAnalyzedTracks = stats.AnalyzedCount;
                _intelligenceFlacCount = stats.FlacCount;
                _intelligenceMp3HqCount = stats.Mp3HqCount;
                _intelligenceLowQualityCount = stats.LowQualityCount;

                OnPropertyChanged(nameof(IntelligenceAnalyzedPercent));
                OnPropertyChanged(nameof(IntelligenceAnalyzedText));
                OnPropertyChanged(nameof(IntelligenceFlacPercent));
                OnPropertyChanged(nameof(IntelligenceMp3Percent));
                OnPropertyChanged(nameof(IntelligenceLowPercent));
                OnPropertyChanged(nameof(IntelligenceFlacCount));
                OnPropertyChanged(nameof(IntelligenceMp3HqCount));
                OnPropertyChanged(nameof(IntelligenceLowQualityCount));

                KeyDistributionBars.Clear();
                for (int i = 0; i < camelotPositions.Length; i++)
                {
                    var key = camelotPositions[i];
                    var count = stats.KeyCounts.GetValueOrDefault(key, 0);
                    KeyDistributionBars.Add(new KeyBarViewModel(key, count, (double)count / maxKey));
                }

                EnergyBucketBars.Clear();
                for (int i = 0; i < 5; i++)
                {
                    EnergyBucketBars.Add(new EnergyBucketViewModel(
                        bucketLabels[i], stats.EnergyBuckets[i],
                        (double)stats.EnergyBuckets[i] / maxBucket,
                        i));
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load intelligence stats");
        }
    }

    private async Task LoadLibraryHealthAsync()
    {
        Dispatcher.UIThread.Post(() => IsLoadingHealth = true);
        try
        {
            // Recalculate when the cache is empty, old, or counts a different number of tracks
            // than the library holds now, so Audio quality agrees with Format split.
            if (await _dashboardService.NeedsLibraryHealthRefreshAsync())
                await _dashboardService.RecalculateLibraryHealthAsync();
            var health = await _dashboardService.GetLibraryHealthAsync();

            // Phase 3A (Transparency): Inject real Journal Health data (Recovery Status)
            if (health != null)
            {
                var journalStats = await _crashJournal.GetSystemHealthAsync();

                if (journalStats.DeadLetterCount > 0)
                {
                    health.HealthScore = 85; // Penalty for dead letters
                    health.HealthStatus = "Requires Attention";
                    health.IssuesCount = journalStats.DeadLetterCount;
                    // We could add a more specific message property if the view supported it,
                    // but for now, 'Issues Count' drives the orange UI state.
                }
                else if (journalStats.ActiveCount > 0)
                {
                    health.HealthStatus = $"Recovering ({journalStats.ActiveCount})";
                    // Active recovery is good, so keep score high
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                LibraryHealth = health;
                if (health != null) UpdateTopGenres(health.TopGenresJson);
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsLoadingHealth = false;
                PopulateActiveMissions();
            });
        }
    }

    private int _incompleteCountInFlight;

    /// <summary>
    /// Kept off the dashboard's loading gate on purpose: it File.Exists-checks every downloaded
    /// track, which on a cold boot (OS file cache not yet warm, library spread across drives)
    /// measured ~60s — and since SQLite/File I/O here is synchronous, it used to also stall every
    /// other dashboard loader behind it, leaving the whole page on "Loading dashboard..." for a
    /// minute. It only feeds the "Finish incomplete analysis" hint, so it fills in on its own.
    /// </summary>
    private async Task LoadIncompleteAnalysisCountAsync()
    {
        if (Interlocked.Exchange(ref _incompleteCountInFlight, 1) == 1) return;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var count = await _dashboardService.GetIncompleteAnalysisTrackCountAsync();
            _logger.LogDebug("[Dashboard] IncompleteAnalysisCount finished in {Ms}ms", sw.ElapsedMilliseconds);
            Dispatcher.UIThread.Post(() =>
            {
                IncompleteAnalysisCount = count;
                PopulateActiveMissions();
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load incomplete analysis count");
        }
        finally
        {
            Interlocked.Exchange(ref _incompleteCountInFlight, 0);
        }
    }

    private void ShowFailedDownloads()
    {
        if (_downloadCenter != null)
            _downloadCenter.StatusFilter = Downloads.DownloadStatusFilter.Failed;
        _navigationService.NavigateTo("Projects"); // the Download Center page key
    }

    private async Task ClearDeadLettersAsync()
    {
        try
        {
            int count = await _crashJournal.ResetDeadLettersAsync();
            if (count > 0)
            {
                _notificationService.Show("Recovery Started", $"Queued {count} stalled items for retry via Health Monitor.");
                await RefreshDashboardAsync();
            }
            else
            {
                _notificationService.Show("No Items", "No dead-lettered items found to retry.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to clear dead letters");
            _notificationService.Show("Error", "Failed to reset dead letters. Check logs.");
        }
    }

    private async Task LoadRecentPlaylistsAsync()
    {
        Dispatcher.UIThread.Post(() => IsLoadingRecent = true);
        try
        {
            var recent = await _dashboardService.GetRecentPlaylistsAsync(10); // Show more for horizontal scroll

            // Map to ViewModels on background thread
            var viewModels = recent.Select(p => new PlaylistCardViewModel(p, _artworkCacheService, _mosaicService)).ToList();

            Dispatcher.UIThread.Post(() =>
            {
                RecentPlaylists.Clear();
                foreach (var vm in viewModels) RecentPlaylists.Add(vm);
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsLoadingRecent = false);
        }
    }

    private async Task LoadRecentDownloadsAsync()
    {
        Dispatcher.UIThread.Post(() => IsLoadingRecentDownloads = true);
        try
        {
            var downloads = await _dashboardService.GetRecentDownloadedTracksAsync(8);
            var cards = downloads.Select(track => new RecentDownloadedTrackCardViewModel(track, _artworkCacheService)).ToList();

            Dispatcher.UIThread.Post(() =>
            {
                RecentDownloads.Clear();
                foreach (var card in cards)
                {
                    RecentDownloads.Add(card);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load recent downloads");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsLoadingRecentDownloads = false);
        }
    }

    // Epic #508 / #510: Spotify GET /recommendations is unavailable for dev-mode apps;
    // the dead "For you" panel and background recommendations fetch have been removed.

    private void ExecuteViewPlaylist(PlaylistCardViewModel? card)
    {
        if (card == null) return;
        _libraryViewModel.SelectedProject = card.Model;
        _navigationService.NavigateTo("Library");
    }

    /// <summary>
    /// Genre Galaxy planet clicked — selects All tracks, applies the planet's canonical
    /// <see cref="Services.Library.GenreKey"/> filter, expands/highlights the GENRES tree node,
    /// and navigates to the Library (Epic #561 / #567 GV6).
    /// </summary>
    private void ExecuteSelectGenre(GenrePlanetViewModel? genre)
    {
        if (genre == null) return;
        if (genre.GenreKey is { } key)
        {
            _libraryViewModel.ShowGenre(key);
        }
        _navigationService.NavigateTo("Library");
    }

    private async Task ExecuteRunMissionAsync(MissionOperation? mission)
    {
        if (mission == null) return;

        switch (mission.Type)
        {
            case Models.OperationType.Download:
                // "Upgrade Bronze Tracks" / "Re-download Low Bitrate" — deep-link into the real,
                // already-built Upgrade Scout panel where a user reviews/queues candidates,
                // instead of a bare unfiltered Library nav.
                _libraryViewModel.IsUpgradeScoutVisible = true;
                _navigationService.NavigateTo("Library");
                break;

            case Models.OperationType.System:
                // "Repair Dead Letters" is the exact same action as the SELF-HEAL button —
                // just a second entry point into it.
                mission.IsRunning = true;
                try
                {
                    await ClearDeadLettersAsync();
                }
                finally
                {
                    mission.IsRunning = false;
                }
                break;

            case Models.OperationType.Analysis:
                // "Finish incomplete analysis" — navigate, then trigger the real batch-reanalyze
                // command Analysis already has, same navigate-then-trigger pattern as quick search.
                _navigationService.NavigateTo("Analysis");
                mission.IsRunning = true;
                try
                {
                    await Task.Delay(50); // allow navigation frame to settle
                    ICommand reanalyzeCommand = _analysisPageViewModel.ReanalyzeAllIncompleteCommand;
                    if (reanalyzeCommand.CanExecute(null))
                        reanalyzeCommand.Execute(null);
                }
                finally
                {
                    mission.IsRunning = false;
                }
                break;

            case Models.OperationType.Enrichment:
                // "Enrich Metadata" — no batch metadata-enrichment trigger exists anywhere in the
                // codebase to deep-link into yet; honest navigation-only until that's built.
                _navigationService.NavigateTo("Library");
                break;

            default:
                _navigationService.NavigateTo("Library");
                break;
        }
    }

    private void PopulateActiveMissions()
    {
        ActiveMissions.Clear();
        if (LibraryHealth == null) return;

        if (LibraryHealth.BronzeCount > 0)
            ActiveMissions.Add(new MissionOperation
            {
                Name = "Upgrade Bronze Tracks",
                StatusText = $"{LibraryHealth.BronzeCount} tracks below quality threshold",
                Type = Models.OperationType.Download
            });

        if (LibraryHealth.UpgradableCount > 0)
            ActiveMissions.Add(new MissionOperation
            {
                Name = "Re-download Low Bitrate",
                StatusText = $"{LibraryHealth.UpgradableCount} tracks with low bitrate",
                Type = Models.OperationType.Download
            });

        if (LibraryHealth.PendingUpdates > 0)
            ActiveMissions.Add(new MissionOperation
            {
                Name = "Enrich Metadata",
                StatusText = $"{LibraryHealth.PendingUpdates} tracks missing metadata",
                Type = Models.OperationType.Enrichment
            });

        if (LibraryHealth.IssuesCount > 0)
            ActiveMissions.Add(new MissionOperation
            {
                Name = "Repair Dead Letters",
                StatusText = $"{LibraryHealth.IssuesCount} items need recovery",
                Type = Models.OperationType.System
            });

        if (IncompleteAnalysisCount > 0)
            ActiveMissions.Add(new MissionOperation
            {
                Name = "Finish incomplete analysis",
                StatusText = $"{IncompleteAnalysisCount} tracks missing analysis fields",
                Type = Models.OperationType.Analysis
            });

        if (ActiveMissions.Count == 0)
            ActiveMissions.Add(new MissionOperation
            {
                Name = "Library is Healthy",
                StatusText = "No missions required",
                Type = Models.OperationType.System
            });
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        
        _eventSubscription?.Dispose();
        
        if (_connectionChangedHandler != null)
        {
            _connectionViewModel.PropertyChanged -= _connectionChangedHandler;
        }

        _isDisposed = true;
    }



    private void UpdateTopGenres(string? json)
    {
        if (string.IsNullOrEmpty(json)) return;
        try
        {
            var genres = System.Text.Json.JsonSerializer.Deserialize<List<GenreData>>(json);
            if (genres == null) return;

            TopGenres.Clear();
            for (int i = 0; i < genres.Count; i++)
            {
                var g = genres[i];
                Services.Library.GenreKey? key = null;
                if (g.IsUnclassified)
                {
                    key = Services.Library.GenreKey.Unclassified;
                }
                else if (g.Bucket.HasValue)
                {
                    key = new Services.Library.GenreKey(g.Bucket.Value, string.IsNullOrWhiteSpace(g.Subgenre) ? null : g.Subgenre.Trim());
                }
                else if (!string.IsNullOrWhiteSpace(g.Genre))
                {
                    var mapped = Engine.Analysis.GenreTaxonomy.MapFreeText(g.Genre);
                    if (!mapped.IsJunk && mapped.Weight > 0)
                        key = new Services.Library.GenreKey(mapped.Bucket, mapped.Subgenre);
                }

                TopGenres.Add(new GenrePlanetViewModel
                {
                    Name = g.Genre,
                    Count = g.Count,
                    PaletteIndex = i,
                    GenreKey = key
                });
            }
            OnPropertyChanged(nameof(HasTopGenres));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse top genres JSON");
        }
    }

    private class GenreData
    {
        public string Genre { get; set; } = string.Empty;
        public int Count { get; set; }
        public Engine.Analysis.GenreBucket? Bucket { get; set; }
        public string? Subgenre { get; set; }
        public bool IsUnclassified { get; set; }
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

public class GenrePlanetViewModel
{
    public string Name { get; set; } = string.Empty;
    public int Count { get; set; }
    public double Size => 40 + (Math.Min(Count, 100) * 0.5);
    public int PaletteIndex { get; set; }
    public Services.Library.GenreKey? GenreKey { get; set; }
}

public class RecentDownloadedTrackCardViewModel
{
    private readonly PlaylistTrack _track;

    public RecentDownloadedTrackCardViewModel(PlaylistTrack track, ArtworkCacheService? artworkCacheService = null)
    {
        _track = track;
        Artwork = artworkCacheService != null ? new ArtworkProxy(artworkCacheService, track.AlbumArtUrl) : null;
    }

    /// <summary>Lazily loads the track's art from its (typically remote) URL on first access.</summary>
    public ArtworkProxy? Artwork { get; }

    public string Title => string.IsNullOrWhiteSpace(_track.Title) ? "Unknown Title" : _track.Title;
    public string Artist => string.IsNullOrWhiteSpace(_track.Artist) ? "Unknown Artist" : _track.Artist;
    public string? CoverImageUrl => _track.AlbumArtUrl;
    public string FormatLabel => string.IsNullOrWhiteSpace(_track.Format) ? "FILE" : _track.Format.ToUpperInvariant();
    public string QualityLabel => _track.Bitrate > 0 ? $"{_track.Bitrate} kbps" : FormatLabel;
    public string SourceLabel => string.IsNullOrWhiteSpace(_track.SourcePlaylistName) ? "Library" : _track.SourcePlaylistName!;
    public string CompletedLabel => _track.CompletedAt?.ToLocalTime().ToString("MMM d, HH:mm") ?? "Just now";
}

public record KeyBarViewModel(string Key, int Count, double RelativeHeight)
{
    public Avalonia.Media.IBrush Color => PlaylistTrackViewModel.GetHarmonicColor(Key);
    public double BarHeight => Math.Max(2, RelativeHeight * 88);
    public string TooltipText => $"{Key}: {Count} tracks";
}

public record EnergyBucketViewModel(string Label, int Count, double RelativeHeight, int BucketIndex)
{
    public bool IsLow => BucketIndex == 0;
    public bool IsMedLow => BucketIndex == 1;
    public bool IsMid => BucketIndex == 2;
    public bool IsMedHigh => BucketIndex == 3;
    public bool IsHigh => BucketIndex == 4;
    public double BarHeight => Math.Max(2, RelativeHeight * 80);
    public string TooltipText => $"{Label}: {Count} tracks";
}

/// <summary>One row of the Dashboard's "Top Peers" mini-leaderboard, built from
/// PeerReliabilityService data that previously only ever reached the Users page.</summary>
public record PeerLeaderboardEntry(string Username, double Score, long DownloadStarts)
{
    public string ScoreText => NumFormat.Ui($"{Score:P0}");
}

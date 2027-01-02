using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Utils;
using SLSKDONET.Views;
using Avalonia.Controls.Selection;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Threading;
using SLSKDONET.Events;
using SLSKDONET.Configuration;
using SLSKDONET.Services.Library;
using SLSKDONET.Services.Playlist;
using SLSKDONET.Services.Similarity;
using SLSKDONET.Models.Musical;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Coordinator ViewModel for the Library page.
/// Delegates responsibilities to child ViewModels following Single Responsibility Principle.
/// </summary>
public partial class LibraryViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly CompositeDisposable _disposables = new();
    private readonly System.Reactive.Subjects.Subject<System.Reactive.Unit> _intelligenceContextRefreshRequests = new();
    private readonly System.Reactive.Subjects.Subject<System.Reactive.Unit> _selectionInspectorRefreshRequests = new();
    private bool _isDisposed;
    private bool _isViewActive = true;
    private bool _reloadWhenVisible;

    private readonly ILogger<LibraryViewModel> _logger;
    private readonly INavigationService _navigationService;
    private readonly ImportHistoryViewModel _importHistoryViewModel;
    private readonly ILibraryService _libraryService;
    internal ILibraryService LibraryService => _libraryService;
    private readonly ITaggerService _taggerService;
    private ILifecycleProjectionService _lifecycleProjectionService;
    private readonly IEventBus _eventBus;
    private readonly IDialogService _dialogService;
    private readonly INotificationService _notificationService;
    
    // Core Dependencies
    private readonly SpotifyEnrichmentService _spotifyEnrichmentService;
    private readonly LibraryCacheService _libraryCacheService;
    private readonly IServiceProvider? _serviceProvider;
    private readonly DatabaseService _databaseService;
    private readonly SmartCrateService _smartCrateService;
    private readonly DownloadManager _downloadManager;
    private readonly Services.Library.ColumnConfigurationService _columnConfigService;
    private readonly Configuration.AppConfig _appConfig;
    private readonly ConfigManager _configManager;
    private readonly Services.Library.PlaylistExportService _exportService;
    private readonly Services.Export.UsbExportOrchestrator _exportOrchestrator;
    private readonly PlaylistIntelligenceService? _playlistIntelligenceService;
    private readonly ISavedDoublesService? _savedDoublesService;
    private readonly TrackSimilarityService? _trackSimilarityService;
    private readonly SimilarityIndex? _similarityIndex;
    private readonly TransitionStyleClassifier? _transitionStyleClassifier;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly Services.Library.Maintenance.TrackMetadataWriter? _metadataWriter;
    private readonly Services.Library.Files.FileRelocationService? _fileRelocationService;
    private readonly Services.Library.LibraryGenreIndex? _genreIndex;
    
    public Library.ProjectListViewModel Projects { get; }
    public Library.TrackListViewModel Tracks { get; }
    public Library.TrackOperationsViewModel Operations { get; }
    public Library.SmartPlaylistViewModel SmartPlaylists { get; }
    /// <summary>Collapsible GENRES tree in the Library left sidebar (Epic #561 / #564 GV3).</summary>
    public Library.LibraryGenresSectionViewModel Genres { get; }
    public System.Collections.ObjectModel.ObservableCollection<ColumnDefinition> AvailableColumns { get; } = new();
    public LibrarySourcesViewModel LibrarySourcesViewModel { get; }
    public Library.LibraryHealthViewModel LibraryHealthViewModel { get; }
    public ImportHistoryViewModel ImportHistoryViewModel => _importHistoryViewModel;
    public LibraryDoubleInspectorViewModel DoubleInspector { get; }
    public LibraryTrackInspectorViewModel TrackInspector { get; }

    /// <summary>Inspector content when 3+ tracks are selected (summary + bulk actions).</summary>
    public LibraryMultiSelectionInspectorViewModel MultiSelection { get; }
    public PlaylistIntelligenceViewModel Intelligence { get; }

    /// <summary>Mix readiness badge ("Ready 42/45") and unready track list for the active playlist (#526).</summary>
    public Library.PlaylistReadinessViewModel Readiness { get; }

    /// <summary>Runs PlaylistPrepService for a playlist from right-click or the readiness badge (#527).</summary>
    public System.Windows.Input.ICommand PrepPlaylistForMixCommand { get; }

    private Views.MainViewModel? _mainViewModel;
    public Views.MainViewModel? MainViewModel
    {
        get => _mainViewModel;
        private set { _mainViewModel = value; OnPropertyChanged(); }
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set { _isLoading = value; OnPropertyChanged(); }
    }

    private bool _isSourcesOpen = false;
    public bool IsSourcesOpen
    {
        get => _isSourcesOpen;
        set
        {
            if (SetProperty(ref _isSourcesOpen, value))
                OnPropertyChanged(nameof(ActiveLibrarySourcesViewModel));
        }
    }

    public LibrarySourcesViewModel? ActiveLibrarySourcesViewModel =>
        IsSourcesOpen ? LibrarySourcesViewModel : null;

    private System.Collections.ObjectModel.ObservableCollection<PlaylistJob> _deletedProjects = new();
    public System.Collections.ObjectModel.ObservableCollection<PlaylistJob> DeletedProjects
    {
        get => _deletedProjects;
        set { _deletedProjects = value; OnPropertyChanged(); }
    }

    private System.Collections.ObjectModel.ObservableCollection<OrphanedTrackViewModel> _orphanedTracks = new();
    public System.Collections.ObjectModel.ObservableCollection<OrphanedTrackViewModel> OrphanedTracks
    {
        get => _orphanedTracks;
        set { _orphanedTracks = value; OnPropertyChanged(); }
    }

    // Expose commonly used child properties for backward compatibility (XAML Bindings)
    public PlaylistJob? SelectedProject 
    { 
        get => Projects.SelectedProject;
        set => Projects.SelectedProject = value;
    }

    /// <summary>
    /// Header title for the active Library view: shows the active genre name when browsing a genre
    /// on All Tracks (Epic #561 / #564 GV3), otherwise the selected project's title.
    /// </summary>
    public string HeaderTitle =>
        Tracks.SmartList is { } smart ? smart.Name
        : Tracks.GenreFilter is { } gf && IsAllTracksSelected ? gf.DisplayName
        : IsLikedView ? "Liked songs"
        : SelectedProject?.SourceTitle ?? string.Empty;

    /// <summary>The sidebar highlights where you are: these two entries, a genre or a playlist.</summary>
    public bool IsAllTracksView => SelectedProject?.Id == Guid.Empty && !Tracks.HasGenreFilter && !Tracks.IsFilterLiked && Tracks.SmartList == null;

    private bool IsAllTracksSelected => SelectedProject == null || SelectedProject.Id == Guid.Empty;

    /// <summary>All tracks narrowed to the ones with a heart (sidebar → Liked songs).</summary>
    public bool IsLikedView => Tracks.IsFilterLiked && !Tracks.HasGenreFilter && IsAllTracksSelected && Tracks.SmartList == null;

    private int? _filteredHeaderTotalCount;
    private int? _filteredHeaderDownloadedCount;

    public int HeaderTotalTracks =>
        (Tracks.HasGenreFilter || IsLikedView || Tracks.SmartList != null) && _filteredHeaderTotalCount.HasValue
            ? _filteredHeaderTotalCount.Value
            : SelectedProject?.TotalTracks ?? 0;

    public int HeaderDownloadedCount =>
        (Tracks.HasGenreFilter || IsLikedView || Tracks.SmartList != null) && _filteredHeaderDownloadedCount.HasValue
            ? _filteredHeaderDownloadedCount.Value
            : SelectedProject?.SuccessfulCount ?? 0;

    /// <summary>"18 tracks" when everything is on disk, otherwise "16 of 18 tracks", as in the sidebar.</summary>
    public string HeaderCountsText => HeaderDownloadedCount < HeaderTotalTracks
        ? $"{Utils.CountFormat.N(HeaderDownloadedCount)} of {Utils.CountFormat.N(HeaderTotalTracks)} tracks"
        : HeaderTotalTracks == 1 ? "1 track" : $"{Utils.CountFormat.N(HeaderTotalTracks)} tracks";

    public string? HeaderSourceTitle => SelectedProject?.SourceTitle;
    public string HeaderFailedCountSuffix => SelectedProject?.FailedCountSuffix ?? string.Empty;

    private PlaylistJob? _subscribedHeaderProject;

    private void UpdateSubscribedHeaderProject(PlaylistJob? project)
    {
        if (ReferenceEquals(_subscribedHeaderProject, project))
            return;
        if (_subscribedHeaderProject != null)
            _subscribedHeaderProject.PropertyChanged -= OnSubscribedHeaderProjectPropertyChanged;
        _subscribedHeaderProject = project;
        if (_subscribedHeaderProject != null)
            _subscribedHeaderProject.PropertyChanged += OnSubscribedHeaderProjectPropertyChanged;
    }

    private void OnSubscribedHeaderProjectPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlaylistJob.SourceTitle)
            or nameof(PlaylistJob.FailedCountSuffix)
            or nameof(PlaylistJob.TotalTracks)
            or nameof(PlaylistJob.SuccessfulCount))
        {
            RaiseHeaderChanged();
        }
    }

    /// <summary>
    /// Selects All tracks, applies <paramref name="key"/> as the active genre filter,
    /// expands the GENRES section, and highlights the matching tree node (Epic #561 / #564 GV3 &amp; #567 GV6).
    /// </summary>
    public void ShowGenre(Services.Library.GenreKey key)
    {
        LeaveSmartList();
        if (Projects.LoadAllTracksCommand.CanExecute(null))
        {
            Projects.LoadAllTracksCommand.Execute(null);
        }

        Tracks.GenreFilter = key;
        Genres.IsCollapsed = false;
        Genres.SyncSelection(key);
        RaiseHeaderChanged();
        _ = RefreshGenreHeaderCountsAsync(key);
    }

    /// <summary>Every track, without the genre or liked narrowing of the sidebar's other entries.</summary>
    public void ShowAllTracks()
    {
        LeaveSmartList();
        // Select first: the filters belong to the selected view, and a playlist keeps its own.
        Projects.LoadAllTracksCommand.Execute(null);
        Tracks.GenreFilter = null;
        Tracks.IsFilterLiked = false;
    }

    /// <summary>Every track with a heart, wherever it is.</summary>
    public void ShowLikedTracks()
    {
        LeaveSmartList();
        Projects.LoadAllTracksCommand.Execute(null);
        Tracks.GenreFilter = null;
        Tracks.IsFilterLiked = true;
    }

    private async Task RefreshLikedHeaderCountsAsync()
    {
        if (Tracks.SmartList != null) return; // the smart list has its own counts
        _filteredHeaderTotalCount = null;
        _filteredHeaderDownloadedCount = null;
        RaiseHeaderChanged();
        if (!IsLikedView) return;

        try
        {
            var hashes = await Services.Library.LikedTracksQuery.GetHashesAsync();
            var total = hashes.Count == 0 ? 0 : await _libraryService.GetTrackCountAsync(Guid.Empty, hashFilter: hashes);
            var downloaded = hashes.Count == 0 ? 0 : await _libraryService.GetTrackCountAsync(Guid.Empty, downloadedOnly: true, hashFilter: hashes);
            if (!IsLikedView) return;
            _filteredHeaderTotalCount = total;
            _filteredHeaderDownloadedCount = downloaded;
            RaiseHeaderChanged();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't count the liked tracks for the header");
        }
    }

    private void RaiseHeaderChanged()
    {
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(IsAllTracksView));
        OnPropertyChanged(nameof(IsLikedView));
        OnPropertyChanged(nameof(HeaderTotalTracks));
        OnPropertyChanged(nameof(HeaderDownloadedCount));
        OnPropertyChanged(nameof(HeaderCountsText));
        OnPropertyChanged(nameof(HeaderSourceTitle));
        OnPropertyChanged(nameof(HeaderFailedCountSuffix));
    }

    private async Task RefreshGenreHeaderCountsAsync(Services.Library.GenreKey? key)
    {
        if (Tracks.SmartList != null) return; // the smart list has its own counts
        if (!key.HasValue || _genreIndex == null)
        {
            _filteredHeaderTotalCount = null;
            _filteredHeaderDownloadedCount = null;
            RaiseHeaderChanged();
            return;
        }

        try
        {
            var projectId = SelectedProject?.Id ?? Guid.Empty;
            var hashes = _genreIndex.GetHashes(key.Value);
            var total = hashes.Count == 0
                ? 0
                : await _libraryService.GetTrackCountAsync(projectId, hashFilter: hashes);
            var downloaded = hashes.Count == 0
                ? 0
                : await _libraryService.GetTrackCountAsync(projectId, downloadedOnly: true, hashFilter: hashes);

            if (Tracks.GenreFilter == key)
            {
                _filteredHeaderTotalCount = total;
                _filteredHeaderDownloadedCount = downloaded;
                RaiseHeaderChanged();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to compute genre header counts for {Genre}", key.Value.DisplayName);
        }
    }
    
    public System.Collections.ObjectModel.ObservableCollection<PlaylistTrackViewModel> CurrentProjectTracks
    {
        get => Tracks.CurrentProjectTracks;
        set => Tracks.CurrentProjectTracks = value;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _isEditMode;
    public bool IsEditMode
    {
        get => _isEditMode;
        set { _isEditMode = value; OnPropertyChanged(); }
    }

    private bool _isActiveDownloadsVisible;
    public bool IsActiveDownloadsVisible
    {
        get => _isActiveDownloadsVisible;
        set { _isActiveDownloadsVisible = value; OnPropertyChanged(); }
    }

    // Default expanded until user manually chooses a collapsed state.
    private bool _isNavigationCollapsed;
    private int _manualNavigationCollapseCount;
    private int _physicalOnDiskCount;
    private int _indexedCatalogCount;
    private int _staleIndexedCount;
    private int _ingestionBacklogCount;
    private int _desiredDownloadCount;
    private string _libraryLifecycleStatusMessage = string.Empty;
    private bool _isSmartPlaylistContext;
    private int _savedDoublesSidebarFocusRequestVersion;
    private readonly System.Collections.Generic.HashSet<string> _savedDoublePartnersForCurrentTrack = new(StringComparer.Ordinal);

    private const string IntelligenceTabUpgrade = "Upgrade";
    private const double SavedDoublePriorBonus = 0.03;

    public bool IsNavigationHoverAutoHideEnabled => _appConfig.LibraryNavigationAutoHideEnabled;

    public bool UseNewPlaylistSurface => _appConfig.UseNewPlaylistSurface;

    public int NavigationHoverAutoHideActivationCount => Math.Max(2, _appConfig.LibraryNavigationAutoHideActivationToggleCount);

    public bool IsNavigationHoverAutoHideArmed =>
        IsNavigationHoverAutoHideEnabled && _manualNavigationCollapseCount >= NavigationHoverAutoHideActivationCount;

    public bool IsNavigationCollapsed
    {
        get => _isNavigationCollapsed;
        set { SetProperty(ref _isNavigationCollapsed, value); }
    }

    private const double CollapsedNavPanelWidth = 60;
    private double _lastExpandedNavPanelWidth = NavPanelAutoMaxWidth;
    private bool _navPanelWidthDragged;
    private double _lastLibraryPageWidth;
    private bool _autoCollapsedNavForNarrowWidth;
    private bool _userExpandedNavAtNarrowWidth;
    private bool _isCompactSelectionBar;

    /// <summary>User-drag-resizable width of the playlist navigation panel (All Tracks/Liked Songs/Folders/Projects).</summary>
    private double _libraryNavPanelWidth = NavPanelAutoMaxWidth;
    public double LibraryNavPanelWidth
    {
        get => _libraryNavPanelWidth;
        set
        {
            // The column writes back here only when its splitter is dragged.
            if (Math.Abs(value - _libraryNavPanelWidth) >= 1) _navPanelWidthDragged = true;
            SetProperty(ref _libraryNavPanelWidth, value);
        }
    }

    private void SetNavPanelWidth(double width) => SetProperty(ref _libraryNavPanelWidth, width, nameof(LibraryNavPanelWidth));

    public const double NavPanelMinExpandedWidth = 260, NavPanelAbsoluteMaxWidth = 560, NavPanelMaxShare = 0.32;
    public const double NavPanelAutoShare = 0.24, NavPanelAutoMaxWidth = 340;

    /// <summary>The playlist panel's width until you drag it: a quarter of the page, 260–340 px, so opening
    /// the details panel takes space from both side panels and not only from the tracks (UI uplift U5).</summary>
    public static double AutoNavPanelWidth(double pageWidth) =>
        pageWidth > 0 ? Math.Clamp(Math.Round(pageWidth * NavPanelAutoShare), NavPanelMinExpandedWidth, NavPanelAutoMaxWidth) : NavPanelAutoMaxWidth;

    public const double AutoCollapseNavPanelPageWidth = 740, AutoRestoreNavPanelPageWidth = 770;
    public const double CompactSelectionBarWidth = 520;

    /// <summary>The widest the playlist panel may be on a Library page this wide: at most a third of
    /// the page, never under its 260 px readable minimum or over 560 px. Without the page-relative cap
    /// a wide panel plus the context panel left the track list ~320 px, too narrow for a title.</summary>
    public static double FitNavPanelMaxWidth(double pageWidth) =>
        pageWidth > 0
            ? Math.Clamp(pageWidth * NavPanelMaxShare, NavPanelMinExpandedWidth, NavPanelAbsoluteMaxWidth)
            : NavPanelAbsoluteMaxWidth;

    private double _libraryNavPanelMaxWidth = NavPanelAbsoluteMaxWidth;
    /// <summary>Bound to the playlist column's MaxWidth. The dragged width is kept as it is; the grid
    /// just won't render it wider than this.</summary>
    public double LibraryNavPanelMaxWidth
    {
        get => _libraryNavPanelMaxWidth;
        private set => SetProperty(ref _libraryNavPanelMaxWidth, value);
    }

    public bool IsCompactSelectionBar
    {
        get => _isCompactSelectionBar;
        private set => SetProperty(ref _isCompactSelectionBar, value);
    }

    public static bool ShouldUseCompactSelectionBar(double paneWidth) =>
        paneWidth > 0 && paneWidth < CompactSelectionBarWidth;

    /// <summary>Determines automatic collapse/restore for narrow Library windows while respecting manual expansion.</summary>
    public static (bool IsCollapsed, bool AutoCollapsed, bool UserExpandedAtNarrow) ResolveAutoNavCollapse(
        double pageWidth, bool currentCollapsed, bool wasAutoCollapsed, bool userExpandedAtNarrow)
    {
        if (pageWidth > 0 && pageWidth < AutoCollapseNavPanelPageWidth)
        {
            if (!currentCollapsed && !userExpandedAtNarrow)
                return (true, true, false);
            return (currentCollapsed, wasAutoCollapsed, userExpandedAtNarrow);
        }

        if (pageWidth >= AutoRestoreNavPanelPageWidth)
            return wasAutoCollapsed ? (false, false, false) : (currentCollapsed, false, false);

        return (currentCollapsed, wasAutoCollapsed, userExpandedAtNarrow);
    }

    /// <summary>Set by LibraryPage when it is resized.</summary>
    public void OnLibraryPageResized(double pageWidth)
    {
        _lastLibraryPageWidth = pageWidth;
        var max = FitNavPanelMaxWidth(pageWidth);
        if (Math.Abs(max - _libraryNavPanelMaxWidth) >= 1) LibraryNavPanelMaxWidth = max;
        if (!_navPanelWidthDragged && pageWidth > 0)
        {
            _lastExpandedNavPanelWidth = AutoNavPanelWidth(pageWidth);
            if (!IsNavigationCollapsed) SetNavPanelWidth(_lastExpandedNavPanelWidth);
        }

        var (nextCollapsed, nextAuto, nextUserExpanded) = ResolveAutoNavCollapse(
            pageWidth, IsNavigationCollapsed, _autoCollapsedNavForNarrowWidth, _userExpandedNavAtNarrowWidth);
        _autoCollapsedNavForNarrowWidth = nextAuto;
        _userExpandedNavAtNarrowWidth = nextUserExpanded;
        if (nextCollapsed != IsNavigationCollapsed)
        {
            IsNavigationCollapsed = nextCollapsed;
            if (nextCollapsed)
                CollapseNavPanelWidth();
            else
                ExpandNavPanelWidth();
        }
    }

    /// <summary>Set by LibraryPage when the track-list column is resized.</summary>
    public void OnTrackListPaneResized(double paneWidth)
    {
        IsCompactSelectionBar = ShouldUseCompactSelectionBar(paneWidth);
    }

    public double LibrarySmartInsertMinConfidence
    {
        get => Intelligence.LibrarySmartInsertMinConfidence;
        set => Intelligence.LibrarySmartInsertMinConfidence = value;
    }

    public int LibrarySmartInsertStructureSensitivity
    {
        get => Intelligence.LibrarySmartInsertStructureSensitivity;
        set => Intelligence.LibrarySmartInsertStructureSensitivity = value;
    }

    public string LibrarySmartInsertThresholdPreset => Intelligence.LibrarySmartInsertThresholdPreset;

    public bool IsSmartInsertStrictPresetActive => Intelligence.IsSmartInsertStrictPresetActive;

    public bool IsSmartInsertNormalPresetActive => Intelligence.IsSmartInsertNormalPresetActive;

    public bool IsSmartInsertLoosePresetActive => Intelligence.IsSmartInsertLoosePresetActive;

    public bool IsLibraryIntelligencePanelVisible =>
        !_isSmartPlaylistContext && Projects.SelectedProject is { Id: var id } && id != Guid.Empty;

    public string LibraryIntelligencePlaylistTitle =>
        IsLikedView || Tracks.SmartList != null ? HeaderTitle : Projects.SelectedProject?.SourceTitle ?? "No playlist selected";

    public string SelectedLibraryIntelligenceTab
    {
        get => Intelligence.SelectedLibraryIntelligenceTab;
        set
        {
            if (Intelligence.FocusLibraryIntelligenceTab(value))
                RaiseLibraryIntelligenceTabStateChanged();
        }
    }

    public System.Collections.ObjectModel.ObservableCollection<Library.SavedDoubleViewModel> SavedDoubles { get; } = new();

    public bool HasSavedDoubles => SavedDoubles.Count > 0;

    public System.Collections.ObjectModel.ObservableCollection<Library.SavedDoubleViewModel> SavedDoublesForLeadTrack { get; } = new();

    public bool HasSavedDoublesForLeadTrack => SavedDoublesForLeadTrack.Count > 0;

    public System.Collections.Generic.IEnumerable<Library.SavedDoubleViewModel> SavedDoublesForLeadTrackPreview => SavedDoublesForLeadTrack.Take(4);

    public bool HasMoreSavedDoublesForLeadTrack => SavedDoublesForLeadTrack.Count > 4;

    public System.Collections.ObjectModel.ObservableCollection<Library.SavedDoubleViewModel> SavedDoublesForCurrentPlayerTrack { get; } = new();

    public bool HasSavedDoublesForCurrentPlayerTrack => SavedDoublesForCurrentPlayerTrack.Count > 0;

    public System.Collections.Generic.IEnumerable<Library.SavedDoubleViewModel> SavedDoublesForCurrentPlayerTrackPreview => SavedDoublesForCurrentPlayerTrack.Take(4);

    public bool HasMoreSavedDoublesForCurrentPlayerTrack => SavedDoublesForCurrentPlayerTrack.Count > 4;

    public int SavedDoublesSidebarFocusRequestVersion
    {
        get => _savedDoublesSidebarFocusRequestVersion;
        private set => SetProperty(ref _savedDoublesSidebarFocusRequestVersion, value);
    }

    public System.Collections.ObjectModel.ObservableCollection<Library.SuggestNextCandidateViewModel> SuggestNextCandidates => Intelligence.SuggestNextCandidates;

    public bool HasSuggestNextCandidates => SuggestNextCandidates.Count > 0;

    public bool IsSuggestNextLoading => Intelligence.IsSuggestNextLoading;

    public string SuggestNextInfoText => Intelligence.SuggestNextInfoText;

    public System.Collections.ObjectModel.ObservableCollection<Library.PlaylistUpgradeCandidateViewModel> PlaylistUpgradeCandidates => Intelligence.PlaylistUpgradeCandidates;

    public bool HasPlaylistUpgradeCandidates => PlaylistUpgradeCandidates.Count > 0;

    public bool IsPlaylistUpgradeLoading => Intelligence.IsPlaylistUpgradeLoading;

    public string PlaylistUpgradeInfoText => Intelligence.PlaylistUpgradeInfoText;

    public string SmartInsertFromLabel
    {
        get => Intelligence.SmartInsertFromLabel;
    }

    public string SmartInsertToLabel
    {
        get => Intelligence.SmartInsertToLabel;
    }

    public string SmartInsertContextSummary => Intelligence.SmartInsertContextSummary;

    public string SmartInsertPreparationHint
    {
        get => Intelligence.SmartInsertPreparationHint;
    }

    public bool IsSmartInsertPreparationHintVisible => Intelligence.IsSmartInsertPreparationHintVisible;

    public bool HasPendingSmartInsertContext => Intelligence.HasPendingSmartInsertContext;

    private void RaiseSmartInsertPresetStateChanged()
    {
        OnPropertyChanged(nameof(LibrarySmartInsertThresholdPreset));
        OnPropertyChanged(nameof(IsSmartInsertStrictPresetActive));
        OnPropertyChanged(nameof(IsSmartInsertNormalPresetActive));
        OnPropertyChanged(nameof(IsSmartInsertLoosePresetActive));
    }

    internal (double MinConfidence, int StructureSensitivity) GetSmartInsertSettingsSnapshot()
    {
        if (_appConfig is null)
            return (0.72, 55);

        return (
            Math.Clamp(_appConfig.LibrarySmartInsertMinConfidence, 0.0, 1.0),
            Math.Clamp(_appConfig.LibrarySmartInsertStructureSensitivity, 0, 100));
    }

    internal bool UpdateSmartInsertSettingsFromIntelligence(double minConfidence, int structureSensitivity)
    {
        if (_appConfig is null)
        {
            OnPropertyChanged(nameof(LibrarySmartInsertMinConfidence));
            OnPropertyChanged(nameof(LibrarySmartInsertStructureSensitivity));
            RaiseSmartInsertPresetStateChanged();
            return true;
        }

        var normalizedMin = Math.Clamp(minConfidence, 0.0, 1.0);
        var normalizedStructure = Math.Clamp(structureSensitivity, 0, 100);

        var changed = Math.Abs(_appConfig.LibrarySmartInsertMinConfidence - normalizedMin) >= 0.0001
            || _appConfig.LibrarySmartInsertStructureSensitivity != normalizedStructure;

        _appConfig.LibrarySmartInsertMinConfidence = normalizedMin;
        _appConfig.LibrarySmartInsertStructureSensitivity = normalizedStructure;

        OnPropertyChanged(nameof(LibrarySmartInsertMinConfidence));
        OnPropertyChanged(nameof(LibrarySmartInsertStructureSensitivity));
        RaiseSmartInsertPresetStateChanged();

        return changed;
    }

    private void RaiseLibraryIntelligenceTabStateChanged()
    {
        OnPropertyChanged(nameof(SelectedLibraryIntelligenceTab));
    }

    private void RaiseLibraryIntelligenceContextStateChanged()
    {
        OnPropertyChanged(nameof(IsLibraryIntelligencePanelVisible));
        OnPropertyChanged(nameof(LibraryIntelligencePlaylistTitle));
    }

    internal TrackSimilarityService? TrackSimilarityService => _trackSimilarityService;
    internal ILogger<LibraryViewModel> Logger => _logger;
    internal PlayerViewModel Player => _playerViewModel;

    internal static string BuildCamelotCompatibilityLabel(string? leftCamelot, string? rightCamelot)
    {
        if (!TryParseCamelot(leftCamelot, out var leftNumber, out var leftWheel) ||
            !TryParseCamelot(rightCamelot, out var rightNumber, out var rightWheel))
        {
            return "Key compatibility: Analyze both tracks";
        }

        var wheelDistance = Math.Abs(leftNumber - rightNumber);
        wheelDistance = Math.Min(wheelDistance, 12 - wheelDistance);
        var sameWheel = leftWheel == rightWheel;

        var verdict = (wheelDistance, sameWheel) switch
        {
            (0, true) => "Lock",
            (0, false) => "Relative",
            (1, true) => "Compatible",
            (1, false) => "Creative",
            (2, _) => "Stretch",
            _ => "Risky"
        };

        return $"Key: {leftCamelot} -> {rightCamelot} ({verdict})";
    }

    private static bool TryParseCamelot(string? camelot, out int number, out char wheel)
    {
        number = 0;
        wheel = 'A';

        if (string.IsNullOrWhiteSpace(camelot))
            return false;

        var trimmed = camelot.Trim().ToUpperInvariant();
        if (trimmed.Length < 2)
            return false;

        wheel = trimmed[^1];
        if (wheel is not ('A' or 'B'))
            return false;

        if (!int.TryParse(trimmed[..^1], out number))
            return false;

        return number is >= 1 and <= 12;
    }

    private void SetSmartPlaylistContextMode(bool enabled)
    {
        if (_isSmartPlaylistContext == enabled)
            return;

        _isSmartPlaylistContext = enabled;
        RaiseLibraryIntelligenceContextStateChanged();
    }

    internal void FocusLibraryIntelligenceTab(string tab)
    {
        SelectedLibraryIntelligenceTab = tab;
    }

    public int PhysicalOnDiskCount
    {
        get => _physicalOnDiskCount;
        private set => SetProperty(ref _physicalOnDiskCount, value);
    }

    public int IndexedCatalogCount
    {
        get => _indexedCatalogCount;
        private set => SetProperty(ref _indexedCatalogCount, value);
    }

    public int StaleIndexedCount
    {
        get => _staleIndexedCount;
        private set => SetProperty(ref _staleIndexedCount, value);
    }

    public int IngestionBacklogCount
    {
        get => _ingestionBacklogCount;
        private set => SetProperty(ref _ingestionBacklogCount, value);
    }

    public int DesiredDownloadCount
    {
        get => _desiredDownloadCount;
        private set => SetProperty(ref _desiredDownloadCount, value);
    }

    public string LibraryLifecycleStatusMessage
    {
        get => _libraryLifecycleStatusMessage;
        private set => SetProperty(ref _libraryLifecycleStatusMessage, value);
    }

    public string LibraryCountDifferentiationSummary =>
        $"Wanted downloads: {DesiredDownloadCount} • Ingestion backlog: {IngestionBacklogCount} • Physical on-disk indexed: {PhysicalOnDiskCount} • Stale indexed rows: {StaleIndexedCount}";

    private void RegisterManualNavigationCollapse()
    {
        _manualNavigationCollapseCount++;
        OnPropertyChanged(nameof(IsNavigationHoverAutoHideArmed));
    }

    private bool _isRemovalHistoryVisible;
    public bool IsRemovalHistoryVisible
    {
        get => _isRemovalHistoryVisible;
        set { SetProperty(ref _isRemovalHistoryVisible, value); }
    }

    private bool _isImportHistoryVisible;
    public bool IsImportHistoryVisible
    {
        get => _isImportHistoryVisible;
        set { SetProperty(ref _isImportHistoryVisible, value); }
    }

    private bool _isOrphanedTracksVisible;
    public bool IsOrphanedTracksVisible
    {
        get => _isOrphanedTracksVisible;
        set { SetProperty(ref _isOrphanedTracksVisible, value); }
    }

    private bool _isLibraryHealthVisible;
    public bool IsLibraryHealthVisible
    {
        get => _isLibraryHealthVisible;
        set
        {
            if (SetProperty(ref _isLibraryHealthVisible, value))
                OnPropertyChanged(nameof(ActiveLibraryHealthViewModel));
        }
    }

    public Library.LibraryHealthViewModel? ActiveLibraryHealthViewModel =>
        IsLibraryHealthVisible ? LibraryHealthViewModel : null;

    private double _sidebarWidth = 420;
    public double SidebarWidth
    {
        get => _sidebarWidth;
        set { SetProperty(ref _sidebarWidth, value); }
    }

    private readonly PlayerViewModel _playerViewModel;
    public PlayerViewModel PlayerViewModel => _playerViewModel;
    
    // Track View Customization
    public TrackViewSettings ViewSettings { get; } = new();
    
    // Help Panel
    private bool _isHelpPanelOpen;
    public bool IsHelpPanelOpen
    {
        get => _isHelpPanelOpen;
        set => SetProperty(ref _isHelpPanelOpen, value);
    }

    partial void InitializeCommands();

    public LibraryViewModel(
        ILogger<LibraryViewModel> logger,
        Library.ProjectListViewModel projects,
        Library.TrackListViewModel tracks,
        Library.TrackOperationsViewModel operations,
        Library.SmartPlaylistViewModel smartPlaylists,
        INavigationService navigationService,
        ImportHistoryViewModel importHistoryViewModel,
        ILibraryService libraryService,
        ITaggerService taggerService,
        ILifecycleProjectionService lifecycleProjectionService,
        IEventBus eventBus,
        PlayerViewModel playerViewModel,
        IDialogService dialogService,
        INotificationService notificationService,
        SpotifyEnrichmentService spotifyEnrichmentService,
        LibraryCacheService libraryCacheService,
        LibrarySourcesViewModel librarySourcesViewModel,
        Library.LibraryHealthViewModel libraryHealthViewModel,
        IServiceProvider serviceProvider,
        DatabaseService databaseService,
        SearchFilterViewModel searchFilters,
        SmartCrateService smartCrateService,
        DownloadManager downloadManager,
        Services.Library.ColumnConfigurationService columnConfigService,
        Configuration.AppConfig appConfig,
        ConfigManager configManager,
        Services.Library.PlaylistExportService exportService,
        Services.Export.UsbExportOrchestrator exportOrchestrator,
        IDbContextFactory<AppDbContext> dbFactory,
        PlaylistIntelligenceService? playlistIntelligenceService = null,
        ISavedDoublesService? savedDoublesService = null,
        TrackSimilarityService? trackSimilarityService = null,
        SimilarityIndex? similarityIndex = null,
        TransitionStyleClassifier? transitionStyleClassifier = null,
        Services.Library.Maintenance.TrackMetadataWriter? metadataWriter = null,
        Services.Library.Files.FileRelocationService? fileRelocationService = null,
        Services.Library.LibraryGenreIndex? genreIndex = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _navigationService = navigationService;
        _importHistoryViewModel = importHistoryViewModel;
        _libraryService = libraryService;
        _taggerService = taggerService;
        _lifecycleProjectionService = lifecycleProjectionService;
        _eventBus = eventBus;
        _dialogService = dialogService;
        _notificationService = notificationService;
        _spotifyEnrichmentService = spotifyEnrichmentService;
        _playerViewModel = playerViewModel;
        _libraryCacheService = libraryCacheService;
        _serviceProvider = serviceProvider;
        _databaseService = databaseService;
        _smartCrateService = smartCrateService;
        _downloadManager = downloadManager;
        _columnConfigService = columnConfigService;
        _appConfig = appConfig;
        _configManager = configManager;
        _exportService = exportService;
        _exportOrchestrator = exportOrchestrator;
        _playlistIntelligenceService = playlistIntelligenceService;
        _savedDoublesService = savedDoublesService;
        _metadataWriter = metadataWriter;
        _fileRelocationService = fileRelocationService;
        _genreIndex = genreIndex ?? _serviceProvider?.GetService(typeof(Services.Library.LibraryGenreIndex)) as Services.Library.LibraryGenreIndex;
        _trackSimilarityService = trackSimilarityService;
        _similarityIndex = similarityIndex;
        _transitionStyleClassifier = transitionStyleClassifier;
        LibrarySourcesViewModel = librarySourcesViewModel;
        LibraryHealthViewModel = libraryHealthViewModel;

        _isNavigationCollapsed = _appConfig.LibraryNavigationCollapsed;
        // Every runtime toggle path (ExecuteToggleNavigation, the hover handlers) sets this flag
        // and the panel width together via CollapseNavPanelWidth/ExpandNavPanelWidth. Restoring
        // the flag from persisted config here is the one path that didn't — so a session that had
        // been left collapsed would reopen with IsNavigationCollapsed=true (content hidden) but
        // LibraryNavPanelWidth still at its unrelated 340 default, leaving a big blank gap where
        // the column's MinWidth correctly shrank to 60 for the (now-hidden) content but its actual
        // Width never followed.
        if (_isNavigationCollapsed)
        {
            _libraryNavPanelWidth = CollapsedNavPanelWidth;
        }

        Projects = projects;
        Projects.StartViewPreference = () => (_appConfig.LibraryStartView, _appConfig.LibraryLastOpenedPlaylistId);
        Tracks = tracks;
        Operations = operations;
        SmartPlaylists = smartPlaylists;
        Genres = new Library.LibraryGenresSectionViewModel(
            _genreIndex,
            Tracks,
            onGenreActivated: ShowGenre,
            onPlayGenre: key => _ = ExecutePlayGenreAsync(key, shuffle: false),
            onShuffleGenre: key => _ = ExecutePlayGenreAsync(key, shuffle: true),
            onSaveAsPlaylist: key => _ = ExecuteSaveGenreAsPlaylistAsync(key),
            onSaveAsSmartCrate: key => _ = ExecuteSaveGenreAsSmartCrateAsync(key),
            onAnalyzeUnclassified: ExecuteAnalyzeUnclassifiedGenre,
            onOpenAnalysis: () => _navigationService.NavigateTo("Analysis"),
            initialCollapsed: _appConfig.LibraryGenresSectionCollapsed,
            onCollapsedChanged: collapsed =>
            {
                _appConfig.LibraryGenresSectionCollapsed = collapsed;
                _configManager.Save(_appConfig);
            });
        DoubleInspector = new LibraryDoubleInspectorViewModel(this, _logger, _trackSimilarityService, _transitionStyleClassifier);
        TrackInspector = new LibraryTrackInspectorViewModel(
            _logger,
            _serviceProvider?.GetService(typeof(ICuePointService)) as ICuePointService,
            _serviceProvider?.GetService(typeof(Services.Library.Files.PathProtectionService)) as Services.Library.Files.PathProtectionService,
            _libraryService,
            onOpenPlaylist: id =>
            {
                var match = Projects.AllProjects.FirstOrDefault(p => p.Id == id);
                if (match != null) SelectedProject = match;
            });
        MultiSelection = new LibraryMultiSelectionInspectorViewModel(this);
        var optimizer = _serviceProvider?.GetService(typeof(Services.Playlist.PlaylistOptimizer)) as Services.Playlist.PlaylistOptimizer;
        Intelligence = new PlaylistIntelligenceViewModel(this, _trackSimilarityService, optimizer);
        Readiness = new Library.PlaylistReadinessViewModel(
            _dbFactory,
            openInCueForge: item => _eventBus.Publish(new OpenInCueForgeFromInspectorEvent(item.TrackUniqueHash)),
            prepForMix: ExecutePrepPlaylistByIdAsync,
            logger: _logger);
        PrepPlaylistForMixCommand = new AsyncRelayCommand<PlaylistJob>(ExecutePrepPlaylistForMixAsync);

        // Bridge TrackList and Operations for ContextMenu functionality
        Tracks.Operations = operations;

        // Load columns
        _ = InitializeColumnsAsync();

        InitializeCommands();

        // Wire up events
        UpdateSubscribedHeaderProject(Projects.SelectedProject);
        Projects.ProjectSelected += OnProjectSelected;
        SmartPlaylists.OpenRequested += OnSmartListOpenRequested;
        SmartPlaylists.SendRequested += OnSmartListSendRequested;
        SmartPlaylists.OpenListDeleted += OnOpenSmartListDeleted;
        Tracks.SelectedTracks.CollectionChanged += OnTrackSelectionChanged;
        WireIntelligenceRefreshDebounce();
        WireSelectionInspectorRefreshDebounce();

        // Turning "+ Mix" on mid-playback should surface the current pair's transition settings
        // immediately (same as pressing Play with Mix already on) — not silently do nothing until
        // the next time Play happens to be pressed.
        Tracks.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Tracks.IsMixModeEnabled) && Tracks.IsMixModeEnabled && _playerViewModel.HasCurrentTrack)
            {
                _playerViewModel.ShowMixPanelForCurrentPair();
            }
            else if (e.PropertyName == nameof(Tracks.GenreFilter))
            {
                RaiseHeaderChanged();
                _ = RefreshGenreHeaderCountsAsync(Tracks.GenreFilter);
            }
            else if (e.PropertyName == nameof(Tracks.IsFilterLiked))
            {
                _ = RefreshLikedHeaderCountsAsync();
                RaiseLibraryIntelligenceContextStateChanged();
                _ = Intelligence.RefreshOverviewStatsAsync();
            }
        };
        _playerViewModel.PropertyChanged += OnPlayerViewModelPropertyChanged;
        _playerViewModel.Queue.CollectionChanged += OnPlayerQueueCollectionChanged;
        SavedDoubles.CollectionChanged += OnSavedDoublesCollectionChanged;
        SavedDoublesForLeadTrack.CollectionChanged += OnSavedDoublesForLeadTrackCollectionChanged;
        SavedDoublesForCurrentPlayerTrack.CollectionChanged += OnSavedDoublesForCurrentPlayerTrackCollectionChanged;
        

        
        _disposables.Add(_eventBus.GetEvent<ProjectAddedEvent>().Subscribe(OnProjectAdded));
        _disposables.Add(_eventBus.GetEvent<RekordboxDbWriteSettingChangedEvent>().Subscribe(_ => OnRekordboxDbWriteSettingChanged()));
        _disposables.Add(_eventBus.GetEvent<FileIngestionQueuedEvent>().Subscribe(OnFileIngestionQueued));
        _disposables.Add(_eventBus.GetEvent<FileIngestionStartedEvent>().Subscribe(OnFileIngestionStarted));
        _disposables.Add(_eventBus.GetEvent<FileIngestionCompletedEvent>().Subscribe(OnFileIngestionCompleted));
        _disposables.Add(_eventBus.GetEvent<FileMissingDetectedEvent>().Subscribe(OnFileMissingDetected));
        _disposables.Add(_eventBus.GetEvent<TrackRemovedEvent>().Subscribe(evt => OnLibraryTrackRemoved(evt.TrackGlobalId)));
        // A track was added outside the download pipeline (e.g. an Edit Lab render): reload quietly.
        _disposables.Add(_eventBus.GetEvent<SLSKDONET.Events.LibraryUpdatedEvent>().Subscribe(evt =>
            Dispatcher.UIThread.Post(() =>
            {
                // Backfills/renders can finish while Library is hidden. Mark it stale instead of
                // reloading every playlist and the selected track list on the hidden page.
                if (!_isViewActive) { _reloadWhenVisible = true; return; }
                RequestExternalReload(evt.Reason);
            })));
        // Playlist Overview stats should update live as tracks land in whichever playlist is
        // currently open, not just when the user re-selects it — filtered so an import into a
        // different playlist elsewhere doesn't trigger a pointless refresh.
        _disposables.Add(_eventBus.GetEvent<TrackAddedEvent>().Subscribe(evt =>
        {
            if (SelectedProject != null && evt.TrackModel.PlaylistId == SelectedProject.Id)
                _ = Intelligence.RefreshOverviewStatsAsync();
        }));
        _disposables.Add(_eventBus.GetEvent<BatchTracksAddedEvent>().Subscribe(evt =>
        {
            if (SelectedProject != null && evt.Tracks.Any(t => t.Track.PlaylistId == SelectedProject.Id))
                _ = Intelligence.RefreshOverviewStatsAsync();
        }));
        // "All Tracks" overview: a folder import or a batch of enriched metadata (genres) changes
        // the whole-library stats; throttled so a long enrichment run doesn't recompute constantly.
        _disposables.Add(_eventBus.GetEvent<LibraryImportCompletedEvent>().Select(_ => System.Reactive.Unit.Default)
            .Merge(_eventBus.GetEvent<Services.Enrichment.TracksEnrichedEvent>().Select(_ => System.Reactive.Unit.Default))
            .Throttle(TimeSpan.FromSeconds(5))
            .Where(_ => SelectedProject is { Id: var id } && id == Guid.Empty)
            .Subscribe(unit => { _ = Intelligence.RefreshOverviewStatsAsync(); }));
        _disposables.Add(_eventBus.GetEvent<RemoveTrackFromInspectorEvent>().Subscribe(_ =>
            Dispatcher.UIThread.InvokeAsync(() => Operations.RemoveTrackCommand.Execute(null))));
        _disposables.Add(_eventBus.GetEvent<EditTagsFromInspectorEvent>().Subscribe(_ =>
            Dispatcher.UIThread.InvokeAsync(() => BatchTagEditCommand.Execute(null))));
        _disposables.Add(_eventBus.GetEvent<OpenInCueForgeFromInspectorEvent>().Subscribe(evt =>
            Dispatcher.UIThread.InvokeAsync(() => Operations.OpenInCueForgeCommand.Execute(FindSelectedTrack(evt.TrackGlobalId)))));
        _disposables.Add(
            _eventBus.GetEvent<TrackAnalysisUpdatedEvent>().Select(_ => System.Reactive.Unit.Default)
                .Merge(_eventBus.GetEvent<TrackMetadataUpdatedEvent>().Select(_ => System.Reactive.Unit.Default))
                .Merge(_eventBus.GetEvent<Services.AudioAnalysis.PlaylistPrepStatusChangedEvent>()
                    .Where(e => !e.IsRunning)
                    .Select(_ => System.Reactive.Unit.Default))
                .Throttle(TimeSpan.FromMilliseconds(250))
                .Subscribe(unit =>
                {
                    var current = SelectedProject;
                    if (current is { Id: var id } && id != Guid.Empty)
                    {
                        _ = Readiness.RefreshAsync(id, current.SourceTitle);
                    }
                }));
        _disposables.Add(_eventBus.GetEvent<OpenInEditLabFromInspectorEvent>().Subscribe(evt =>
            Dispatcher.UIThread.InvokeAsync(() => Operations.OpenInEditLabCommand.Execute(FindSelectedTrack(evt.TrackGlobalId)))));
        _disposables.Add(_eventBus.GetEvent<RetryDownloadFromInspectorEvent>().Subscribe(evt =>
            Dispatcher.UIThread.InvokeAsync(() => Operations.HardRetryCommand.Execute(FindSelectedTrack(evt.TrackGlobalId)))));
        
        // App startup owns the one library-entry synchronization pass, after database recovery.
        // Running another pass from this constructor duplicated every track/library DB read.
        _ = RefreshLifecycleMetricsAsync();
        Intelligence.SeedSuggestNextScaffoldCandidates();
        Intelligence.SeedPlaylistUpgradeScaffoldCandidates();
        _ = Intelligence.RefreshSuggestNextCandidatesAsync();
        _ = Intelligence.RefreshPlaylistUpgradeCandidatesAsync();
        _ = Intelligence.RefreshOverviewStatsAsync();

        _ = RefreshSavedDoublesAsync();
    }

    /// <summary>
    /// RefreshSuggestNextCandidatesAsync/RefreshPlaylistUpgradeCandidatesAsync (both invoked from
    /// OnTrackSelectionChanged, see LibraryViewModel.Events.cs) each walk up to 120-140 candidate
    /// tracks with a sequential awaited similarity lookup — clicking rapidly through the track
    /// list used to fire a fresh pair of these scans on every single click with no debounce, so
    /// overlapping stale scans piled up (their internal version-counter guard only checks between
    /// loop iterations, it doesn't stop in-flight work) and visibly delayed the CONTEXT sidepanel
    /// reacting to whichever track is actually selected now. Collapsed to one recompute per
    /// click-burst, matching the Throttle pattern TrackListViewModel already uses for search.
    /// </summary>
    private void WireIntelligenceRefreshDebounce()
    {
        _disposables.Add(_intelligenceContextRefreshRequests
            .Throttle(TimeSpan.FromMilliseconds(200))
            .Subscribe(__ =>
            {
                // Throttle's timer fires on a raw ThreadPool thread with no synchronization
                // context safety net — an exception here (e.g. Dispatcher.UIThread.Post throwing
                // when no Avalonia dispatcher loop is running, such as inside a headless test host)
                // propagates unhandled through Rx and has been observed to crash the entire
                // process/test run rather than just this one operation. Guarded defensively since
                // "one click's refresh failed" must never be allowed to take down the whole app.
                try
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        // Guarded separately from the Post(...) call itself: this delegate runs
                        // later/elsewhere (the real UI-thread dispatcher loop in production, but
                        // synchronously or on some other thread in a headless/test host with no
                        // dispatcher loop pumping), so an exception thrown here is NOT inside the
                        // outer try's dynamic scope and would otherwise still escape unhandled.
                        try
                        {
                            _ = Intelligence.RefreshSuggestNextCandidatesAsync();
                            _ = Intelligence.RefreshPlaylistUpgradeCandidatesAsync();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Intelligence candidate refresh failed");
                        }
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to schedule Intelligence candidate refresh");
                }
            }));
    }

    /// <summary>
    /// Shift-click range selection and marquee drag-select fire one CollectionChanged event per
    /// row as the DataGrid's selection grows/shrinks — without this debounce, each of those raw
    /// events used to synchronously kick off DoubleInspector's pairwise DB/similarity lookup and
    /// TrackInspector's enhancement fetch (both real per-row DB work), piling up overlapping,
    /// mostly-stale async calls for selection states the user never actually settled on. Collapsed
    /// to one recompute per selection-burst, reading the settled selection fresh when the throttle
    /// fires rather than the stale snapshot from whichever intermediate event triggered it — same
    /// pattern as WireIntelligenceRefreshDebounce above. The cheap, immediately-user-visible parts
    /// of OnTrackSelectionChanged (Mix-mode click-through pairing, opening the right sidepanel via
    /// the message bus) stay synchronous/undebounced since they're what the user directly sees.
    /// </summary>
    private void WireSelectionInspectorRefreshDebounce()
    {
        _disposables.Add(_selectionInspectorRefreshRequests
            .Throttle(TimeSpan.FromMilliseconds(200))
            .Subscribe(__ =>
            {
                try
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            var current = Tracks.SelectedTracks.ToList();
                            _ = DoubleInspector.HandleSelectionChangedAsync(current);
                            if (current.Count == 1)
                            {
                                _ = TryAttachInspectorPairwiseContextAsync(current[0]);
                                _ = TrackInspector.TryAttachEnhancementsAsync(current[0]);
                            }
                            else if (current.Count >= 3 && !Tracks.IsMixModeEnabled)
                            {
                                // 3+ rows: summary + bulk actions instead of leaving the last
                                // single-track inspector on screen as if it still applied.
                                MultiSelection.Update(current);
                                ReactiveUI.MessageBus.Current.SendMessage(
                                    OpenInspectorEvent.Create(MultiSelection, "Library.TrackSelection.Multi"));
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Selection inspector refresh failed");
                        }
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to schedule selection inspector refresh");
                }
            }));
    }

    /// <summary>The selected row for an inspector action, or null (the handlers then fall back to
    /// the lead selected track).</summary>
    private PlaylistTrackViewModel? FindSelectedTrack(string globalId) =>
        Tracks.SelectedTracks.FirstOrDefault(t => string.Equals(t.GlobalId, globalId, StringComparison.Ordinal));

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_isDisposed)
        {
            if (disposing)
            {
                _disposables.Dispose();

                UpdateSubscribedHeaderProject(null);
                Projects.ProjectSelected -= OnProjectSelected;
                SmartPlaylists.OpenRequested -= OnSmartListOpenRequested;
                SmartPlaylists.SendRequested -= OnSmartListSendRequested;
                SmartPlaylists.OpenListDeleted -= OnOpenSmartListDeleted;
                Tracks.SelectedTracks.CollectionChanged -= OnTrackSelectionChanged;
                _playerViewModel.PropertyChanged -= OnPlayerViewModelPropertyChanged;
                _playerViewModel.Queue.CollectionChanged -= OnPlayerQueueCollectionChanged;
                SavedDoubles.CollectionChanged -= OnSavedDoublesCollectionChanged;
                SavedDoublesForLeadTrack.CollectionChanged -= OnSavedDoublesForLeadTrackCollectionChanged;
                SavedDoublesForCurrentPlayerTrack.CollectionChanged -= OnSavedDoublesForCurrentPlayerTrackCollectionChanged;
                Intelligence.Dispose();
                Genres.Dispose();
            }
            _isDisposed = true;
        }
    }

    private void OnSavedDoublesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasSavedDoubles));
    }

    private void OnSavedDoublesForLeadTrackCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(SavedDoublesForLeadTrackPreview));
        OnPropertyChanged(nameof(HasSavedDoublesForLeadTrack));
        OnPropertyChanged(nameof(HasMoreSavedDoublesForLeadTrack));
    }

    private void OnSavedDoublesForCurrentPlayerTrackCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(SavedDoublesForCurrentPlayerTrackPreview));
        OnPropertyChanged(nameof(HasSavedDoublesForCurrentPlayerTrack));
        OnPropertyChanged(nameof(HasMoreSavedDoublesForCurrentPlayerTrack));
    }

    private void OnPlayerViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(PlayerViewModel.CurrentTrack), StringComparison.Ordinal) &&
            !string.Equals(e.PropertyName, nameof(PlayerViewModel.HasCurrentTrack), StringComparison.Ordinal))
        {
            return;
        }

        // No Overview-stats refresh here: they describe the open playlist, not what's playing, and
        // recomputing them on every track change (twice — CurrentTrack and HasCurrentTrack both
        // land here) reloaded the whole playlist each time; on a 2k-track playlist that was a
        // visible stutter on every track change during a listening session.
        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshSavedDoublesForCurrentPlayerTrack();
            _ = Intelligence.RefreshSuggestNextCandidatesAsync();
            _ = Intelligence.RefreshPlaylistUpgradeCandidatesAsync();
            return;
        }

        _ = Dispatcher.UIThread.InvokeAsync(() =>
        {
            RefreshSavedDoublesForCurrentPlayerTrack();
            _ = Intelligence.RefreshSuggestNextCandidatesAsync();
            _ = Intelligence.RefreshPlaylistUpgradeCandidatesAsync();
        });
    }

    private void OnPlayerQueueCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        UpdateQueueSavedDoublePartnerFlags();
    }

    private void RefreshSavedDoublesForLeadTrack(PlaylistTrackViewModel? leadTrack)
    {
        SavedDoublesForLeadTrack.Clear();

        var leadTrackId = leadTrack?.GlobalId;
        if (string.IsNullOrWhiteSpace(leadTrackId))
        {
            OnPropertyChanged(nameof(SavedDoublesForLeadTrack));
            OnPropertyChanged(nameof(HasSavedDoublesForLeadTrack));
            return;
        }

        var matches = SavedDoubles
            .Where(saved =>
                string.Equals(saved.Model.TrackAId, leadTrackId, StringComparison.Ordinal) ||
                string.Equals(saved.Model.TrackBId, leadTrackId, StringComparison.Ordinal))
            .ToList();

        foreach (var saved in matches)
        {
            var hydrated = Library.SavedDoubleViewModel.TryCreate(saved.Model, ResolveTrackViewModel);
            if (hydrated is null)
                continue;

            hydrated.LeadTrackId = leadTrackId;

            SavedDoublesForLeadTrack.Add(hydrated);
        }

        OnPropertyChanged(nameof(SavedDoublesForLeadTrack));
        OnPropertyChanged(nameof(SavedDoublesForLeadTrackPreview));
        OnPropertyChanged(nameof(HasSavedDoublesForLeadTrack));
        OnPropertyChanged(nameof(HasMoreSavedDoublesForLeadTrack));
    }

    private void RefreshSavedDoublesForCurrentPlayerTrack()
    {
        SavedDoublesForCurrentPlayerTrack.Clear();
        _savedDoublePartnersForCurrentTrack.Clear();

        var currentTrackId = _playerViewModel.CurrentTrack?.GlobalId;
        if (string.IsNullOrWhiteSpace(currentTrackId))
        {
            UpdateQueueSavedDoublePartnerFlags();
            OnPropertyChanged(nameof(SavedDoublesForCurrentPlayerTrack));
            OnPropertyChanged(nameof(SavedDoublesForCurrentPlayerTrackPreview));
            OnPropertyChanged(nameof(HasSavedDoublesForCurrentPlayerTrack));
            OnPropertyChanged(nameof(HasMoreSavedDoublesForCurrentPlayerTrack));
            return;
        }

        var matches = SavedDoubles
            .Where(saved =>
                string.Equals(saved.Model.TrackAId, currentTrackId, StringComparison.Ordinal) ||
                string.Equals(saved.Model.TrackBId, currentTrackId, StringComparison.Ordinal))
            .ToList();

        foreach (var saved in matches)
        {
            var hydrated = Library.SavedDoubleViewModel.TryCreate(saved.Model, ResolveTrackViewModel);
            if (hydrated is null)
                continue;

            hydrated.LeadTrackId = currentTrackId;
            var counterpartId = string.Equals(saved.Model.TrackAId, currentTrackId, StringComparison.Ordinal)
                ? saved.Model.TrackBId
                : saved.Model.TrackAId;
            if (!string.IsNullOrWhiteSpace(counterpartId))
                _savedDoublePartnersForCurrentTrack.Add(counterpartId);
            SavedDoublesForCurrentPlayerTrack.Add(hydrated);
        }

        UpdateQueueSavedDoublePartnerFlags();

        OnPropertyChanged(nameof(SavedDoublesForCurrentPlayerTrack));
        OnPropertyChanged(nameof(SavedDoublesForCurrentPlayerTrackPreview));
        OnPropertyChanged(nameof(HasSavedDoublesForCurrentPlayerTrack));
        OnPropertyChanged(nameof(HasMoreSavedDoublesForCurrentPlayerTrack));
    }

    private void UpdateQueueSavedDoublePartnerFlags()
    {
        foreach (var track in _playerViewModel.Queue)
        {
            var trackId = track.GlobalId;
            track.IsSavedDoublePartner =
                !string.IsNullOrWhiteSpace(trackId) &&
                _savedDoublePartnersForCurrentTrack.Contains(trackId);
        }
    }

    private PlaylistTrackViewModel? ResolveTrackViewModel(string trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId))
            return null;

        return Tracks.FilteredTracks
            .Concat(Tracks.CurrentProjectTracks)
            .FirstOrDefault(track => string.Equals(track.GlobalId, trackId, StringComparison.Ordinal));
    }

    private async Task RefreshSavedDoublesAsync()
    {
        if (_savedDoublesService is null)
            return;

        var savedPairs = await _savedDoublesService.LoadAsync().ConfigureAwait(false);
        var resolved = savedPairs
            .Select(saved => Library.SavedDoubleViewModel.TryCreate(saved, ResolveTrackViewModel))
            .Where(saved => saved is not null)
            .Select(saved => saved!)
            .ToList();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            SavedDoubles.Clear();
            foreach (var saved in resolved)
                SavedDoubles.Add(saved);

            var selected = Tracks.SelectedTracks.Count == 1
                ? Tracks.SelectedTracks.First()
                : null;
            RefreshSavedDoublesForLeadTrack(selected);
            RefreshSavedDoublesForCurrentPlayerTrack();
            // Only refreshes that use saved-double data — Overview stats don't, and re-running them
            // here made every playlist selection load and compute the whole overview twice.
            _ = Intelligence.RefreshSuggestNextCandidatesAsync();
            _ = Intelligence.RefreshPlaylistUpgradeCandidatesAsync();
        });
    }

    public void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public void SetMainViewModel(Views.MainViewModel mainViewModel)
    {
        MainViewModel = mainViewModel;
        if (Tracks != null)
            Tracks.SetMainViewModel(mainViewModel);
        Operations?.SetMainViewModel(mainViewModel);
    }

    public void AddToPlaylist(PlaylistJob targetPlaylist, PlaylistTrackViewModel track)
    {
        // Drag/drop invokes this compatibility entry point; playlist add flow is owned elsewhere.
    }

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private LibraryEntry MapEntityToLibraryEntry(PlaylistTrackEntity entity)
    {
        return new LibraryEntry
        {
            UniqueHash = entity.TrackUniqueHash,
            FilePath = entity.ResolvedFilePath ?? "",
            Title = entity.Title,
            Artist = entity.Artist,
            Album = entity.Album,
            Genres = entity.Genres,
            BPM = entity.BPM,
            MusicalKey = entity.MusicalKey,
            Bitrate = entity.Bitrate
        };
    }

    private async Task InitializeColumnsAsync()
    {
        var columns = await _columnConfigService.LoadConfigurationAsync();
        foreach (var col in columns.OrderBy(c => c.DisplayOrder))
        {
            AvailableColumns.Add(col);
        }
    }

    private async Task RefreshLifecycleMetricsAsync()
    {
        try
        {
            var metrics = await _lifecycleProjectionService.ComputeMetricsAsync().ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ApplyLifecycleMetrics(metrics);
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh library lifecycle metrics");
        }
    }

    private void OnFileIngestionQueued(FileIngestionQueuedEvent evt)
    {
        Dispatcher.UIThread.Post(() =>
            ApplyFileIngestionQueued(evt));
    }

    private void OnFileIngestionStarted(FileIngestionStartedEvent evt)
    {
        Dispatcher.UIThread.Post(() =>
            ApplyFileIngestionStarted(evt));
    }

    private CoalescingRunner? _externalReload;
    private string _externalReloadReason = string.Empty;

    /// <summary>
    /// Asks for one reload of the playlists and the open track list. Analysis re-files a track every
    /// few seconds and each one says "library updated": one reload at a time, and a burst of
    /// requests becomes one reload.
    /// </summary>
    private void RequestExternalReload(string reason)
    {
        _externalReloadReason = reason;
        _externalReload ??= new CoalescingRunner(
            () =>
            {
                if (_isDisposed) return Task.CompletedTask;
                // The page may have been left while the reload waited.
                if (!_isViewActive) { _reloadWhenVisible = true; return Task.CompletedTask; }
                return ReloadAfterExternalAddAsync(_externalReloadReason);
            },
            ExternalReloadQuiet,
            ex => _logger.LogWarning(ex, "Library reload after external add failed"));
        _externalReload.Request();
    }

    internal static readonly TimeSpan ExternalReloadQuiet = TimeSpan.FromSeconds(1.5);

    private async Task ReloadAfterExternalAddAsync(string reason)
    {
        try
        {
            await _libraryCacheService.ClearCacheAsync();
            var before = SelectedProject;
            await Projects.LoadProjectsAsync();
            // LoadProjectsAsync re-selects the reloaded copy of the open playlist, and selecting a
            // playlist loads its tracks: loading them here too did the work twice.
            if (SelectedProject is { } current && ReferenceEquals(current, before))
                await Tracks.LoadProjectTracksAsync(current);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Library reload after external add failed ({Reason})", reason);
        }
    }

    /// <summary>LibraryPage calls these on every attach/detach; the VM itself is a singleton.</summary>
    public void OnViewActivated()
    {
        _isViewActive = true;
        if (!_reloadWhenVisible) return;
        _reloadWhenVisible = false;
        RequestExternalReload("updates while Library was hidden");
    }

    public void OnViewDeactivated() => _isViewActive = false;

    private void OnFileIngestionCompleted(FileIngestionCompletedEvent evt)
    {
        Dispatcher.UIThread.Post(() =>
            ApplyFileIngestionCompleted(evt));
    }

    private void OnFileMissingDetected(FileMissingDetectedEvent evt)
    {
        Dispatcher.UIThread.Post(() =>
            ApplyFileMissingDetected(evt));
    }

    private void ApplyFileIngestionQueued(FileIngestionQueuedEvent evt)
    {
        var next = _lifecycleProjectionService.ApplyFileIngestionQueued(GetCurrentLifecycleMetrics());

        ApplyLifecycleMetrics(next);
        LibraryLifecycleStatusMessage = $"Ingestion pending: {System.IO.Path.GetFileName(evt.FilePath)}";
    }

    private void ApplyFileIngestionStarted(FileIngestionStartedEvent evt)
    {
        LibraryLifecycleStatusMessage = $"Ingestion started: {System.IO.Path.GetFileName(evt.FilePath)}";
    }

    private void ApplyFileIngestionCompleted(FileIngestionCompletedEvent evt)
    {
        var next = _lifecycleProjectionService.ApplyFileIngestionCompleted(GetCurrentLifecycleMetrics());

        ApplyLifecycleMetrics(next);
        LibraryLifecycleStatusMessage = $"Indexed: {System.IO.Path.GetFileName(evt.FilePath)}";
    }

    private void ApplyFileMissingDetected(FileMissingDetectedEvent evt)
    {
        var next = _lifecycleProjectionService.ApplyFileMissingDetected(GetCurrentLifecycleMetrics());

        ApplyLifecycleMetrics(next);
        LibraryLifecycleStatusMessage = $"Stale index detected: {System.IO.Path.GetFileName(evt.FilePath)}";
    }

    private LifecycleMetrics GetCurrentLifecycleMetrics()
    {
        return new LifecycleMetrics(
            PhysicalOnDiskCount,
            IndexedCatalogCount,
            StaleIndexedCount,
            IngestionBacklogCount,
            DesiredDownloadCount);
    }

    private void ApplyLifecycleMetrics(LifecycleMetrics metrics)
    {
        PhysicalOnDiskCount = metrics.PhysicalOnDisk;
        IndexedCatalogCount = metrics.IndexedCatalog;
        StaleIndexedCount = metrics.StaleIndexed;
        IngestionBacklogCount = metrics.IngestionBacklog;
        DesiredDownloadCount = metrics.DesiredDownloads;
        OnPropertyChanged(nameof(LibraryCountDifferentiationSummary));
    }

    private async Task ExecutePrepPlaylistForMixAsync(PlaylistJob? job)
    {
        if (job is null || job.Id == Guid.Empty) return;
        await ExecutePrepPlaylistByIdAsync(job.Id, job.SourceTitle);
    }

    private async Task ExecutePrepPlaylistByIdAsync(Guid playlistId, string playlistTitle)
    {
        if (playlistId == Guid.Empty) return;

        var coordinator = _serviceProvider?.GetService(typeof(Services.AudioAnalysis.IPlaylistPrepCoordinator))
            as Services.AudioAnalysis.IPlaylistPrepCoordinator;
        if (coordinator is null)
        {
            _notificationService.Show(
                "Prep for Mix unavailable",
                "Playlist prep service is not available in this session.",
                Views.NotificationType.Warning);
            return;
        }

        await coordinator.RunAsync(playlistId, playlistTitle);
        if (SelectedProject is { Id: var selectedId } && selectedId == playlistId)
        {
            await Readiness.RefreshAsync(playlistId, playlistTitle);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Library;

/// <summary>
/// Manages the list of projects/playlists in the library.
/// Handles project selection, creation, deletion, and refresh.
/// </summary>
public partial class ProjectListViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly System.Reactive.Disposables.CompositeDisposable _disposables = new();
    private bool _isDisposed;

    private readonly ILogger<ProjectListViewModel> _logger;
    private readonly ILibraryService _libraryService;
    private readonly DownloadManager _downloadManager;
    private readonly INotificationService _notificationService;
    private readonly ArtworkCacheService? _artworkCacheService;
    private readonly PlaylistMosaicService? _mosaicService;
    private readonly IEventBus _eventBus;
    private readonly AnalyzeTrackStructureJob? _cueStructureJob;

    // Master List: All import jobs/projects
    private ObservableCollection<PlaylistJob> _allProjects = new();
    public ObservableCollection<PlaylistJob> AllProjects
    {
        get => _allProjects;
        set
        {
            _allProjects = value;
            OnPropertyChanged();
        }
    }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText != value)
            {
                _searchText = value;
                OnPropertyChanged();
                RefreshFilteredProjects();
            }
        }
    }

    private ObservableCollection<PlaylistJob> _filteredProjects = new();
    public ObservableCollection<PlaylistJob> FilteredProjects
    {
        get => _filteredProjects;
        set
        {
            _filteredProjects = value;
            OnPropertyChanged();
        }
    }

    private ObservableCollection<LibraryPlaylistCardViewModel> _filteredProjectCards = new();
    public ObservableCollection<LibraryPlaylistCardViewModel> FilteredProjectCards
    {
        get => _filteredProjectCards;
        set
        {
            _filteredProjectCards = value;
            OnPropertyChanged();
        }
    }

    // Playlist Folders: nested tree used by the sidebar
    public ObservableCollection<PlaylistFolder> AllFolders { get; } = new();
    public ObservableCollection<PlaylistTreeNodeViewModel> RootTreeNodes { get; } = new();

    private PlaylistTreeNodeViewModel? _selectedTreeNode;
    public PlaylistTreeNodeViewModel? SelectedTreeNode
    {
        get => _selectedTreeNode;
        set
        {
            if (ReferenceEquals(_selectedTreeNode, value))
            {
                return;
            }

            _selectedTreeNode = value;
            OnPropertyChanged();

            if (value is PlaylistTreeCardNodeViewModel cardNode && !ReferenceEquals(SelectedProjectCard, cardNode.Card))
            {
                SelectedProjectCard = cardNode.Card;
            }
        }
    }

    /// <summary>
    /// Multi-select companion to <see cref="SelectedTreeNode"/>, bound to the sidebar TreeView's
    /// SelectedItems (SelectionMode="Multiple"). Additive — doesn't affect the single-select browse
    /// behavior driven by SelectedTreeNode/SelectedProjectCard above. Used by bulk playlist actions
    /// like "Combine into New Playlist…".
    /// </summary>
    public ObservableCollection<PlaylistTreeNodeViewModel> SelectedTreeNodes { get; } = new();

    /// <summary>True when 2+ playlists (not folders) are present in <see cref="SelectedTreeNodes"/>.</summary>
    public bool HasMultiplePlaylistsSelected =>
        SelectedTreeNodes.Count(n => n is PlaylistTreeCardNodeViewModel) >= 2;

    private LibraryPlaylistCardViewModel? _selectedProjectCard;
    public LibraryPlaylistCardViewModel? SelectedProjectCard
    {
        get => _selectedProjectCard;
        set
        {
            if (_selectedProjectCard == value)
            {
                return;
            }

            _selectedProjectCard = value;
            OnPropertyChanged();
            SyncSelectedTreeNodeFromCard(value);

            var selectedFromCard = value?.Model;
            if (!ReferenceEquals(_selectedProject, selectedFromCard))
            {
                SelectedProject = selectedFromCard;
            }
        }
    }

    // Selected project
    private PlaylistJob? _selectedProject;
    public PlaylistJob? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (_selectedProject != value)
            {
                _logger.LogInformation("SelectedProject changing to {Id} - {Title}", value?.Id, value?.SourceTitle);
                _selectedProject = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSelectedProject));
                OnPropertyChanged(nameof(CanDeleteProject));

                var cardForSelection = value is null
                    ? null
                    : FilteredProjectCards.FirstOrDefault(card => ReferenceEquals(card.Model, value));
                if (!ReferenceEquals(_selectedProjectCard, cardForSelection))
                {
                    _selectedProjectCard = cardForSelection;
                    OnPropertyChanged(nameof(SelectedProjectCard));
                }
                SyncSelectedTreeNodeFromCard(cardForSelection);

                if (ReferenceEquals(value, _allTracksJob)) _ = RefreshAllTracksCountsAsync();
                AutoSelectedStartView = _selectingStartView ? value : null;

                // Raise event for parent ViewModel to handle
                ProjectSelected?.Invoke(this, value);
            }
        }
    }

    public bool HasSelectedProject => SelectedProject != null;
    public bool CanDeleteProject => SelectedProject != null && !IsEditMode;

    private bool _isEditMode;
    public bool IsEditMode
    {
        get => _isEditMode;
        set
        {
            if (_isEditMode != value)
            {
                _isEditMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanDeleteProject));
            }
        }
    }

    // Special "All Tracks" pseudo-project
    private readonly PlaylistJob _allTracksJob = new()
    {
        Id = Guid.Empty,
        SourceTitle = "All Tracks",
        SourceType = "Global Library"
    };

    // Events
    public event EventHandler<PlaylistJob?>? ProjectSelected;
    public event PropertyChangedEventHandler? PropertyChanged;

    // Commands
    public System.Windows.Input.ICommand OpenProjectCommand { get; }
    public System.Windows.Input.ICommand DeleteProjectCommand { get; }
    public System.Windows.Input.ICommand AddPlaylistCommand { get; }
    public System.Windows.Input.ICommand LoadAllTracksCommand { get; }
    public System.Windows.Input.ICommand SyncProjectCommand { get; }
    public System.Windows.Input.ICommand OpenSourceUrlCommand { get; }
    public System.Windows.Input.ICommand GenerateCuesCommand { get; }
    public System.Windows.Input.ICommand GenerateCuesForSelectedPlaylistsCommand { get; }
    public System.Windows.Input.ICommand ForceReanalyzePlaylistCommand { get; }

    // Playlist Folder commands
    public System.Windows.Input.ICommand CreateFolderCommand { get; }
    public System.Windows.Input.ICommand CreateSubfolderCommand { get; }
    public System.Windows.Input.ICommand RenameFolderCommand { get; }
    public System.Windows.Input.ICommand DeleteFolderCommand { get; }

    // Services
    private readonly ImportOrchestrator _importOrchestrator;
    private readonly IEnumerable<IImportProvider> _importProviders;
    private readonly IDialogService _dialogService;

    public ProjectListViewModel(
        ILogger<ProjectListViewModel> logger,
        ILibraryService libraryService,
        DownloadManager downloadManager,
        ImportOrchestrator importOrchestrator,
        IEnumerable<IImportProvider> importProviders,
        IDialogService dialogService,
        IEventBus eventBus,
        INotificationService notificationService,
        ArtworkCacheService? artworkCacheService = null,
        PlaylistMosaicService? mosaicService = null,
        AnalyzeTrackStructureJob? cueStructureJob = null)
    {
        _logger = logger;
        _libraryService = libraryService;
        _downloadManager = downloadManager;
        _importOrchestrator = importOrchestrator;
        _importProviders = importProviders;
        _dialogService = dialogService;
        _notificationService = notificationService;
        _artworkCacheService = artworkCacheService;
        _mosaicService = mosaicService;
        _eventBus = eventBus;
        _cueStructureJob = cueStructureJob;

        // Initialize commands
        OpenProjectCommand = new RelayCommand<PlaylistJob>(project => SelectedProject = project);
        DeleteProjectCommand = new AsyncRelayCommand<PlaylistJob>(ExecuteDeleteProjectAsync);
        AddPlaylistCommand = new AsyncRelayCommand(ExecuteAddPlaylistAsync);
        LoadAllTracksCommand = new RelayCommand(() => SelectedProject = _allTracksJob);
        SyncProjectCommand = new AsyncRelayCommand<PlaylistJob>(ExecuteSyncProjectAsync);
        OpenSourceUrlCommand = new RelayCommand<PlaylistJob>(ExecuteOpenSourceUrl);
        GenerateCuesCommand = new AsyncRelayCommand<PlaylistJob>(ExecuteGenerateCuesAsync);
        GenerateCuesForSelectedPlaylistsCommand = new AsyncRelayCommand(ExecuteGenerateCuesForSelectedPlaylistsAsync);
        ForceReanalyzePlaylistCommand = new AsyncRelayCommand<PlaylistJob>(ExecuteForceReanalyzePlaylistAsync);

        CreateFolderCommand = new AsyncRelayCommand(() => ExecuteCreateFolderAsync(null));
        CreateSubfolderCommand = new AsyncRelayCommand<PlaylistTreeFolderNodeViewModel>(node => ExecuteCreateFolderAsync(node?.Folder.Id));
        RenameFolderCommand = new AsyncRelayCommand<PlaylistTreeFolderNodeViewModel>(ExecuteRenameFolderAsync);
        DeleteFolderCommand = new AsyncRelayCommand<PlaylistTreeFolderNodeViewModel>(ExecuteDeleteFolderAsync);

        AddDividerCommand = new AsyncRelayCommand<PlaylistTreeNodeViewModel>(ExecuteAddDividerAsync);
        RenameDividerCommand = new AsyncRelayCommand<PlaylistTreeDividerNodeViewModel>(ExecuteRenameDividerAsync);
        RemoveDividerCommand = new AsyncRelayCommand<PlaylistTreeDividerNodeViewModel>(ExecuteRemoveDividerAsync);

        FilteredProjectCards.CollectionChanged += (_, _) => ScheduleRebuildTree();
        SelectedTreeNodes.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMultiplePlaylistsSelected));
        AllFolders.CollectionChanged += (_, _) => ScheduleRebuildTree();

        // Subscribe to events
        _disposables.Add(eventBus.GetEvent<ProjectAddedEvent>().Subscribe(async evt =>
        {
            var job = await _libraryService.FindPlaylistJobAsync(evt.ProjectId);
            if (job != null) OnPlaylistAdded(this, job);
        }));
        _disposables.Add(eventBus.GetEvent<ProjectUpdatedEvent>().Subscribe(evt => OnProjectUpdated(this, evt.ProjectId)));
        _disposables.Add(eventBus.GetEvent<ProjectDeletedEvent>().Subscribe(evt => OnProjectDeleted(this, evt.ProjectId)));

        // Subscribe to track state changes to update active download counts in real-time
        _disposables.Add(eventBus.GetEvent<TrackStateChangedEvent>().Subscribe(OnTrackStateChanged));

        // Freshly-queued tracks only publish TrackAddedEvent/BatchTracksAddedEvent (state=Pending) —
        // without this, the sidebar's "Syncing..." indicator stayed off until the engine actually
        // picked the track up and transitioned its state (TrackStateChangedEvent), which can lag far
        // behind the click if other playlists are ahead in the queue.
        _disposables.Add(eventBus.GetEvent<TrackAddedEvent>().Subscribe(evt => RefreshActiveDownloadStats(evt.TrackModel.PlaylistId)));
        _disposables.Add(eventBus.GetEvent<BatchTracksAddedEvent>().Subscribe(evt =>
        {
            foreach (var projectId in evt.Tracks.Select(t => t.Track.PlaylistId).Distinct())
                RefreshActiveDownloadStats(projectId);
        }));

        // A folder import publishes one completion event; the All Tracks header counts follow it.
        _disposables.Add(eventBus.GetEvent<LibraryImportCompletedEvent>().Subscribe(evt =>
        {
            if (evt.Result.ChangedLibrary) _ = RefreshAllTracksCountsAsync();
        }));
        // ...and grow with the import while it runs (batches land every few seconds).
        _disposables.Add(System.Reactive.Linq.Observable.Sample(eventBus.GetEvent<LibraryEntriesAddedEvent>(), TimeSpan.FromSeconds(3))
            .Subscribe(evt => { _ = RefreshAllTracksCountsAsync(); }));
    }

    /// <summary>
    /// "All Tracks" is a pseudo-project with no PlaylistJobs row, so nothing ever filled its
    /// TotalTracks / SuccessfulCount: the header read "0 tracks · 0 downloaded" on a full library.
    /// Counted from the same LibraryEntries query the grid uses.
    /// </summary>
    internal async Task RefreshAllTracksCountsAsync()
    {
        try
        {
            var total = await _libraryService.GetTrackCountAsync(Guid.Empty).ConfigureAwait(false);
            var downloaded = await _libraryService.GetTrackCountAsync(Guid.Empty, downloadedOnly: true).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _allTracksJob.TotalTracks = total;
                _allTracksJob.SuccessfulCount = downloaded;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to count All Tracks for the library header");
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_isDisposed) return;

        if (disposing)
        {
            _disposables.Dispose();
            foreach (var card in FilteredProjectCards) card.Dispose();
        }

        _isDisposed = true;
    }


    private void OnTrackStateChanged(TrackStateChangedEvent evt) => RefreshActiveDownloadStats(evt.ProjectId);

    private void RefreshActiveDownloadStats(Guid projectId)
    {
        // PERFORMANCE FIX: Target specific project instead of looping through all
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            try
            {
                // Fix 5: Threading Race Condition Safety
                // Ensure AllProjects isn't null or being modified by another thread (though UI thread marshaling helps)
                if (AllProjects == null) return;

                // Find the specific project that changed
                var project = AllProjects.FirstOrDefault(p => p.Id == projectId);
                if (project != null)
                {
                    // Refresh ONLY the affected project's stats
                    project.RefreshStatusCounts();

                    // Real tracking via DownloadManager
                    project.ActiveDownloadsCount = _downloadManager.GetActiveDownloadsCountForProject(project.Id);
                    project.CurrentDownloadingTrack = _downloadManager.GetCurrentlyDownloadingTrackName(project.Id);
                }
            }
            catch (Exception ex)
            {
                // Prevent crash if collection is modified during read or other race condition
                _logger.LogWarning(ex, "Race condition avoided in RefreshActiveDownloadStats for project {Id}", projectId);
            }
        });
    }

    /// <summary>
    /// Loads all projects from the database.
    /// </summary>
    public async Task LoadFoldersAsync()
    {
        try
        {
            var folders = await _libraryService.LoadAllPlaylistFoldersAsync().ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                AllFolders.Clear();
                foreach (var folder in folders)
                {
                    AllFolders.Add(folder);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load playlist folders");
        }
    }

    public async Task LoadProjectsAsync()
    {
        try
        {
            _logger.LogInformation("Loading projects from database...");
            _ = RefreshAllTracksCountsAsync();
            var jobs = await _libraryService.LoadAllPlaylistJobsAsync();
            var dividers = await _libraryService.LoadPlaylistDividersAsync();
            await LoadFoldersAsync();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Performance fix: Batch add items instead of one-by-one to avoid repeated UI reflows
                // Clear collection
                if (AllProjects == null) AllProjects = new ObservableCollection<PlaylistJob>();
                AllProjects.Clear();
                _dividers = dividers ?? new List<PlaylistJob>();

                // Manual order is global across folders; creation time keeps legacy rows stable
                // until the user explicitly arranges them for the first time.
                var sortedJobs = jobs
                    .Where(j => !IsEmptyBuiltInLikedPlaylist(j))
                    .OrderBy(j => j.ManualSortOrder)
                    .ThenByDescending(j => j.CreatedAt)
                    .ToList();
                foreach (var job in sortedJobs)
                {
                    AllProjects.Add(job);
                }

                _logger.LogInformation("Loaded {Count} projects", AllProjects.Count);

                RefreshFilteredProjects();

                // Database reloads create new PlaylistJob instances. Restore by stable ID so the
                // selected playlist, tree card and track context survive manual refreshes and
                // navigation reloads; only fall back to the first project when it no longer exists.
                var (startView, lastOpened) = StartViewPreference?.Invoke() ?? (LibraryStartView.AllTracks, null);
                var restoredSelection = FindRestoredSelection(AllProjects, SelectedProject, _allTracksJob, startView, lastOpened);
                if (!ReferenceEquals(SelectedProject, restoredSelection))
                {
                    if (SelectedProject == null) SelectAsStartView(restoredSelection);
                    else SelectedProject = restoredSelection;
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load projects");
        }
    }

    /// <summary>
    /// The "Liked Songs" playlist ORBIT makes for itself has no tracks of its own, so it always opened
    /// empty. The sidebar's "Liked songs" entry shows the real ones.
    /// </summary>
    internal static bool IsEmptyBuiltInLikedPlaylist(PlaylistJob job) =>
        job.IsSmartPlaylist && job.TotalTracks == 0
        && string.Equals(job.SourceType, "Smart:Liked", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How the Library opens when nothing is selected yet: the user's choice in Settings, and the
    /// playlist open when ORBIT last closed. Set by LibraryViewModel; null means All tracks.
    /// </summary>
    internal Func<(LibraryStartView View, Guid? LastOpenedId)>? StartViewPreference { get; set; }

    private bool _selectingStartView;

    /// <summary>
    /// The view the Library opened on by itself, until the user picks another. Selecting it doesn't
    /// open the Intelligence panel, so the first view stays put; picking a playlist still does.
    /// </summary>
    public PlaylistJob? AutoSelectedStartView { get; private set; }

    /// <summary>Selects the view the Library opens on (Settings → Playlist panel → "Open the Library on").</summary>
    public void SelectStartView()
    {
        var (view, lastOpened) = StartViewPreference?.Invoke() ?? (LibraryStartView.AllTracks, null);
        SelectAsStartView(ChooseStartView(AllProjects, _allTracksJob, view, lastOpened));
    }

    private void SelectAsStartView(PlaylistJob? project)
    {
        _selectingStartView = true;
        try { SelectedProject = project; }
        finally { _selectingStartView = false; }
    }

    /// <summary>
    /// The view to open on. A remembered or newest playlist that no longer exists falls back to
    /// All tracks, which ORBIT loads at startup anyway.
    /// </summary>
    internal static PlaylistJob ChooseStartView(
        IReadOnlyCollection<PlaylistJob> projects,
        PlaylistJob allTracks,
        LibraryStartView view,
        Guid? lastOpenedId) => view switch
    {
        LibraryStartView.NewestPlaylist => projects.OrderByDescending(p => p.CreatedAt).FirstOrDefault() ?? allTracks,
        LibraryStartView.LastOpened when lastOpenedId is { } id && id != Guid.Empty
            => projects.FirstOrDefault(p => p.Id == id) ?? allTracks,
        _ => allTracks,
    };

    internal static PlaylistJob? FindRestoredSelection(
        IEnumerable<PlaylistJob> projects,
        PlaylistJob? current,
        PlaylistJob allTracks,
        LibraryStartView startView = LibraryStartView.AllTracks,
        Guid? lastOpenedId = null)
    {
        var available = projects.ToList();
        if (current == null) return ChooseStartView(available, allTracks, startView, lastOpenedId);
        if (current.Id == Guid.Empty) return allTracks;
        return available.FirstOrDefault(project => project.Id == current.Id) ?? available.FirstOrDefault();
    }

    /// <summary>
    /// Inserts a playlist immediately before or after another playlist. Moving between folders
    /// adopts the target's folder, and the shared download/sidebar order is normalized in one pass.
    /// </summary>
    internal static IReadOnlyList<PlaylistJob> ReorderProjects(
        IEnumerable<PlaylistJob> projects,
        Guid draggedId,
        Guid targetId,
        bool insertAfter)
    {
        var ordered = projects.ToList();
        if (draggedId == targetId) return ordered;

        var dragged = ordered.FirstOrDefault(project => project.Id == draggedId);
        var target = ordered.FirstOrDefault(project => project.Id == targetId);
        if (dragged is null || target is null) return ordered;

        ordered.Remove(dragged);
        var targetIndex = ordered.IndexOf(target);
        ordered.Insert(targetIndex + (insertAfter ? 1 : 0), dragged);
        dragged.FolderId = target.FolderId;

        for (var index = 0; index < ordered.Count; index++)
            ordered[index].ManualSortOrder = index;

        return ordered;
    }

    private void RefreshFilteredProjects()
    {
        // Safety: Ensure filtering runs on UI thread to update ObservableCollection
        Dispatcher.UIThread.Post(async () =>
        {
            // A newer refresh replaces this one: its leftover chunks must not add a second copy
            // of the cards.
            var generation = ++_cardsGeneration;
            _populatingCards = true;
            try
            {
                await PopulateFilteredProjectCardsAsync(generation);
            }
            finally
            {
                if (generation == _cardsGeneration)
                {
                    _populatingCards = false;
                    ScheduleRebuildTree();
                }
            }
        });
    }

    private int _cardsGeneration;
    private bool _populatingCards;

    private async Task PopulateFilteredProjectCardsAsync(int generation)
    {
        var filtered = string.IsNullOrWhiteSpace(SearchText)
            ? AllProjects.ToList()
            : AllProjects.Where(p =>
                (p.SourceTitle?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.SourceType?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        FilteredProjects.Clear();

        // Detach each discarded card from its (long-lived) PlaylistJob before clearing, or the
        // subscription leaks — this rebuild runs on every throttled search keystroke.
        foreach (var oldCard in FilteredProjectCards) oldCard.Dispose();
        FilteredProjectCards.Clear();

        foreach (var p in filtered)
        {
            FilteredProjects.Add(p);
        }

        // Workstation 2026: populate card VM list in background-priority chunks
        // to keep the UI fluid with large libraries.
        const int initialChunk = 40;
        const int chunkSize = 30;

        foreach (var p in filtered.Take(initialChunk))
        {
            FilteredProjectCards.Add(new LibraryPlaylistCardViewModel(p, _artworkCacheService, _mosaicService));
        }
        SyncSelectedProjectCard();

        for (int i = initialChunk; i < filtered.Count; i += chunkSize)
        {
            var batch = filtered.Skip(i).Take(chunkSize).ToList();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != _cardsGeneration) return;
                foreach (var p in batch)
                {
                    FilteredProjectCards.Add(new LibraryPlaylistCardViewModel(p, _artworkCacheService, _mosaicService));
                }

                SyncSelectedProjectCard();
            }, DispatcherPriority.Background);
            if (generation != _cardsGeneration) return;
        }
    }

    private void SyncSelectedProjectCard()
    {
        var card = SelectedProject is null
            ? null
            : FilteredProjectCards.FirstOrDefault(candidate => ReferenceEquals(candidate.Model, SelectedProject));

        if (!ReferenceEquals(_selectedProjectCard, card))
        {
            _selectedProjectCard = card;
            OnPropertyChanged(nameof(SelectedProjectCard));
        }

        SyncSelectedTreeNodeFromCard(card);
    }

    private void SyncSelectedTreeNodeFromCard(LibraryPlaylistCardViewModel? card)
    {
        var node = card is null || RootTreeNodes is null ? null : FindCardNode(RootTreeNodes, card);
        if (!ReferenceEquals(_selectedTreeNode, node))
        {
            _selectedTreeNode = node;
            OnPropertyChanged(nameof(SelectedTreeNode));
        }
    }

    private static PlaylistTreeCardNodeViewModel? FindCardNode(IEnumerable<PlaylistTreeNodeViewModel> nodes, LibraryPlaylistCardViewModel card)
    {
        foreach (var node in nodes)
        {
            if (node is PlaylistTreeCardNodeViewModel cardNode && ReferenceEquals(cardNode.Card, card))
            {
                return cardNode;
            }

            if (node is PlaylistTreeFolderNodeViewModel folderNode)
            {
                var found = FindCardNode(folderNode.ChildNodes, card);
                if (found != null) return found;
            }
        }

        return null;
    }

    private bool _rebuildTreeScheduled;

    /// <summary>
    /// Coalesces bursts of CollectionChanged events (e.g. the chunked population loop in
    /// RefreshFilteredProjects, which adds projects one at a time) into a single RebuildTree call
    /// per burst instead of one full O(folders+cards) rebuild per individual add.
    /// </summary>
    private void ScheduleRebuildTree()
    {
        // RefreshFilteredProjects asks again once the whole list is in. Building the tree from a
        // half-filled list dropped the rows of the playlists still to come and then built them again.
        if (_populatingCards) return;
        if (_rebuildTreeScheduled) return;
        _rebuildTreeScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebuildTreeScheduled = false;
            RebuildTree();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Rebuilds the nested folder/playlist tree from AllFolders + FilteredProjectCards.
    /// Called whenever either source collection changes.
    /// </summary>
    private void RebuildTree()
    {
        _treeBuilder ??= new PlaylistTreeBuilder();
        // A search shows the playlists found, without the lines that were between them.
        _treeBuilder.Rebuild(AllFolders, FilteredProjectCards, RootTreeNodes, string.IsNullOrWhiteSpace(SearchText) ? _dividers : null);
        SyncSelectedTreeNodeFromCard(SelectedProjectCard);
    }

    private PlaylistTreeBuilder? _treeBuilder;

    private async Task ExecuteCreateFolderAsync(Guid? parentFolderId)
    {
        var name = await _dialogService.ShowPromptAsync("New Folder", "Enter a name for the new folder:");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            await _libraryService.CreatePlaylistFolderAsync(name.Trim(), parentFolderId);
            await LoadFoldersAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create playlist folder");
            await _dialogService.ShowAlertAsync("Error", $"Could not create folder: {ex.Message}");
        }
    }

    private async Task ExecuteRenameFolderAsync(PlaylistTreeFolderNodeViewModel? node)
    {
        if (node == null) return;

        var name = await _dialogService.ShowPromptAsync("Rename Folder", "Enter a new name:", node.Folder.Name);
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            await _libraryService.RenamePlaylistFolderAsync(node.Folder.Id, name.Trim());
            await LoadFoldersAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rename playlist folder {Id}", node.Folder.Id);
        }
    }

    private async Task ExecuteDeleteFolderAsync(PlaylistTreeFolderNodeViewModel? node)
    {
        if (node == null) return;

        var confirmed = await _dialogService.ConfirmAsync(
            "Delete Folder",
            $"Delete folder '{node.Folder.Name}'? Playlists and subfolders inside it will move up one level, not be deleted.");
        if (!confirmed) return;

        try
        {
            await _libraryService.DeletePlaylistFolderAsync(node.Folder.Id);
            await LoadFoldersAsync();
            await LoadProjectsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete playlist folder {Id}", node.Folder.Id);
        }
    }

    /// <summary>
    /// Persists an insertion-style playlist rearrange. Existing model instances stay in place so
    /// the open playlist and its track context survive the tree/card refresh.
    /// </summary>
    public async Task ReorderPlaylistAsync(Guid draggedId, Guid targetId, bool insertAfter)
    {
        var current = PlaylistsAndDividers();
        var previousOrders = current.ToDictionary(project => project.Id, project => project.ManualSortOrder);
        var previousFolder = current.FirstOrDefault(project => project.Id == draggedId)?.FolderId;
        var reordered = ReorderProjects(current, draggedId, targetId, insertAfter);
        var dragged = reordered.FirstOrDefault(project => project.Id == draggedId);
        if (dragged is null) return;

        var changedOrders = reordered
            .Where(project => !previousOrders.TryGetValue(project.Id, out var order) || order != project.ManualSortOrder)
            .ToList();
        var folderChanged = dragged.FolderId != previousFolder;
        if (changedOrders.Count == 0 && !folderChanged) return;

        try
        {
            foreach (var project in changedOrders)
                await _downloadManager.SetJobManualSortOrderAsync(project.Id, project.ManualSortOrder).ConfigureAwait(false);

            if (folderChanged)
                await _libraryService.MovePlaylistToFolderAsync(draggedId, dragged.FolderId).ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                AllProjects.Clear();
                foreach (var project in reordered.Where(p => !IsDivider(p)))
                    AllProjects.Add(project);
                _dividers = reordered.Where(IsDivider).ToList();

                RefreshFilteredProjects();
            });
            _eventBus.Publish(new SLSKDONET.Models.PlaylistOrderChangedEvent());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reorder playlist {DraggedId} around {TargetId}", draggedId, targetId);
            await Dispatcher.UIThread.InvokeAsync(() => _notificationService.Show(
                "Reorder Playlist",
                "The new playlist order could not be saved. The previous saved order has been restored.",
                Views.NotificationType.Error));
            await LoadProjectsAsync();
        }
    }

    /// <summary>
    /// Moves a playlist into a folder (or back to root if null). Called from the sidebar's
    /// drag-and-drop handler in code-behind.
    /// </summary>
    public async Task MovePlaylistToFolderAsync(Guid playlistId, Guid? folderId)
    {
        try
        {
            await _libraryService.MovePlaylistToFolderAsync(playlistId, folderId).ConfigureAwait(false);

            var job = AllProjects.FirstOrDefault(p => p.Id == playlistId) ?? _dividers.FirstOrDefault(d => d.Id == playlistId);
            if (job != null)
            {
                job.FolderId = folderId;
            }

            await Dispatcher.UIThread.InvokeAsync(RebuildTree);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to move playlist {Id} to folder {FolderId}", playlistId, folderId);
        }
    }

    /// <summary>
    /// Moves a folder under a new parent (or to root if null). Called from the sidebar's
    /// drag-and-drop handler in code-behind. Silently no-ops if the move would create a cycle.
    /// </summary>
    public async Task MoveFolderAsync(Guid folderId, Guid? newParentFolderId)
    {
        try
        {
            var moved = await _libraryService.MovePlaylistFolderAsync(folderId, newParentFolderId).ConfigureAwait(false);
            if (!moved)
            {
                _notificationService.Show("Move Folder", "Can't move a folder into itself or one of its own subfolders.", Views.NotificationType.Warning);
                return;
            }

            await LoadFoldersAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to move folder {Id} to parent {ParentId}", folderId, newParentFolderId);
        }
    }
    // ... existing methods ...

    // ... existing event handlers ...

    private async Task ExecuteAddPlaylistAsync()
    {
        var name = await _dialogService.ShowPromptAsync("New Playlist", "Enter a name for the new playlist:");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            var job = await _libraryService.CreateEmptyPlaylistAsync(name.Trim());
            _logger.LogInformation("Created new playlist: {Title}", job.SourceTitle);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create playlist");
            await _dialogService.ShowAlertAsync("Error", $"Could not create playlist: {ex.Message}");
        }
    }

    private async Task ExecuteDeleteProjectAsync(PlaylistJob? job)
    {
        if (job == null) return;

        try
        {
            var confirmed = await _dialogService.ConfirmAsync(
                "Remove Playlist",
                $"Remove '{job.SourceTitle}' from the playlist list? Tracks and downloaded files will be kept in the library.");

            if (!confirmed) return;

            _logger.LogInformation("Deleting project: {Title}", job.SourceTitle);
            await _libraryService.DeletePlaylistJobAsync(job.Id);
            _logger.LogInformation("Project deleted successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete project");
        }
    }

    private async Task ExecuteSyncProjectAsync(PlaylistJob? job)
    {
        if (job == null || string.IsNullOrWhiteSpace(job.SourceUrl)) return;

        try
        {
            _logger.LogInformation("Syncing project: {Title} from {Url}", job.SourceTitle, job.SourceUrl);

            var provider = _importProviders.FirstOrDefault(p => p.CanHandle(job.SourceUrl));
            if (provider == null)
            {
                // No provider can re-fetch this source live (e.g. a pasted 1001Tracklists
                // tracklist — there's no API to poll, only the page a human copied it from).
                // A DJ set's tracklist on 1001Tracklists is often edited after the fact as more
                // tracks get IDed, so the practical way to "sync" is: open the page, let the user
                // copy the current version, and paste it back in — Import's existing duplicate
                // detection will offer to merge it into this same playlist, adding only what's
                // new (see ImportPreviewViewModel.IsMergeMode).
                if (TryOpenSourceUrl(job.SourceUrl))
                {
                    _notificationService.Show(
                        "Can't Auto-Sync This Source",
                        $"Opened the source page for '{job.SourceTitle}'. Copy the current tracklist and paste it into Import — it'll offer to merge into this playlist, adding only the new tracks.",
                        Views.NotificationType.Information);
                }
                else
                {
                    _notificationService.Show("Sync Error", "No suitable provider found for this project source, and the source page couldn't be opened.", Views.NotificationType.Error);
                }
                return;
            }

            await _importOrchestrator.SilentImportAsync(provider, job.SourceUrl);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to sync project");
            _notificationService.Show("Sync Error", $"Failed to sync: {ex.Message}", Views.NotificationType.Error);
        }
    }

    /// <summary>Opens the playlist's original source page (e.g. a 1001Tracklists backlink) in the default browser.</summary>
    private void ExecuteOpenSourceUrl(PlaylistJob? job)
    {
        if (job == null || string.IsNullOrWhiteSpace(job.SourceUrl)) return;

        // A local import (CSV/tracklist file) stores file:///… (#332): show the file instead of refusing the URL.
        if (SLSKDONET.Utils.ExternalUrlHelper.LocalFilePath(job.SourceUrl) is { } localPath)
        {
            if (!System.IO.File.Exists(localPath))
                _notificationService.Show("Source file not found",
                    $"This playlist was imported from {System.IO.Path.GetFileName(localPath)}, which is no longer at {System.IO.Path.GetDirectoryName(localPath)}.",
                    Views.NotificationType.Warning);
            else if (!SLSKDONET.Utils.ExternalUrlHelper.TryRevealLocalFile(localPath))
                _notificationService.Show("Open Link Error", $"Could not show {System.IO.Path.GetFileName(localPath)} in the file manager.", Views.NotificationType.Error);
            return;
        }

        if (!TryOpenSourceUrl(job.SourceUrl))
        {
            _notificationService.Show("Open Link Error", "Could not open the source link.", Views.NotificationType.Error);
        }
    }

    private bool TryOpenSourceUrl(string url) => SLSKDONET.Utils.ExternalUrlHelper.TryOpen(url);

    /// <summary>
    /// Re-maps cue points for every already-analysed track in the playlist, without re-running
    /// the full analysis pipeline. Previously this published a TrackAnalysisRequestedEvent per
    /// track — despite being labeled "Generate Auto-Cues", that queued a FULL re-analysis
    /// (corruption scan, BPM/key/energy/vocal/embedding) for every track just to get
    /// at the cue-mapping step buried at the end of it — exactly what you'd want to avoid when
    /// only CueGenerationService's own logic changed. AnalyzeTrackStructureJob.RegenerateCuesOnlyAsync
    /// re-maps cues from each track's already-persisted analysis data instead — a DB round-trip
    /// per track, not an audio-decode + DSP pass.
    /// </summary>
    private async Task ExecuteGenerateCuesAsync(PlaylistJob? job)
    {
        if (job == null) return;
        if (_cueStructureJob == null)
        {
            _notificationService.Show("Generate Cues", "Cue regeneration service unavailable.", Views.NotificationType.Error);
            return;
        }

        try
        {
            var tracks = await _libraryService.LoadPlaylistTracksAsync(job.Id);
            var eligible = tracks
                .Where(t => !string.IsNullOrEmpty(t.TrackUniqueHash))
                .ToList();

            if (eligible.Count == 0)
            {
                _notificationService.Show("Generate Cues",
                    "No tracks found in this playlist.",
                    Views.NotificationType.Warning);
                return;
            }

            int regenerated = 0, locked = 0, notAnalysed = 0, failed = 0;
            foreach (var track in eligible)
            {
                switch (await _cueStructureJob.RegenerateCuesOnlyAsync(track.TrackUniqueHash))
                {
                    case CueRegenerationOutcome.Regenerated: regenerated++; break;
                    case CueRegenerationOutcome.Locked: locked++; break;
                    case CueRegenerationOutcome.NoAnalysis: notAnalysed++; break;
                    default: failed++; break;
                }
            }

            var skipped = new List<string>();
            if (locked > 0) skipped.Add($"{SLSKDONET.Utils.CountFormat.N(locked)} locked (used by saved transitions)");
            if (notAnalysed > 0) skipped.Add($"{SLSKDONET.Utils.CountFormat.N(notAnalysed)} not analysed yet");
            if (failed > 0) skipped.Add($"{SLSKDONET.Utils.CountFormat.N(failed)} failed");
            var message = $"Regenerated cues for {SLSKDONET.Utils.CountFormat.Of(regenerated, "track")} in '{job.SourceTitle}'"
                          + (skipped.Count > 0 ? " — " + string.Join(", ", skipped) + "." : ".");
            _notificationService.Show("Generate Cues", message,
                failed > 0 ? Views.NotificationType.Warning : Views.NotificationType.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GenerateCues failed for playlist {Id}", job.Id);
            _notificationService.Show("Generate Cues Failed", ex.Message, Views.NotificationType.Error);
        }
    }

    /// <summary>Same cues-only regeneration as <see cref="ExecuteGenerateCuesAsync"/>, fanned out
    /// across every track in every currently multi-selected playlist (Ctrl/Shift-click in the
    /// tree) — the "multiple playlists" scope.</summary>
    private async Task ExecuteGenerateCuesForSelectedPlaylistsAsync()
    {
        if (_cueStructureJob == null)
        {
            _notificationService.Show("Generate Cues", "Cue regeneration service unavailable.", Views.NotificationType.Error);
            return;
        }

        var jobs = SelectedTreeNodes.OfType<PlaylistTreeCardNodeViewModel>().Select(n => n.Card.Model).ToList();
        if (jobs.Count == 0) return;

        try
        {
            var hashes = new HashSet<string>();
            foreach (var job in jobs)
            {
                var tracks = await _libraryService.LoadPlaylistTracksAsync(job.Id);
                foreach (var t in tracks)
                    if (!string.IsNullOrEmpty(t.TrackUniqueHash)) hashes.Add(t.TrackUniqueHash);
            }

            int regenerated = 0, locked = 0, notAnalysed = 0, failed = 0;
            foreach (var hash in hashes)
            {
                switch (await _cueStructureJob.RegenerateCuesOnlyAsync(hash))
                {
                    case CueRegenerationOutcome.Regenerated: regenerated++; break;
                    case CueRegenerationOutcome.Locked: locked++; break;
                    case CueRegenerationOutcome.NoAnalysis: notAnalysed++; break;
                    default: failed++; break;
                }
            }

            var skipped = new List<string>();
            if (locked > 0) skipped.Add($"{SLSKDONET.Utils.CountFormat.N(locked)} locked (used by saved transitions)");
            if (notAnalysed > 0) skipped.Add($"{SLSKDONET.Utils.CountFormat.N(notAnalysed)} not analysed yet");
            if (failed > 0) skipped.Add($"{SLSKDONET.Utils.CountFormat.N(failed)} failed");
            _notificationService.Show("Generate Cues",
                $"Regenerated cues for {SLSKDONET.Utils.CountFormat.Of(regenerated, "track")} across {SLSKDONET.Utils.CountFormat.Of(jobs.Count, "playlist")}"
                + (skipped.Count > 0 ? " — " + string.Join(", ", skipped) + "." : "."),
                failed > 0 ? Views.NotificationType.Warning : Views.NotificationType.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GenerateCues failed for {Count} selected playlists", jobs.Count);
            _notificationService.Show("Generate Cues Failed", ex.Message, Views.NotificationType.Error);
        }
    }

    /// <summary>
    /// Force-queues every downloaded track in the playlist for a full re-analysis, bypassing the
    /// "already analysed" completeness check — the playlist-scoped counterpart to the Analysis
    /// page's "Force re-analyse entire library". Use it after a detection-pipeline change, or
    /// whenever one set's stored analysis looks stale and you want it redone from scratch.
    /// </summary>
    private async Task ExecuteForceReanalyzePlaylistAsync(PlaylistJob? job)
    {
        if (job == null) return;

        try
        {
            var tracks = await _libraryService.LoadPlaylistTracksAsync(job.Id);
            var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var track in tracks)
            {
                if (track.Status == TrackStatus.Downloaded && !string.IsNullOrEmpty(track.TrackUniqueHash))
                    hashes.Add(track.TrackUniqueHash);
            }

            if (hashes.Count == 0)
            {
                _notificationService.Show("Force Re-analyse",
                    "This playlist has no downloaded tracks to re-analyse.",
                    Views.NotificationType.Warning);
                return;
            }

            foreach (var hash in hashes)
            {
                _eventBus.Publish(new TrackAnalysisRequestedEvent(hash));
            }

            _notificationService.Show("Force Re-analyse",
                $"Queued {SLSKDONET.Utils.CountFormat.Of(hashes.Count, "track")} in '{job.SourceTitle}' for full re-analysis.",
                Views.NotificationType.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Force re-analyse failed for playlist {Id}", job.Id);
            _notificationService.Show("Force Re-analyse Failed", ex.Message, Views.NotificationType.Error);
        }
    }

    private async void OnPlaylistAdded(object? sender, PlaylistJob job)
    {
        try
        {
            await OnPlaylistAddedCoreAsync(job);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in OnPlaylistAdded for job {JobId}", job.Id);
        }
    }

    private async Task OnPlaylistAddedCoreAsync(PlaylistJob job)
    {
        _logger.LogInformation("[UI TRACE] OnPlaylistAdded event received for job {JobId}. Source: {SourceType}", job.Id, job.SourceType);

        try
        {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var existingProject = AllProjects.FirstOrDefault(j => j.Id == job.Id);
            if (existingProject != null)
            {
                _logger.LogInformation("[UI TRACE] Project {JobId} already exists in AllProjects, selecting existing one", job.Id);
                SelectedProject = existingProject;
                return;
            }

            // 1. Add to Master List (Insert at top for Newest First)
            _logger.LogInformation("[UI TRACE] Adding job {JobId} to AllProjects. Current Count: {Count}", job.Id, AllProjects.Count);
            AllProjects.Insert(0, job);

            // 2. Conditionally add to Filtered List
            // Only show if no filter active OR if it matches the current filter
            bool emptyFilter = string.IsNullOrWhiteSpace(SearchText);
            bool titleMatch = job.SourceTitle?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false;
            bool typeMatch = job.SourceType?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false;

            bool matchesFilter = emptyFilter || titleMatch || typeMatch;

            _logger.LogInformation("[UI TRACE] Filter check for {JobId}: Empty={Empty}, TitleMatch={TitleMatch}, TypeMatch={TypeMatch} => Included={Result}. SourceTitle='{SourceTitle}'",
                job.Id, emptyFilter, titleMatch, typeMatch, matchesFilter, job.SourceTitle);

            if (matchesFilter)
            {
                FilteredProjects.Insert(0, job);
                FilteredProjectCards.Insert(0, new LibraryPlaylistCardViewModel(job, _artworkCacheService, _mosaicService));
                _logger.LogInformation("[UI TRACE] Added job {JobId} to FilteredProjects", job.Id);
            }
            else
            {
                 _logger.LogInformation("[UI TRACE] Job {JobId} excluded from FilteredProjects due to filter '{Filter}'", job.Id, SearchText);
            }

            SelectedProject = job; // Auto-select new project

            _logger.LogInformation("Project '{Title}' added to list", job.SourceTitle);
        });
        }
        catch (Exception ex)
        {
            // Async void — an unobserved exception here (e.g. from constructing the new card's
            // artwork/mosaic pipeline) would otherwise be unhandled and can crash the app instead
            // of just failing to add this one project to the visible list.
            _logger.LogError(ex, "Failed to handle OnPlaylistAdded for job {JobId}", job.Id);
        }
    }

    private async void OnProjectUpdated(object? sender, Guid jobId)
    {
        try
        {
            await OnProjectUpdatedCoreAsync(jobId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in OnProjectUpdated for job {JobId}", jobId);
        }
    }

    private async Task OnProjectUpdatedCoreAsync(Guid jobId)
    {
        var updatedJob = await _libraryService.FindPlaylistJobAsync(jobId);
        if (updatedJob == null) return;

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var existingJob = AllProjects.FirstOrDefault(j => j.Id == jobId);
                if (existingJob != null)
                {
                    existingJob.SourceTitle = updatedJob.SourceTitle;
                    existingJob.SourceType = updatedJob.SourceType;
                    existingJob.AlbumArtUrl = updatedJob.AlbumArtUrl;
                    existingJob.PlaylistTracks = updatedJob.PlaylistTracks;
                    existingJob.TotalTracks = updatedJob.TotalTracks;
                    existingJob.SuccessfulCount = updatedJob.SuccessfulCount;
                    existingJob.FailedCount = updatedJob.FailedCount;
                    existingJob.MissingCount = updatedJob.MissingCount;

                    _logger.LogDebug("Updated project {Title}: {Succ}/{Total}",
                        existingJob.SourceTitle, existingJob.SuccessfulCount, existingJob.TotalTracks);
                }
            });
        }
        catch (TaskCanceledException)
        {
            _logger.LogDebug("Project update UI task canceled for {JobId}", jobId);
        }
    }

    private async void OnProjectDeleted(object? sender, Guid projectId)
    {
        try
        {
            await OnProjectDeletedCoreAsync(projectId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in OnProjectDeleted for job {JobId}", projectId);
        }
    }

    private async Task OnProjectDeletedCoreAsync(Guid projectId)
    {
        _logger.LogInformation("OnProjectDeleted event received for job {JobId}", projectId);

        try
        {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var jobToRemove = AllProjects.FirstOrDefault(p => p.Id == projectId);
            if (jobToRemove != null)
            {
                // 1. Remove from Master List
                AllProjects.Remove(jobToRemove);

                // 2. Remove from Filtered List (if present)
                if (FilteredProjects.Contains(jobToRemove))
                {
                    FilteredProjects.Remove(jobToRemove);
                }

                var cardToRemove = FilteredProjectCards.FirstOrDefault(c => c.Model.Id == projectId);
                if (cardToRemove != null)
                {
                    FilteredProjectCards.Remove(cardToRemove);
                    cardToRemove.Dispose();
                }

                // Auto-select next project if deleted one was selected
                if (SelectedProject == jobToRemove)
                {
                    SelectedProject = FilteredProjects.FirstOrDefault();
                }
            }
        });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to handle OnProjectDeleted for job {JobId}", projectId);
        }
    }


    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

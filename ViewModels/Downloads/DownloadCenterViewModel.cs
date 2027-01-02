using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia.Threading;
using DynamicData;
using DynamicData.Binding;
using ReactiveUI;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Configuration;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels.Downloads;

/// <summary>
/// Phase 2.5: Global Download Center - Singleton observer that tracks all downloads.
/// Manages Active, Completed, and Failed collections with real-time event subscriptions.
/// </summary>
public class DownloadCenterViewModel : ReactiveObject, IDisposable
{
    private readonly DownloadManager _downloadManager;
    private readonly IEventBus _eventBus;
    private readonly AppConfig _config;
    private readonly DatabaseService _databaseService;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDialogService _dialogService;
    private readonly INotificationService _notificationService;
    private readonly CompositeDisposable _subscriptions = new();
    private readonly object _logsLock = new();
    public ObservableCollection<EngineLogEntry> EngineLogs { get; } = new();
    public int EngineLogCount => EngineLogs.Count;
    private DispatcherTimer? _uiBatchTimer;
    private DispatcherTimer? _statusBannerTimer;
    private bool _isApplyingDownloadProfile;
    private string? _globalStatusContext;
    
    // Collections (DynamicData Source)
    private readonly SourceCache<UnifiedTrackViewModel, string> _downloadsSource = new(x => x.GlobalId);

    // Shared, throttled text-only search filter (SearchText, no status component) — both the Hub
    // row projection and the "group by playlist" pipeline subscribe to this same hot observable
    // instead of each debouncing SearchText independently.
    private IObservable<Func<UnifiedTrackViewModel, bool>> _textOnlyFilter = null!;

    // These three drive ActiveCount/CompletedTodayCount/FailedCount only — kept private. The public
    // per-row surface for the UI is the Hub projection below (HubActiveRows/AttentionRows/HubCompletedRows).
    private readonly ReadOnlyObservableCollection<UnifiedTrackViewModel> _activeDownloads;
    private readonly ReadOnlyObservableCollection<UnifiedTrackViewModel> _completedDownloads;
    private readonly ReadOnlyObservableCollection<UnifiedTrackViewModel> _failedDownloads;

    // Download Center v2 (Slice 1): stable projection rows for future card-based layout.
    private readonly ReadOnlyObservableCollection<DownloadRowViewModel> _hubRows;
    public ReadOnlyObservableCollection<DownloadRowViewModel> HubRows => _hubRows;

    /// <summary>In flight right now: searching, downloading, verifying.</summary>
    private readonly ReadOnlyObservableCollection<DownloadRowViewModel> _hubActiveRows;
    public ReadOnlyObservableCollection<DownloadRowViewModel> HubActiveRows => _hubActiveRows;

    /// <summary>Waiting: local queue, peer queue, connecting, paused.</summary>
    private readonly ReadOnlyObservableCollection<DownloadRowViewModel> _hubQueuedRows;
    public ReadOnlyObservableCollection<DownloadRowViewModel> HubQueuedRows => _hubQueuedRows;

    private readonly ReadOnlyObservableCollection<DownloadRowViewModel> _hubAttentionRows;
    public ReadOnlyObservableCollection<DownloadRowViewModel> HubAttentionRows => _hubAttentionRows;

    private readonly ReadOnlyObservableCollection<DownloadRowViewModel> _hubCompletedRows;
    public ReadOnlyObservableCollection<DownloadRowViewModel> HubCompletedRows => _hubCompletedRows;

    public ObservableCollection<DownloadRowViewModel> HubCompletedRecentRows { get; } = new();

    /// <summary>Playlists that still have Missing tracks — start their downloads from here.</summary>
    public ObservableCollection<MissingPlaylistSummaryViewModel> MissingPlaylists { get; } = new();

    /// <summary>
    /// Tracks GhostAcquisitionOrchestrator gave up searching for (TrackStatus.OnHold, after 3
    /// failed background attempts), with their source playlist — otherwise these are invisible
    /// except lumped into the "All" row filter.
    /// </summary>
    public ObservableCollection<UnfindableTrackViewModel> UnfindableTracks { get; } = new();

    /// <summary>
    /// The Attention tab's row source — merges HubAttentionRows (runtime Failed/Stalled/Cancelled,
    /// session-scoped) with UnfindableTracks (persisted OnHold, can outlive the session) into one
    /// filtered, sorted list. These used to be two unrelated UI sections with unrelated filtering
    /// (SearchText never touched UnfindableTracks at all) even though both answer the same user
    /// question: "why can't ORBIT find this track." See RebuildAttentionRows.
    /// </summary>
    public ObservableCollection<IHubRowDisplay> AttentionRows { get; } = new();

    /// <summary>The search-filtered OnHold part of <see cref="AttentionRows"/>, rendered as its own sub-list.</summary>
    public ObservableCollection<UnfindableTrackViewModel> VisibleUnfindableTracks { get; } = new();

    private bool _showAllCompleted;
    /// <summary>False = recent completed only; true = the full completed history inline —
    /// replaces the separate "Completed History" tab so the Hub is the single source of truth.</summary>
    public bool ShowAllCompleted
    {
        get => _showAllCompleted;
        set
        {
            this.RaiseAndSetIfChanged(ref _showAllCompleted, value);
            this.RaisePropertyChanged(nameof(VisibleCompletedRows));
            this.RaisePropertyChanged(nameof(ShowAllCompletedLabel));
        }
    }

    public string ShowAllCompletedLabel => ShowAllCompleted ? "Show recent" : $"Show all {HubCompletedRows.Count}";
    public bool IsShowAllCompletedAvailable => HubCompletedRows.Count > 20;

    /// <summary>Recent-20 or the full completed set, depending on <see cref="ShowAllCompleted"/>.</summary>
    public IEnumerable<DownloadRowViewModel> VisibleCompletedRows
        => ShowAllCompleted ? _hubCompletedRows : HubCompletedRecentRows;

    // Phase 2: Active Groups (Album-Centric)
    private readonly ReadOnlyObservableCollection<DownloadGroupViewModel> _activeGroups;
    public ReadOnlyObservableCollection<DownloadGroupViewModel> ActiveGroups => _activeGroups;

    /// <summary>
    /// Drag-reorder for the "Group by playlist" Active view. ActiveGroups otherwise auto-sorts by
    /// most-recent activity with no way to override it. Called from DownloadsPage's drag handlers
    /// with the dragged group and the group it was dropped onto. Snapshots the current visual
    /// order, moves the dragged item to just before the drop target, then stamps every group's
    /// ManualOrder with its new sequential index — the AutoRefresh(ManualOrder) hooked into the
    /// ActiveGroups sort pipeline picks that up and resorts immediately. A group that isn't part
    /// of this snapshot yet (freshly appeared) keeps ManualOrder == null until it's dragged too,
    /// so it sorts after every manually-placed group, most-recently-active first among those.
    /// </summary>
    public void ReorderActiveGroup(DownloadGroupViewModel dragged, DownloadGroupViewModel dropTarget)
    {
        if (ReferenceEquals(dragged, dropTarget)) return;

        var ordered = _activeGroups.ToList();
        if (!ordered.Remove(dragged)) return;

        var targetIndex = ordered.IndexOf(dropTarget);
        if (targetIndex < 0)
        {
            // Drop target no longer present (e.g. its last track just completed) — append instead
            // of silently dropping the reorder.
            ordered.Add(dragged);
        }
        else
        {
            ordered.Insert(targetIndex, dragged);
        }

        for (var i = 0; i < ordered.Count; i++)
            ordered[i].ManualOrder = i - ordered.Count;

        // The list is only worth arranging if the engine follows it.
        _downloadManager.SetQueueOrder(ordered.Where(g => g.GroupKey.HasValue).Select(g => g.GroupKey!.Value).ToList());

        if (dragged.JobPriority != dropTarget.JobPriority)
            Notify($"{dragged.Title} has {dragged.PriorityLabel.ToLowerInvariant()} priority, so it stays with the other playlists of that priority. Change the priority from the … menu.", NotificationType.Information);
    }

    // Beta 2026: Peer Lane Dashboard — group active tracks by source peer
    private readonly ReadOnlyObservableCollection<PeerLaneViewModel> _byPeerGroups;
    public ReadOnlyObservableCollection<PeerLaneViewModel> ByPeerGroups => _byPeerGroups;

    // Ongoing vs Queued Split — kept private; only used to drive DownloadingCount/QueuedCount below,
    // never exposed as a public bound collection (that role belongs to the Hub rows).
    private readonly ReadOnlyObservableCollection<UnifiedTrackViewModel> _ongoingDownloads;

    private readonly ReadOnlyObservableCollection<UnifiedTrackViewModel> _queuedDownloads;

    // Stats
    private int _activeCount;
    public int ActiveCount
    {
        get => _activeCount;
        set 
        {
            this.RaiseAndSetIfChanged(ref _activeCount, value);
            this.RaisePropertyChanged(nameof(HasAnyActiveOrQueued));
        }
    } 

    private int _queuedCount;
    public int QueuedCount
    {
        get => _queuedCount;
        set 
        {
            this.RaiseAndSetIfChanged(ref _queuedCount, value);
            this.RaisePropertyChanged(nameof(HasAnyActiveOrQueued));
        }
    }

    private int _completedTodayCount;
    public int CompletedTodayCount
    {
        get => _completedTodayCount;
        set => this.RaiseAndSetIfChanged(ref _completedTodayCount, value);
    }

    private bool _isGlobalSearching;
    public bool IsGlobalSearching
    {
        get => _isGlobalSearching;
        set => this.RaiseAndSetIfChanged(ref _isGlobalSearching, value);
    }

    private int _searchingCount;
    public int SearchingCount 
    {
        get => _searchingCount;
        set => this.RaiseAndSetIfChanged(ref _searchingCount, value);
    }
    
    private int _downloadingCount;
    public int DownloadingCount
    {
        get => _downloadingCount;
        set => this.RaiseAndSetIfChanged(ref _downloadingCount, value);
    }
    
    private int _failedCount;
    public int FailedCount
    {
        get => _failedCount;
        set => this.RaiseAndSetIfChanged(ref _failedCount, value);
    }

    private int _remoteQueuedCount;
    public int RemoteQueuedCount
    {
        get => _remoteQueuedCount;
        set => this.RaiseAndSetIfChanged(ref _remoteQueuedCount, value);
    }

    // Unfiltered totals — not affected by search text, used by the metric cards
    private int _totalCompletedCount;
    public int TotalCompletedCount
    {
        get => _totalCompletedCount;
        set => this.RaiseAndSetIfChanged(ref _totalCompletedCount, value);
    }

    private int _totalFailedCount;
    public int TotalFailedCount
    {
        get => _totalFailedCount;
        set => this.RaiseAndSetIfChanged(ref _totalFailedCount, value);
    }

    /// <summary>The figures above the list. Hidden while there is nothing to count.</summary>
    public DownloadOverviewViewModel Overview { get; } = new();
    public bool IsOverviewVisible => _hubRows.Count > 0 || Overview.Session.CompletedCount > 0 || (IsFilterActive && _downloadsSource.Count > 0);

    private string _globalSpeed = "0 KB/s";
    public string GlobalSpeed
    {
        get => _globalSpeed;
        set => this.RaiseAndSetIfChanged(ref _globalSpeed, value);
    }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            this.RaiseAndSetIfChanged(ref _searchText, value);
            RaiseViewState();
        }
    }

    // Session-scoped only — no persistence needed. Toggles the Active tab between the flat
    // HubActiveRows/HubDownloadRowTemplate list and the ActiveGroups/DownloadGroupTemplate
    // per-playlist view.
    private bool _groupActiveByPlaylist;
    public bool GroupActiveByPlaylist
    {
        get => _groupActiveByPlaylist;
        set
        {
            this.RaiseAndSetIfChanged(ref _groupActiveByPlaylist, value);
            this.RaisePropertyChanged(nameof(ViewModeTracks));
            RaiseViewState();
        }
    }

    /// <summary>Inverse of <see cref="GroupActiveByPlaylist"/> for the Tracks | Playlists segmented toggle.</summary>
    public bool ViewModeTracks
    {
        get => !GroupActiveByPlaylist;
        set { if (value) GroupActiveByPlaylist = false; }
    }

    // ── The one filter strip: All | Active | Queued | Failed | Completed ──────────────────────
    // Replaces the old Active/Attention/Completed tabs plus the Active-tab-only
    // All/Searching/Downloading chips (two filter systems that didn't talk to each other).
    private DownloadStatusFilter _statusFilter = DownloadStatusFilter.All;
    public DownloadStatusFilter StatusFilter
    {
        get => _statusFilter;
        set
        {
            if (_statusFilter == value) return;
            this.RaiseAndSetIfChanged(ref _statusFilter, value);
            this.RaisePropertyChanged(nameof(FilterAll));
            this.RaisePropertyChanged(nameof(FilterActive));
            this.RaisePropertyChanged(nameof(FilterQueued));
            this.RaisePropertyChanged(nameof(FilterFailed));
            this.RaisePropertyChanged(nameof(FilterCompleted));
            RaiseViewState();
        }
    }

    // RadioButton.IsChecked adapters (a RadioButton only ever sets true; unchecking is implied).
    public bool FilterAll { get => StatusFilter == DownloadStatusFilter.All; set { if (value) StatusFilter = DownloadStatusFilter.All; } }
    public bool FilterActive { get => StatusFilter == DownloadStatusFilter.Active; set { if (value) StatusFilter = DownloadStatusFilter.Active; } }
    public bool FilterQueued { get => StatusFilter == DownloadStatusFilter.Queued; set { if (value) StatusFilter = DownloadStatusFilter.Queued; } }
    public bool FilterFailed { get => StatusFilter == DownloadStatusFilter.Failed; set { if (value) StatusFilter = DownloadStatusFilter.Failed; } }
    public bool FilterCompleted { get => StatusFilter == DownloadStatusFilter.Completed; set { if (value) StatusFilter = DownloadStatusFilter.Completed; } }

    public static bool MatchesStatusFilter(UnifiedTrackViewModel track, DownloadStatusFilter filter)
        => DownloadStatusLabels.Matches(DownloadRowViewModel.MapStatus(track.State), filter);

    private bool Includes(DownloadStatusFilter section) => StatusFilter == DownloadStatusFilter.All || StatusFilter == section;

    /// <summary>Total for the "All" segment (search-filtered, like the lists it heads).</summary>
    public int AllFilterCount => HubActiveRows.Count + HubQueuedRows.Count + AttentionRows.Count + HubCompletedRows.Count;

    /// <summary>A status segment other than All, or search text, is narrowing the list.</summary>
    public bool IsFilterActive => StatusFilter != DownloadStatusFilter.All || !string.IsNullOrWhiteSpace(SearchText);

    public bool IsActiveSectionVisible => !GroupActiveByPlaylist && Includes(DownloadStatusFilter.Active) && HubActiveRows.Count > 0;
    public bool IsQueuedSectionVisible => !GroupActiveByPlaylist && Includes(DownloadStatusFilter.Queued) && HubQueuedRows.Count > 0;
    public bool IsGroupsSectionVisible => GroupActiveByPlaylist
        && (Includes(DownloadStatusFilter.Active) || Includes(DownloadStatusFilter.Queued))
        && ActiveGroups.Count > 0;
    public bool IsAttentionSectionVisible => Includes(DownloadStatusFilter.Failed) && AttentionRows.Count > 0;
    public bool IsCompletedSectionVisible => Includes(DownloadStatusFilter.Completed) && HubCompletedRows.Count > 0;

    /// <summary>"Playlists with missing tracks" is not a download yet, so it sits under All/Queued and ignores search.</summary>
    public bool IsMissingSectionVisible => (StatusFilter is DownloadStatusFilter.All or DownloadStatusFilter.Queued)
        && string.IsNullOrWhiteSpace(SearchText)
        && MissingPlaylists.Count > 0;

    public bool IsPeerLanesAvailable => ByPeerGroups.Count > 0;

    private bool HasVisibleContent => IsActiveSectionVisible || IsQueuedSectionVisible || IsGroupsSectionVisible
        || IsAttentionSectionVisible || IsCompletedSectionVisible || IsMissingSectionVisible;

    /// <summary>Nothing in the Download Center at all: the first-run state.</summary>
    public bool IsEmptyStateVisible => !HasVisibleContent && !IsFilterActive;

    /// <summary>Only the folded "Missing from playlists" line is left: say so instead of showing an empty page.</summary>
    public bool IsIdleHintVisible => IsMissingSectionVisible && !IsMissingPlaylistsExpanded && !IsFilterActive
        && !IsActiveSectionVisible && !IsQueuedSectionVisible && !IsGroupsSectionVisible
        && !IsAttentionSectionVisible && !IsCompletedSectionVisible;

    /// <summary>There are downloads, but the current segment or search hides all of them.</summary>
    public bool IsFilterEmptyStateVisible => !HasVisibleContent && IsFilterActive;

    public string FilterEmptyTitle => !string.IsNullOrWhiteSpace(SearchText)
        ? $"No downloads match “{SearchText.Trim()}”"
        : StatusFilter switch
        {
            DownloadStatusFilter.Active => "Nothing is downloading",
            DownloadStatusFilter.Queued => "The queue is empty",
            DownloadStatusFilter.Failed => "Nothing failed",
            DownloadStatusFilter.Completed => "Nothing completed yet",
            _ => "No downloads",
        };

    public string FilterEmptyHint => !string.IsNullOrWhiteSpace(SearchText)
        ? "Search matches artist and title."
        : StatusFilter == DownloadStatusFilter.Failed
            ? "Every download either finished or is still in progress."
            : "Other segments still have downloads.";

    private static readonly string[] ViewStateProperties =
    {
        nameof(AllFilterCount), nameof(IsFilterActive), nameof(IsOverviewVisible),
        nameof(IsActiveSectionVisible), nameof(IsQueuedSectionVisible), nameof(IsGroupsSectionVisible),
        nameof(IsAttentionSectionVisible), nameof(IsCompletedSectionVisible), nameof(IsMissingSectionVisible),
        nameof(IsPeerLanesAvailable), nameof(IsPeerLanesVisible), nameof(IsEmptyStateVisible), nameof(IsFilterEmptyStateVisible), nameof(IsIdleHintVisible),
        nameof(FilterEmptyTitle), nameof(FilterEmptyHint),
        nameof(ShowAllCompletedLabel), nameof(IsShowAllCompletedAvailable),
    };

    /// <summary>Re-evaluates every derived section and empty-state flag. Cheap: only raises notifications.</summary>
    private void RaiseViewState()
    {
        foreach (var name in ViewStateProperties)
            this.RaisePropertyChanged(name);
    }

    private void ClearFilters()
    {
        StatusFilter = DownloadStatusFilter.All;
        SearchText = string.Empty;
    }

    private bool _showPeerLanes;
    /// <summary>Expands the per-peer breakdown under the Active section header.</summary>
    public bool ShowPeerLanes
    {
        get => _showPeerLanes;
        set
        {
            this.RaiseAndSetIfChanged(ref _showPeerLanes, value);
            this.RaisePropertyChanged(nameof(IsPeerLanesVisible));
        }
    }

    public bool IsPeerLanesVisible => ShowPeerLanes && IsPeerLanesAvailable;

    private bool _isMissingPlaylistsExpanded;
    private bool _missingPlaylistsOffered;
    public bool IsMissingPlaylistsExpanded
    {
        get => _isMissingPlaylistsExpanded;
        set
        {
            this.RaiseAndSetIfChanged(ref _isMissingPlaylistsExpanded, value);
            this.RaisePropertyChanged(nameof(IsIdleHintVisible));
        }
    }

    // SessionFilterMode and the whole parallel session-ledger filter system it drove were deleted
    // here — confirmed zero XAML bindings anywhere (superseded entirely by RowStatusFilter/the Hub
    // row projection below), but the live subscriptions kept running every frame regardless.

    private string? _globalStatusMessage;
    public string? GlobalStatusMessage
    {
        get => _globalStatusMessage;
        set
        {
            var changed = _globalStatusMessage != value;
            this.RaiseAndSetIfChanged(ref _globalStatusMessage, value);
            if (changed)
            {
                this.RaisePropertyChanged(nameof(IsGlobalStatusInfoVisible));
                this.RaisePropertyChanged(nameof(IsGlobalStatusErrorVisible));
                this.RaisePropertyChanged(nameof(IsGlobalStatusBannerVisible));
            }
        }
    }

    private bool _isGlobalStatusVisible;
    public bool IsGlobalStatusVisible
    {
        get => _isGlobalStatusVisible;
        set
        {
            if (this.RaiseAndSetIfChanged(ref _isGlobalStatusVisible, value))
            {
                this.RaisePropertyChanged(nameof(IsGlobalStatusInfoVisible));
                this.RaisePropertyChanged(nameof(IsGlobalStatusErrorVisible));
                this.RaisePropertyChanged(nameof(IsGlobalStatusBannerVisible));
            }
        }
    }

    private bool _isGlobalStatusError;
    public bool IsGlobalStatusError
    {
        get => _isGlobalStatusError;
        set
        {
            if (this.RaiseAndSetIfChanged(ref _isGlobalStatusError, value))
            {
                this.RaisePropertyChanged(nameof(IsGlobalStatusInfoVisible));
                this.RaisePropertyChanged(nameof(IsGlobalStatusErrorVisible));
                this.RaisePropertyChanged(nameof(IsGlobalStatusBannerVisible));
            }
        }
    }

    // Requiring a non-empty message here (not just IsGlobalStatusVisible) is deliberately
    // redundant with ShowGlobalStatus/ApplyGlobalStatusEvent already guarding against blank
    // messages — reported live as a red error banner rendering with nothing in it "often." Belt
    // and suspenders: whichever future call site turns out to violate that invariant, the banner
    // itself can no longer render empty.
    public bool IsGlobalStatusInfoVisible => IsGlobalStatusVisible && !IsGlobalStatusError && !string.IsNullOrWhiteSpace(GlobalStatusMessage);
    public bool IsGlobalStatusErrorVisible => IsGlobalStatusVisible && IsGlobalStatusError && !string.IsNullOrWhiteSpace(GlobalStatusMessage);
    /// <summary>One banner, tinted by <see cref="IsGlobalStatusError"/>.</summary>
    public bool IsGlobalStatusBannerVisible => IsGlobalStatusInfoVisible || IsGlobalStatusErrorVisible;

    private bool _showEngineLogs;
    public bool ShowEngineLogs
    {
        get => _showEngineLogs;
        set
        {
            this.RaiseAndSetIfChanged(ref _showEngineLogs, value);
            this.RaisePropertyChanged(nameof(EngineLogMenuLabel));
        }
    }

    public string EngineLogMenuLabel => ShowEngineLogs ? "Hide engine log" : "Show engine log";

    public ICommand ToggleLogsCommand { get; }
    public ICommand ClearFiltersCommand { get; }
    public ICommand ShowMissingPlaylistsCommand { get; }
    public ICommand ClearSelectionCommand { get; }
    public ICommand NavigateToSearchCommand { get; }
    public ICommand NavigateToImportCommand { get; }
    public ICommand DismissGlobalStatusCommand { get; }
    public ICommand ClearHubSelectionCommand { get; }
    
    // Alias for HomeViewModel compatibility
    public string GlobalSpeedDisplay => GlobalSpeed;

    // Phase 12.3: Bulk Selection State
    private ObservableCollection<UnifiedTrackViewModel> _selectedItems = new();
    public ObservableCollection<UnifiedTrackViewModel> SelectedItems
    {
        get => _selectedItems;
        set => this.RaiseAndSetIfChanged(ref _selectedItems, value);
    }

    private bool _hasSelection;
    public bool HasSelection
    {
        get => _hasSelection;
        set => this.RaiseAndSetIfChanged(ref _hasSelection, value);
    }

    // Hub row selection — drives the Downloads Hub side panel
    private DownloadRowViewModel? _selectedHubRow;
    public DownloadRowViewModel? SelectedHubRow
    {
        get => _selectedHubRow;
        set
        {
            if (ReferenceEquals(_selectedHubRow, value)) return;
            if (_selectedHubRow != null) _selectedHubRow.IsInspected = false;
            this.RaiseAndSetIfChanged(ref _selectedHubRow, value);
            if (value != null) value.IsInspected = true;
        }
    }

    // Phase 12.8: Track Inspector / Slide-out Panel
    private UnifiedTrackViewModel? _selectedTrack;
    public UnifiedTrackViewModel? SelectedTrack
    {
        get => _selectedTrack;
        set 
        {
            this.RaiseAndSetIfChanged(ref _selectedTrack, value);
            if (value != null)
            {
                ReactiveUI.MessageBus.Current.SendMessage(SLSKDONET.Events.OpenInspectorEvent.Create(value, "Downloads.Selection.Single"));
            }
        }
    }

    public bool HasAnyActiveOrQueued => ActiveCount > 0 || QueuedCount > 0;

    // Engine Master Status
    public bool IsEngineRunning => _downloadManager.IsRunning;
    public bool IsEnginePaused => _downloadManager.IsPaused;
    public string EngineStatusText => !IsEngineRunning ? "Engine stopped" : (IsEnginePaused ? "Engine paused" : "Engine running");
    public bool IsEngineHealthy => IsEngineRunning && !IsEnginePaused && IsSoulseekConnected;
    public bool IsEngineWarning => IsEngineRunning && (IsEnginePaused || !IsSoulseekConnected);
    public bool IsEngineStopped => !IsEngineRunning;
    /// <summary>Running and paused: the engine toggle's primary state is "Resume".</summary>
    public bool IsEngineRunningPaused => IsEngineRunning && IsEnginePaused;
    public bool IsEngineRunningActive => IsEngineRunning && !IsEnginePaused;
    public string ConnectionStatusText => IsSoulseekConnected ? "Soulseek connected" : "Soulseek offline";
    
    // Phase 2: Diagnostic Transparency
    public bool IsSoulseekConnected => _downloadManager.SoulseekConnected;
    public bool IsBackingOff => _downloadManager.IsBackingOff;
    public int BackoffSeconds => _downloadManager.CurrentBackoffSeconds;
    public int ActiveWorkerSlots => _downloadManager.ActiveWorkerSlots;
    public int TotalWorkerSlots => _downloadManager.TotalWorkerSlots;
    public string WorkerSlotsDisplay => $"{ActiveWorkerSlots}/{TotalWorkerSlots}";

    public string SearchLimitMessage => DescribeSearchLimit(_downloadManager.SearchLimit, _downloadManager.CurrentDownloadLimit);
    public bool HasSearchLimit => SearchLimitMessage.Length > 0;

    internal static string DescribeSearchLimit(SearchLimitChangedEvent? limit, int tracksAtOnce) => limit?.Status switch
    {
        ThrottleStatus.Confirmed => "Soulseek isn't answering our searches, which usually means it is limiting this account for a while. "
            + $"New searches wait and at most {CountFormat.Of(tracksAtOnce, "track")} run at once. Downloads that already run continue. "
            + "ORBIT tests regularly and goes back to normal by itself.",
        ThrottleStatus.Suspected => "Many searches in a row got no reply. Soulseek may be limiting this account, so ORBIT searches slower "
            + $"and runs at most {CountFormat.Of(tracksAtOnce, "track")} at once until a search is answered.",
        _ => string.Empty
    };

    public int MaxConcurrentDownloads
    {
        get => _downloadManager.MaxActiveDownloads;
        set 
        {
             // Validate range 1-50
             if (value < 1 || value > 50) return;
             
             if (_downloadManager.MaxActiveDownloads != value)
             {
                 _downloadManager.MaxActiveDownloads = value;
                 this.RaisePropertyChanged();
             }
        }
    }

    public bool DownloadProfileNonStrict

    {
        get => IsNonStrictActive();
        set
        {
            if (!value || _isApplyingDownloadProfile)
                return;

            ApplyDownloadProfile("NonStrict");
        }
    }

    public bool DownloadProfileStrict
    {
        get => IsStrictActive();
        set
        {
            if (!value || _isApplyingDownloadProfile)
                return;

            ApplyDownloadProfile("Strict");
        }
    }

    public bool DownloadProfileStricter
    {
        get => IsStricterActive();
        set
        {
            if (!value || _isApplyingDownloadProfile)
                return;

            ApplyDownloadProfile("Stricter");
        }
    }

    public string DownloadProfileModeText => DownloadProfileStricter
        ? "FLAC only. MP3 only if you ask, track by track"
        : DownloadProfileStrict
            ? "Lossless only (FLAC, WAV, AIFF). MP3 only if you ask, track by track"
            : DownloadProfileNonStrict
                ? $"Lossless or MP3, {SearchQualityProfiles.NonStrict.LossyMinBitrateKbps} kbps floor"
                : "Custom formats from Settings";

    // ── #140 Batch Profile ────────────────────────────────────────────────────
    private BatchProfile _selectedBatchProfile = BatchProfile.DJSetPrep;

    /// <summary>
    /// Switches concurrency + quality floor as a single preset.
    /// DJSetPrep   = 3 concurrent, strict quality filter.
    /// Archival    = 1 concurrent, strictest quality filter (lossless only).
    /// QuickPreview= 8 concurrent, non-strict quality filter.
    /// </summary>
    public BatchProfile SelectedBatchProfile
    {
        get => _selectedBatchProfile;
        set
        {
            if (_selectedBatchProfile == value) return;
            this.RaiseAndSetIfChanged(ref _selectedBatchProfile, value);
            ApplyBatchProfile(value);
        }
    }

    private void ApplyBatchProfile(BatchProfile profile)
    {
        switch (profile)
        {
            case BatchProfile.DJSetPrep:
                MaxConcurrentDownloads = 3;
                if (!DownloadProfileStrict) ApplyDownloadProfile("Strict");
                break;
            case BatchProfile.Archival:
                MaxConcurrentDownloads = 1;
                if (!DownloadProfileStricter) ApplyDownloadProfile("Stricter");
                break;
            case BatchProfile.QuickPreview:
                MaxConcurrentDownloads = 8;
                if (!DownloadProfileNonStrict) ApplyDownloadProfile("NonStrict");
                break;
        }
    }
    
    // Commands
    public ICommand PauseAllCommand { get; }
    public ICommand ResumeAllCommand { get; }
    public ICommand ClearCompletedCommand { get; }
    public ICommand ClearFailedCommand { get; }
    public ICommand RetryAllFailedCommand { get; }
    
    // Phase 12.3: Bulk Commands
    public ICommand VipStartSelectedCommand { get; }
    public ICommand BulkRevealCommand { get; }
    public ICommand CancelSelectedCommand { get; }
    public ICommand PauseSelectedCommand { get; }
    public ICommand ResumeSelectedCommand { get; }

    // Master Commands
    public ICommand StartEngineCommand { get; }
    public ICommand StopEngineCommand { get; }
    public ICommand ToggleEnginePauseCommand { get; }
    public ICommand ResetDownloadCenterCommand { get; }
    public ICommand CancelAllActiveCommand { get; }
    
    private readonly ArtworkCacheService _artworkCache;
    private readonly ILibraryService _libraryService;

    public DownloadCenterViewModel(
        DownloadManager downloadManager,
        IEventBus eventBus,
        AppConfig config,
        ArtworkCacheService artworkCache,
        ILibraryService libraryService,
        DatabaseService databaseService,
        IDbContextFactory<AppDbContext> dbFactory,
        IDialogService dialogService,
        INotificationService notificationService)
    {
        _downloadManager = downloadManager;
        _eventBus = eventBus;
        _artworkCache = artworkCache;
        _libraryService = libraryService;
        _databaseService = databaseService;
        _config = config;
        _dbFactory = dbFactory;
        _dialogService = dialogService;
        _notificationService = notificationService;
        
        ToggleLogsCommand = ReactiveCommand.Create(() => ShowEngineLogs = !ShowEngineLogs);
        ClearFiltersCommand = ReactiveCommand.Create(ClearFilters);
        ShowMissingPlaylistsCommand = ReactiveCommand.Create(() => { IsMissingPlaylistsExpanded = true; });
        ClearSelectionCommand = ReactiveCommand.Create(ClearSelection);
        NavigateToSearchCommand = ReactiveCommand.Create(() => _eventBus.Publish(new NavigateToPageEvent("Search")));
        NavigateToImportCommand = ReactiveCommand.Create(() => _eventBus.Publish(new NavigateToPageEvent("Import")));
        DismissGlobalStatusCommand = ReactiveCommand.Create(() => ClearGlobalStatus());
        ClearHubSelectionCommand = ReactiveCommand.Create(() => SelectedHubRow = null);
        
        ResetDownloadCenterCommand = ReactiveCommand.CreateFromTask(ExecuteResetDownloadCenterAsync);
        CancelAllActiveCommand = ReactiveCommand.Create(ExecuteCancelAllActive);

        // Propagate playlist renames to DownloadGroupViewModel titles so the Download
        // Center reflects the new name without requiring a session restart.
        _eventBus.GetEvent<ProjectUpdatedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(evt =>
            {
                var newName = _downloadManager.GetPlaylistSourceName(evt.ProjectId);
                if (string.IsNullOrEmpty(newName)) return;
                foreach (var grp in _activeGroups!)
                {
                    if (grp.GroupKey == evt.ProjectId)
                        grp.Title = newName;
                }
            })
            .DisposeWith(_subscriptions);
        
        // Initialize commands (ReactiveCommand)
        PauseAllCommand = ReactiveCommand.Create(PauseAll, 
            this.WhenAnyValue(x => x.ActiveCount, count => count > 0));
        
        ResumeAllCommand = ReactiveCommand.CreateFromTask(async () => await _downloadManager.ResumeAllAsync());
        
        StartEngineCommand = ReactiveCommand.CreateFromTask(async () => await _downloadManager.StartAsync(), 
            this.WhenAnyValue(x => x.IsEngineRunning, running => !running));
            
        StopEngineCommand = ReactiveCommand.CreateFromTask(async () => await _downloadManager.StopAsync(),
            this.WhenAnyValue(x => x.IsEngineRunning));

        ToggleEnginePauseCommand = ReactiveCommand.CreateFromTask(async () => await _downloadManager.TogglePauseEngineAsync(),
            this.WhenAnyValue(x => x.IsEngineRunning));

        // Sync manager state — use Observable so the subscription is tracked and disposed with the VM
        Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                h => _downloadManager.PropertyChanged += h,
                h => _downloadManager.PropertyChanged -= h)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(pattern =>
            {
                var e = pattern.EventArgs;
                if (e.PropertyName == nameof(DownloadManager.IsRunning) || e.PropertyName == nameof(DownloadManager.IsPaused))
                {
                    this.RaisePropertyChanged(nameof(IsEngineRunning));
                    this.RaisePropertyChanged(nameof(IsEnginePaused));
                    this.RaisePropertyChanged(nameof(EngineStatusText));
                    this.RaisePropertyChanged(nameof(IsEngineHealthy));
                    this.RaisePropertyChanged(nameof(IsEngineWarning));
                    this.RaisePropertyChanged(nameof(IsEngineStopped));
                    this.RaisePropertyChanged(nameof(IsEngineRunningPaused));
                    this.RaisePropertyChanged(nameof(IsEngineRunningActive));
                }
                else if (e.PropertyName == nameof(DownloadManager.ActiveWorkerSlots))
                {
                    this.RaisePropertyChanged(nameof(ActiveWorkerSlots));
                    this.RaisePropertyChanged(nameof(WorkerSlotsDisplay));
                }
                else if (e.PropertyName == nameof(DownloadManager.SearchLimit))
                {
                    this.RaisePropertyChanged(nameof(SearchLimitMessage));
                    this.RaisePropertyChanged(nameof(HasSearchLimit));
                }
                else if (e.PropertyName == nameof(DownloadManager.SoulseekConnected))
                {
                    this.RaisePropertyChanged(nameof(IsSoulseekConnected));
                    this.RaisePropertyChanged(nameof(ConnectionStatusText));
                    this.RaisePropertyChanged(nameof(IsEngineHealthy));
                    this.RaisePropertyChanged(nameof(IsEngineWarning));
                }
                else if (e.PropertyName == nameof(DownloadManager.IsBackingOff) || e.PropertyName == nameof(DownloadManager.CurrentBackoffSeconds))
                {
                    this.RaisePropertyChanged(nameof(IsBackingOff));
                    this.RaisePropertyChanged(nameof(BackoffSeconds));
                }
            })
            .DisposeWith(_subscriptions);
        
        // Soft-clear: flip the VM flag — DynamicData AutoRefresh + !IsClearedFromDownloadCenter
        // filter removes the row from the session ledger without destroying the VM. Files stay on disk.
        ClearCompletedCommand = ReactiveCommand.CreateFromTask(() => SoftClearAsync(
            _downloadsSource.Items.Where(x => x.IsCompleted && !x.IsClearedFromDownloadCenter).ToList(),
            n => $"Cleared {CountFormat.Of(n, "completed download", "completed downloads")}", "Nothing completed to clear"));

        ClearFailedCommand = ReactiveCommand.CreateFromTask(() => SoftClearAsync(
            _downloadsSource.Items.Where(x => (x.IsFailed || x.IsStalled || x.State == PlaylistTrackState.Cancelled) && !x.IsClearedFromDownloadCenter).ToList(),
            n => $"Cleared {CountFormat.Of(n, "failed download", "failed downloads")}", "Nothing failed to clear"));

        RetryAllFailedCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var failedItems = _failedDownloads!.ToList();
            Notify($"Retrying {CountFormat.Of(failedItems.Count, "failed download", "failed downloads")}", NotificationType.Information);
            for (var i = 0; i < failedItems.Count; i++)
            {
                // Stagger retries to avoid a search storm that pushes active search count
                // past the Critical threshold (5+) and locks variationCap to 1.
                // 500ms between each retry → at MaxConcurrentSearches=5, we naturally
                // spread load without hammering the Soulseek search network all at once.
                if (i > 0)
                    await Task.Delay(500);

                await _downloadManager.HardRetryTrack(failedItems[i].GlobalId);
            }
        }, this.WhenAnyValue(x => x.FailedCount, count => count > 0));

        // Phase 12.3: Bulk actions on the checkbox selection. Each one acts on the rows it applies
        // to, reports how many that was, and clears the selection (including the checkboxes —
        // the old code emptied SelectedItems but left every row's IsSelected ticked).
        VipStartSelectedCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var targets = SelectedItems.Where(x => x.CanForceStart).ToList();
            foreach (var item in targets)
                await _downloadManager.ForceStartTrack(item.GlobalId);
            FinishBulkAction(targets.Count, n => $"Started {CountFormat.Of(n, "download")} now", "None of the selected downloads are waiting");
        }, this.WhenAnyValue(x => x.HasSelection));

        CancelSelectedCommand = ReactiveCommand.Create(() =>
        {
            var targets = SelectedItems.Where(x => !x.IsCompleted && !x.IsFailed).ToList();
            foreach (var item in targets)
                _downloadManager.CancelTrack(item.GlobalId);
            FinishBulkAction(targets.Count, n => $"Cancelled {CountFormat.Of(n, "download")}", "None of the selected downloads are in progress");
        }, this.WhenAnyValue(x => x.HasSelection));

        PauseSelectedCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var targets = SelectedItems.Where(x => x.IsActive).ToList();
            foreach (var item in targets)
                await _downloadManager.PauseTrackAsync(item.GlobalId);
            FinishBulkAction(targets.Count, n => $"Paused {CountFormat.Of(n, "download")}", "None of the selected downloads are active");
        }, this.WhenAnyValue(x => x.HasSelection));

        ResumeSelectedCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var targets = SelectedItems.Where(x => x.IsPaused).ToList();
            foreach (var item in targets)
                await _downloadManager.ResumeTrackAsync(item.GlobalId);
            FinishBulkAction(targets.Count, n => $"Resumed {CountFormat.Of(n, "download")}", "None of the selected downloads are paused");
        }, this.WhenAnyValue(x => x.HasSelection));

        BulkRevealCommand = ReactiveCommand.Create(() =>
        {
            var revealed = 0;
            foreach (var item in SelectedItems.Where(x => x.IsCompleted).ToList())
            {
                var path = item.Model.ResolvedFilePath;
                if (string.IsNullOrEmpty(path)) continue;
                if (SLSKDONET.Services.Platform.PlatformShell.Current.RevealInFolder(path))
                    revealed++;
                else
                    Notify($"Could not reveal {System.IO.Path.GetFileName(path)}", NotificationType.Error);
            }
            if (revealed == 0)
                Notify("None of the selected downloads have a file yet", NotificationType.Information);
        }, this.WhenAnyValue(x => x.HasSelection));

        // Monitor Selection Changes
        SelectedItems.CollectionChanged += (s, e) => HasSelection = SelectedItems.Count > 0;
        
        // Initialize DynamicData Pipelines
        
        // Critical: Lifecycle Management - Dispose ViewModels when removed from SourceCache (e.g. Clear Completed)
        _downloadsSource.Connect()
            .DisposeMany()
            .Subscribe()
            .DisposeWith(_subscriptions);

        // 1. Base Pipeline (Active vs Completed vs Failed)
        var sharedSource = _downloadsSource.Connect()
            .AutoRefresh(x => x.State) // Logic re-evaluates when State changes
            .AutoRefresh(x => x.IsActive) // FIX: UI lists bind to IsActive etc.
            .AutoRefresh(x => x.IsCompleted)
            .AutoRefresh(x => x.IsFailed)
            .AutoRefresh(x => x.PeerName)
            .AutoRefresh(x => x.IsClearedFromDownloadCenter) // Soft Clear
            .Publish(); // Share subscription

        // Active Pipeline
        var activeComparer = SortExpressionComparer<UnifiedTrackViewModel>.Descending(x => x.State == PlaylistTrackState.Downloading);
        
        sharedSource
            .Filter(x => x.IsActive) // strictly downloading/searching
            .SortAndBind(out _activeDownloads, activeComparer)
            // No DisposeMany() here: a row leaves this list whenever its search or download ends, and a
            // disposed row hears no more events, so a second search never showed. The connection
            // above disposes rows when they leave the source.
            .Subscribe()
            .DisposeWith(_subscriptions);

        // Download Center v2 (Slice 1): unified row projection for future card-based hub.
        var hubRowComparer = SortExpressionComparer<DownloadRowViewModel>
            .Ascending(x => x.Priority)
            .ThenByDescending(x => x.LastUpdatedUtc);

        // Text-only search filter — deliberately has NO RowStatusFilter component, so SearchText
        // applies uniformly to every tab (Active/Attention/Completed) instead of only the section
        // RowStatusFilter happened to be scoped to. This is the fix for search feeling inconsistent
        // across the page: it used to gate _hubRows upstream of the 3-way Active/Attention/Completed
        // split combined with the status chips, so e.g. clicking "Failed" silently emptied Completed
        // too. RowStatusFilter is now applied only within the Active tab's own filter chain below.
        _textOnlyFilter = this.WhenAnyValue(x => x.SearchText)
            .Throttle(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Select<string?, Func<UnifiedTrackViewModel, bool>>(text =>
            {
                // Accent-insensitive, same rationale as BuildFilter: typing "beyonce" must still
                // find "Beyoncé" — computed once per filter change, not per track, for efficiency.
                var normalizedSearch = string.IsNullOrWhiteSpace(text) ? null : StripDiacritics(text);
                return track =>
                    normalizedSearch == null
                    || StripDiacritics(track.TrackTitle).Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase)
                    || StripDiacritics(track.ArtistName).Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase);
            })
            .Replay(1)
            .RefCount();

        sharedSource
            .Filter(x => !x.IsClearedFromDownloadCenter)
            .Filter(_textOnlyFilter)
            .Transform(x => new DownloadRowViewModel(x, row => SelectedHubRow = row, RemoveRowAsync))
            .DisposeMany() // rows subscribe to their track's PropertyChanged — unhook on removal
            .AutoRefresh(x => x.Priority) // re-sort when a row's status flips its section
            .SortAndBind(out _hubRows, hubRowComparer)
            .Subscribe()
            .DisposeWith(_subscriptions);

        // AutoRefresh(Status) on each section: Searching→Pending (a failed search attempt going
        // back to the retry queue) doesn't change Priority, so without watching Status a row would
        // stay stuck in the wrong section. AutoRefresh(Priority) moves rows between sections
        // (e.g. Downloading → Completed). The status-strip filter itself is applied in the view
        // (section visibility), so every list stays populated and the segment counts stay honest.
        _hubRows.ToObservableChangeSet()
            .AutoRefresh(x => x.Priority)
            .AutoRefresh(x => x.Status)
            .Filter(x => DownloadStatusLabels.Matches(x.Status, DownloadStatusFilter.Active))
            .Bind(out _hubActiveRows)
            .Subscribe()
            .DisposeWith(_subscriptions);

        // What decides the queue order lives on plain models, so a change is announced by an event.
        var queueReordered = _eventBus.GetEvent<DownloadQueueReorderedEvent>().Select(_ => System.Reactive.Unit.Default)
            .Merge(_eventBus.GetEvent<TrackStateChangedEvent>()
                .Where(e => e.State is PlaylistTrackState.Pending or PlaylistTrackState.Queued or PlaylistTrackState.Paused or PlaylistTrackState.WaitingForConnection)
                .Select(_ => System.Reactive.Unit.Default))
            .Throttle(TimeSpan.FromMilliseconds(300))
            .ObserveOn(RxApp.MainThreadScheduler);

        _hubRows.ToObservableChangeSet()
            .AutoRefresh(x => x.Priority)
            .AutoRefresh(x => x.Status)
            .Filter(x => DownloadStatusLabels.Matches(x.Status, DownloadStatusFilter.Queued))
            .Sort(QueuedRowOrder, resort: queueReordered)
            .Bind(out _hubQueuedRows)
            .Subscribe()
            .DisposeWith(_subscriptions);

        _hubRows.ToObservableChangeSet()
            .AutoRefresh(x => x.Priority)
            .Filter(x => x.Priority == DownloadRowPriority.Attention)
            .Bind(out _hubAttentionRows)
            .Subscribe()
            .DisposeWith(_subscriptions);

        _hubAttentionRows.ToObservableChangeSet()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => RebuildAttentionRows())
            .DisposeWith(_subscriptions);

        // SearchText changes UnfindableTracks' own filtered contribution to AttentionRows (the
        // HubAttentionRows side is already covered by the subscription above, since _textOnlyFilter
        // changing re-fires _hubRows itself).
        this.WhenAnyValue(x => x.SearchText)
            .Throttle(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => RebuildAttentionRows())
            .DisposeWith(_subscriptions);

        _hubRows.ToObservableChangeSet()
            .AutoRefresh(x => x.Priority)
            .Filter(x => x.Priority == DownloadRowPriority.Completed)
            .Bind(out _hubCompletedRows)
            .Subscribe()
            .DisposeWith(_subscriptions);

        _hubCompletedRows.ToObservableChangeSet()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => RefreshHubCompletedRecentRows())
            .DisposeWith(_subscriptions);

        // 1.1 Ongoing Downloads (Downloading/Searching state)
        sharedSource
            .Filter(x => x.State == PlaylistTrackState.Downloading || x.State == PlaylistTrackState.Searching || x.State == PlaylistTrackState.Queued)
            .SortAndBind(out _ongoingDownloads, SortExpressionComparer<UnifiedTrackViewModel>.Descending(x => x.State == PlaylistTrackState.Downloading).ThenByDescending(x => x.DownloadSpeed))
            .Subscribe(_ => {
                DownloadingCount = _downloadsSource.Items.Count(x => x.State == PlaylistTrackState.Downloading);
                SearchingCount = _downloadsSource.Items.Count(x => x.State == PlaylistTrackState.Searching);
                RemoteQueuedCount = _downloadsSource.Items.Count(x => x.State == PlaylistTrackState.Queued);
            })
            .DisposeWith(_subscriptions);

        // 1.2 Queued Downloads (Queued/Pending -> IsWaiting)
        sharedSource
            .Filter(x => x.IsWaiting)
            .SortAndBind(out _queuedDownloads, SortExpressionComparer<UnifiedTrackViewModel>.Ascending(x => x.Model.Priority).ThenByAscending(x => x.Model.AddedAt))
            .Subscribe(_ => QueuedCount = _queuedDownloads.Count)
            .DisposeWith(_subscriptions);

        // Phase 11.1: Global Search Status Logic
        sharedSource
            .Filter(x => x.State == PlaylistTrackState.Searching)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => 
            {
                SearchingCount = _downloadsSource.Items.Count(x => x.State == PlaylistTrackState.Searching);
                IsGlobalSearching = SearchingCount > 0;
            })
            .DisposeWith(_subscriptions);


        // Update counts
        _activeDownloads.ToObservableChangeSet()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => ActiveCount = _activeDownloads.Count)
            .DisposeWith(_subscriptions);

        _queuedDownloads.ToObservableChangeSet()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => QueuedCount = _queuedDownloads.Count)
            .DisposeWith(_subscriptions);

        // Phase 11: Global Search Status Tracking
        sharedSource
            .Filter(x => x.State == PlaylistTrackState.Searching)
            .ToObservableChangeSet()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => {
                SearchingCount = _downloadsSource.Items.Count(x => x.State == PlaylistTrackState.Searching);
                IsGlobalSearching = SearchingCount > 0;
            })
            .DisposeWith(_subscriptions);

        // "Group by playlist" pipeline for the Active tab — widened to include IsActive (a playlist
        // with a track actively downloading right now used to be excluded from its own group card)
        // and now shares _textOnlyFilter so SearchText actually narrows grouped view too (previously
        // this pipeline had no SearchText awareness at all — the same class of bug as the Hub rows
        // fix above, just in the grouped-view sibling). Also applies RowStatusFilter (All/Searching/
        // Downloading) directly to UnifiedTrackViewModel — the flat view's chips filter DownloadRowViewModel
        // via activeRowStatusFilter above, but that filter never touched this pipeline at all, so
        // clicking "Searching" while "Group by playlist" was on silently did nothing.
        sharedSource
            .Filter(x => x.IsActive || x.IsWaiting || x.IsStalled)
            .Filter(_textOnlyFilter)
            .Group(x => x.Model.SourcePlaylistId ?? x.Model.PlaylistId)
            .Transform((IGroup<UnifiedTrackViewModel, string, Guid> group) => new DownloadGroupViewModel(group, _downloadManager, _libraryService, _notificationService, row => SelectedHubRow = row, RemoveRowAsync))
            .DisposeMany()
            // The same order the engine uses (DownloadQueueOrder): priority tier, then the order set
            // by dragging, then first come first served. These change on VMs already in the list, so
            // each needs an AutoRefresh to re-sort.
            .AutoRefresh(x => x.JobPriority)
            .AutoRefresh(x => x.IsFocused)
            .AutoRefresh(x => x.ManualOrder)
            .AutoRefresh(x => x.FirstAdded)
            .SortAndBind(out _activeGroups, SortExpressionComparer<DownloadGroupViewModel>
                .Ascending(x => x.IsFocused ? 0 : (int)x.JobPriority)
                .ThenByAscending(x => x.QueueOrder)
                .ThenByAscending(x => x.FirstAdded))
            .Subscribe()
            .DisposeWith(_subscriptions);

        // Completed Pipeline
        var completedFilter = this.WhenAnyValue(x => x.SearchText)
            .Throttle(TimeSpan.FromMilliseconds(250))
            .Select(BuildFilter);

        sharedSource
            .Filter(x => x.State == PlaylistTrackState.Completed && !x.IsClearedFromDownloadCenter)
            .Filter(completedFilter)
            .ObserveOn(RxApp.MainThreadScheduler)
            .SortAndBind(out _completedDownloads, SortExpressionComparer<UnifiedTrackViewModel>.Descending(x => x.Model.CompletedAt ?? x.Model.AddedAt))
            .Subscribe()
            .DisposeWith(_subscriptions);

        _completedDownloads.ToObservableChangeSet()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => CompletedTodayCount = _completedDownloads.Count)
            .DisposeWith(_subscriptions);

        // Failed Pipeline
        sharedSource
            .Filter(x => (x.State == PlaylistTrackState.Failed || x.State == PlaylistTrackState.Cancelled || x.State == PlaylistTrackState.Stalled) && !x.IsClearedFromDownloadCenter)
            .Filter(completedFilter)
            .ObserveOn(RxApp.MainThreadScheduler)
            .SortAndBind(out _failedDownloads, SortExpressionComparer<UnifiedTrackViewModel>.Descending(x => x.Model.CompletedAt ?? x.Model.AddedAt))
            .Subscribe()
            .DisposeWith(_subscriptions);

        _failedDownloads.ToObservableChangeSet()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => FailedCount = _failedDownloads.Count)
            .DisposeWith(_subscriptions);

        // Unfiltered metric card totals — independent of SearchText so the cards never drop counts
        // when the user types in the search box. These mirror the filtered pipelines above but skip
        // the completedFilter so they always reflect the true session totals.
        _downloadsSource.Connect()
            .AutoRefresh(x => x.State)
            .AutoRefresh(x => x.IsClearedFromDownloadCenter)
            .Filter(x => x.State == PlaylistTrackState.Completed && !x.IsClearedFromDownloadCenter)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => TotalCompletedCount = _downloadsSource.Items.Count(x =>
                x.State == PlaylistTrackState.Completed && !x.IsClearedFromDownloadCenter))
            .DisposeWith(_subscriptions);

        _downloadsSource.Connect()
            .AutoRefresh(x => x.State)
            .AutoRefresh(x => x.IsClearedFromDownloadCenter)
            .Filter(x => (x.State == PlaylistTrackState.Failed ||
                          x.State == PlaylistTrackState.Cancelled ||
                          x.State == PlaylistTrackState.Stalled) && !x.IsClearedFromDownloadCenter)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => TotalFailedCount = _downloadsSource.Items.Count(x =>
                (x.State == PlaylistTrackState.Failed ||
                 x.State == PlaylistTrackState.Cancelled ||
                 x.State == PlaylistTrackState.Stalled) && !x.IsClearedFromDownloadCenter))
            .DisposeWith(_subscriptions);

        sharedSource.Connect(); // Connect the publisher

        // Section visibility, segment counts and empty states all derive from these collections.
        Observable.Merge(
                _hubActiveRows.ToObservableChangeSet().Select(_ => System.Reactive.Unit.Default),
                _hubQueuedRows.ToObservableChangeSet().Select(_ => System.Reactive.Unit.Default),
                _hubCompletedRows.ToObservableChangeSet().Select(_ => System.Reactive.Unit.Default),
                _activeGroups.ToObservableChangeSet().Select(_ => System.Reactive.Unit.Default))
            .Subscribe(_ => RaiseViewState())
            .DisposeWith(_subscriptions);
        AttentionRows.CollectionChanged += OnViewStateCollectionChanged;
        MissingPlaylists.CollectionChanged += OnViewStateCollectionChanged;

        // Beta 2026: Peer Lane Dashboard — group downloading/searching tracks by their peer name
        sharedSource
            .Filter(x => x.IsActive && !string.IsNullOrWhiteSpace(x.PeerName))
            .Group(GetPeerLaneGroupKey)
            .Transform((IGroup<UnifiedTrackViewModel, string, string> group) => new PeerLaneViewModel(group))
            .DisposeMany()
            .SortAndBind(out _byPeerGroups,
                SortExpressionComparer<PeerLaneViewModel>.Descending(x => x.TotalSpeed))
            .Subscribe(_ =>
            {
                this.RaisePropertyChanged(nameof(IsPeerLanesAvailable));
                this.RaisePropertyChanged(nameof(IsPeerLanesVisible));
            })
            .DisposeWith(_subscriptions);

        // Subscribe to creation events ONLY (State/Progress handled by Smart Component)
        _eventBus.GetEvent<TrackAddedEvent>()
            .Subscribe(OnTrackAdded)
            .DisposeWith(_subscriptions);

        // Live Log Engine Subscription
        _eventBus.GetEvent<TrackStateChangedEvent>()
            .Subscribe(OnTrackStateChanged)
            .DisposeWith(_subscriptions);
        
        // Issue #4: Subscribe to batch track additions from imports
        _eventBus.GetEvent<BatchTracksAddedEvent>()
            .Subscribe(OnBatchTracksAdded)
            .DisposeWith(_subscriptions);
            
        // Used to catch removals (e.g. Delete command from within VM)
        _eventBus.GetEvent<TrackRemovedEvent>()
             .Subscribe(OnTrackRemoved)
             .DisposeWith(_subscriptions);

        _eventBus.GetEvent<GlobalStatusEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(ApplyGlobalStatusEvent)
            .DisposeWith(_subscriptions);

        _eventBus.GetEvent<FileIngestionQueuedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(evt =>
                ShowGlobalStatus(
                    $"Ingestion pending: {BuildIngestionDisplayName(evt.FilePath, evt.TrackUniqueHash)}",
                    isError: false,
                    autoHide: true,
                    context: "ingestion-lifecycle"))
            .DisposeWith(_subscriptions);

        _eventBus.GetEvent<FileIngestionStartedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(evt =>
                ShowGlobalStatus(
                    $"Indexing: {BuildIngestionDisplayName(evt.FilePath, evt.TrackUniqueHash)}",
                    isError: false,
                    autoHide: true,
                    context: "ingestion-lifecycle"))
            .DisposeWith(_subscriptions);

        _eventBus.GetEvent<FileIngestionCompletedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(evt =>
                ShowGlobalStatus(
                    $"Ready: {BuildIngestionDisplayName(evt.FilePath, evt.TrackUniqueHash)}",
                    isError: false,
                    autoHide: true,
                    context: "ingestion-lifecycle"))
            .DisposeWith(_subscriptions);

        _eventBus.GetEvent<FileMissingDetectedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(evt =>
                ShowGlobalStatus(
                    $"Missing file detected: {BuildIngestionDisplayName(evt.FilePath, evt.TrackUniqueHash)}",
                    isError: true,
                    autoHide: false,
                    context: "ingestion-lifecycle"))
            .DisposeWith(_subscriptions);

        // Phase 3.7 Fix: Respond to background hydration completion
        _eventBus.GetEvent<DownloadManagerHydratedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => 
            {
                Serilog.Log.Information("DownloadCenterViewModel: Received hydration signal, refreshing view...");
                InitialHydration();
            })
            .DisposeWith(_subscriptions);

        // Start global speed calculator
        StartGlobalSpeedTimer();

        RefreshHubCompletedRecentRows();

        // Playlists-with-missing panel: initial load, then refresh (throttled) whenever
        // completions land so counts stay honest.
        _ = RefreshMissingPlaylistsAsync();
        _ = RefreshUnfindableTracksAsync();
        _hubCompletedRows.ToObservableChangeSet()
            .Select(_ => System.Reactive.Unit.Default)
            // A playlist that joins the list needs its "23 of 32" too.
            .Merge(_activeGroups.ToObservableChangeSet().Where(c => c.Adds > 0).Select(_ => System.Reactive.Unit.Default))
            .Throttle(TimeSpan.FromSeconds(3))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(changes =>
            {
                var fireAndForget = RefreshMissingPlaylistsAsync();
                var fireAndForgetUnfindable = RefreshUnfindableTracksAsync();
            })
            .DisposeWith(_subscriptions);

        // Phase 3.7: Defensive Hydration - Catch up if Manager already finished while we were initializing
        if (_downloadManager.IsHydrated)
        {
            Serilog.Log.Information("DownloadCenterViewModel: Manager already hydrated, performing immediate hydration...");
            InitialHydration();
        }
        
    }

    /// <summary>
    /// The Queued section lists what starts next: tracks already waiting at a peer, then the
    /// engine's own queue, then paused ones (which it skips).
    /// </summary>
    private static readonly IComparer<DownloadRowViewModel> QueuedRowOrder = Comparer<DownloadRowViewModel>.Create((a, b) =>
    {
        static int Rank(DownloadRowViewModel r) => r.Track.State switch
        {
            PlaylistTrackState.Queued or PlaylistTrackState.WaitingForConnection => 0,
            PlaylistTrackState.Paused => 2,
            _ => 1,
        };
        var order = Rank(a).CompareTo(Rank(b));
        return order != 0 ? order : DownloadQueueOrder.Instance.Compare(a.Track.Model, b.Track.Model);
    });

    private void RefreshHubCompletedRecentRows()
    {
        HubCompletedRecentRows.Clear();
        foreach (var row in _hubCompletedRows.Take(20))
        {
            HubCompletedRecentRows.Add(row);
        }
    }

    /// <summary>
    /// Rebuilds AttentionRows from HubAttentionRows + UnfindableTracks. HubAttentionRows is
    /// already text-filtered upstream (via _textOnlyFilter on _hubRows), so only UnfindableTracks
    /// needs its own SearchText check here — this is the fix for "the search box doesn't affect
    /// Unfindable Tracks," which previously had zero SearchText awareness at all.
    /// </summary>
    private void RebuildAttentionRows()
    {
        var normalizedSearch = string.IsNullOrWhiteSpace(SearchText) ? null : StripDiacritics(SearchText);
        var unfindableFiltered = normalizedSearch == null
            ? UnfindableTracks.AsEnumerable()
            : UnfindableTracks.Where(t => StripDiacritics(t.DisplayName).Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase));

        var unfindable = unfindableFiltered.ToList();
        AttentionRows.Clear();
        // HubAttentionRows first (already sorted newest-activity-first); Unfindable rows after
        // (already sorted by playlist title, then artist, from RefreshUnfindableTracksAsync).
        foreach (var row in _hubAttentionRows) AttentionRows.Add(row);
        foreach (var row in unfindable) AttentionRows.Add(row);

        VisibleUnfindableTracks.Clear();
        foreach (var row in unfindable) VisibleUnfindableTracks.Add(row);
    }

    /// <summary>
    /// Rebuilds the "Playlists with missing tracks" panel from live DB counts
    /// (persisted PlaylistJob.MissingCount can drift, so count for real).
    /// </summary>
    public async System.Threading.Tasks.Task RefreshMissingPlaylistsAsync()
    {
        try
        {
            List<(Guid PlaylistId, int Missing, int Have, int Total)> counts;
            await using (var db = await _dbFactory.CreateDbContextAsync())
            {
                counts = (await db.PlaylistTracks
                        .AsNoTracking()
                        .GroupBy(t => t.PlaylistId)
                        .Select(g => new
                        {
                            PlaylistId = g.Key,
                            Missing = g.Count(t => t.Status == TrackStatus.Missing),
                            Have = g.Count(t => t.Status == TrackStatus.Downloaded),
                            Total = g.Count(),
                        })
                        .ToListAsync())
                    .Select(x => (x.PlaylistId, x.Missing, x.Have, x.Total))
                    .ToList();
            }

            var jobs = await _libraryService.LoadAllPlaylistJobsAsync();
            var titleById = jobs.ToDictionary(j => j.Id, j => j.SourceTitle);

            var queuedPlaylistIds = _downloadsSource.Items
                .Where(x => x.IsActive || x.IsWaiting)
                .Select(x => x.Model.SourcePlaylistId ?? x.Model.PlaylistId)
                .Where(id => id != Guid.Empty)
                .ToHashSet();

            var summaries = counts
                .Where(c => c.Missing > 0 && titleById.ContainsKey(c.PlaylistId))
                .OrderByDescending(c => c.Missing)
                .Select(c =>
                {
                    var vm = new MissingPlaylistSummaryViewModel(
                        c.PlaylistId,
                        titleById[c.PlaylistId],
                        c.Missing,
                        c.Total,
                        StartMissingPlaylistAsync);
                    vm.IsQueued = queuedPlaylistIds.Contains(c.PlaylistId);
                    return vm;
                })
                .ToList();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                MissingPlaylists.Clear();
                foreach (var summary in summaries)
                {
                    MissingPlaylists.Add(summary);
                }

                // With nothing else on the page, open the list instead of hiding it behind a button. Once: folding it is the user's.
                if (!_missingPlaylistsOffered && IsIdleHintVisible)
                    IsMissingPlaylistsExpanded = true;
                _missingPlaylistsOffered |= MissingPlaylists.Count > 0;

                var countsById = counts.ToDictionary(c => c.PlaylistId);
                foreach (var group in _activeGroups)
                    if (group.GroupKey is { } id && countsById.TryGetValue(id, out var c))
                        group.SetPlaylistCounts(c.Have, c.Total);
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to refresh missing-playlists panel");
        }
    }

    /// <summary>
    /// Queues every Missing track of the given playlist — same path as the Library page's
    /// "Download Missing" context-menu action, now reachable directly from the Download Center.
    /// </summary>
    private async System.Threading.Tasks.Task StartMissingPlaylistAsync(MissingPlaylistSummaryViewModel playlist, PlaylistPriority priority)
    {
        // Set before either await below: SetJobPriorityAsync and LoadPlaylistTracksAsync are both
        // full DB round-trips, so without this the row gives zero visual feedback for the whole
        // duration and a click reads as not having registered at all.
        playlist.IsStarting = true;
        ShowGlobalStatus($"Looking up missing tracks in \"{playlist.Title}\"...", isError: false, autoHide: true, context: "missing-playlists");

        try
        {
            await _downloadManager.SetJobPriorityAsync(playlist.PlaylistId, priority);

            var tracks = await _libraryService.LoadPlaylistTracksAsync(playlist.PlaylistId);
            var missing = tracks
                .Where(t => t.Status != TrackStatus.Downloaded && t.Status != TrackStatus.OnHold)
                .ToList();

            if (missing.Count == 0)
            {
                ShowGlobalStatus($"All tracks in \"{playlist.Title}\" are already downloaded or on hold.", isError: false, autoHide: true, context: "missing-playlists");
                return;
            }

            foreach (var t in missing)
            {
                // Track-level Priority 0 = explicit user action — bypasses lazy-buffer size gate.
                t.Priority = 0;
                if (string.IsNullOrEmpty(t.SourcePlaylistName))
                {
                    t.SourcePlaylistName = playlist.Title;
                    t.SourcePlaylistId = playlist.PlaylistId;
                }
            }

            _downloadManager.QueueTracks(missing);

            var priorityLabel = priority == PlaylistPriority.Normal ? string.Empty : $" [{priority}]";
            ShowGlobalStatus($"Queued {CountFormat.Of(missing.Count, "missing track", "missing tracks")} from \"{playlist.Title}\"{priorityLabel}.", isError: false, autoHide: true, context: "missing-playlists");

            playlist.IsQueued = true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to start missing downloads for playlist {Playlist}", playlist.Title);
            ShowGlobalStatus($"Failed to queue \"{playlist.Title}\": {ex.Message}", isError: true, autoHide: false, context: "missing-playlists");
        }
        finally
        {
            playlist.IsStarting = false;
        }
    }

    /// <summary>
    /// Rebuilds the "Unfindable Tracks" panel — every track GhostAcquisitionOrchestrator gave up
    /// on (TrackStatus.OnHold) plus its source playlist name, same live-DB-count approach as
    /// <see cref="RefreshMissingPlaylistsAsync"/>.
    /// </summary>
    public async System.Threading.Tasks.Task RefreshUnfindableTracksAsync()
    {
        try
        {
            List<(Guid Id, Guid PlaylistId, string Artist, string Title, int SearchRetryCount)> rows;
            await using (var db = await _dbFactory.CreateDbContextAsync())
            {
                rows = (await db.PlaylistTracks
                        .AsNoTracking()
                        .Where(t => t.Status == TrackStatus.OnHold)
                        .Select(t => new { t.Id, t.PlaylistId, t.Artist, t.Title, t.SearchRetryCount })
                        .ToListAsync())
                    .Select(x => (x.Id, x.PlaylistId, x.Artist, x.Title, x.SearchRetryCount))
                    .ToList();
            }

            var jobs = await _libraryService.LoadAllPlaylistJobsAsync();
            var titleById = jobs.ToDictionary(j => j.Id, j => j.SourceTitle);

            var items = rows
                .Where(r => titleById.ContainsKey(r.PlaylistId))
                .OrderBy(r => titleById[r.PlaylistId])
                .ThenBy(r => r.Artist)
                .Select(r => new UnfindableTrackViewModel(
                    r.Id,
                    r.PlaylistId,
                    r.Artist,
                    r.Title,
                    titleById[r.PlaylistId],
                    r.SearchRetryCount,
                    RetryUnfindableTrackAsync))
                .ToList();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                UnfindableTracks.Clear();
                foreach (var item in items)
                {
                    UnfindableTracks.Add(item);
                }
                RebuildAttentionRows();
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to refresh unfindable-tracks panel");
        }
    }

    /// <summary>
    /// Resets an OnHold track back to Missing with a clean retry count so the next idle sweep (or
    /// a manual "Download Missing") reconsiders it — otherwise OnHold is a one-way trip.
    /// </summary>
    private async System.Threading.Tasks.Task RetryUnfindableTrackAsync(UnfindableTrackViewModel track)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            var entity = await db.PlaylistTracks.FirstOrDefaultAsync(t => t.Id == track.PlaylistTrackId);
            if (entity == null)
            {
                ShowGlobalStatus($"\"{track.DisplayName}\" no longer exists.", isError: true, autoHide: true, context: "unfindable-tracks");
                return;
            }

            entity.Status = TrackStatus.Missing;
            entity.SearchRetryCount = 0;
            await db.SaveChangesAsync();

            // The DB flip alone doesn't touch this track's live in-memory DownloadContext — if it
            // was already hydrated this session (OnHold hydrates into Paused), it would otherwise
            // sit inert until the next app restart despite the UI saying "will be retried."
            if (!string.IsNullOrEmpty(entity.TrackUniqueHash))
                await _downloadManager.ResumeTrackAsync(entity.TrackUniqueHash);

            UnfindableTracks.Remove(track);
            ShowGlobalStatus($"\"{track.DisplayName}\" will be retried.", isError: false, autoHide: true, context: "unfindable-tracks");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to retry unfindable track {Track}", track.DisplayName);
            ShowGlobalStatus($"Failed to retry \"{track.DisplayName}\": {ex.Message}", isError: true, autoHide: false, context: "unfindable-tracks");
        }
    }

    private void ApplyDownloadProfile(string mode)
    {
        _isApplyingDownloadProfile = true;
        try
        {
            var kind = string.Equals(mode, "Stricter", StringComparison.OrdinalIgnoreCase)
                ? SearchQualityProfileKind.Stricter
                : string.Equals(mode, "Strict", StringComparison.OrdinalIgnoreCase)
                    ? SearchQualityProfileKind.Strict
                    : SearchQualityProfileKind.NonStrict;

            SearchQualityProfiles.Apply(_config, kind);

            this.RaisePropertyChanged(nameof(DownloadProfileNonStrict));
            this.RaisePropertyChanged(nameof(DownloadProfileStrict));
            this.RaisePropertyChanged(nameof(DownloadProfileStricter));
            this.RaisePropertyChanged(nameof(DownloadProfileModeText));

            _eventBus.Publish(new GlobalStatusEvent($"Quality profile applied: {DownloadProfileModeText}", IsActive: true, IsError: false));
        }
        finally
        {
            _isApplyingDownloadProfile = false;
        }
    }

    private bool IsNonStrictActive() =>
        SearchQualityProfiles.Detect(_config) == SearchQualityProfileKind.NonStrict;

    private bool IsStrictActive() =>
        SearchQualityProfiles.Detect(_config) == SearchQualityProfileKind.Strict;

    private bool IsStricterActive() =>
        SearchQualityProfiles.Detect(_config) == SearchQualityProfileKind.Stricter;

    private static HashSet<string> NormalizeFormats(List<string>? formats)
    {
        return (formats ?? new List<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToLowerInvariant())
            .ToHashSet();
    }

    private static string GetPeerLaneGroupKey(UnifiedTrackViewModel track)
    {
        return string.IsNullOrWhiteSpace(track.PeerName)
            ? string.Empty
            : track.PeerName.Trim();
    }

    public static bool ShouldAutoDismissGlobalStatus(GlobalStatusEvent evt)
    {
        return evt.IsActive
            && !evt.IsError
            && !string.IsNullOrWhiteSpace(evt.Message)
            && evt.Message.Contains("profile", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyGlobalStatusEvent(GlobalStatusEvent evt)
    {
        if (!evt.IsActive || string.IsNullOrWhiteSpace(evt.Message))
        {
            ClearGlobalStatus();
            return;
        }

        ShowGlobalStatus(evt.Message, evt.IsError, ShouldAutoDismissGlobalStatus(evt), evt.IsError ? "global-error" : "global-info");
    }

    private void ShowGlobalStatus(string message, bool isError, bool autoHide, string context)
    {
        _statusBannerTimer?.Stop();
        _globalStatusContext = context;
        GlobalStatusMessage = message;
        IsGlobalStatusError = isError;
        IsGlobalStatusVisible = true;

        if (!autoHide)
        {
            return;
        }

        _statusBannerTimer ??= new DispatcherTimer();
        _statusBannerTimer.Interval = TimeSpan.FromSeconds(3);
        _statusBannerTimer.Tick -= OnStatusBannerTimerTick;
        _statusBannerTimer.Tick += OnStatusBannerTimerTick;
        _statusBannerTimer.Start();
    }

    private void OnStatusBannerTimerTick(object? sender, EventArgs e)
    {
        ClearGlobalStatus();
    }

    private void ClearGlobalStatus(string? context = null)
    {
        if (!string.IsNullOrWhiteSpace(context)
            && !string.Equals(_globalStatusContext, context, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _statusBannerTimer?.Stop();
        GlobalStatusMessage = null;
        IsGlobalStatusVisible = false;
        IsGlobalStatusError = false;
        _globalStatusContext = null;
    }

    private Func<UnifiedTrackViewModel, bool> BuildFilter(string searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText)) return _ => true;

        // Accent-insensitive: typing "beyonce" must still find "Beyoncé" — the track/artist
        // names routinely carry diacritics that a user's search text won't reproduce.
        var normalizedSearch = StripDiacritics(searchText);

        return vm => StripDiacritics(vm.TrackTitle).Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase) ||
                     StripDiacritics(vm.ArtistName).Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase);
    }

    internal static string StripDiacritics(string text)
    {
        var normalized = text.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString().Normalize(System.Text.NormalizationForm.FormC);
    }

    internal static string BuildIngestionDisplayName(string? filePath, string? fallbackHash)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            return System.IO.Path.GetFileName(filePath);
        }

        return string.IsNullOrWhiteSpace(fallbackHash) ? "unknown track" : fallbackHash;
    }

    private void InitialHydration()
    {
        // BatchTracksAddedEvent normally delivers these rows before the hydration-complete signal.
        // Only catch up rows that were actually missed; replacing every existing row would create a
        // second set of view models, event subscriptions and timers for the same restored tracks.
        var knownTrackIds = _downloadsSource.Items.Select(x => x.Model.Id).ToHashSet();
        var missingDownloads = _downloadManager.GetAllDownloads()
            .Where(x => !knownTrackIds.Contains(x.Model.Id))
            .Select(x => (x.Model, (PlaylistTrackState?)x.State))
            .ToList();

        if (missingDownloads.Count > 0)
            OnBatchTracksAdded(new BatchTracksAddedEvent(missingDownloads));
    }
    
    private void OnTrackAdded(TrackAddedEvent e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _downloadsSource.AddOrUpdate(CreateTrackViewModel(e.TrackModel, e.InitialState));
        });
    }
    
    /// <summary>
    /// Issue #4: Batch handler for bulk track additions from imports or hydration.
    /// Processes all tracks in one UI update cycle to prevent freeze during large imports.
    /// </summary>
    private void OnBatchTracksAdded(BatchTracksAddedEvent e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var viewModels = e.Tracks
                .Select(x => CreateTrackViewModel(x.Track, x.InitialState))
                .ToList();

            // One cache transaction means one changeset for every downstream DynamicData pipeline,
            // rather than replaying all filters, projections, groups and sorts once per track.
            _downloadsSource.Edit(updater => updater.AddOrUpdate(viewModels));
        });
    }

    private UnifiedTrackViewModel CreateTrackViewModel(PlaylistTrack track, PlaylistTrackState? initialState)
    {
        var viewModel = new UnifiedTrackViewModel(track, _downloadManager, _eventBus, _artworkCache, _libraryService, _databaseService, _config, _dbFactory);

        viewModel.WhenAnyValue(x => x.IsSelected)
            .Subscribe(selected =>
            {
                if (selected)
                {
                    if (!SelectedItems.Contains(viewModel)) SelectedItems.Add(viewModel);
                }
                else
                {
                    SelectedItems.Remove(viewModel);
                }
            })
            .DisposeWith(_subscriptions); // Note: Should ideally attach to VM lifetime, but Global subscriptions are fine for now.

        if (initialState.HasValue)
            viewModel.State = initialState.Value;

        return viewModel;
    }
    
    // New: Handle global removal
    private void OnTrackRemoved(TrackRemovedEvent e)
    {
         Dispatcher.UIThread.Post(() =>
        {
            _downloadsSource.Remove(e.TrackGlobalId);
        });
    }
    
    private void StartGlobalSpeedTimer()
    {
        // A plain clock rather than "after a progress event": when the last download ends there are
        // no more progress events, and the total stayed at its last value.
        _uiBatchTimer?.Stop();
        _uiBatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiBatchTimer.Tick += (_, _) => RefreshGlobalSpeed();

        _uiBatchTimer.Start();
    }

    /// <summary>
    /// Snapshot for the tray tooltip and the Windows taskbar progress bar (Services/Shell). UI
    /// thread only, like every other read of these collections. "Failed" counts real failures and
    /// stalls still listed in the Download Center — user cancellations are not something that
    /// needs attention, so they don't turn the taskbar red.
    /// </summary>
    public SLSKDONET.Services.Shell.ShellDownloadState GetShellDownloadState()
    {
        double progressSum = 0;
        int transferring = 0;
        foreach (var d in _activeDownloads)
        {
            if (d.State != PlaylistTrackState.Downloading) continue;
            transferring++;
            progressSum += Math.Clamp(d.Progress, 0, 100) / 100.0;
        }

        int failed = 0;
        foreach (var d in _downloadsSource.Items)
        {
            if ((d.State == PlaylistTrackState.Failed || d.State == PlaylistTrackState.Stalled) && !d.IsClearedFromDownloadCenter)
                failed++;
        }

        var running = IsEngineRunning;
        var toggle = running ? ToggleEnginePauseCommand : StartEngineCommand;
        return new SLSKDONET.Services.Shell.ShellDownloadState(
            Downloading: DownloadingCount,
            Searching: SearchingCount,
            Queued: QueuedCount,
            Failed: failed,
            EngineRunning: running,
            EnginePaused: IsEnginePaused,
            Progress: transferring == 0 ? 0 : progressSum / transferring,
            CanToggleEngine: toggle.CanExecute(null));
    }

    internal void RefreshGlobalSpeed()
    {
        try
        {
            var totalSpeedBytes = _activeDownloads
                .Where(d => d.State == PlaylistTrackState.Downloading)
                .Sum(d => d.CurrentSpeedBytes);

            GlobalSpeed = NumFormat.Speed(totalSpeedBytes);
            Overview.Tick(totalSpeedBytes);
            Overview.Update(DownloadingCount, _downloadManager.CurrentDownloadLimit, SearchingCount, _activeDownloads.Count(d => d.IsSearching && d.SearchSent), RemoteQueuedCount,
                Math.Max(0, QueuedCount - RemoteQueuedCount), IsEngineHealthy, DateTime.UtcNow, TotalFailedCount + UnfindableTracks.Count);

            foreach (var lane in _byPeerGroups)
                lane.Share = totalSpeedBytes <= 0 ? 0 : Math.Clamp(lane.TotalSpeed / totalSpeedBytes, 0, 1);
        }
        catch (Exception ex)
        {
            // Runs every second on the UI thread — a transient race over
            // _activeDownloads during add/remove must not crash the whole app.
            Serilog.Log.Warning(ex, "DownloadCenterViewModel: RefreshGlobalSpeed failed — skipping tick");
        }
    }
    
    private async Task PauseAll()
    {
        await _downloadManager.PauseAllAsync();
    }

    private void OnTrackStateChanged(TrackStateChangedEvent e)
    {
        string artist = "Unknown Artist";
        string title = "Unknown Title";
        
        var trackVm = _downloadsSource.Items.FirstOrDefault(x => x.GlobalId == e.TrackGlobalId);
        if (trackVm != null)
        {
            artist = trackVm.ArtistName;
            title = trackVm.TrackTitle;
        }
        
        Dispatcher.UIThread.Post(() => RecordInSession(e, trackVm));

        string level = "INFO";
        string stage = "ENGINE";
        string message = "";
        
        switch (e.State)
        {
            case PlaylistTrackState.Searching:
                level = "INFO";
                stage = "SEARCH";
                message = $"Started searching for '{artist} - {title}'";
                break;
            case PlaylistTrackState.Downloading:
                level = "INFO";
                stage = "DOWNLOAD";
                message = $"Downloading '{artist} - {title}'" + (!string.IsNullOrEmpty(e.PeerName) ? $" from peer '{e.PeerName}'" : "");
                break;
            case PlaylistTrackState.Completed:
                level = "SUCCESS";
                stage = "ENGINE";
                message = $"Successfully downloaded '{artist} - {title}'";
                break;
            case PlaylistTrackState.Failed:
                level = "ERROR";
                stage = "ENGINE";
                message = $"Failed to download '{artist} - {title}'" + (!string.IsNullOrEmpty(e.Error) ? $": {e.Error}" : "");
                break;
            case PlaylistTrackState.Cancelled:
                level = "WARN";
                stage = "ENGINE";
                message = $"Cancelled download for '{artist} - {title}'";
                break;
            default:
                return;
        }
        
        Dispatcher.UIThread.Post(() =>
        {
            lock (_logsLock)
            {
                if (EngineLogs.LastOrDefault()?.Message == message) return;
                
                EngineLogs.Add(new EngineLogEntry
                {
                    Timestamp = DateTime.Now,
                    Level = level,
                    Stage = stage,
                    Message = message
                });
                
                if (EngineLogs.Count > 1000)
                    EngineLogs.RemoveAt(0);
                
                this.RaisePropertyChanged(nameof(EngineLogCount));
            }
        });
    }

    private void RecordInSession(TrackStateChangedEvent e, UnifiedTrackViewModel? track)
    {
        switch (e.State)
        {
            // "Already in the library, reused" is not a download.
            case PlaylistTrackState.Completed when !e.WasAlreadyPresent:
                Overview.Session.Completed(e.TrackGlobalId, track?.TotalBytes ?? 0, DateTime.UtcNow);
                break;
            case PlaylistTrackState.Failed:
                Overview.Session.Failed(e.TrackGlobalId);
                break;
            case PlaylistTrackState.Pending or PlaylistTrackState.Searching:
                Overview.Session.Restarted(e.TrackGlobalId);
                break;
        }
    }

    private void ExecuteCancelAllActive()
    {
        var targets = _downloadsSource.Items
            .Where(x => x.State == PlaylistTrackState.Searching || x.State == PlaylistTrackState.Downloading)
            .ToList();
        foreach (var track in targets)
        {
            _downloadManager.CancelTrack(track.GlobalId);
        }
        Notify(targets.Count > 0 ? $"Cancelled {CountFormat.Of(targets.Count, "active download", "active downloads")}" : "Nothing is downloading",
            targets.Count > 0 ? NotificationType.Success : NotificationType.Information);
    }

    private void OnViewStateCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => RaiseViewState();

    private void Notify(string message, NotificationType type)
        => _notificationService?.Show("Downloads", message, type, TimeSpan.FromSeconds(3));

    private void ClearSelection()
    {
        // Unticking each row is what removes it from SelectedItems (see the IsSelected subscription).
        foreach (var item in SelectedItems.ToList())
            item.IsSelected = false;
        SelectedItems.Clear();
        HasSelection = false;
    }

    private void FinishBulkAction(int affected, Func<int, string> formatSuccess, string zeroMessage)
    {
        Notify(affected > 0 ? formatSuccess(affected) : zeroMessage,
            affected > 0 ? NotificationType.Success : NotificationType.Information);
        ClearSelection();
    }

    /// <summary>
    /// Soft-clears tracks from the Download Center (files stay on disk) and persists the flag.
    /// Reports what actually happened: a partial failure is an error toast, not a success.
    /// </summary>
    private async Task SoftClearAsync(List<UnifiedTrackViewModel> items, Func<int, string> formatSuccess, string zeroMessage)
    {
        if (items.Count == 0)
        {
            Notify(zeroMessage, NotificationType.Information);
            return;
        }

        var failed = 0;
        foreach (var item in items)
        {
            item.IsClearedFromDownloadCenter = true;
            item.Model.IsClearedFromDownloadCenter = true;
            try
            {
                await _libraryService.UpdatePlaylistTrackAsync(item.Model);
            }
            catch (Exception ex)
            {
                failed++;
                Serilog.Log.Warning(ex, "Download Center: failed to persist soft-clear for {Track}", item.TrackTitle);
            }
        }

        if (failed > 0)
            Notify($"Cleared {items.Count - failed} of {items.Count}; {failed} will reappear after restart (see log)", NotificationType.Error);
        else
            Notify(formatSuccess(items.Count), NotificationType.Success);
    }

    /// <summary>Row "Remove from list": cancels an in-flight download, then soft-clears it.</summary>
    private async Task RemoveRowAsync(DownloadRowViewModel row)
    {
        var track = row.Track;
        if (!track.IsCompleted && !track.IsFailed)
            _downloadManager.CancelTrack(track.GlobalId);

        if (ReferenceEquals(SelectedHubRow, row))
            SelectedHubRow = null;

        track.IsClearedFromDownloadCenter = true;
        track.Model.IsClearedFromDownloadCenter = true;
        try
        {
            await _libraryService.UpdatePlaylistTrackAsync(track.Model);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Download Center: failed to persist removal of {Track}", track.TrackTitle);
            Notify($"Removed {track.TrackTitle} for this session only; saving failed (see log)", NotificationType.Error);
        }
    }

    private async Task ExecuteResetDownloadCenterAsync()
    {
        bool confirm = await _dialogService.ConfirmAsync(
            "Reset downloads",
            "Are you sure you want to cancel all active downloads and clear the whole download history? Your library stays as it is.",
            "Yes", "No");
            
        if (!confirm) return;

        var activeTracks = _downloadsSource.Items
            .Where(x => x.State == PlaylistTrackState.Searching || x.State == PlaylistTrackState.Downloading || x.State == PlaylistTrackState.Pending || x.State == PlaylistTrackState.Queued)
            .ToList();

        foreach (var track in activeTracks)
        {
            _downloadManager.CancelTrack(track.GlobalId);
        }

        await Task.Delay(250);

        var allTracks = _downloadsSource.Items.ToList();
        foreach (var track in allTracks)
        {
            track.IsClearedFromDownloadCenter = true;
            track.Model.IsClearedFromDownloadCenter = true;
            await _libraryService.UpdatePlaylistTrackAsync(track.Model);
        }

        Dispatcher.UIThread.Post(() =>
        {
            lock (_logsLock)
            {
                EngineLogs.Clear();
                this.RaisePropertyChanged(nameof(EngineLogCount));
            }
        });

        ShowGlobalStatus("Downloads have been reset.", isError: false, autoHide: true, context: "reset");
    }
    
    public void Dispose()
    {
        AttentionRows.CollectionChanged -= OnViewStateCollectionChanged;
        MissingPlaylists.CollectionChanged -= OnViewStateCollectionChanged;
        _uiBatchTimer?.Stop();
        _statusBannerTimer?.Stop();
        _subscriptions.Dispose();
        _downloadsSource.Dispose();
    }
}

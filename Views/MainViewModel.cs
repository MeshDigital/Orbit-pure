using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Reactive.Disposables;
using Microsoft.Extensions.DependencyInjection; // Added for GetRequiredService
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using Avalonia.Threading;
using Avalonia.Controls;
using System.Collections.Generic; // Added this using directive
using SLSKDONET.Models;
using System.Reactive.Linq;
using ReactiveUI;
using SLSKDONET.Utils;

namespace SLSKDONET.Views;

/// <summary>
/// Main window ViewModel - coordinates navigation and global app state.
/// Delegates responsibilities to specialized child ViewModels.
/// </summary>
public partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly CompositeDisposable _disposables = new();
    private bool _isDisposed;

    private readonly ILogger<MainViewModel> _logger;
    private readonly AppConfig _config;
    private readonly ConfigManager _configManager;
    private readonly ISoulseekAdapter _soulseek;
    private readonly ISoulseekCredentialService _credentialService;
    private readonly INavigationService _navigationService;
    private readonly IEventBus _eventBus;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly SLSKDONET.ViewModels.Sets.SetsViewModel? _setsViewModel;
    private readonly DownloadManager _downloadManager;
    private readonly ISpotifyMetadataService _spotifyMetadata;
    private readonly SpotifyAuthService _spotifyAuth;
    private readonly IFileInteractionService _fileInteractionService;
    private readonly NativeDependencyHealthService _dependencyHealthService; // Phase 10.5
    private readonly IDialogService _dialogService;
    private readonly ILibraryService _libraryService;
    private readonly GlobalHotkeyService _globalHotkeyService;
    private readonly FlowBuilderViewModel _flowBuilderViewModel;
    private readonly SLSKDONET.ViewModels.Workstation.WorkstationViewModel? _workstation;
    private readonly SLSKDONET.ViewModels.EditLab.EditLabViewModel? _editLabViewModel;
    private readonly SLSKDONET.ViewModels.CueForgeViewModel? _cueForgeViewModel;

    // Child ViewModels
    public PlayerViewModel PlayerViewModel { get; }
    public PerformanceTracker PerfTracker { get; }
    public LibraryViewModel LibraryViewModel { get; }
    public SidebarViewModel Sidebar { get; }
    private readonly IRightPanelService _rightPanelService;
    public SearchViewModel SearchViewModel { get; }
    public ConnectionViewModel ConnectionViewModel { get; }
    public SettingsViewModel SettingsViewModel { get; }
    /// <summary>First-run setup wizard and quick tour (null only in tests that build the shell by hand).</summary>
    public SLSKDONET.ViewModels.Setup.SetupShellViewModel? Setup { get; }

    /// <summary>The Library Maintenance wizard overlay (null only in tests).</summary>
    public SLSKDONET.ViewModels.Maintenance.MaintenanceShellViewModel? Maintenance { get; }

    /// <summary>The folder import sheet / top-bar chip (Library folders, Settings and setup "Scan now").</summary>
    public SLSKDONET.ViewModels.LibraryImportViewModel? Import { get; }

    /// <summary>The one background-activity chip (import, analysis, enrichment, loudness).</summary>
    public SLSKDONET.ViewModels.Activity.BackgroundActivityHubViewModel? Activity { get; }
    public HomeViewModel HomeViewModel { get; }
    public TimelineViewModel TimelineViewModel { get; }
    public StatusBarViewModel StatusBar { get; }
    /// <summary>The title bar's one status dot: Soulseek, Spotify and sharing together.</summary>
    public SLSKDONET.ViewModels.Shell.ConnectionSummaryViewModel Connections { get; }
    /// <summary>The title bar's search (Ctrl+K): library, Soulseek and commands.</summary>
    public SLSKDONET.ViewModels.Shell.CommandSearchViewModel CommandSearch { get; }
    // Phase 24: Stem Workspace
    
    // Operation Glass Console: Unified Intelligence Center
    // Operation Glass Console: Unified Intelligence Center


    public event PropertyChangedEventHandler? PropertyChanged;

    // Navigation state
    private object? _currentPage;
    public object? CurrentPage
    {
        get => _currentPage;
        set => SetProperty(ref _currentPage, value);
    }
    
    private PageType _currentPageType;
    public PageType CurrentPageType
    {
        get => _currentPageType;
        set
        {
            if (SetProperty(ref _currentPageType, value))
            {
                RememberPageGroup(value);
                RaiseNavigationStateProperties();
            }
        }
    }
    
    // ... (StatusText property omitted for brevity, keeping existing) ...

    // ... (UI State properties omitted for brevity, keeping existing) ...

    public MainViewModel(
        ILogger<MainViewModel> logger,
        AppConfig config,
        ConfigManager configManager,
        ISoulseekAdapter soulseek,
        ISoulseekCredentialService credentialService,
        INavigationService navigationService,
        PlayerViewModel playerViewModel,
        LibraryViewModel libraryViewModel,
        SearchViewModel searchViewModel,
        ConnectionViewModel connectionViewModel,
        SettingsViewModel settingsViewModel,
        HomeViewModel homeViewModel,
        TimelineViewModel timelineViewModel,
        DownloadManager downloadManager,
        ISpotifyMetadataService spotifyMetadata,
        SpotifyAuthService spotifyAuth,
        IFileInteractionService fileInteractionService,
        IEventBus eventBus,
        IDbContextFactory<AppDbContext> dbFactory,
        NativeDependencyHealthService dependencyHealthService,
        IDialogService dialogService,
        ILibraryService libraryService,
        GlobalHotkeyService globalHotkeyService,
        SidebarViewModel sidebarViewModel,
        IRightPanelService rightPanelService,
        PerformanceTracker perfTracker,
        FlowBuilderViewModel flowBuilderViewModel,
        SLSKDONET.ViewModels.Setup.SetupShellViewModel? setup = null,
        SLSKDONET.ViewModels.LibraryImportViewModel? import = null,
        SLSKDONET.ViewModels.Activity.BackgroundActivityHubViewModel? activity = null,
        SLSKDONET.ViewModels.Workstation.WorkstationViewModel? workstation = null,
        SLSKDONET.ViewModels.Sets.SetsViewModel? sets = null,
        SLSKDONET.ViewModels.Maintenance.MaintenanceShellViewModel? maintenance = null,
        SLSKDONET.Services.AudioAnalysis.IPlaylistPrepCoordinator? playlistPrepCoordinator = null,
        SLSKDONET.ViewModels.EditLab.EditLabViewModel? editLab = null,
        SLSKDONET.ViewModels.CueForgeViewModel? cueForge = null)

    {
        _setsViewModel = sets;
        _playlistPrepCoordinator = playlistPrepCoordinator;
        _editLabViewModel = editLab;
        _cueForgeViewModel = cueForge;
        _logger = logger;
        _config = config;
        _configManager = configManager;
        _soulseek = soulseek;
        _credentialService = credentialService;
        _navigationService = navigationService;
        _fileInteractionService = fileInteractionService;
        _dependencyHealthService = dependencyHealthService; // Phase 10.5
        
        // Assign missing fields
        _eventBus = eventBus;
        _dbFactory = dbFactory;
        _downloadManager = downloadManager;
        _spotifyMetadata = spotifyMetadata;
        _spotifyAuth = spotifyAuth;
        _dialogService = dialogService;
        _libraryService = libraryService;
        _globalHotkeyService = globalHotkeyService;
        _flowBuilderViewModel = flowBuilderViewModel;

        Sidebar = sidebarViewModel;
        Setup = setup;
        Import = import;
        Activity = activity;
        Maintenance = maintenance;
        _workstation = workstation;
        _rightPanelService = rightPanelService;
        PerfTracker = perfTracker;

        PlayerViewModel = playerViewModel;
        LibraryViewModel = libraryViewModel;
        SearchViewModel = searchViewModel;
        ConnectionViewModel = connectionViewModel;
        SettingsViewModel = settingsViewModel;
        HomeViewModel = homeViewModel;
        TimelineViewModel = timelineViewModel;
        StatusBar = new StatusBarViewModel(eventBus, _dependencyHealthService);
        Connections = new SLSKDONET.ViewModels.Shell.ConnectionSummaryViewModel(ConnectionViewModel, StatusBar);
        
        // Setup Global Shell Fallbacks
        _rightPanelService.SetFallback(PlayerViewModel, "NOW PLAYING", "");
        PlayerViewModel.PropertyChanged += OnPlayerViewModelPropertyChanged;
        if (PlayerViewModel.Lyrics is { } lyrics) lyrics.PropertyChanged += OnLyricsPropertyChanged;
        
        // Listen to Global Shell Context Calls
        _disposables.Add(ReactiveUI.MessageBus.Current.Listen<SLSKDONET.Events.OpenInspectorEvent>()
            .Subscribe(evt =>
            {
                var source = NormalizeInspectorOpenSource(evt.Source);

                if (!ShouldApplyInspectorPayload(evt.ViewModel))
                {
                    _logger.LogInformation("Inspector open ignored because payload was null on page {PageType}", CurrentPageType);
                    return;
                }

                if (!ShouldApplyInspectorOpenForCurrentPage(source, CurrentPageType))
                {
                    _logger.LogInformation("Inspector open ignored as stale source {Source} on page {PageType}", source, CurrentPageType);
                    return;
                }

                _logger.LogInformation("Inspector open requested from {Source} ({Title})", source, evt.Title);
                _rightPanelService.OpenPanel(evt.ViewModel, evt.Title, evt.Icon);
            }));

        _disposables.Add(ReactiveUI.MessageBus.Current.Listen<SLSKDONET.Events.CloseInspectorEvent>()
            .Subscribe(_ =>
            {
                _rightPanelService.ClosePanel();
            }));

        _disposables.Add(_rightPanelService
            .WhenAnyValue(service => service.IsPanelOpen)
            .Subscribe(isOpen =>
            {
                OnPropertyChanged(nameof(IsGlobalSidebarOpen));
            }));

        // The Workstation is retired (its jobs live in Cue Forge, Transitions and Edit Lab): stem
        // requests open Edit Lab with the track loaded and start separation; prep requests open Cue Forge.
        _disposables.Add(_eventBus.GetEvent<OpenStemWorkspaceRequestEvent>()
            .Subscribe(evt => _ = HandleOpenStemWorkspaceRequestAsync(evt)));

        _disposables.Add(_eventBus.GetEvent<OpenConversationRequestedEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => HandleOpenConversationRequested(evt))));

        _disposables.Add(_eventBus.GetEvent<OpenFlowBuilderForPlaylistEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => HandleOpenFlowBuilderForPlaylist(evt))));

        _disposables.Add(_eventBus.GetEvent<OpenLibraryForPlaylistEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => HandleOpenLibraryForPlaylist(evt))));

        _disposables.Add(_eventBus.GetEvent<OpenPlaylistInLibraryEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => HandleOpenPlaylistInLibrary(evt))));

        _disposables.Add(_eventBus.GetEvent<SLSKDONET.Services.AudioAnalysis.PlaylistPrepStatusChangedEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => ApplyPlaylistPrepStatus(evt))));

        CancelPlaylistPrepCommand = new RelayCommand(() => _playlistPrepCoordinator?.Cancel());

        // Initialize commands
        NavigateHomeCommand = new RelayCommand(NavigateToHome); // Phase 6D
        NavigateSearchCommand = new RelayCommand(NavigateToSearch);
        NavigateLibraryCommand = new RelayCommand(NavigateToLibrary);
        NavigateProjectsCommand = new RelayCommand(NavigateToProjects);
        NavigatePlayerCommand = new RelayCommand(NavigateToPlayer);
        NavigateSettingsCommand = new RelayCommand(NavigateToSettings);
        NavigateImportCommand = new RelayCommand(NavigateToImport); // Phase 6D
        NavigateAnalysisCommand = new RelayCommand(NavigateToAnalysis);
        NavigateIntakeCommand = new RelayCommand(() => _navigationService.NavigateTo("Intake"));
        NavigateVaultCommand = new RelayCommand(() => _navigationService.NavigateTo("Vault"));
        NavigateStatisticsCommand = new RelayCommand(() => _navigationService.NavigateTo("Statistics"));
        NavigateEditLabCommand = new RelayCommand(NavigateToEditLab);
        NavigateCueForgeCommand = new RelayCommand(NavigateToCueForge);
        NavigateUsersCommand = new RelayCommand(NavigateToUsers);
        NavigateFlowBuilderCommand = new RelayCommand(NavigateToFlowBuilder);
        NavigateSetsCommand = new RelayCommand(() => _navigationService.NavigateTo("Sets"));
        NavigateGetMusicCommand = new RelayCommand(() => _navigationService.NavigateTo(_lastGetMusicPage.ToString()));
        NavigateLabsCommand = new RelayCommand(() => _navigationService.NavigateTo(_lastLabsPage.ToString()));
        PlayPauseCommand = new RelayCommand(() => PlayerViewModel.TogglePlayPauseCommand.Execute(null));
        FocusSearchCommand = new RelayCommand(FocusSearch);
        // Wide -> Rail -> Hidden -> Wide. Each state's width transition is
        // handled by the IsNavigationMini/IsNavigationCollapsed setters themselves, so this just
        // walks the flag cycle.
        ToggleNavigationCommand = new RelayCommand(() =>
        {
            if (!IsNavigationMini && !IsNavigationCollapsed)
            {
                IsNavigationMini = true;
            }
            else if (IsNavigationMini)
            {
                IsNavigationCollapsed = true;
            }
            else
            {
                IsNavigationCollapsed = false;
                IsNavigationMini = false;
            }
            SaveNavMenuWidth();
        });
        TogglePlayerCommand = new RelayCommand(() =>
        {
            if (PlayerViewModel.HasCurrentTrack)
            {
                PlayerViewModel.IsPlayerVisible = !PlayerViewModel.IsPlayerVisible;
                return;
            }

            PlayerViewModel.OpenPlayerViewCommand.Execute(null);
        });
        ZoomInCommand = new RelayCommand(ZoomIn);
        ZoomOutCommand = new RelayCommand(ZoomOut);
        
        // Phase 24: Stem Workspace Toggle
        
        // Operation Glass Console Toggles
        ToggleZenModeCommand = new RelayCommand(ToggleZenMode);
        ToggleTopBarCommand = new RelayCommand(() => IsTopCommandBarVisible = !IsTopCommandBarVisible);
        TogglePerformanceOverlayCommand = new RelayCommand(() => IsPerformanceOverlayVisible = !IsPerformanceOverlayVisible);
        SendFeedbackCommand = new AsyncRelayCommand(() => _dialogService.ShowFeedbackDialogAsync());
        ShowErrorsCommand = new RelayCommand(() => global::SLSKDONET.Views.Avalonia.ErrorStreamWindow.ShowOne());

        OpenCommandSearchCommand = new RelayCommand(OpenCommandSearch);
        CommandSearch = new SLSKDONET.ViewModels.Shell.CommandSearchViewModel(
            BuildAppCommands(), _libraryService, ShowLibrarySearch, SearchViewModel.OpenSearch, _logger);


        // Downloads Page Commands — all Pause/Resume/Retry/Cancel live on DownloadCenterViewModel
        DismissToastCommand = new RelayCommand<ToastNotificationViewModel>(toast =>
        {
            if (toast != null) Toasts.Remove(toast);
        });
        
        // Subscribe to EventBus events
        _disposables.Add(_eventBus.GetEvent<ConnectionLifecycleStateChangedEvent>().Subscribe(HandleConnectionLifecycleChanged));
        _disposables.Add(_eventBus.GetEvent<TrackAddedEvent>().Subscribe(evt => OnTrackAdded(evt.TrackModel)));
        _disposables.Add(_eventBus.GetEvent<BatchTracksAddedEvent>().Subscribe(evt => OnBatchTracksAdded(evt.Tracks))); // Issue #4: Batch UI updates
        _disposables.Add(_eventBus.GetEvent<TrackRemovedEvent>().Subscribe(evt => OnTrackRemoved(evt.TrackGlobalId)));


        // Phase 12.7: Context Menu Requests
        _disposables.Add(_eventBus.GetEvent<RevealFileRequestEvent>().Subscribe(evt => 
            _fileInteractionService.RevealFileInExplorer(evt.FilePath)));
            
        _disposables.Add(_eventBus.GetEvent<AddToProjectRequestEvent>().Subscribe(evt =>
        {
            _ = OnAddToProjectRequested(evt.Tracks, evt.OnSaved);
        }));

        // Theater Mode: chrome-hiding (Zen Mode) + true OS fullscreen (see MainWindow's
        // IsZenMode PropertyChanged handler) + the actual visualizer-first expanded player.
        // Previously this only hid the nav chrome and left the window exactly as it was — the
        // "Visualizer (Theater Mode)" button didn't actually show any visualizer on its own.
        _disposables.Add(_eventBus.GetEvent<RequestTheaterModeEvent>().Subscribe(_ =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                PlayerViewModel.IsTheaterMode = !PlayerViewModel.IsTheaterMode;
                IsZenMode = PlayerViewModel.IsTheaterMode;
                PlayerViewModel.IsExpandedPlayerOpen = PlayerViewModel.IsTheaterMode;
            });
        }));

        // Toast notifications: INotificationService.Show(...) used to only log; render it for real.
        _disposables.Add(_eventBus.GetEvent<SLSKDONET.Services.ToastRequestedEvent>().Subscribe(evt =>
        {
            Dispatcher.UIThread.Post(() => ShowToast(evt));
        }));

        // NotificationEvent is the older of the two toast events and had no subscriber at all, so
        // every warning/error published with it (session conflict, auto-retry, Download Album /
        // Remove Track / Open Folder failures, ...) was silently dropped by the event bus.
        _disposables.Add(_eventBus.GetEvent<SLSKDONET.Services.NotificationEvent>().Subscribe(evt =>
        {
            Dispatcher.UIThread.Post(() => ShowToast(
                new SLSKDONET.Services.ToastRequestedEvent(evt.Title, evt.Message, evt.Type, evt.Duration), evt.OpenPage));
        }));
        
        // Glass Box Architecture: Analysis Queue Visibility


        // Phase 14: Forensic Lab Navigation (NOW REDIRECTED TO GLASS CONSOLE)


        // Phase 24: Stem Workspace Navigation



        // Phase 25: Generic Navigation Event
        _disposables.Add(_eventBus.GetEvent<NavigateToPageEvent>().Subscribe(evt =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                _navigationService.NavigateTo(evt.PageName);
            });
        }));
        // Sync initial state in case events fired before subscription
        
        // Local collection monitoring for stats
        AllGlobalTracks.CollectionChanged += (s, e) => 
        {
             OnPropertyChanged(nameof(SuccessfulCount));
             OnPropertyChanged(nameof(FailedCount));
             OnPropertyChanged(nameof(TodoCount));
             OnPropertyChanged(nameof(DownloadProgressPercentage));
        };
        
        // Set application version from assembly
        // Set application version
        try
        {
            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            var infoVersion = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion;
            
            // Clean up the version string (e.g. remove commit hash if present)
            if (infoVersion != null && infoVersion.Contains('+'))
            {
                infoVersion = infoVersion.Split('+')[0];
            }

            ApplicationVersion = !string.IsNullOrEmpty(infoVersion) ? infoVersion : "0.1.0-alpha";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get application version");
            ApplicationVersion = "0.1.0-alpha";
        }

        // Set LibraryViewModel's MainViewModel reference
        LibraryViewModel.SetMainViewModel(this);

        _logger.LogInformation("MainViewModel initialized");

        // Sync Spotify auth state
        IsSpotifyAuthenticated = _spotifyAuth.IsAuthenticated;
        _spotifyAuth.AuthenticationChanged += OnSpotifyAuthChanged;

        // Register pages for navigation service
        _navigationService.RegisterPage("Home", typeof(Avalonia.HomePage));
        _navigationService.RegisterPage("Search", typeof(Avalonia.SearchPage));
        _navigationService.RegisterPage("Library", typeof(Avalonia.LibraryPage));
        _navigationService.RegisterPage("Projects", typeof(Avalonia.DownloadsPage));
        _navigationService.RegisterPage("Player", typeof(Avalonia.NowPlayingPage));
        _navigationService.RegisterPage("Settings", typeof(Avalonia.SettingsPage));
        _navigationService.RegisterPage("Import", typeof(Avalonia.ImportPage));
        _navigationService.RegisterPage("ImportPreview", typeof(Avalonia.ImportPreviewPage));
        _navigationService.RegisterPage("Analysis", typeof(Avalonia.AnalysisPage));
        _navigationService.RegisterPage("Intake", typeof(Avalonia.IntakePage));
        _navigationService.RegisterPage("Vault", typeof(Avalonia.VaultPage));
        _navigationService.RegisterPage("Statistics", typeof(Avalonia.StatisticsPage));
        _navigationService.RegisterPage("NowPlaying", typeof(Avalonia.NowPlayingPage));
        // "Workstation" is no longer a route (retired 2026-11-28); the page and its code stay for now.
        _navigationService.RegisterPage("EditLab", typeof(Avalonia.EditLabPage));
        _navigationService.RegisterPage("CueForge", typeof(Avalonia.CueForgePage));
        _navigationService.RegisterPage("Users", typeof(Avalonia.UsersPage));
        _navigationService.RegisterPage("FlowBuilder", typeof(Avalonia.FlowBuilderPage));
        _navigationService.RegisterPage("Sets", typeof(Avalonia.SetsPage));

        // Subscribe to navigation events
        _navigationService.Navigated += OnNavigated;
        _navigationService.HistoryChanged += OnNavigationHistoryChanged;
        _navigationService.IsLabsEnabled = () => _config.LabsEnabled;
        _navigationService.LabsNavigationBlocked += OnLabsNavigationBlocked;
        PlayerViewModel.DeckLanes = _config.PlayerDeckLanes;
        _disposables.Add(_eventBus.GetEvent<PlayerDeckChangedEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => PlayerViewModel.DeckLanes = evt.Lanes)));
        RestoreNavMenuWidth();
        _isGlassEnabled = _config.GlassEnabled;
        _disposables.Add(_eventBus.GetEvent<GlassEnabledChangedEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => IsGlassEnabled = evt.Enabled)));
        _disposables.Add(_eventBus.GetEvent<ThemeChangedEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => Avalonia.AppTheme.Apply(evt.Theme))));
        _isMotionReduced = _config.ReduceMotion;
        _disposables.Add(_eventBus.GetEvent<ReduceMotionChangedEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() => IsMotionReduced = evt.Reduce)));
        _isCreativeVisible = _config.LabsEnabled;
        _disposables.Add(_eventBus.GetEvent<LabsEnabledChangedEvent>()
            .Subscribe(evt => Dispatcher.UIThread.Post(() =>
            {
                if (_isCreativeVisible != evt.Enabled)
                {
                    _isCreativeVisible = evt.Enabled;
                    OnPropertyChanged(nameof(IsCreativeVisible));
                }
            })));
        _ = RunLabsMigrationOnceAsync();

        // Navigate to Home page by default
        NavigateToHome();

        _ = InitializeSpotifyAsync();
    }

    private void OnSpotifyAuthChanged(object? sender, bool authenticated)
    {
        IsSpotifyAuthenticated = authenticated;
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
            _spotifyAuth.AuthenticationChanged -= OnSpotifyAuthChanged;
            _navigationService.Navigated -= OnNavigated;
            _navigationService.HistoryChanged -= OnNavigationHistoryChanged;
            
            foreach (var track in AllGlobalTracks.ToList()) // ToList to avoid collection modified exception
            {
                track.Dispose();
            }
            AllGlobalTracks.Clear();

            // Explicitly dispose injected ViewModels that implement IDisposable
            PlayerViewModel.PropertyChanged -= OnPlayerViewModelPropertyChanged;
            if (PlayerViewModel.Lyrics is { } lyrics) lyrics.PropertyChanged -= OnLyricsPropertyChanged;
            Connections.Dispose();
            CommandSearch.Dispose();
            PlayerViewModel?.Dispose();
            LibraryViewModel?.Dispose();
            SearchViewModel?.Dispose();
            SettingsViewModel?.Dispose();
            Setup?.Dispose();
            Maintenance?.Dispose();
            HomeViewModel?.Dispose();
            _globalHotkeyService?.Dispose();
        }

        _isDisposed = true;
    }

    private async Task InitializeSpotifyAsync()
    {
        try
        {
            if (_config.SpotifyUseApi && await _spotifyAuth.IsAuthenticatedAsync())
            {
                _logger.LogInformation("Spotify silent session refresh successful");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify silent refresh failed");
        }
    }

    private void NavigateToSettings()
    {
        // Safety: ensure Spotify auth UI isn't stuck disabled on arrival
        try { SettingsViewModel.IsAuthenticating = false; }
        catch (Exception ex) { _logger.LogDebug(ex, "Resetting SettingsViewModel.IsAuthenticating during navigation failed"); }
        _navigationService.NavigateTo("Settings");
    }


    // Connection logic moved to ConnectionViewModel
    // StatusText is now delegated/coordinated via ConnectionViewModel binding in UI
    // But MainViewModel might still need a status text for other things? 
    // For now we keep StatusText for "Initializing" status but binding in Main Window should point to ConnectionViewModel for connection status.
    // Simplifying MainViewModel:
    
    private string _statusText = "Ready";
    public string StatusText
    {
        get => _statusText;
        set
        {
            if (SetProperty(ref _statusText, value)) Connections?.SetAppStatus(value);
        }
    }

    // UI State
    /// <summary>Right-hand context panel width — drag its left edge to resize (MainWindow), kept
    /// between sessions. Bounded so the page beside it always keeps room for a track list.</summary>
    public double ContextPanelWidth
    {
        get => FitContextPanelWidth(_config.ContextPanelWidth, _windowWidth);
        set
        {
            int width = (int)Math.Round(FitContextPanelWidth(value, _windowWidth));
            if (width == (int)Math.Round(ContextPanelWidth)) return;
            _config.ContextPanelWidth = width;
            OnPropertyChanged(nameof(ContextPanelWidth));
        }
    }

    public const double MinContextPanelWidth = 300, MaxContextPanelWidth = 800, ContextPanelMaxWindowShare = 0.35;
    /// <summary>A panel that was never dragged: about a fifth of the window, 300–400 px, so on a laptop the
    /// Library's tracks keep at least 55% of the window with details open (UI uplift U5).</summary>
    public const double AutoContextPanelWindowShare = 0.21, MaxAutoContextPanelWidth = 400;

    /// <summary>The width the context panel is shown at: the saved width (0 = never dragged, follow the
    /// window), but never more than 35% of the window (and 300–800 px). A saved ~590 px panel on a ~1400 px window left the Library track
    /// list ~320 px, too narrow for a title. The saved width is kept, so a wider window gets it back.</summary>
    public static double FitContextPanelWidth(double savedWidth, double windowWidth)
    {
        if (savedWidth <= 0)
            savedWidth = windowWidth > 0 ? Math.Min(MaxAutoContextPanelWidth, windowWidth * AutoContextPanelWindowShare) : MaxAutoContextPanelWidth;
        double max = MaxContextPanelWidth;
        if (windowWidth > 0)
            max = Math.Min(max, Math.Max(MinContextPanelWidth, windowWidth * ContextPanelMaxWindowShare));
        return Math.Clamp(savedWidth, MinContextPanelWidth, max);
    }

    private double _windowWidth;
    /// <summary>Set by MainWindow on resize so <see cref="ContextPanelWidth"/> can follow the window.</summary>
    public double WindowWidth
    {
        get => _windowWidth;
        set
        {
            if (Math.Abs(_windowWidth - value) < 1) return;
            _windowWidth = value;
            OnPropertyChanged(nameof(ContextPanelWidth));
        }
    }

    /// <summary>Called when a resize drag ends, so dragging doesn't write the config on every pixel.</summary>
    public void SaveContextPanelWidth()
    {
        try { _configManager.Save(_config); }
        catch (Exception ex)
        {
            // The width is a UI convenience; keep it in memory when config persistence fails.
            _logger.LogDebug(ex, "Failed to persist context panel width to config");
        }
    }

    /// <summary>The menu rail: icon above label.</summary>
    public const double MiniNavSidebarWidth = 72;
    /// <summary>Narrower than this, labels no longer fit beside the icons, so the menu becomes the rail.</summary>
    public const double MinWideNavSidebarWidth = 140;
    private const double DefaultWideNavSidebarWidth = 200, MaxNavSidebarWidth = 320;
    private double _lastExpandedNavSidebarWidth = DefaultWideNavSidebarWidth;
    private bool _wasMiniBeforeCollapse;

    private bool _isNavigationCollapsed;
    /// <summary>
    /// Fully hides the left nav sidebar (0 width) — set by Zen Mode, Theater Mode, and the
    /// narrow-window auto-collapse in MainWindow.axaml.cs. The width transition lives here in
    /// the setter, not in each of those call sites, because none of them previously touched
    /// NavSidebarWidth: they set this flag expecting the sidebar to disappear, but nothing in
    /// MainWindow.axaml ever bound to it, so the column's actual pixel width (and MinWidth) never
    /// changed — the "collapsed" nav stayed fully visible the whole time under all three features.
    /// </summary>
    public bool IsNavigationCollapsed
    {
        get => _isNavigationCollapsed;
        set
        {
            if (!SetProperty(ref _isNavigationCollapsed, value)) return;

            if (value)
            {
                // Come back as the rail or as the wide menu, whichever it was.
                _wasMiniBeforeCollapse = IsNavigationMini;
                RememberWideNavWidth();
                IsNavigationMini = false;
                NavSidebarWidth = 0;
            }
            else if (_wasMiniBeforeCollapse)
            {
                IsNavigationMini = true;
            }
            else if (NavSidebarWidth <= 0)
            {
                NavSidebarWidth = WideNavWidth;
            }
        }
    }

    private double WideNavWidth =>
        _lastExpandedNavSidebarWidth >= MinWideNavSidebarWidth ? _lastExpandedNavSidebarWidth : DefaultWideNavSidebarWidth;

    private void RememberWideNavWidth()
    {
        if (NavSidebarWidth >= MinWideNavSidebarWidth) _lastExpandedNavSidebarWidth = NavSidebarWidth;
    }

    private bool _isNavigationMini;
    /// <summary>
    /// Rail mode (72px, icon above label). Width bookkeeping lives here (mirroring
    /// <see cref="IsNavigationCollapsed"/>) so ToggleNavigationCommand's Expanded/Mini/Collapsed
    /// cycle only has to flip these two flags — every width transition, and remembering the real
    /// expanded width across both mini and hidden states, happens in exactly one place each.
    /// </summary>
    public bool IsNavigationMini
    {
        get => _isNavigationMini;
        set
        {
            if (!SetProperty(ref _isNavigationMini, value)) return;

            if (value)
            {
                RememberWideNavWidth();
                NavSidebarWidth = MiniNavSidebarWidth;
            }
            else if (NavSidebarWidth < MinWideNavSidebarWidth && !IsNavigationCollapsed)
            {
                NavSidebarWidth = WideNavWidth;
            }
        }
    }

    /// <summary>User-drag-resizable width of the left nav sidebar; the mini/expanded/collapsed toggle also drives this.</summary>
    private double _navSidebarWidth = DefaultWideNavSidebarWidth;
    public double NavSidebarWidth
    {
        get => _navSidebarWidth;
        set
        {
            // Dragging the edge switches between rail and wide menu at the width where labels stop fitting.
            if (SetProperty(ref _navSidebarWidth, value) && !IsNavigationCollapsed && value > 0)
                IsNavigationMini = value < MinWideNavSidebarWidth;
        }
    }

    private void RestoreNavMenuWidth()
    {
        NavSidebarWidth = Math.Clamp(_config.NavMenuWidth, MiniNavSidebarWidth, MaxNavSidebarWidth);
        if (IsNavigationMini) NavSidebarWidth = MiniNavSidebarWidth;
    }

    /// <summary>Remembers the menu's shape (rail or wide) for the next start. A hidden menu isn't remembered.</summary>
    public void SaveNavMenuWidth()
    {
        if (IsNavigationCollapsed) return;
        if (IsNavigationMini) NavSidebarWidth = MiniNavSidebarWidth; // a drag can end between the two shapes
        var width = (int)Math.Round(NavSidebarWidth);
        if (width == _config.NavMenuWidth) return;
        _config.NavMenuWidth = width;
        try { _configManager.Save(_config); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not save the menu width"); }
    }

    private bool _isZenMode;
    public bool IsZenMode
    {
        get => _isZenMode;
        set
        {
            if (SetProperty(ref _isZenMode, value))
            {
                if (value)
                {
                    IsNavigationCollapsed = true;
                    IsTopCommandBarVisible = false;
                }
                else
                {
                    IsNavigationCollapsed = false;
                    IsTopCommandBarVisible = true;
                }
                RaisePlayerBarVisibility();
            }
        }
    }

    private bool _isTopCommandBarVisible = true;
    public bool IsTopCommandBarVisible
    {
        get => _isTopCommandBarVisible;
        set
        {
            if (SetProperty(ref _isTopCommandBarVisible, value)) OnPropertyChanged(nameof(ShowFloatingPlayButton));
        }
    }

    /// <summary>Live perf overlay (F12) — MainWindow reacts to this to also toggle Avalonia's own
    /// native FPS overlay, since RendererDiagnostics is a Window-level rendering API this ViewModel
    /// has no direct access to.</summary>
    private bool _isPerformanceOverlayVisible;
    public bool IsPerformanceOverlayVisible
    {
        get => _isPerformanceOverlayVisible;
        set => SetProperty(ref _isPerformanceOverlayVisible, value);
    }

    private bool _isAcquireVisible = true;
    public bool IsAcquireVisible
    {
        get => _isAcquireVisible;
        set => SetProperty(ref _isAcquireVisible, value);
    }

    private bool _isSystemVisible = true;
    public bool IsSystemVisible
    {
        get => _isSystemVisible;
        set => SetProperty(ref _isSystemVisible, value);
    }

    private bool _isCreativeVisible;
    public bool IsCreativeVisible
    {
        get => _isCreativeVisible;
        set
        {
            if (SetProperty(ref _isCreativeVisible, value) && _config.LabsEnabled != value)
            {
                _config.LabsEnabled = value;
                _configManager.Save(_config);
            }
        }
    }

    private async Task RunLabsMigrationOnceAsync()
    {
        var result = await SLSKDONET.Services.Setup.LabsMigrationService
            .RunOnceAsync(_config, _configManager, _dbFactory, _logger);
        if (!result.EnabledLabs) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _isCreativeVisible = _config.LabsEnabled;
            OnPropertyChanged(nameof(IsCreativeVisible));
            if (result.ShouldShowNote)
            {
                _eventBus.Publish(new ToastRequestedEvent(
                    "Labs kept on for your saved sets",
                    "Sets and Edit Lab now live under Labs (Settings → Advanced → Labs). We turned Labs on automatically because you have existing saved sets.",
                    NotificationType.Information,
                    TimeSpan.FromSeconds(10)));
            }
        });
    }

    private async void OnLabsNavigationBlocked(object? sender, string pageKey)
    {
        try
        {
            string friendlyName = pageKey switch
            {
                "Sets" => "Sets",
                "Workstation" => "Cue Forge",
                "EditLab" => "Edit Lab",
                _ => pageKey,
            };

            bool confirmed = await _dialogService.ConfirmAsync(
                "Turn on Labs?",
                $"{friendlyName} lives in Labs (Settings → Advanced → Labs). Turn on Labs to open it?",
                confirmLabel: "Turn on",
                cancelLabel: "Cancel");

            if (!confirmed) return;

            IsCreativeVisible = true;
            _eventBus.Publish(new LabsEnabledChangedEvent(true));
            _navigationService.NavigateTo(pageKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to handle Labs navigation prompt for {PageKey}", pageKey);
        }
    }

    // ── Responsive breakpoints — Epic 12 (#111/#112) ──────────────────────

    private bool _isMobileMode;
    /// <summary>True when window width is below 600px.</summary>
    public bool IsMobileMode
    {
        get => _isMobileMode;
        set => SetProperty(ref _isMobileMode, value);
    }




    // === Analysis Queue Status (Glass Box Architecture) ===
    
    private int _analysisQueueCount;
    public int AnalysisQueueCount
    {
        get => _analysisQueueCount;
        set
        {
            if (SetProperty(ref _analysisQueueCount, value))
            {
                OnPropertyChanged(nameof(HasActiveAnalysis));
                OnPropertyChanged(nameof(AnalysisETA));
                OnPropertyChanged(nameof(HasETA));
                OnPropertyChanged(nameof(IsGlobalActivityActive)); // Notify unified activity
                OnPropertyChanged(nameof(IsAnalysisPillActive));
                OnPropertyChanged(nameof(AnalysisStatusPillText));
                OnPropertyChanged(nameof(AnalysisStatusPillTooltip));
            }
        }
    }

    private readonly SLSKDONET.Services.AudioAnalysis.IPlaylistPrepCoordinator? _playlistPrepCoordinator;
    private bool _isPlaylistPrepRunning;
    private int _playlistPrepCompleted;
    private int _playlistPrepTotal;
    private string _playlistPrepTitle = string.Empty;

    public ICommand CancelPlaylistPrepCommand { get; }

    public bool IsPlaylistPrepRunning
    {
        get => _isPlaylistPrepRunning;
        private set
        {
            if (SetProperty(ref _isPlaylistPrepRunning, value))
            {
                OnPropertyChanged(nameof(CanCancelAnalysisPill));
                OnPropertyChanged(nameof(IsAnalysisPillActive));
                OnPropertyChanged(nameof(AnalysisStatusPillText));
                OnPropertyChanged(nameof(AnalysisStatusPillTooltip));
                OnPropertyChanged(nameof(IsGlobalActivityActive));
            }
        }
    }

    public bool IsAnalysisPillActive => IsPlaylistPrepRunning || AnalysisQueueCount > 0;
    public bool CanCancelAnalysisPill => IsPlaylistPrepRunning;

    public string AnalysisStatusPillText
    {
        get
        {
            if (IsPlaylistPrepRunning)
            {
                return _playlistPrepTotal > 0
                    ? $"Analysing {_playlistPrepCompleted}/{_playlistPrepTotal}"
                    : "Analysing…";
            }

            if (AnalysisQueueCount > 0)
            {
                int total = AnalysisProcessedCount + AnalysisQueueCount;
                return AnalysisProcessedCount > 0
                    ? $"Analysing {AnalysisProcessedCount}/{total}"
                    : $"Analysing {AnalysisQueueCount}";
            }

            return "0";
        }
    }

    public string AnalysisStatusPillTooltip => IsPlaylistPrepRunning
        ? $"Prepping '{_playlistPrepTitle}' ({_playlistPrepCompleted}/{_playlistPrepTotal}) — click to open Analysis queue"
        : AnalysisQueueCount > 0
            ? $"Analysis queue ({AnalysisQueueCount} remaining) — click to open"
            : "Analysis queue — click to open";

    private void ApplyPlaylistPrepStatus(SLSKDONET.Services.AudioAnalysis.PlaylistPrepStatusChangedEvent evt)
    {
        _playlistPrepCompleted = evt.Completed;
        _playlistPrepTotal = evt.Total;
        _playlistPrepTitle = evt.PlaylistTitle;
        IsPlaylistPrepRunning = evt.IsRunning;
        OnPropertyChanged(nameof(AnalysisStatusPillText));
        OnPropertyChanged(nameof(AnalysisStatusPillTooltip));
    }

    private int _analysisProcessedCount;
    public int AnalysisProcessedCount
    {
        get => _analysisProcessedCount;
        set => SetProperty(ref _analysisProcessedCount, value);
    }

    public bool HasActiveAnalysis => AnalysisQueueCount > 0;

    private bool _isAnalysisPaused;
    public bool IsAnalysisPaused
    {
        get => _isAnalysisPaused;
        set
        {
            if (SetProperty(ref _isAnalysisPaused, value))
            {
                OnPropertyChanged(nameof(PauseButtonTooltip));
                OnPropertyChanged(nameof(PauseButtonIcon));
            }
        }
    }

    public string PauseButtonTooltip => IsAnalysisPaused 
        ? "Resume Analysis (CPU saver mode active)" 
        : "Pause Analysis (save CPU for gaming/other tasks)";

    public string PauseButtonIcon => IsAnalysisPaused 
        ? "play_regular" 
        : "pause_regular";

    public string? AnalysisETA
    {
        get
        {
            if (AnalysisQueueCount == 0) return null;
            
            // Estimate: ~2 seconds per track
            int seconds = AnalysisQueueCount * 2;
            
            if (seconds < 60)
                return $"~{seconds}s";
            
            int minutes = seconds / 60;
            if (minutes < 60)
                return $"~{minutes}m";
            
            int hours = minutes / 60;
            int remainingMinutes = minutes % 60;
            return $"~{hours}h {remainingMinutes}m";
        }
    }

    public bool HasETA => !string.IsNullOrEmpty(AnalysisETA);


    /// <summary>
    /// The player deck shows a track: one is loaded and the deck is not hidden by the user (Ctrl+P),
    /// in zen mode, or already on the full Now Playing view.
    /// </summary>
    public bool ShowBottomPlayerDrawer =>
        CurrentPageType != PageType.NowPlaying
        && !IsZenMode
        && PlayerViewModel.IsPlayerVisible
        && PlayerViewModel.HasCurrentTrack;

    private void OnPlayerViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.IsPlayerVisible)
            or nameof(PlayerViewModel.HasCurrentTrack)
            or nameof(PlayerViewModel.CurrentTrack))
        {
            RaisePlayerBarVisibility();
        }
        else if (e.PropertyName is nameof(PlayerViewModel.IsExpandedPlayerOpen)) OnPropertyChanged(nameof(ShowLyricsStrip));
    }

    private void OnLyricsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LyricsViewModel.IsOpen)) OnPropertyChanged(nameof(ShowLyricsStrip));
    }

    /// <summary>Lyrics are on: two lines float above the player bar. Now Playing and the full-screen player show them
    /// all, so not there.</summary>
    public bool ShowLyricsStrip => ShowBottomPlayerDrawer && PlayerViewModel.Lyrics is { IsOpen: true } && !PlayerViewModel.IsExpandedPlayerOpen;

    // Phase 12.4: explicit nav-state flags for import/search overlays
    public bool IsAcquireOverlayActive => IsAcquireOverlayPage(CurrentPageType);
    public bool IsSystemOverlayActive => IsSystemOverlayPage(CurrentPageType);
    public bool IsCreativeOverlayActive => IsCreativeOverlayPage(CurrentPageType);
    public bool IsSearchOverlayActive => CurrentPageType == PageType.Search;
    public bool IsProjectsOverlayActive => CurrentPageType == PageType.Projects;
    public bool IsImportOverlayActive => CurrentPageType == PageType.Import;
    public bool IsHomeOverlayActive => CurrentPageType == PageType.Home;
    public bool IsLibraryOverlayActive => CurrentPageType == PageType.Library;
    public bool IsAnalysisOverlayActive => CurrentPageType == PageType.Analysis;
    public bool IsIntakeOverlayActive => CurrentPageType == PageType.Intake;
    public bool IsVaultOverlayActive => CurrentPageType == PageType.Vault;
    public bool IsStatisticsOverlayActive => CurrentPageType == PageType.Statistics;
    public bool IsPlayerOverlayActive => CurrentPageType == PageType.NowPlaying;
    public bool IsSettingsOverlayActive => CurrentPageType == PageType.Settings;
    public bool IsWorkstationOverlayActive => IsCreativeOverlayPage(CurrentPageType);
    /// <summary>Nav highlight for the plain "Workstation" entry.</summary>
    public bool IsWorkstationNavActive => IsWorkstationOverlayActive;
    public bool IsCueForgeOverlayActive => CurrentPageType == PageType.CueForge;
    public bool IsEditLabOverlayActive => CurrentPageType == PageType.EditLab;
    public bool IsUsersOverlayActive => CurrentPageType == PageType.Users;
    public bool IsFlowBuilderOverlayActive => CurrentPageType == PageType.FlowBuilder;
    public bool IsSetsOverlayActive => CurrentPageType == PageType.Sets;

    private static readonly string[] NavigationOverlayPropertyNames =
    [
        nameof(IsAcquireOverlayActive),
        nameof(IsSystemOverlayActive),
        nameof(IsCreativeOverlayActive),
        nameof(IsSearchOverlayActive),
        nameof(IsProjectsOverlayActive),
        nameof(IsImportOverlayActive),
        nameof(IsHomeOverlayActive),
        nameof(IsLibraryOverlayActive),
        nameof(IsAnalysisOverlayActive),
        nameof(IsIntakeOverlayActive),
        nameof(IsVaultOverlayActive),
        nameof(IsStatisticsOverlayActive),
        nameof(IsAnalysisGroupActive),
        nameof(IsPlayerOverlayActive),
        nameof(IsSettingsOverlayActive),
        nameof(IsWorkstationOverlayActive),
        nameof(IsWorkstationNavActive),
        nameof(IsCueForgeOverlayActive),
        nameof(IsEditLabOverlayActive),
        nameof(IsUsersOverlayActive),
        nameof(IsFlowBuilderOverlayActive),
        nameof(IsSetsOverlayActive),
        nameof(IsGetMusicGroupActive),
        nameof(IsSettingsGroupActive),
        nameof(IsLabsGroupActive),
        nameof(HasPageTabs)
    ];

    public static PageType ResolvePageType(Type? pageType, PageType fallback)
    {
        if (pageType == null)
        {
            return fallback;
        }

        if (typeof(Avalonia.HomePage).IsAssignableFrom(pageType)) return PageType.Home;
        if (typeof(Avalonia.SearchPage).IsAssignableFrom(pageType)) return PageType.Search;
        if (typeof(Avalonia.LibraryPage).IsAssignableFrom(pageType)) return PageType.Library;
        if (typeof(Avalonia.DownloadsPage).IsAssignableFrom(pageType)) return PageType.Projects;
        if (typeof(Avalonia.ImportPage).IsAssignableFrom(pageType) || typeof(Avalonia.ImportPreviewPage).IsAssignableFrom(pageType)) return PageType.Import;
        if (typeof(Avalonia.AnalysisPage).IsAssignableFrom(pageType)) return PageType.Analysis;
        if (typeof(Avalonia.IntakePage).IsAssignableFrom(pageType)) return PageType.Intake;
        if (typeof(Avalonia.VaultPage).IsAssignableFrom(pageType)) return PageType.Vault;
        if (typeof(Avalonia.StatisticsPage).IsAssignableFrom(pageType)) return PageType.Statistics;
        if (typeof(Avalonia.NowPlayingPage).IsAssignableFrom(pageType)) return PageType.NowPlaying;
        if (typeof(Avalonia.SettingsPage).IsAssignableFrom(pageType)) return PageType.Settings;
        if (typeof(Avalonia.WorkstationPage).IsAssignableFrom(pageType)) return PageType.Workstation;
        if (typeof(Avalonia.EditLabPage).IsAssignableFrom(pageType)) return PageType.EditLab;
        if (typeof(Avalonia.UsersPage).IsAssignableFrom(pageType)) return PageType.Users;
        if (typeof(Avalonia.FlowBuilderPage).IsAssignableFrom(pageType)) return PageType.FlowBuilder;
        if (typeof(Avalonia.SetsPage).IsAssignableFrom(pageType)) return PageType.Sets;
        // Was missing: opening Cue Forge kept the previous page highlighted (Dashboard at startup).
        if (typeof(Avalonia.CueForgePage).IsAssignableFrom(pageType)) return PageType.CueForge;

        return fallback;
    }

    /// <summary>
    /// Now Playing and Player routes open the real <see cref="Avalonia.NowPlayingPage"/> and must
    /// never redirect to Workstation (Workstation is an opt-in Labs tool).
    /// </summary>
    public static bool ShouldRemapToWorkstationDestination(string? pageName) => false;

    public static string NormalizeInspectorOpenSource(string? source)
    {
        return string.IsNullOrWhiteSpace(source) ? "Unknown" : source.Trim();
    }

    public static bool ShouldApplyInspectorPayload(object? viewModel)
    {
        return viewModel is not null;
    }

    public static bool ShouldApplyInspectorOpenForCurrentPage(string? source, PageType currentPageType)
    {
        var normalizedSource = NormalizeInspectorOpenSource(source);

        if (string.Equals(normalizedSource, "Unknown", StringComparison.Ordinal))
        {
            return true;
        }

        if (normalizedSource.StartsWith("Library.", StringComparison.Ordinal))
        {
            return currentPageType == PageType.Library;
        }

        if (normalizedSource.StartsWith("Search.", StringComparison.Ordinal))
        {
            return currentPageType == PageType.Search;
        }

        if (normalizedSource.StartsWith("Downloads.", StringComparison.Ordinal))
        {
            return currentPageType == PageType.Projects;
        }

        if (normalizedSource.StartsWith("FlowBuilder.", StringComparison.Ordinal))
        {
            return currentPageType is PageType.Workstation or PageType.Decks or PageType.Timeline;
        }

        return true;
    }

    public static bool ShouldCloseInspectorOnRouteTransition(PageType previousPageType, PageType nextPageType, object? currentPanelVm, object playerPanelVm)
    {
        if (currentPanelVm == null)
        {
            return false;
        }

        if (ReferenceEquals(currentPanelVm, playerPanelVm))
        {
            return false;
        }

        return previousPageType != nextPageType;
    }

    public static SplitViewDisplayMode ResolveSidebarDisplayMode(double width)
    {
        return width < 1024 ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
    }

    public static bool IsAcquireOverlayPage(PageType pageType) => pageType is PageType.Search or PageType.Projects or PageType.Import;
    public static bool IsSystemOverlayPage(PageType pageType) => pageType is PageType.Home or PageType.Library or PageType.Analysis or PageType.Intake or PageType.Vault or PageType.Statistics or PageType.NowPlaying or PageType.Settings;
    public static bool IsCreativeOverlayPage(PageType pageType) => pageType is PageType.Workstation or PageType.Decks or PageType.Timeline;

    // Pages that share one menu entry; a tab strip above the page switches between them.
    public static bool IsGetMusicPage(PageType pageType) => pageType is PageType.Search or PageType.Import or PageType.Projects or PageType.Intake;
    public static bool IsSettingsGroupPage(PageType pageType) => pageType is PageType.Settings or PageType.Vault;
    public static bool IsAnalysisGroupPage(PageType pageType) => pageType is PageType.Analysis or PageType.Statistics;
    public static bool IsLabsGroupPage(PageType pageType) => pageType is PageType.Sets or PageType.EditLab;

    public bool IsGetMusicGroupActive => IsGetMusicPage(CurrentPageType);
    public bool IsSettingsGroupActive => IsSettingsGroupPage(CurrentPageType);
    public bool IsAnalysisGroupActive => IsAnalysisGroupPage(CurrentPageType);
    public bool IsLabsGroupActive => IsLabsGroupPage(CurrentPageType);

    public bool HasPageTabs => IsGetMusicGroupActive || IsSettingsGroupActive || IsAnalysisGroupActive || IsLabsGroupActive;

    private PageType _lastGetMusicPage = PageType.Search;
    private PageType _lastLabsPage = PageType.Sets;

    private void RememberPageGroup(PageType pageType)
    {
        if (IsGetMusicPage(pageType)) _lastGetMusicPage = pageType;
        if (IsLabsGroupPage(pageType)) _lastLabsPage = pageType;
    }

    private void RaiseNavigationStateProperties()
    {
        foreach (var propertyName in NavigationOverlayPropertyNames)
        {
            OnPropertyChanged(propertyName);
        }
    }

    /// <summary>The deck keeps its place on every page, also before a track is opened. Not on Now Playing, which has
    /// its own large controls, in zen mode, or when hidden with Ctrl+P. Cue Forge plays by itself and needs the height for its
    /// waveform, so an empty deck stays away there.</summary>
    public bool ShowPlayerDeck => CurrentPageType != PageType.NowPlaying && !IsZenMode && PlayerViewModel.IsPlayerVisible
        && (PlayerViewModel.HasCurrentTrack || CurrentPageType != PageType.CueForge);

    /// <summary>The small transport in the top bar: only where no other play button is on screen (deck hidden with
    /// Ctrl+P).</summary>
    public bool ShowTopTransport => CurrentPageType != PageType.NowPlaying && !PlayerViewModel.IsPlayerVisible;

    /// <summary>Top bar hidden and no player bar on screen: a floating button keeps play/pause in reach.</summary>
    public bool ShowFloatingPlayButton => !IsTopCommandBarVisible && !ShowPlayerDeck;

    private void RaisePlayerBarVisibility()
    {
        OnPropertyChanged(nameof(ShowFloatingPlayButton));
        OnPropertyChanged(nameof(ShowBottomPlayerDrawer));
        OnPropertyChanged(nameof(ShowPlayerDeck));
        OnPropertyChanged(nameof(ShowTopTransport));
        OnPropertyChanged(nameof(ShowLyricsStrip));
    }

    private bool _isMotionReduced;
    /// <summary>The "Reduce motion" setting. MainWindow applies it, together with Windows' own switch.</summary>
    public bool IsMotionReduced
    {
        get => _isMotionReduced;
        private set => SetProperty(ref _isMotionReduced, value);
    }

    private bool _isGlassEnabled = true;
    /// <summary>The desktop shows softly through the window's frame (Mica). MainWindow applies it.</summary>
    public bool IsGlassEnabled
    {
        get => _isGlassEnabled;
        private set => SetProperty(ref _isGlassEnabled, value);
    }

    private double _baseFontSize = 14.0;
    public double BaseFontSize
    {
        get => _baseFontSize;
        set
        {
            if (SetProperty(ref _baseFontSize, Math.Clamp(value, 8.0, 24.0)))
            {
                UpdateFontSizeResources();
                OnPropertyChanged(nameof(FontSizeSmall));
                OnPropertyChanged(nameof(FontSizeMedium));
                OnPropertyChanged(nameof(FontSizeLarge));
                OnPropertyChanged(nameof(UIScalePercentage));
            }
        }
    }

    public double FontSizeSmall => BaseFontSize * 0.85;
    public double FontSizeMedium => BaseFontSize;
    public double FontSizeLarge => BaseFontSize * 1.2;
    public string UIScalePercentage => NumFormat.Ui($"{(BaseFontSize / 14.0):P0}");

    private string _applicationVersion = "Unknown";
    public string ApplicationVersion
    {
        get => _applicationVersion;
        set => SetProperty(ref _applicationVersion, value);
    }

    private bool _isInitializing = true;
    public bool IsInitializing
    {
        get => _isInitializing;
        set 
        {
            if (SetProperty(ref _isInitializing, value))
            {
                OnPropertyChanged(nameof(IsGlobalActivityActive));
            }
        }
    }
    
    // Computed property to drive the global activity spinner
    public bool IsGlobalActivityActive 
    {
        get => (TodoCount > 0) || (AnalysisQueueCount > 0) || IsInitializing;
    }

    private bool _isSpotifyAuthenticated;
    public bool IsSpotifyAuthenticated
    {
        get => _isSpotifyAuthenticated;
        set => SetProperty(ref _isSpotifyAuthenticated, value);
    }

    // Event-Driven Collection
    public System.Collections.ObjectModel.ObservableCollection<ToastNotificationViewModel> Toasts { get; } = new();

    public System.Collections.ObjectModel.ObservableCollection<PlaylistTrackViewModel> AllGlobalTracks { get; } = new();
    
    // Filtered Collection for Downloads Page
    private System.Collections.ObjectModel.ObservableCollection<PlaylistTrackViewModel> _filteredGlobalTracks = new();
    public System.Collections.ObjectModel.ObservableCollection<PlaylistTrackViewModel> FilteredGlobalTracks
    {
        get => _filteredGlobalTracks;
        set => SetProperty(ref _filteredGlobalTracks, value);
    }
    
    private string _downloadsSearchText = "";
    public string DownloadsSearchText
    {
        get => _downloadsSearchText;
        set
        {
            if (SetProperty(ref _downloadsSearchText, value))
            {
                 UpdateDownloadsFilter();
            }
        }
    }

    private int _downloadsFilterIndex = 0; 
    public int DownloadsFilterIndex
    {
        get => _downloadsFilterIndex;
        set
        {
            if (SetProperty(ref _downloadsFilterIndex, value))
            {
                UpdateDownloadsFilter();
            }
        }
    }

    // Navigation Commands

    public ICommand NavigateHomeCommand { get; } // Phase 6D
    public ICommand NavigateSearchCommand { get; }
    public ICommand NavigateLibraryCommand { get; }
    public ICommand NavigatePlayerCommand { get; }
    public ICommand NavigateProjectsCommand { get; }
    public ICommand NavigateSettingsCommand { get; }
    public ICommand NavigateImportCommand { get; } // Phase 6D
    public ICommand NavigateAnalysisCommand { get; }
    public ICommand NavigateIntakeCommand { get; }
    public ICommand NavigateVaultCommand { get; }
    public ICommand NavigateStatisticsCommand { get; }
    public ICommand NavigateEditLabCommand { get; }
    public ICommand NavigateCueForgeCommand { get; }
    public ICommand NavigateUsersCommand { get; }
    public ICommand NavigateFlowBuilderCommand { get; }
    public ICommand NavigateSetsCommand { get; }
    /// <summary>The menu's "Get music": opens the page of that group you used last (Search at first).</summary>
    public ICommand NavigateGetMusicCommand { get; }
    /// <summary>The menu's "Labs": opens the Labs page you used last (Sets at first).</summary>
    public ICommand NavigateLabsCommand { get; }
    public ICommand PlayPauseCommand { get; }
    public ICommand FocusSearchCommand { get; }
    public ICommand OpenCommandSearchCommand { get; }

    /// <summary>Global keyboard-shortcut cheat-sheet overlay (Ctrl+F1 by default).</summary>
    public SLSKDONET.ViewModels.Workstation.KeyboardOverlayViewModel KeyboardOverlay { get; } = new();

    public void ToggleKeyboardOverlay(SLSKDONET.Services.Input.IKeyboardMappingService mapping)
        => KeyboardOverlay.Toggle(mapping);
    public ICommand ToggleNavigationCommand { get; }
    public ICommand TogglePlayerCommand { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand ToggleZenModeCommand { get; }
    public ICommand ToggleTopBarCommand { get; }
    public ICommand TogglePerformanceOverlayCommand { get; }
    /// <summary>Top-bar "Send feedback": zip of screenshot + recent logs for beta testers to send in.</summary>
    public ICommand SendFeedbackCommand { get; }
    public ICommand ShowErrorsCommand { get; }
    public Services.Diagnostics.ErrorLog ErrorLog => Services.Diagnostics.ErrorLog.Current;
    
    public bool IsGlobalSidebarOpen
    {
        get => _rightPanelService.IsPanelOpen;
        set
        {
            if (_rightPanelService.IsPanelOpen == value)
            {
                return;
            }

            _rightPanelService.IsPanelOpen = value;
            OnPropertyChanged();
        }
    }

    
    public ICommand DismissToastCommand { get; }

    // Page instances (lazy-loaded)
    // Lazy-loaded page instances
    // Page instances no longer needed here as they are managed by NavigationService

    /// <summary>A "Back to …" target for a page Cue Forge was opened from; null for pages that are
    /// not a destination of their own (Now Playing overlays, Theater Mode).</summary>
    private SLSKDONET.ViewModels.CueForgeReturnPoint? BuildReturnPointTo(PageType page)
    {
        string? label = page switch
        {
            PageType.Home => "Home",
            PageType.Search => "Search",
            PageType.Library => LibraryViewModel.SelectedProject is { } project ? $"Library · {project.SourceTitle}" : "Library",
            PageType.Projects => "Downloads",
            PageType.Settings => "Settings",
            PageType.Import => "Import",
            PageType.Analysis => "Analysis",
            PageType.Intake => "Intake",
            PageType.Vault => "Backup",
            PageType.Statistics => "Statistics",
            PageType.Workstation => "Cue Forge",
            PageType.EditLab => "Edit Lab",
            PageType.Users => "Users",
            PageType.FlowBuilder => "Auto-Mix",
            PageType.Sets => "Sets",
            _ => null,
        };
        return label == null ? null
            : new SLSKDONET.ViewModels.CueForgeReturnPoint(label, () => _navigationService.NavigateTo(page.ToString()));
    }

    private void OnNavigated(object? sender, global::Avalonia.Controls.UserControl page)
    {
        if (page != null)
        {
            var previousPageType = CurrentPageType;
            var nextPageType = ResolvePageType(page.GetType(), CurrentPageType);
            // Cue Forge offers "← Back to <the page you came from>" (before the page attaches, so
            // its activation already sees it).
            if (nextPageType == PageType.CueForge && previousPageType != PageType.CueForge)
                _eventBus.Publish(new SLSKDONET.Events.CueForgeVisitStartedEvent(BuildReturnPointTo(previousPageType)));
            CurrentPage = page;
            CurrentPageType = nextPageType;

            if (ShouldCloseInspectorOnRouteTransition(previousPageType, CurrentPageType, _rightPanelService.CurrentPanelVm, PlayerViewModel))
            {
                ReactiveUI.MessageBus.Current.SendMessage(new SLSKDONET.Events.CloseInspectorEvent());
            }

            // PageType.TheaterMode is never actually produced by ResolvePageType (no page maps to
            // it — Theater Mode is implemented as an IsZenMode overlay toggle, not a navigable
            // page), so this used to be dead code. Worse than just dead: since it unconditionally
            // reset IsNavigationCollapsed to false on every navigation, it would fight IsZenMode's
            // own IsNavigationCollapsed=true if a route change ever fired while zen/theater mode
            // was active. Only restore the default when zen mode isn't the one driving it.
            if (!IsZenMode)
            {
                IsNavigationCollapsed = false;
            }

            // Player visibility is now computed based on CurrentPageType
            RaisePlayerBarVisibility();
            OnPropertyChanged(nameof(IsGlobalSidebarOpen));
            
            _logger.LogInformation("Navigation sync: CurrentPage updated to {PageType}", CurrentPageType);

            // Structure Fix B.2: Reset Search State on Navigation
            // If we have navigated away from Search (or just generally navigating), ensure search state is clean
            // unless we are specifically in a search-related flow (like ImportPreview).
            // But user requested "whenever a navigation event occurs".
            // We'll reset if we are NOT on Search page anymore.
            if (CurrentPageType != PageType.Search)
            {
               SearchViewModel.ResetState();
            }
        }
    }

    // Navigation Methods (lazy-loading pattern)

    private void NavigateToHome()
    {
        _navigationService.NavigateTo("Home");
    }

    private void NavigateToSearch()
    {
        _navigationService.NavigateTo("Search");
    }

    private void FocusSearch()
    {
        // Navigate to search page and focus the search box
        NavigateToSearch();
        _eventBus.Publish(new FocusSearchBoxRequestedEvent());
    }

    private void OpenCommandSearch()
    {
        // These lock the window until they are finished.
        if (Import?.IsOpen == true || Setup?.IsWizardOpen == true || Maintenance?.IsAnyOpen == true) return;
        CommandSearch.Open();
    }

    /// <summary>All tracks, narrowed to what was typed. Other filters go, or they would hide what was found.</summary>
    private void ShowLibrarySearch(string text)
    {
        LibraryViewModel.ShowAllTracks();
        LibraryViewModel.Tracks.ClearFilters();
        LibraryViewModel.Tracks.SearchText = text;
        NavigateToLibrary();
    }

    /// <summary>What the title bar's search can open or do: only commands that already have a button.</summary>
    private IReadOnlyList<SLSKDONET.ViewModels.Shell.AppCommand> BuildAppCommands()
    {
        var player = PlayerViewModel;
        return new SLSKDONET.ViewModels.Shell.AppCommand[]
        {
            new("Home", "dashboard genres start", NavigateHomeCommand),
            new("Library", "tracks playlists music", NavigateLibraryCommand),
            new("Cue Forge", "cues beatgrid grid loops", NavigateCueForgeCommand),
            new("Search Soulseek", "find get music", NavigateSearchCommand),
            new("Import a playlist", "spotify csv link", NavigateImportCommand),
            new("Downloads", "queue inbox projects", NavigateProjectsCommand),
            new("Intake", "new files folder", NavigateIntakeCommand),
            new("Auto-Mix", "transitions flow", NavigateFlowBuilderCommand),
            new("Users", "chat people contacts uploads", NavigateUsersCommand),
            new("Analysis", "scan bpm key", NavigateAnalysisCommand),
            new("Settings", "preferences options", NavigateSettingsCommand),
            new("Backup", "vault restore", NavigateVaultCommand),
            new("Statistics", "numbers stats counts database charts", NavigateStatisticsCommand),
            new("Sets", "labs", NavigateSetsCommand, () => IsCreativeVisible),
            new("Edit Lab", "labs stems", NavigateEditLabCommand, () => IsCreativeVisible),
            new("Now Playing", "player", NavigatePlayerCommand),
            new("Play or pause", "stop resume", PlayPauseCommand),
            new("Next track", "skip", player.NextTrackCommand),
            new("Previous track", "back", player.PreviousTrackCommand),
            new("Show the queue", "up next", player.ToggleQueueCommand),
            new("Full-screen player", "visualizer expand", player.ToggleExpandedPlayerCommand),
            new("Lyrics", "words sing karaoke", player.ToggleLyricsCommand!),
            new("Mini player", "small", player.ToggleMiniPlayerCommand),
            new("Theater mode", "zen fullscreen", ToggleZenModeCommand),
            new("Send feedback", "bug report", SendFeedbackCommand),
            new("Show errors", "problems error log stream", ShowErrorsCommand),
        };
    }

    private void ToggleZenMode()
    {
        IsZenMode = !IsZenMode;
    }

    private void NavigateToLibrary()
    {
        _navigationService.NavigateTo("Library");
    }

    private void NavigateToProjects()
    {
        IsGlobalSidebarOpen = false;
        _navigationService.NavigateTo("Projects");
    }

    private void NavigateToPlayer()
    {
        PlayerViewModel.IsExpandedPlayerOpen = false;
        IsGlobalSidebarOpen = false;
        _navigationService.NavigateTo("NowPlaying");
    }

    private void NavigateToImport()
    {
        _navigationService.NavigateTo("Import");
    }

    private void NavigateToAnalysis()
    {
        _navigationService.NavigateTo("Analysis");
    }

    private void NavigateToEditLab()
    {
        _navigationService.NavigateTo("EditLab");
    }

    private void NavigateToCueForge()
    {
        _navigationService.NavigateTo("CueForge");
    }

    private void NavigateToUsers()
    {
        _navigationService.NavigateTo("Users");
    }

    private void NavigateToFlowBuilder()
    {
        _navigationService.NavigateTo("FlowBuilder");
    }

    /// <summary>
    /// Handles a click on a chat/room notification: navigates to the Users page and asks its
    /// (cached, per-instance-persistent) ViewModel to jump straight to that conversation or room.
    /// </summary>
    private async void HandleOpenConversationRequested(OpenConversationRequestedEvent evt)
    {
        try
        {
            await HandleOpenConversationRequestedCoreAsync(evt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unhandled error opening conversation (Username={Username}, RoomName={RoomName})", evt.Username, evt.RoomName);
        }
    }

    private async Task HandleOpenConversationRequestedCoreAsync(OpenConversationRequestedEvent evt)
    {
        NavigateToUsers();

        if (_navigationService.CurrentPage is Control { DataContext: UsersViewModel usersVm })
        {
            try
            {
                await usersVm.OpenConversationFromNotificationAsync(evt.Username, evt.RoomName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to open conversation from notification (Username={Username}, RoomName={RoomName})", evt.Username, evt.RoomName);
            }
        }
    }

    /// <summary>
    /// Opens the in-app MIX transition designer with the originating playlist. Auto-Mix
    /// persists its own selection independently of professional DJ prep in Workstation.
    /// </summary>
    internal async Task HandleOpenStemWorkspaceRequestAsync(OpenStemWorkspaceRequestEvent evt)
    {
        Task RunOnUiAsync(Action action)
        {
            if (global::Avalonia.Application.Current != null && !Dispatcher.UIThread.CheckAccess())
                return Dispatcher.UIThread.InvokeAsync(action).GetTask();
            action();
            return Task.CompletedTask;
        }

        await RunOnUiAsync(() => IsGlobalSidebarOpen = false);

        var hash = !string.IsNullOrWhiteSpace(evt.Track?.TrackUniqueHash)
            ? evt.Track.TrackUniqueHash
            : evt.Track?.Id.ToString("N");

        if (evt.OpenStemRack)
        {
            await RunOnUiAsync(() => _navigationService.NavigateTo("EditLab"));

            if (_editLabViewModel != null && !string.IsNullOrEmpty(hash))
            {
                try
                {
                    await _editLabViewModel.OpenAndSeparateTrackAsync(
                        hash,
                        evt.Track?.Title,
                        evt.Track?.Artist,
                        evt.Track?.ResolvedFilePath);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to open '{Title}' in Edit Lab for stem separation", evt.Track?.Title);
                    await RunOnUiAsync(() => ShowToast(new SLSKDONET.Services.ToastRequestedEvent(
                        "Edit Lab",
                        $"Couldn't open \"{evt.Track?.Title ?? "track"}\" for stem separation: {ex.Message}",
                        NotificationType.Error,
                        null)));
                }
            }
            return;
        }

        if (_cueForgeViewModel != null && !string.IsNullOrEmpty(hash))
        {
            try
            {
                await _cueForgeViewModel.LoadTrackAsync(hash, evt.Track?.Title ?? string.Empty, evt.Track?.Artist ?? string.Empty);
                _cueForgeViewModel.KeepLoadedTrack();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load '{Title}' in Cue Forge", evt.Track?.Title);
            }
        }

        await RunOnUiAsync(() => _navigationService.NavigateTo("CueForge"));
    }

    private async void HandleOpenFlowBuilderForPlaylist(OpenFlowBuilderForPlaylistEvent evt)
    {
        try
        {
            await HandleOpenFlowBuilderForPlaylistCoreAsync(evt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unhandled error opening playlist {PlaylistId} in Auto-Mix", evt.PlaylistId);
        }
    }

    private async Task HandleOpenFlowBuilderForPlaylistCoreAsync(OpenFlowBuilderForPlaylistEvent evt)
    {
        NavigateToFlowBuilder();
        if (evt.PlaylistId == Guid.Empty)
        {
            _eventBus.Publish(new NotificationEvent(
                "Auto-Mix",
                "Opened Auto-Mix. Select a playlist to edit its in-app MIX transitions.",
                NotificationType.Information));
            return;
        }

        try
        {
            var playlist = _flowBuilderViewModel.Playlists.FirstOrDefault(p => p.Id == evt.PlaylistId);
            if (playlist == null)
            {
                await _flowBuilderViewModel.LoadPlaylistsCommand.Execute().FirstAsync();
                playlist = _flowBuilderViewModel.Playlists.FirstOrDefault(p => p.Id == evt.PlaylistId);
            }

            if (playlist == null)
            {
                _eventBus.Publish(new NotificationEvent(
                    "Auto-Mix",
                    "The originating playlist could not be found. Select another playlist to continue.",
                    NotificationType.Warning));
                return;
            }

            if (!ReferenceEquals(_flowBuilderViewModel.SelectedPlaylist, playlist))
            {
                _flowBuilderViewModel.SelectedPlaylist = playlist;
                await _flowBuilderViewModel.LoadSelectedPlaylistCommand.Execute().FirstAsync();
            }

            _eventBus.Publish(new NotificationEvent(
                "Auto-Mix",
                $"Opened \"{playlist.SourceTitle}\".",
                NotificationType.Success));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to preload playlist {PlaylistId} into Auto-Mix", evt.PlaylistId);
            _eventBus.Publish(new NotificationEvent(
                "Couldn't open playlist in Auto-Mix",
                ex.Message,
                NotificationType.Error));
        }
    }

    /// <summary>
    /// Round-trip half of MixTransitionViewModel's "Fix in Cue Forge" link: Cue Forge's own
    /// "Back to Mix Transition" button (CueForgeViewModel.BackToMixTransitionCommand) publishes
    /// this to get back to exactly the playlist + track pair the user came from, instead of a
    /// dead end once they're done fixing a cue.
    /// </summary>
    /// <summary>Import page "Recent imports" → open that playlist in the Library.</summary>
    private async void HandleOpenPlaylistInLibrary(OpenPlaylistInLibraryEvent evt)
    {
        try
        {
            await HandleOpenPlaylistInLibraryCoreAsync(evt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unhandled error opening playlist {PlaylistId} in the Library", evt.PlaylistId);
        }
    }

    private async Task HandleOpenPlaylistInLibraryCoreAsync(OpenPlaylistInLibraryEvent evt)
    {
        NavigateToLibrary();
        try
        {
            if (evt.PlaylistId == Guid.Empty)
            {
                // "All Tracks" (the import sheet's "Open in Library").
                LibraryViewModel.Projects.LoadAllTracksCommand.Execute(null);
                return;
            }

            var playlist = LibraryViewModel.Projects.AllProjects.FirstOrDefault(p => p.Id == evt.PlaylistId);
            if (playlist == null)
            {
                await LibraryViewModel.Projects.LoadProjectsAsync();
                playlist = LibraryViewModel.Projects.AllProjects.FirstOrDefault(p => p.Id == evt.PlaylistId);
            }

            if (playlist != null) LibraryViewModel.SelectedProject = playlist;
            else _logger.LogWarning("Open playlist: {PlaylistId} not found in the Library", evt.PlaylistId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to open playlist {PlaylistId} in the Library", evt.PlaylistId);
        }
    }

    private async void HandleOpenLibraryForPlaylist(OpenLibraryForPlaylistEvent evt)
    {
        try
        {
            await HandleOpenLibraryForPlaylistCoreAsync(evt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unhandled error preloading playlist {PlaylistId} into Library", evt.PlaylistId);
        }
    }

    private async Task HandleOpenLibraryForPlaylistCoreAsync(OpenLibraryForPlaylistEvent evt)
    {
        NavigateToLibrary();

        try
        {
            var playlist = LibraryViewModel.Projects.AllProjects.FirstOrDefault(p => p.Id == evt.PlaylistId);
            if (playlist == null)
            {
                await LibraryViewModel.Projects.LoadProjectsAsync();
                playlist = LibraryViewModel.Projects.AllProjects.FirstOrDefault(p => p.Id == evt.PlaylistId);
            }

            if (playlist != null)
            {
                LibraryViewModel.SelectedProject = playlist;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to preload playlist {PlaylistId} into Library for Mix Transition round-trip", evt.PlaylistId);
        }

        // Reopens the CONTEXT sidepanel's Mix tab on the exact pair — same event the Library
        // track list's own transition badge publishes (see TrackListViewModel), so this behaves
        // identically to the user clicking that badge themselves.
        ReactiveUI.MessageBus.Current.SendMessage(
            new SLSKDONET.Events.OpenMixTransitionEvent(evt.PlaylistId, evt.OutgoingPlaylistTrackId, evt.IncomingPlaylistTrackId));
    }

    private void UpdateFontSizeResources()
    {
        if (global::Avalonia.Application.Current?.Resources != null)
        {
            global::Avalonia.Application.Current.Resources["FontSizeSmall"] = BaseFontSize * 0.85;
            global::Avalonia.Application.Current.Resources["FontSizeMedium"] = BaseFontSize;
            global::Avalonia.Application.Current.Resources["FontSizeLarge"] = BaseFontSize * 1.2;
            global::Avalonia.Application.Current.Resources["FontSizeXLarge"] = BaseFontSize * 1.4;
        }
    }



    private void ZoomIn() => BaseFontSize += 1;
    private void ZoomOut() => BaseFontSize -= 1;

    // Download Progress Properties (computed from AllGlobalTracks)
    public int SuccessfulCount => AllGlobalTracks.Count(t => t.State == PlaylistTrackState.Completed);
    public int FailedCount => AllGlobalTracks.Count(t => t.State == PlaylistTrackState.Failed);
    public int TodoCount => AllGlobalTracks.Count(t => t.State == PlaylistTrackState.Pending);
    
    // TodoCount changes also notify IsGlobalActivityActive
    public double DownloadProgressPercentage
    {
        get
        {
            var total = AllGlobalTracks.Count;
            if (total == 0) return 0;
            var completed = AllGlobalTracks.Count(t => t.State == PlaylistTrackState.Completed);
            return (double)completed / total * 100;
        }
    }

    // Event Handlers for Global Status
    private void HandleConnectionLifecycleChanged(ConnectionLifecycleStateChangedEvent evt)
    {
        global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => 
        {
            if (evt.Current == nameof(ConnectionLifecycleState.LoggedIn))
            {
                StatusText = "Ready";
            }
            else if (evt.Current == nameof(ConnectionLifecycleState.Connecting))
            {
                StatusText = "Connecting...";
            }
            else if (evt.Current == nameof(ConnectionLifecycleState.LoggingIn))
            {
                StatusText = "Logging in...";
            }
            else if (evt.Current == nameof(ConnectionLifecycleState.CoolingDown))
            {
                StatusText = "Cooling down before reconnect...";
            }
            else if (evt.Current == nameof(ConnectionLifecycleState.Disconnected)
                  && (evt.Reason.StartsWith("login rejected:", StringComparison.OrdinalIgnoreCase)
                   || evt.Reason.StartsWith("connect failed:", StringComparison.OrdinalIgnoreCase)))
            {
                StatusText = "Connection failed";
            }
        });
    }

    private const int MaxVisibleToasts = 4;

    /// <summary>A click on a toast that leads somewhere (e.g. "Queued for download" → Download Center).</summary>
    public void OpenToast(ToastNotificationViewModel toast)
    {
        Toasts.Remove(toast);

        // Update notices carry the exact release page. Open it in the user's browser instead of
        // navigating somewhere in-app; a failure to launch the browser is non-fatal.
        if (!string.IsNullOrWhiteSpace(toast.OpenUrl))
        {
            // Update notices carry the exact release page. Only absolute http/https is opened;
            // a failure to launch the browser is non-fatal (the URL is also in the toast text).
            ExternalUrlHelper.TryOpen(toast.OpenUrl);

            return;
        }

        if (toast.OpenPlaylistId is { } playlistId)
        {
            _eventBus.Publish(new OpenPlaylistInLibraryEvent(playlistId));
            return;
        }

        if (toast.OpenPage == App.ErrorsPage) ShowErrorsCommand.Execute(null);
        else if (toast.OpenPage == "Projects") NavigateProjectsCommand.Execute(null);
        else if (toast.OpenPage != null)
        {
            IsGlobalSidebarOpen = false;
            _navigationService.NavigateTo(toast.OpenPage);
        }
    }

    private void ShowToast(SLSKDONET.Services.ToastRequestedEvent evt, string? openPage = null, Guid? openPlaylistId = null)
    {
        var toast = new ToastNotificationViewModel(evt.Title, evt.Message, evt.Type, openPage ?? evt.OpenPage, evt.OpenUrl, openPlaylistId);
        // Same title + type replaces the visible toast (progress updates); oldest drops off past the cap.
        ToastStack.Show(Toasts, toast, MaxVisibleToasts);

        var lifetime = evt.Duration ?? TimeSpan.FromSeconds(4);
        _ = Task.Delay(lifetime).ContinueWith(_ =>
        {
            Dispatcher.UIThread.Post(() => Toasts.Remove(toast));
        }, TaskScheduler.Default);
    }

    private void OnTrackAdded(PlaylistTrack trackModel)
    {
        global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => 
        {
            var vm = new PlaylistTrackViewModel(trackModel, _eventBus);
            AllGlobalTracks.Add(vm);
            UpdateDownloadsFilter(); // Refresh filter
        });
    }
    
    /// <summary>
    /// Issue #4: Batch handler for bulk track additions from imports or hydration.
    /// Processes all tracks in one UI update cycle to prevent freeze.
    /// </summary>
    private void OnBatchTracksAdded(System.Collections.Generic.IReadOnlyList<(PlaylistTrack Track, PlaylistTrackState? InitialState)> tracksData)
    {
        global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => 
        {
            foreach (var (track, _) in tracksData)
            {
                var vm = new PlaylistTrackViewModel(track, _eventBus);
                AllGlobalTracks.Add(vm);
            }
            UpdateDownloadsFilter(); // Single refresh for all tracks
        });
    }

    private void OnTrackRemoved(string globalId)
    {
        global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => 
        {
            var toRemove = System.Linq.Enumerable.FirstOrDefault(AllGlobalTracks, t => t.GlobalId == globalId);
            if (toRemove != null)
            {
                AllGlobalTracks.Remove(toRemove);
                toRemove.Dispose(); // Fix Memory Leak: Dispose the removed track!
                UpdateDownloadsFilter(); // Refresh filter
            }

        });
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




    private void UpdateDownloadsFilter()
    {
        var search = DownloadsSearchText.Trim();
        var filterIdx = DownloadsFilterIndex;

        IEnumerable<PlaylistTrackViewModel> query = AllGlobalTracks;

        // 1. Apply Search
        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(t => 
                (t.Title?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (t.Artist?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        // 2. Apply State Filter
        // 0=All, 1=Downloading, 2=Completed, 3=Failed, 4=Pending
        if (filterIdx > 0)
        {
            query = filterIdx switch
            {
                1 => query.Where(t => t.State == PlaylistTrackState.Downloading),
                2 => query.Where(t => t.State == PlaylistTrackState.Completed),
                3 => query.Where(t => t.State == PlaylistTrackState.Failed),
                4 => query.Where(t => t.State == PlaylistTrackState.Pending || t.State == PlaylistTrackState.Searching || t.State == PlaylistTrackState.Queued),
                _ => query
            };
        }

        // Update ObservableCollection
        // Note: For large lists this is inefficient, but for <1000 downloads it's fine for now.
        // Optimization: Use DynamicData or similar if list grows large.
        FilteredGlobalTracks = new System.Collections.ObjectModel.ObservableCollection<PlaylistTrackViewModel>(query.ToList());
    }

    internal async Task OnAddToProjectRequested(IEnumerable<PlaylistTrack> tracks, Action? onSaved = null)
    {
        Task RunOnUiAsync(Action action)
        {
            if (global::Avalonia.Application.Current != null && !Dispatcher.UIThread.CheckAccess())
                return Dispatcher.UIThread.InvokeAsync(action).GetTask();
            action();
            return Task.CompletedTask;
        }

        try
        {
            var trackList = tracks.ToList();
            if (!trackList.Any()) return;

            _logger.LogInformation("Showing project picker for {Count} tracks", trackList.Count);

            // 1. Load all projects
            var projects = await _libraryService.LoadAllPlaylistJobsAsync();

            // Filter out "All Tracks" (Guid.Empty) if it's in the list
            projects = projects.Where(p => p.Id != Guid.Empty).ToList();

            if (!projects.Any())
            {
                _logger.LogInformation("No playlists to add tracks to");
                await RunOnUiAsync(() => ShowToast(new SLSKDONET.Services.ToastRequestedEvent(
                    "No playlists yet", "Make a playlist in the Library first, then add tracks to it.", SLSKDONET.Views.NotificationType.Information, null)));
                return;
            }

            // 2. Show Picker
            var selectedProject = await _dialogService.ShowProjectPickerAsync(projects,
                "Add to playlist", $"Choose where {SLSKDONET.Utils.CountFormat.Of(trackList.Count, "track")} will go.", "Add to playlist");
            if (selectedProject != null)
            {
                _logger.LogInformation("Adding tracks to project: {Title}", selectedProject.SourceTitle);

                // 3. Perform addition
                await _libraryService.AddTracksToProjectAsync(trackList, selectedProject.Id);

                // 4. Mark caller items as added and confirm with an in-place toast (keep user on current page).
                string message = $"Added {SLSKDONET.Utils.CountFormat.Of(trackList.Count, "track")} to {selectedProject.SourceTitle}";
                await RunOnUiAsync(() =>
                {
                    onSaved?.Invoke();
                    StatusText = message;
                    ShowToast(
                        new SLSKDONET.Services.ToastRequestedEvent("Added to playlist", message, SLSKDONET.Views.NotificationType.Success, null),
                        openPlaylistId: selectedProject.Id);
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to handle Add to Project request");
            await RunOnUiAsync(() => ShowToast(new SLSKDONET.Services.ToastRequestedEvent(
                "Couldn't add to the playlist", ex.Message, SLSKDONET.Views.NotificationType.Error, null)));
        }
    }
}

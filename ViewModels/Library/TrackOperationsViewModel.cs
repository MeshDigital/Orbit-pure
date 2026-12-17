using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Views;
using SLSKDONET.Events;

namespace SLSKDONET.ViewModels.Library;

/// <summary>
/// Manages track-level operations like play, pause, resume, cancel, retry, etc.
/// Handles download operations and playback integration.
/// </summary>
public class TrackOperationsViewModel : INotifyPropertyChanged, IDisposable
{
    private bool _isDisposed;
    private EventHandler<bool>? _healthChangedHandler;

    private readonly ILogger<TrackOperationsViewModel> _logger;
    private readonly DownloadManager _downloadManager;
    private MainViewModel? _mainViewModel; // Injected post-construction
    private readonly PlayerViewModel _playerViewModel;
    private readonly IFileInteractionService _fileInteractionService;
    private readonly Services.IO.IFileWriteService _fileWriteService; // Phase 11.6 Physical Duplication
    private readonly LibraryService _libraryService; // Phase 11.6 Physical Duplication
    private readonly NativeDependencyHealthService _dependencyHealthService; // Phase 10.5
    private readonly IBulkOperationCoordinator _bulkCoordinator; // Phase 10.5
    private readonly IEventBus _eventBus; // Phase 11.6 Notification
    private readonly IDialogService _dialogService;
    private readonly CueForgeViewModel _cueForgeViewModel;
    private readonly EditLab.EditLabViewModel? _editLabViewModel;
    private readonly INotificationService _notificationService;
    private readonly AnalyzeTrackStructureJob? _cueStructureJob;
    private readonly Services.Repositories.ITrackRepository _trackRepository;
    private readonly Services.Integrations.Serato.SeratoCueExportService? _seratoExport;
    private readonly Services.AudioAnalysis.CueDetrCueService? _cueDetrCues;
    private readonly IDbContextFactory<AppDbContext>? _dbFactory;
    private readonly Services.Sets.ISetProjectService? _setProjects;
    private readonly IServiceProvider? _services;

    /// <summary>
    /// Opens the shared transition editor for the two selected tracks, in selection order (#204
    /// AdHoc). Returns null (after a toast saying why) when it can't; the view shows the window.
    /// </summary>
    public async Task<(MixTransitionViewModel Editor, string Title)?> CreateAdHocTransitionEditorAsync()
    {
        var selected = LibraryViewModel?.Tracks.SelectedTracks?.Where(t => t is not null).ToList() ?? new();
        if (selected.Count != 2)
        {
            _notificationService.Show("Edit transition", "Select exactly two tracks: the one to mix out of first.", NotificationType.Information);
            return null;
        }
        if (_services?.GetService(typeof(MixTransitionViewModel)) is not MixTransitionViewModel editor)
        {
            _logger.LogError("MixTransitionViewModel isn't registered; can't open the transition editor");
            _notificationService.Show("Edit transition", "The transition editor isn't available right now.", NotificationType.Error);
            return null;
        }

        try
        {
            var (from, to) = (selected[0].Model, selected[1].Model);
            if (await editor.LoadAdHocPairAsync(from.TrackUniqueHash, to.TrackUniqueHash))
                return (editor, $"Transition: {from.Title} → {to.Title}");
            _notificationService.Show("Edit transition", editor.StatusMessage ?? "Couldn't open that transition.", NotificationType.Warning);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opening an ad-hoc transition failed");
            _notificationService.Show("Edit transition", $"Couldn't open the transition editor: {ex.Message}", NotificationType.Error);
        }
        editor.Dispose();
        return null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // Commands
    public System.Windows.Input.ICommand PlayTrackCommand { get; }
    public System.Windows.Input.ICommand HardRetryCommand { get; }
    public System.Windows.Input.ICommand PauseCommand { get; }
    public System.Windows.Input.ICommand ResumeCommand { get; }
    public System.Windows.Input.ICommand CancelCommand { get; }
    public System.Windows.Input.ICommand DownloadAlbumCommand { get; }
    public System.Windows.Input.ICommand RemoveTrackCommand { get; }
    public System.Windows.Input.ICommand CloneTrackCommand { get; } // Phase 11.6: Physical Clone
    public System.Windows.Input.ICommand AddToProjectCommand { get; }
    public System.Windows.Input.ICommand RetryOfflineTracksCommand { get; }
    public System.Windows.Input.ICommand OpenFolderCommand { get; }
    public System.Windows.Input.ICommand AddToQueueCommand { get; }
    public System.Windows.Input.ICommand AddSelectedToQueueCommand { get; }
    public System.Windows.Input.ICommand AnalyseTrackCommand { get; }
    public System.Windows.Input.ICommand OpenAuditLogCommand { get; }
    /// <summary>"Locate file…" for the clicked or lead-selected track (moved here from the retired Workstation).</summary>
    public System.Windows.Input.ICommand LocateFileCommand { get; }
    public System.Windows.Input.ICommand OpenInCueForgeCommand { get; }
    /// <summary>New Edit Lab project with the track as its base, then shows the Edit Lab.</summary>
    public System.Windows.Input.ICommand OpenInEditLabCommand { get; }
    public System.Windows.Input.ICommand SetColorTagCommand { get; }
    /// <summary>Parameter "1"-"10" sets the energy by hand on the selected tracks; "" clears it.</summary>
    public System.Windows.Input.ICommand SetManualEnergyCommand { get; }
    public System.Windows.Input.ICommand RegenerateCuesCommand { get; }
    public System.Windows.Input.ICommand RefreshBpmFromTagsCommand { get; }
    /// <summary>Parameter "keep" (default) or "replace" — see <see cref="Services.Integrations.Serato.SeratoWriteMode"/>.</summary>
    public System.Windows.Input.ICommand WriteSeratoCuesCommand { get; }
    /// <summary>Parameter "compare" (ORBIT + CUE-DETR side by side) or "ai" (CUE-DETR only).</summary>
    public System.Windows.Input.ICommand GenerateCuesWithAiCommand { get; }
    /// <summary>Moves the clicked (or all selected) still-pending tracks to the front of the download queue.</summary>
    public System.Windows.Input.ICommand DownloadNextCommand { get; }

    // Phase 10.5: Dependency Warning Property
    public bool AreDependenciesHealthy => _dependencyHealthService.IsHealthy;
    public string DependencyWarningMessage => AreDependenciesHealthy ? string.Empty : "⚠️ CORE TOOLS MISSING: Analysis Disabled";

    public TrackOperationsViewModel(
        ILogger<TrackOperationsViewModel> logger,
        DownloadManager downloadManager,
        PlayerViewModel playerViewModel,
        IFileInteractionService fileInteractionService,
        Services.IO.IFileWriteService fileWriteService,
        LibraryService libraryService,
        NativeDependencyHealthService dependencyHealthService,
        IBulkOperationCoordinator bulkCoordinator,
        IEventBus eventBus,
        IDialogService dialogService,
        CueForgeViewModel cueForgeViewModel,
        INotificationService notificationService,
        Services.Repositories.ITrackRepository trackRepository,
        AnalyzeTrackStructureJob? cueStructureJob = null,
        Services.Integrations.Serato.SeratoCueExportService? seratoExport = null,
        Services.AudioAnalysis.CueDetrCueService? cueDetrCues = null,
        EditLab.EditLabViewModel? editLabViewModel = null,
        IDbContextFactory<AppDbContext>? dbFactory = null,
        Services.Sets.ISetProjectService? setProjects = null,
        IServiceProvider? services = null)
    {
        _services = services;
        _editLabViewModel = editLabViewModel;
        _dbFactory = dbFactory;
        _setProjects = setProjects;
        _logger = logger;
        _downloadManager = downloadManager;
        _playerViewModel = playerViewModel;
        _fileInteractionService = fileInteractionService;
        _fileWriteService = fileWriteService;
        _libraryService = libraryService;
        _dependencyHealthService = dependencyHealthService;
        _bulkCoordinator = bulkCoordinator;
        _eventBus = eventBus;
        _dialogService = dialogService;
        _cueForgeViewModel = cueForgeViewModel;
        _notificationService = notificationService;
        _trackRepository = trackRepository;
        _cueStructureJob = cueStructureJob;
        _seratoExport = seratoExport;
        _cueDetrCues = cueDetrCues;

        // Subscribe to dynamic health updates
        _healthChangedHandler = (s, healthy) =>
        {
             Avalonia.Threading.Dispatcher.UIThread.Post(() =>
             {
                 OnPropertyChanged(nameof(AreDependenciesHealthy));
                 OnPropertyChanged(nameof(DependencyWarningMessage));
             });
        };
        _dependencyHealthService.HealthChanged += _healthChangedHandler;


        // Initialize commands
        PlayTrackCommand = new RelayCommand<PlaylistTrackViewModel>(ExecutePlayTrack);
        HardRetryCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteHardRetry);
        PauseCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecutePause);
        ResumeCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteResume);
        CancelCommand = new RelayCommand<PlaylistTrackViewModel>(ExecuteCancel);
        DownloadAlbumCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteDownloadAlbum);
        RemoveTrackCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteRemoveTrack);
        CloneTrackCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteCloneTrack); // Phase 11.6
        AddToProjectCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteAddToProject);
        RetryOfflineTracksCommand = new AsyncRelayCommand(ExecuteRetryOfflineTracks);
        OpenFolderCommand = new RelayCommand<PlaylistTrackViewModel>(ExecuteOpenFolder);
        AddToQueueCommand = new RelayCommand<PlaylistTrackViewModel>(ExecuteAddToQueue);
        AddSelectedToQueueCommand = new RelayCommand(ExecuteAddSelectedToQueue);
        AnalyseTrackCommand = new RelayCommand<PlaylistTrackViewModel>(ExecuteAnalyseTrack);
        RegenerateCuesCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteRegenerateCues);
        RefreshBpmFromTagsCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteRefreshBpmFromTags);
        OpenAuditLogCommand = new RelayCommand<PlaylistTrackViewModel>(ExecuteOpenAuditLog);
        LocateFileCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(t => LocateFileAsync((t ?? LibraryViewModel?.Tracks.LeadSelectedTrack)?.Model));
        _locateSubscription = eventBus.GetEvent<LocateTrackFileRequestEvent>()
            .Subscribe(evt => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = LocateFileAsync(evt.Track)));
        OpenInCueForgeCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteOpenInCueForge);
        OpenInEditLabCommand = new AsyncRelayCommand<PlaylistTrackViewModel>(ExecuteOpenInEditLab);
        SetColorTagCommand = new RelayCommand<string>(ExecuteSetColorTag);
        SetManualEnergyCommand = new RelayCommand<string>(ExecuteSetManualEnergy);
        WriteSeratoCuesCommand = new AsyncRelayCommand<string>(ExecuteWriteSeratoCues);
        GenerateCuesWithAiCommand = new AsyncRelayCommand<string>(ExecuteGenerateCuesWithAi);
        DownloadNextCommand = new RelayCommand<PlaylistTrackViewModel>(ExecuteDownloadNext);
    }

    /// <summary>
    /// "Download next": pins the clicked track (or every selected track) to the very top of the
    /// download queue via DownloadManager.BumpTrackToTop. Only tracks that are still waiting
    /// (Pending/Paused/Stalled) can be moved; the toast says how many actually were.
    /// </summary>
    private void ExecuteDownloadNext(PlaylistTrackViewModel? track)
    {
        var selected = LibraryViewModel?.Tracks.SelectedTracks?.ToList() ?? [];
        var targets = selected.Count > 0 ? selected : (track != null ? [track] : []);
        var pending = targets.Where(t => t.CanBumpToTop && !string.IsNullOrEmpty(t.GlobalId)).ToList();
        if (pending.Count == 0)
        {
            _notificationService.Show("Download next", "None of the selected tracks are waiting to download.", Views.NotificationType.Information);
            return;
        }

        // Bump in reverse so the first selected track ends up first in the queue.
        for (int i = pending.Count - 1; i >= 0; i--)
            _downloadManager.BumpTrackToTop(pending[i].GlobalId);

        _notificationService.Show("Download next",
            pending.Count == 1 ? $"\"{pending[0].Title}\" moved to the front of the download queue."
                               : $"{pending.Count} tracks moved to the front of the download queue.",
            Views.NotificationType.Success);
    }

    /// <summary>
    /// Regenerates the selected tracks' auto cues with CUE-DETR in the loop, so its opinion can be
    /// judged on the waveform: "compare" keeps ORBIT's cues (marked ✓AI where CUE-DETR agrees) and
    /// adds CUE-DETR's other points as cyan "AI" cues; "ai" shows CUE-DETR's points alone. The model
    /// runs once per track (~10 s) and is cached, so switching back and forth is instant after that.
    /// "Regenerate Cues → ORBIT analysis" restores the normal cues. Hand-placed cues are kept.
    /// </summary>
    private async Task ExecuteGenerateCuesWithAi(string? modeText)
    {
        if (_cueDetrCues == null) return;
        if (!_cueDetrCues.IsModelAvailable)
        {
            if (!await OfferCueDetrDownloadAsync())
                return;
        }
        var mode = modeText == "ai" ? Engine.Analysis.CueDetr.CueSourceMode.AiOnly : Engine.Analysis.CueDetr.CueSourceMode.Compare;
        var selected = LibraryViewModel?.Tracks.SelectedTracks?.ToList() ?? [];
        var targets = selected.Count > 0
            ? selected
            : LibraryViewModel?.Tracks.LeadSelectedTrack is { } lead ? new List<PlaylistTrackViewModel> { lead } : new List<PlaylistTrackViewModel>();
        if (targets.Count == 0) return;
        if (targets.Count > 3)
            _notificationService.Show("CUE-DETR",
                $"Running CUE-DETR on {targets.Count} tracks — about {Math.Ceiling(targets.Count * 13 / 60.0)} min the first time (results are cached).",
                Views.NotificationType.Information);

        int done = 0, cues = 0, agreed = 0, ai = 0;
        var problems = new List<string>();
        async Task<bool> RunOne(PlaylistTrackViewModel t, System.Threading.CancellationToken ct)
        {
            var hash = t.Model?.TrackUniqueHash;
            if (string.IsNullOrEmpty(hash)) { lock (problems) problems.Add($"{t.Title}: no track id"); return false; }
            var r = await _cueDetrCues.RegenerateAsync(hash, t.Model?.ResolvedFilePath, mode, ct);
            if (!r.Success) { lock (problems) problems.Add($"{t.Title}: {r.Error}"); return false; }
            System.Threading.Interlocked.Increment(ref done);
            System.Threading.Interlocked.Add(ref cues, r.CueCount);
            System.Threading.Interlocked.Add(ref agreed, r.Agreed);
            System.Threading.Interlocked.Add(ref ai, r.AiPoints);
            return true;
        }

        if (targets.Count == 1) await RunOne(targets[0], default);
        else
        {
            if (_bulkCoordinator.IsRunning) return;
            await _bulkCoordinator.RunOperationAsync(targets, RunOne, mode == Engine.Analysis.CueDetr.CueSourceMode.AiOnly ? "CUE-DETR Cues" : "Compare Cues (ORBIT + CUE-DETR)");
        }

        string summary = mode == Engine.Analysis.CueDetr.CueSourceMode.AiOnly
            ? $"{SLSKDONET.Utils.CountFormat.Of(done, "track")}: {SLSKDONET.Utils.CountFormat.Of(cues, "CUE-DETR cue", "CUE-DETR cues")}, shown in cyan as \"AI n\"."
            : $"{SLSKDONET.Utils.CountFormat.Of(done, "track")}: {SLSKDONET.Utils.CountFormat.Of(agreed, "ORBIT cue", "ORBIT cues")} marked ✓AI where CUE-DETR agrees; CUE-DETR's other points added as cyan \"AI\" cues ({SLSKDONET.Utils.CountFormat.N(ai)} AI points in total).";
        if (problems.Count > 0) summary += $" Skipped {problems.Count}: {string.Join("; ", problems.Take(3))}";
        _notificationService.Show("CUE-DETR", summary, problems.Count == 0 ? Views.NotificationType.Success : Views.NotificationType.Warning);
    }

    /// <summary>
    /// Offers to download the optional CUE-DETR model (~159 MB) via <see cref="Services.Components.ComponentManager"/>
    /// when invoked from the track menu without the model installed. Returns true when the model is ready to run.
    /// </summary>
    internal async Task<bool> OfferCueDetrDownloadAsync()
    {
        var components = _services?.GetService(typeof(Services.Components.ComponentManager)) as Services.Components.ComponentManager;
        var def = components?.Find("cue-detr");
        if (components == null || def is not { CanDownload: true })
        {
            _notificationService.Show(
                "CUE-DETR",
                "The optional CUE-DETR model (~159 MB) isn't installed. Download it in Settings → Components.",
                Views.NotificationType.Warning);
            return false;
        }

        var confirmed = await _dialogService.ConfirmAsync(
            "Download AI cue model (CUE-DETR)?",
            "CUE-DETR (~159 MB) is an optional download that suggests DJ cue points from the audio. Download it now?",
            "Download (159 MB)",
            "Not now");
        if (!confirmed) return false;

        _notificationService.Show("CUE-DETR", "Downloading AI cue model (~159 MB)…", Views.NotificationType.Information);
        var result = await components.InstallAsync(def);
        _notificationService.Show(
            result.Success ? "CUE-DETR installed" : "CUE-DETR download failed",
            result.Message,
            result.Success ? Views.NotificationType.Success : Views.NotificationType.Error);

        return result.Success && (_cueDetrCues?.IsModelAvailable ?? false);
    }

    /// <summary>
    /// Writes the selected tracks' cues into their files as Serato Markers2 (Serato DJ and Mixxx
    /// read them straight from the file). "keep" leaves cues already set in Serato alone and uses
    /// free slots; "replace" swaps all of the file's cues/loops for ORBIT's after a confirmation.
    /// </summary>
    private async Task ExecuteWriteSeratoCues(string? modeText)
    {
        if (_seratoExport == null) return;
        var mode = modeText == "replace" ? Services.Integrations.Serato.SeratoWriteMode.Replace : Services.Integrations.Serato.SeratoWriteMode.KeepExisting;
        var selected = LibraryViewModel?.Tracks.SelectedTracks?.ToList() ?? [];
        var targets = selected.Count > 0
            ? selected
            : LibraryViewModel?.Tracks.LeadSelectedTrack is { } lead ? new List<PlaylistTrackViewModel> { lead } : new List<PlaylistTrackViewModel>();
        if (targets.Count == 0) return;

        if (mode == Services.Integrations.Serato.SeratoWriteMode.Replace && !await _dialogService.ConfirmAsync(
                "Replace Serato cues",
                $"Replace all hot cues and saved loops in {SLSKDONET.Utils.CountFormat.Of(targets.Count, "file")} with ORBIT's cues? Cues you set in Serato for these tracks will be lost. Track colour and BPM lock are kept.",
                "Replace", "Cancel"))
            return;

        int cues = 0, files = 0;
        var problems = new List<string>();
        async Task<bool> WriteOne(PlaylistTrackViewModel t, System.Threading.CancellationToken ct)
        {
            var path = t.Model?.ResolvedFilePath;
            var hash = t.Model?.TrackUniqueHash;
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(hash)) { problems.Add($"{t.Title}: no file"); return false; }
            var result = await _seratoExport.WriteAsync(path, hash, mode, ct);
            if (!result.Success) { problems.Add($"{t.Title}: {result.Error}"); return false; }
            System.Threading.Interlocked.Add(ref cues, result.CuesWritten + result.LoopsWritten);
            System.Threading.Interlocked.Increment(ref files);
            return true;
        }

        if (targets.Count == 1) await WriteOne(targets[0], default);
        else
        {
            if (_bulkCoordinator.IsRunning) return;
            await _bulkCoordinator.RunOperationAsync(targets, WriteOne, "Write Serato Cues");
        }

        var message = $"Wrote {SLSKDONET.Utils.CountFormat.Of(cues, "cue")} to {SLSKDONET.Utils.CountFormat.Of(files, "file")}." + (problems.Count > 0 ? $" Skipped {SLSKDONET.Utils.CountFormat.N(problems.Count)}: {string.Join("; ", problems.Take(3))}" : "");
        _notificationService.Show("Serato cues", message, problems.Count == 0 ? Views.NotificationType.Success : Views.NotificationType.Warning);
    }

    public void SetMainViewModel(MainViewModel mainViewModel)
    {
        _mainViewModel = mainViewModel;
    }

    private async Task ExecuteCloneTrack(PlaylistTrackViewModel? vm)
    {
        if (vm?.Model == null || string.IsNullOrEmpty(vm.Model.ResolvedFilePath))
        {
            _eventBus.Publish(new NotificationEvent("Clone Track", "Select a track with an available local file.", NotificationType.Warning));
            return;
        }

        try 
        {
            var sourcePath = vm.Model.ResolvedFilePath;
            var directory = System.IO.Path.GetDirectoryName(sourcePath);
            var fileName = System.IO.Path.GetFileNameWithoutExtension(sourcePath);
            var extension = System.IO.Path.GetExtension(sourcePath);
            
            if (string.IsNullOrEmpty(directory))
            {
                _eventBus.Publish(new NotificationEvent("Clone Track", "The track's containing folder could not be determined.", NotificationType.Warning));
                return;
            }

            // 1. Generate descriptive new name
            var newPath = System.IO.Path.Combine(directory, $"{fileName} (Clone){extension}");
            int counter = 1;
            while (System.IO.File.Exists(newPath))
            {
                newPath = System.IO.Path.Combine(directory, $"{fileName} (Clone {++counter}){extension}");
            }

            _logger.LogInformation("Cloning track '{Title}' to '{Path}'", vm.Title, newPath);

            // 2. Physical Atomic Copy
            var copySuccess = await _fileWriteService.CopyFileAtomicAsync(sourcePath, newPath);
            if (!copySuccess) throw new System.IO.IOException("Failed to duplicate file on disk.");

            // 3. Register in Engine
            var clone = await _libraryService.CreatePhysicalCloneAsync(vm.Model, newPath);

            _logger.LogInformation("Clone successful. New Track ID: {Id}", clone.Id);

            // 4. Trigger UI Refresh
            _eventBus.Publish(new TrackAddedEvent(clone, PlaylistTrackState.Completed));
            _eventBus.Publish(new NotificationEvent("Clone Track", $"Created a copy of '{vm.Title}' and added it to the Library.", NotificationType.Success));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Clone operation failed");
            _eventBus.Publish(new NotificationEvent("Couldn't clone track", ex.Message, NotificationType.Error));
        }
    }

    private async Task ExecuteAddToProject(PlaylistTrackViewModel? track)
    {
        if (track == null || track.Model == null) return;
        
        var selectedTracks = LibraryViewModel?.Tracks.SelectedTracks;
        var toAdd = new System.Collections.Generic.List<PlaylistTrack>();

        if (selectedTracks != null && selectedTracks.Contains(track))
        {
            toAdd.AddRange(selectedTracks.Select(t => t.Model));
            
            // Loop through selected tracks to update metadata if needed
            // The original intent seemed to be updating the track being operated on.
            // When adding to project, we might want to refresh metadata?
            // Or maybe this was just a snippet inserted for testing?
            // Assuming we update the prompt track for now as per the snippet location.
            // But since we are inside a bulk block, maybe strictly 'track' is enough?
            // The snippet was:
            var result = track.Model; 
            if (result != null)
            {
                await _libraryService.UpdatePlaylistTrackAsync(result);
            }
        }
        else
        {
            toAdd.Add(track.Model);
            var result = track.Model; 
            if (result != null)
            {
                await _libraryService.UpdatePlaylistTrackAsync(result);
            }
        }

        _logger.LogInformation("Requesting Add To Project for {Count} tracks", toAdd.Count);
        _eventBus.Publish(new AddToProjectRequestEvent(toAdd));
    }

    private LibraryViewModel? LibraryViewModel => _mainViewModel?.LibraryViewModel;

    /// <summary>
    /// Sets the energy by hand (1-10) on every selected track, or clears it with "" so the
    /// measured value shows again. Same targets as <see cref="ExecuteSetColorTag"/>.
    /// </summary>
    private void ExecuteSetManualEnergy(string? level)
    {
        int? energy = null;
        if (!string.IsNullOrEmpty(level))
        {
            if (!int.TryParse(level, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                || parsed is < 1 or > 10)
            {
                _logger.LogWarning("Set energy: ignored invalid level '{Level}'", level);
                return;
            }
            energy = parsed;
        }

        var targets = SelectedOrLeadTracks();
        if (targets.Count == 0) return;

        foreach (var track in targets)
            track.ManualEnergy = energy;

        _logger.LogInformation("Set energy {Energy} by hand on {Count} track(s)", energy?.ToString() ?? "(cleared)", targets.Count);
    }

    private System.Collections.Generic.List<PlaylistTrackViewModel> SelectedOrLeadTracks()
    {
        var selected = LibraryViewModel?.Tracks.SelectedTracks?.ToList();
        if (selected != null && selected.Count > 0) return selected;
        return LibraryViewModel?.Tracks.LeadSelectedTrack is { } lead
            ? new System.Collections.Generic.List<PlaylistTrackViewModel> { lead }
            : new System.Collections.Generic.List<PlaylistTrackViewModel>();
    }

    /// <summary>
    /// Applies a colour tag (Rekordbox-style hex, or null to clear) to every currently
    /// selected track, falling back to the lead-selected track when nothing is multi-selected.
    /// </summary>
    private void ExecuteSetColorTag(string? colorHex)
    {
        // XAML CommandParameter can't carry a literal null, so "Clear" swatches pass "" instead.
        if (colorHex == string.Empty) colorHex = null;

        var targets = SelectedOrLeadTracks();
        if (targets.Count == 0) return;

        foreach (var track in targets)
        {
            track.ColorTag = colorHex;
        }

        _logger.LogInformation("Set colour tag '{Colour}' on {Count} track(s)", colorHex ?? "(none)", targets.Count);
    }

    private void ExecutePlayTrack(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null) return;

        var filePath = track.Model?.ResolvedFilePath;
        if (string.IsNullOrEmpty(filePath))
        {
            _logger.LogWarning("Cannot play track - no resolved file path");
            _notificationService.Show(
                "Playback unavailable",
                $"'{track.Title}' isn't downloaded yet. Download it before playback.",
                NotificationType.Warning);
            return;
        }

        if (!System.IO.File.Exists(filePath))
        {
            _logger.LogWarning("Cannot play track - file does not exist: {Path}", filePath);
            _notificationService.Show(
                "Audio file missing",
                $"The file for '{track.Title}' can't be found. Relink or restore it, then try again.",
                NotificationType.Warning);
            return;
        }

        _logger.LogInformation("Playing track: {Artist} - {Title}", track.Artist, track.Title);

        // Mix on: play this track and keep mixing through the rest of the playlist from here,
        // instead of playing it on its own.
        if (LibraryViewModel?.Tracks.IsMixModeEnabled == true && track.Model is { PlaylistId: var playlistId } model && playlistId != Guid.Empty)
        {
            _ = PlayPlaylistFromTrackAsync(playlistId, model.Id, track);
            return;
        }

        // Clear queue and add this track
        _playerViewModel.ClearQueue();
        _playerViewModel.AddToQueue(track);
    }

    /// <summary>Queues the playlist (downloaded tracks, playlist order) and starts at
    /// <paramref name="startTrackId"/>, with Mix on — the same request the playlist Play button
    /// sends, so every following pair crossfades with its saved transition.</summary>
    private async Task PlayPlaylistFromTrackAsync(Guid playlistId, Guid startTrackId, PlaylistTrackViewModel fallback)
    {
        try
        {
            var tracks = await _libraryService.LoadPlaylistTracksAsync(playlistId);
            var playable = tracks.Where(t => !string.IsNullOrEmpty(t.ResolvedFilePath)).ToList();
            if (playable.Any(t => t.Id == startTrackId))
            {
                _eventBus.Publish(new PlayAlbumRequestEvent(playable, MixModeEnabled: true, StartTrackId: startTrackId));
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't queue the playlist for mix playback; playing the track on its own");
        }

        _playerViewModel.ClearQueue();
        _playerViewModel.AddToQueue(fallback);
    }

    private void ExecuteAddToQueue(PlaylistTrackViewModel? track)
    {
        if (track == null)
        {
            ExecuteAddSelectedToQueue();
            return;
        }

        var selectedTracks = LibraryViewModel?.Tracks.SelectedTracks?.ToList() ?? [];
        var shouldQueueSelection = selectedTracks.Count > 1 && selectedTracks.Contains(track);
        var tracksToQueue = shouldQueueSelection ? selectedTracks : new System.Collections.Generic.List<PlaylistTrackViewModel> { track };

        int added = 0;
        foreach (var candidate in tracksToQueue)
        {
            _playerViewModel.AddToQueue(candidate);
            added++;
        }

        _logger.LogInformation("Queued {Count} track(s) into player queue from Library", added);
        _notificationService.Show(
            "Queue updated",
            added == 1 ? $"'{track.Title}' was added to the queue." : $"{added} tracks were added to the queue.",
            NotificationType.Success);
    }

    private void ExecuteAddSelectedToQueue()
    {
        var selected = LibraryViewModel?.Tracks.SelectedTracks?.ToList() ?? [];
        if (!selected.Any())
        {
            _notificationService.Show("Queue unchanged", "Select one or more tracks first.", NotificationType.Information);
            return;
        }

        int added = 0;
        foreach (var track in selected)
        {
            _playerViewModel.AddToQueue(track);
            added++;
        }

        _logger.LogInformation("Queued {Count} selected track(s) into player queue from Library", added);
        _notificationService.Show(
            "Queue updated",
            added == 1 ? "1 selected track was added to the queue." : $"{added} selected tracks were added to the queue.",
            NotificationType.Success);
    }

    private void ExecuteAnalyseTrack(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null) return;
        _eventBus.Publish(new Models.TrackAnalysisRequestedEvent(track.GlobalId));
        _logger.LogInformation("Analysis queued for track: {Title}", track.Title);
    }

    /// <summary>
    /// Re-maps cue points from this track's (or, if multiple rows are selected, every selected
    /// track's) already-persisted analysis data — no full re-analysis. The fast path for picking
    /// up a CueGenerationService logic change without re-decoding audio; see
    /// AnalyzeTrackStructureJob.RegenerateCuesOnlyAsync. Tracks that have never been fully
    /// analysed are skipped (nothing to re-map cues from) and counted separately.
    /// </summary>
    private async Task ExecuteRegenerateCues(PlaylistTrackViewModel? track)
    {
        if (_cueStructureJob == null) return;

        var selectedTracks = LibraryViewModel?.Tracks.SelectedTracks?.ToList() ?? [];
        var operateOnSelection = track != null && selectedTracks.Count > 1 && selectedTracks.Contains(track);
        var targets = operateOnSelection
            ? selectedTracks
            : (track ?? LibraryViewModel?.Tracks.LeadSelectedTrack) is { } single
                ? new List<PlaylistTrackViewModel> { single }
                : new List<PlaylistTrackViewModel>();

        if (targets.Count == 0) return;

        if (targets.Count == 1)
        {
            var ok = await _cueStructureJob.RegenerateCuesOnlyAsync(targets[0].GlobalId);
            _notificationService.Show("Regenerate Cues",
                ok ? $"Regenerated cues for '{targets[0].Title}'." : $"'{targets[0].Title}' hasn't been analysed yet — nothing to regenerate from.",
                ok ? Views.NotificationType.Success : Views.NotificationType.Warning);
            return;
        }

        if (_bulkCoordinator.IsRunning) return;
        await _bulkCoordinator.RunOperationAsync(
            targets,
            (t, ct) => _cueStructureJob.RegenerateCuesOnlyAsync(t.GlobalId, ct),
            "Regenerate Cues");
    }

    /// <summary>
    /// Re-reads each track's file-embedded BPM tag (TagLib BeatsPerMinute) and, when present and
    /// plausible, stores it as TagBPM and (unless the track has a manual override) the primary
    /// BPM — the backfill path for tracks imported before file-tag BPM was trusted over Essentia.
    /// See LibraryFolderScannerService.CreateLibraryEntry for the same read at fresh import, and
    /// TrackRepository.UpdateTagBpmAsync/DatabaseService.SyncDenormalizedFeaturesAsync for why this
    /// sticks across future re-analysis. Tracks with no BPM tag on the file are skipped and counted
    /// separately (mirrors ExecuteRegenerateCues's "nothing to do" handling above).
    /// </summary>
    private async Task ExecuteRefreshBpmFromTags(PlaylistTrackViewModel? track)
    {
        var selectedTracks = LibraryViewModel?.Tracks.SelectedTracks?.ToList() ?? [];
        var operateOnSelection = track != null && selectedTracks.Count > 1 && selectedTracks.Contains(track);
        var targets = operateOnSelection
            ? selectedTracks
            : (track ?? LibraryViewModel?.Tracks.LeadSelectedTrack) is { } single
                ? new List<PlaylistTrackViewModel> { single }
                : new List<PlaylistTrackViewModel>();

        if (targets.Count == 0) return;

        if (targets.Count == 1)
        {
            var ok = await TryRefreshBpmFromTagAsync(targets[0]);
            _notificationService.Show("Refresh BPM from Tags",
                ok ? $"Updated BPM for '{targets[0].Title}' from its file tag." : $"'{targets[0].Title}' has no BPM tag on file — nothing to update.",
                ok ? Views.NotificationType.Success : Views.NotificationType.Warning);
            return;
        }

        if (_bulkCoordinator.IsRunning) return;
        await _bulkCoordinator.RunOperationAsync(
            targets,
            (t, ct) => TryRefreshBpmFromTagAsync(t),
            "Refresh BPM from Tags");
    }

    private async Task<bool> TryRefreshBpmFromTagAsync(PlaylistTrackViewModel track)
    {
        var filePath = track.Model?.ResolvedFilePath;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        try
        {
            using var file = TagLib.File.Create(filePath);
            var rawTagBpm = file.Tag.BeatsPerMinute; // uint — same bound as LibraryFolderScannerService.CreateLibraryEntry
            if (rawTagBpm is < 60 or > 220) return false;

            await _trackRepository.UpdateTagBpmAsync(track.GlobalId, rawTagBpm);
            _eventBus.Publish(new Models.TrackMetadataUpdatedEvent(track.GlobalId));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Refresh BPM from tags failed for {Title}", track.Title);
            return false;
        }
    }

    /// <summary>
    /// Reported directly by the user: clicking "Hard Retry" on a bad-content track (e.g. a
    /// download that completed but is only 30 seconds long) did nothing visible — no error, no
    /// confirmation, nothing. Two stacked causes: (1) no notification was ever shown for either
    /// outcome, and (2) DownloadManager.HardRetryTrack only resets in-memory state for a track
    /// it's still actively tracking — a track that already reached "Downloaded" has long since
    /// left that working set, so the method silently had nothing to do.
    /// </summary>
    private async Task ExecuteHardRetry(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null) return;

        _logger.LogInformation("Hard retry for track: {Title}", track.Title);

        try
        {
            var retriedActiveDownload = await _downloadManager.HardRetryTrack(track.GlobalId);

            if (!retriedActiveDownload)
            {
                // Not an active/recent download — re-queue from scratch instead, mirroring
                // LibraryViewModel.Commands.ExecuteForceRedownloadAsync's reset-and-requeue recipe
                // for a single track. Deleting the existing file matters: without it, the
                // "file already on disk" dedup fast-path would just see the bad file and skip
                // redownloading it again.
                _downloadManager.CancelTrack(track.GlobalId);

                if (!string.IsNullOrEmpty(track.Model.ResolvedFilePath) && File.Exists(track.Model.ResolvedFilePath))
                {
                    try
                    {
                        File.Delete(track.Model.ResolvedFilePath);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not delete existing file during hard retry for {Title}", track.Title);
                    }
                }

                track.Model.ResolvedFilePath = string.Empty;
                track.Model.Priority = 0;
                track.Model.Status = TrackStatus.Missing;
                track.Model.IsClearedFromDownloadCenter = false;

                await _libraryService.SavePlaylistTracksAsync(new List<PlaylistTrack> { track.Model });
                await Task.Delay(100);
                _downloadManager.QueueTracks(new List<PlaylistTrack> { track.Model });
            }

            _notificationService.Show("Hard Retry", $"Re-downloading '{track.Title}' from scratch.", NotificationType.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Hard retry failed for track: {Title}", track.Title);
            _notificationService.Show("Hard Retry Failed", ex.Message, NotificationType.Error);
        }
    }

    private async Task ExecutePause(PlaylistTrackViewModel? track)
    {
        if (track == null) return;
        _logger.LogInformation("Pausing track: {Title}", track.Title);
        await _downloadManager.PauseTrackAsync(track.GlobalId);
    }

    private async Task ExecuteResume(PlaylistTrackViewModel? track)
    {
        if (track == null) return;
        _logger.LogInformation("Resuming track: {Title}", track.Title);
        await _downloadManager.ResumeTrackAsync(track.GlobalId);
    }

    private void ExecuteCancel(PlaylistTrackViewModel? track)
    {
        if (track == null) return;
        _logger.LogInformation("Cancelling track: {Title}", track.Title);
        _downloadManager.CancelTrack(track.GlobalId);
    }

    private async Task ExecuteDownloadAlbum(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null) return;

        var album = track.Album?.Trim();
        if (string.IsNullOrWhiteSpace(album))
        {
            _logger.LogWarning("Download album skipped: selected track has no album metadata");
            _eventBus.Publish(new NotificationEvent("Download Album", "Track has no album metadata.", NotificationType.Warning));
            return;
        }

        var sameAlbumTracks = (LibraryViewModel?.Tracks.CurrentProjectTracks ?? [])
            .Where(t => t.Model != null
                && string.Equals(t.Album?.Trim(), album, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(t.Model.ResolvedFilePath))
            .ToList();

        if (sameAlbumTracks.Count == 0 && _mainViewModel != null)
        {
            sameAlbumTracks = _mainViewModel.AllGlobalTracks
                .Where(t => t.Model != null
                    && string.Equals(t.Album?.Trim(), album, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(t.Model.ResolvedFilePath))
                .ToList();
        }

        if (sameAlbumTracks.Count == 0)
        {
            _logger.LogWarning("Download album found no tracks for album: {Album}", album);
            _eventBus.Publish(new NotificationEvent("Download Album", $"No tracks found for album \"{album}\".", NotificationType.Warning));
            return;
        }

        var queueBatch = sameAlbumTracks
            .Select(t => t.Model)
            .Where(m => m != null)
            .GroupBy(m => m.TrackUniqueHash)
            .Select(g => g.First())
            .ToList();

        foreach (var candidate in queueBatch)
        {
            candidate.Priority = 0;
        }

        _downloadManager.QueueTracks(queueBatch);

        _logger.LogInformation(
            "Queued {Count} track(s) for album download: {Artist} - {Album}",
            queueBatch.Count,
            track.Artist,
            album);
        _eventBus.Publish(new NotificationEvent(
            "Download Album",
            $"Queued {queueBatch.Count} track{(queueBatch.Count == 1 ? string.Empty : "s")} from \"{album}\".",
            NotificationType.Success));

        await Task.CompletedTask;
    }

    private async Task ExecuteRemoveTrack(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null) return;

        var label = string.IsNullOrWhiteSpace(track.Title) ? track.GlobalId : $"{track.ArtistName} - {track.TrackTitle}";

        // "Remove from playlist" only makes sense when a specific playlist is actually in
        // view — in All Tracks there's no single playlist to scope the removal to.
        var selectedProject = LibraryViewModel?.SelectedProject;
        var canRemoveFromPlaylist = selectedProject is { Id: var pid } && pid != Guid.Empty;

        var choice = await _dialogService.ShowRemoveTrackChoiceAsync(label, canRemoveFromPlaylist, selectedProject?.SourceTitle);

        switch (choice)
        {
            case Views.Avalonia.Controls.RemoveTrackChoice.RemoveFromPlaylist:
                try
                {
                    _logger.LogInformation("Removing track {Title} from playlist {Playlist} only", track.Title, selectedProject!.SourceTitle);
                    await _libraryService.RemoveTracksFromPlaylistAsync(selectedProject.Id, new List<Guid> { track.Model.Id });
                    _logger.LogInformation("Track removed from playlist");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to remove track from playlist");
                    _eventBus.Publish(new NotificationEvent("Remove Track", "Failed to remove track from playlist.", NotificationType.Error));
                }
                break;

            case Views.Avalonia.Controls.RemoveTrackChoice.DeletePermanently:
                try
                {
                    _logger.LogInformation("Deleting track from disk and history: {Title}", track.Title);
                    // Must happen first and finish (synchronous, not fire-and-forget) — NAudio
                    // keeps the file open for as long as it's the loaded/playing track, so
                    // deleting before this releases the handle fails silently.
                    _playerViewModel.StopIfCurrentTrack(track.GlobalId);
                    await _downloadManager.DeleteTrackFromDiskAndHistoryAsync(track.GlobalId);
                    _logger.LogInformation("Track deleted successfully");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete track");
                    _eventBus.Publish(new NotificationEvent("Remove Track", "Failed to delete track.", NotificationType.Error));
                }
                break;

            case Views.Avalonia.Controls.RemoveTrackChoice.Cancel:
            default:
                break;
        }
    }

    private async Task ExecuteRetryOfflineTracks()
    {
        try
        {
            _logger.LogInformation("Retrying all offline tracks");
            
            if (_mainViewModel == null)
            {
                _eventBus.Publish(new NotificationEvent("Retry Failed Tracks", "The Library is not ready yet. Try again shortly.", NotificationType.Warning));
                return;
            }
            
            var offlineTracks = _mainViewModel.AllGlobalTracks
                .Where(t => t.State == PlaylistTrackState.Failed)
                .ToList();

            _logger.LogInformation("Found {Count} failed tracks to retry", offlineTracks.Count);
            if (offlineTracks.Count == 0)
            {
                _eventBus.Publish(new NotificationEvent("Retry Failed Tracks", "There are no failed tracks to retry.", NotificationType.Information));
                return;
            }

            _eventBus.Publish(new NotificationEvent(
                "Retry Failed Tracks",
                $"Submitting {offlineTracks.Count} failed track{(offlineTracks.Count == 1 ? string.Empty : "s")} for another download attempt…",
                NotificationType.Information));

            foreach (var track in offlineTracks)
            {
                await _downloadManager.HardRetryTrack(track.GlobalId);
                await Task.Delay(100); // Small delay to avoid overwhelming the system
            }

            _logger.LogInformation("Retry offline tracks completed");
            _eventBus.Publish(new NotificationEvent(
                "Retry Failed Tracks",
                $"Submitted {offlineTracks.Count} track{(offlineTracks.Count == 1 ? string.Empty : "s")} for another download attempt.",
                NotificationType.Success));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retry offline tracks");
            _eventBus.Publish(new NotificationEvent("Couldn't retry failed tracks", ex.Message, NotificationType.Error));
        }
    }

    private void ExecuteOpenFolder(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null) return;

        var filePath = track.Model?.ResolvedFilePath;
        if (string.IsNullOrEmpty(filePath))
        {
            _logger.LogWarning("Cannot open folder - no resolved file path");
            _eventBus.Publish(new NotificationEvent("Open Folder", "Track has no local file path.", NotificationType.Warning));
            return;
        }

        try
        {
            var directory = System.IO.Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory) && System.IO.Directory.Exists(directory))
            {
                // Open folder in file explorer
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = directory,
                    UseShellExecute = true,
                    Verb = "open"
                });
                _logger.LogInformation("Opened folder: {Directory}", directory);
            }
            else
            {
                _logger.LogWarning("Directory does not exist: {Directory}", directory);
                _eventBus.Publish(new NotificationEvent("Open Folder", "Folder not found on disk.", NotificationType.Warning));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open folder");
            _eventBus.Publish(new NotificationEvent("Open Folder", "Could not open folder.", NotificationType.Error));
        }
    }


    private void ExecuteOpenAuditLog(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null) return;

        var trackHash = string.IsNullOrWhiteSpace(track.Model?.TrackUniqueHash)
            ? track.Model?.Id.ToString("N")
            : track.Model?.TrackUniqueHash;

        if (string.IsNullOrEmpty(trackHash)) return;

        ReactiveUI.MessageBus.Current.SendMessage(SLSKDONET.Events.OpenInspectorEvent.Create(
            new SLSKDONET.ViewModels.Diagnostics.BlackBoxTerminalViewModel(trackHash), 
            "Library.TrackSelection.AuditLog"));
    }

    private IDisposable? _locateSubscription;

    /// <summary>
    /// Lets the user pick the moved or renamed file for a track and re-points the library at it;
    /// cues, grids and analysis stay attached (they're keyed by the track, not the path).
    /// </summary>
    internal async Task LocateFileAsync(PlaylistTrack? track)
    {
        if (track == null)
        {
            _notificationService.Show("Locate file", "Select a track first.", NotificationType.Warning);
            return;
        }
        try
        {
            var result = await TrackRelink.RelinkAsync(track, _libraryService, _fileInteractionService);
            switch (result.Outcome)
            {
                case TrackRelinkOutcome.Cancelled:
                    return;
                case TrackRelinkOutcome.InvalidFile:
                    _notificationService.Show("Locate file", "That file doesn't exist. Nothing was changed.", NotificationType.Warning);
                    return;
                case TrackRelinkOutcome.MissingIdentity:
                    _notificationService.Show("Locate file", "This row has no library identity yet, so it can't be re-pointed safely. Nothing was changed.", NotificationType.Warning);
                    return;
            }
            track.ResolvedFilePath = result.FilePath!;
            track.Status = TrackStatus.Downloaded;
            if (track.AvailabilityState is TrackAvailabilityState.Ghost or TrackAvailabilityState.QueuedForDownload or TrackAvailabilityState.Downloading)
                track.AvailabilityState = TrackAvailabilityState.LocalUnanalyzed;
            _notificationService.Show("File located",
                $"{track.Artist} – {track.Title} now points at {System.IO.Path.GetFileName(result.FilePath)}. Cues, grid and analysis were kept.",
                NotificationType.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Locate file failed for {Hash}", track.TrackUniqueHash);
            _notificationService.Show("Locate file failed", ex.Message, NotificationType.Error);
        }
    }

    /// <summary>
    /// "Add to Set" submenu entries: the most recent active sets, then "New set…". Refreshed each
    /// time the track context menu opens (<see cref="RefreshSetMenuAsync"/>).
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<SetMenuEntry> SetMenuEntries { get; } = new();

    private SLSKDONET.Services.Sets.ISetProjectService? Sets =>
        _setProjects ?? (_dbFactory is null ? null : new SLSKDONET.Services.Sets.SetProjectService(_dbFactory));

    /// <summary>Reloads the "Add to Set" submenu. Failures are logged and leave just "New set…".</summary>
    public async Task RefreshSetMenuAsync()
    {
        IReadOnlyList<SLSKDONET.Services.Sets.SetSummary> recent = Array.Empty<SLSKDONET.Services.Sets.SetSummary>();
        try
        {
            if (Sets is { } sets)
                recent = (await sets.GetSetsAsync(includeArchived: false)).Take(8).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't load sets for the Add to Set menu");
        }

        SetMenuEntries.Clear();
        foreach (var set in recent)
        {
            var id = set.Id;
            var name = set.Name;
            SetMenuEntries.Add(new SetMenuEntry(name, new AsyncRelayCommand(() => AddSelectionToSetAsync(id, name))));
        }
        SetMenuEntries.Add(new SetMenuEntry("New set…", new AsyncRelayCommand(() => AddSelectionToSetAsync(null, null))));
    }

    /// <summary>Appends the selected tracks (or the clicked one) to a set; a null id creates a new set first.</summary>
    private async Task AddSelectionToSetAsync(Guid? setId, string? setName)
    {
        var selected = LibraryViewModel?.Tracks.SelectedTracks?.ToList() ?? [];
        if (selected.Count == 0 && LibraryViewModel?.Tracks.LeadSelectedTrack is { } lead)
            selected.Add(lead);
        var hashes = selected
            .Select(t => t.Model?.TrackUniqueHash)
            .Where(h => !string.IsNullOrEmpty(h))
            .Cast<string>()
            .ToList();
        if (hashes.Count == 0)
        {
            _notificationService.Show("Add to Set", "Select a track that's in your library first.", NotificationType.Warning);
            return;
        }
        if (Sets is not { } sets)
        {
            _logger.LogError("Add to Set unavailable: no database factory was injected");
            _notificationService.Show("Add to Set", "Sets are unavailable right now.", NotificationType.Error);
            return;
        }

        try
        {
            if (setId is null)
            {
                var created = await sets.CreateSetAsync();
                (setId, setName) = (created.Id, created.Name);
            }

            var added = 0;
            foreach (var hash in hashes)
                if (await sets.AppendTrackAsync(setId.Value, hash) is not null)
                    added++;

            if (added == 0)
                _notificationService.Show("Add to Set", $"\"{setName}\" no longer exists.", NotificationType.Warning);
            else
                _notificationService.Show("Add to Set",
                    $"Added {Utils.CountFormat.Of(added, "track")} to \"{setName}\". Open Sets to arrange it.",
                    NotificationType.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Add to Set failed for set {SetId}", setId);
            _notificationService.Show("Add to Set", $"Couldn't add to the set: {ex.Message}", NotificationType.Error);
        }
    }

    private async Task ExecuteOpenInCueForge(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null) return;

        var hash = string.IsNullOrWhiteSpace(track.Model?.TrackUniqueHash)
            ? track.Model?.Id.ToString("N")
            : track.Model?.TrackUniqueHash;
        if (string.IsNullOrEmpty(hash)) return;

        // Sync browser sidebar to the playlist that contains this track
        _cueForgeViewModel.SetPlaylistContext(LibraryViewModel?.SelectedProject);

        await _cueForgeViewModel.LoadTrackAsync(hash, track.Title, track.Artist);
        // This is an explicit "open this track", not a plain visit to Cue Forge (which follows the
        // playing track), so keep it for this visit.
        _cueForgeViewModel.KeepLoadedTrackForThisVisit();
        _eventBus.Publish(new Models.NavigateToPageEvent("CueForge"));
        _notificationService.Show("Cue Forge", $"Opened '{track.Title}' in Cue Forge.", NotificationType.Success);
    }

    private async Task ExecuteOpenInEditLab(PlaylistTrackViewModel? track)
    {
        track ??= LibraryViewModel?.Tracks.LeadSelectedTrack;
        if (track == null)
        {
            _notificationService.Show("Edit Lab", "Select a track to open in Edit Lab.", NotificationType.Warning);
            return;
        }

        if (_editLabViewModel == null)
        {
            _notificationService.Show("Edit Lab", "Edit Lab is unavailable in the current application state.", NotificationType.Warning);
            return;
        }

        var hash = string.IsNullOrWhiteSpace(track.Model?.TrackUniqueHash)
            ? track.Model?.Id.ToString("N")
            : track.Model?.TrackUniqueHash;
        if (string.IsNullOrEmpty(hash))
        {
            _notificationService.Show("Edit Lab", "This track has no stable library identity yet.", NotificationType.Warning);
            return;
        }

        try
        {
            await _editLabViewModel.OpenWithTrackAsync(hash, track.Title, track.Artist, track.Model?.ResolvedFilePath);
            _eventBus.Publish(new Models.NavigateToPageEvent("EditLab"));
            _notificationService.Show("Edit Lab", $"Opened '{track.Title}' in Edit Lab.", NotificationType.Success);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Open in Edit Lab failed for {Hash}", hash);
            _notificationService.Show("Couldn't open in Edit Lab", ex.Message, Views.NotificationType.Error);
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _locateSubscription?.Dispose();
        if (_healthChangedHandler != null)
        {
            _dependencyHealthService.HealthChanged -= _healthChangedHandler;
        }
        _isDisposed = true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

}

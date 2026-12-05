using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Export;
using SLSKDONET.Services.Vault;
using SLSKDONET.Utils;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Vault;

/// <summary>One playlist in the "Selected playlists" list, with its tick.</summary>
public sealed class DriveCopyPlaylistRow : ReactiveObject
{
    private readonly Action _changed;
    private bool _isChecked;
    private bool _isShown = true;

    public DriveCopyPlaylistRow(PlaylistJob playlist, bool isChecked, Action changed)
    {
        Playlist = playlist;
        _isChecked = isChecked;
        _changed = changed;
    }

    public PlaylistJob Playlist { get; }
    public Guid Id => Playlist.Id;
    public string Title => Playlist.SourceTitle;
    public string TracksText => Playlist.TotalTracks == 1 ? "1 track" : $"{CountFormat.N(Playlist.TotalTracks)} tracks";

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (value == _isChecked) return;
            this.RaiseAndSetIfChanged(ref _isChecked, value);
            _changed();
        }
    }

    /// <summary>Matches the search box.</summary>
    public bool IsShown { get => _isShown; set => this.RaiseAndSetIfChanged(ref _isShown, value); }
}

/// <summary>
/// The Backup page's "Selected playlists" choice (#727): pick a drive (USB stick, SSD, phone, MP3
/// player), tick playlists, see what it takes against the space free, copy. The drive remembers its
/// playlists, so the next copy to it starts with them ticked and only adds what changed.
/// </summary>
public sealed class DriveCopyViewModel : ReactiveObject
{
    private readonly DriveCopyService _service;
    private readonly IDialogService _dialogs;
    private readonly ILogger _logger;
    private readonly AsyncRelayCommand _chooseDriveCommand;
    private readonly AsyncRelayCommand _copyCommand;
    private readonly RelayCommand _pauseCommand;
    private readonly RelayCommand _clearCommand;
    private readonly Dictionary<Guid, DriveCopyPlaylist> _loaded = new();
    private CancellationTokenSource? _cts;
    private string? _destination;
    private DriveCopyPlan? _plan;
    private bool _isBusy;
    private bool _isLoading;
    private bool _loadedOnce;
    private bool _rekordboxFile;
    private string _search = string.Empty;
    private double _progress;
    private string _progressText = string.Empty;
    private string _currentFile = string.Empty;
    private string? _resultText;
    private bool _resultIsWarning;
    private string? _errorText;
    private int _planVersion;

    public DriveCopyViewModel(DriveCopyService service, IDialogService dialogs, ILogger logger)
    {
        _service = service;
        _dialogs = dialogs;
        _logger = logger;
        _chooseDriveCommand = new AsyncRelayCommand(ChooseDriveAsync, () => !IsBusy);
        _copyCommand = new AsyncRelayCommand(CopyAsync, () => !IsBusy && _destination != null && CheckedCount > 0 && _plan is { Fits: true });
        _pauseCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        _clearCommand = new RelayCommand(() => { foreach (var r in Rows) r.IsChecked = false; }, () => !IsBusy && CheckedCount > 0);
    }

    public AsyncRelayCommand ChooseDriveCommand => _chooseDriveCommand;
    public AsyncRelayCommand CopyCommand => _copyCommand;
    public RelayCommand PauseCommand => _pauseCommand;
    public RelayCommand ClearCommand => _clearCommand;

    public ObservableCollection<DriveCopyPlaylistRow> Rows { get; } = new();

    public bool HasDrive => _destination != null;
    public string DriveText => _destination ?? "No drive chosen";
    public bool HasPlaylists => Rows.Count > 0;
    public bool HasNoPlaylists => _loadedOnce && Rows.Count == 0;
    public bool IsLoading { get => _isLoading; private set { this.RaiseAndSetIfChanged(ref _isLoading, value); RaiseAll(); } }
    public int CheckedCount => Rows.Count(r => r.IsChecked);
    public bool HasChecked => CheckedCount > 0;
    public string CheckedText => CheckedCount == 1 ? "1 playlist ticked" : $"{CountFormat.N(CheckedCount)} playlists ticked";

    /// <summary>Also write PIONEER/rekordbox.xml, for preparing a DJ USB in Rekordbox.</summary>
    public bool RekordboxFile { get => _rekordboxFile; set => this.RaiseAndSetIfChanged(ref _rekordboxFile, value); }

    public string Search
    {
        get => _search;
        set
        {
            this.RaiseAndSetIfChanged(ref _search, value ?? string.Empty);
            foreach (var row in Rows)
                row.IsShown = _search.Length == 0 || row.Title.Contains(_search, StringComparison.CurrentCultureIgnoreCase);
        }
    }

    /// <summary>"3 playlists · 212 songs · 1.4 GB to copy (2.1 GB in all) · 28 GB free".</summary>
    public string PlanText => _plan is not { } p ? string.Empty
        : $"{CountFormat.N(p.Tracks)} song" + (p.Tracks == 1 ? "" : "s")
          + (p.ToCopy == 0 ? " · all on the drive already" : $" · {NumFormat.Size(p.BytesToCopy)} to copy")
          + $" ({NumFormat.Size(p.BytesOnDrive)} in all)"
          + (p.FreeBytes is long free ? $" · {NumFormat.Size(free)} free" : "")
          + (p.NotDownloaded > 0 ? $" · {CountFormat.N(p.NotDownloaded)} not downloaded yet" : "");
    public bool HasPlan => _plan != null && HasDrive && CheckedCount > 0;

    /// <summary>What's still needed before the copy can start.</summary>
    public string HintText => !HasPlaylists ? string.Empty
        : !HasDrive ? "Choose a drive to see what the copy takes and whether it fits."
        : CheckedCount == 0 ? "Tick the playlists to copy."
        : string.Empty;
    public bool HasHint => HintText.Length > 0;
    public bool PlanTooBig => _plan is { Fits: false } && HasDrive && CheckedCount > 0;

    public bool IsBusy { get => _isBusy; private set { this.RaiseAndSetIfChanged(ref _isBusy, value); RaiseAll(); } }
    public double Progress { get => _progress; private set => this.RaiseAndSetIfChanged(ref _progress, value); }
    public string ProgressText { get => _progressText; private set => this.RaiseAndSetIfChanged(ref _progressText, value); }
    public string CurrentFile { get => _currentFile; private set => this.RaiseAndSetIfChanged(ref _currentFile, value); }
    public string? ResultText { get => _resultText; private set { this.RaiseAndSetIfChanged(ref _resultText, value); RaiseAll(); } }
    public bool HasHealthyResult => !string.IsNullOrEmpty(_resultText) && !_resultIsWarning;
    public bool HasWarningResult => !string.IsNullOrEmpty(_resultText) && _resultIsWarning;
    public string? ErrorText { get => _errorText; private set { this.RaiseAndSetIfChanged(ref _errorText, value); RaiseAll(); } }
    public bool HasError => !string.IsNullOrEmpty(_errorText);

    /// <summary>Loads the playlist list (once; again after a copy). Ticks what the chosen drive remembers.</summary>
    public async Task LoadAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        try
        {
            var ticked = new HashSet<Guid>(Rows.Where(r => r.IsChecked).Select(r => r.Id));
            if (_destination != null && ticked.Count == 0)
                ticked.UnionWith(DriveCopyService.LoadRemembered(_destination));
            var playlists = await _service.ListPlaylistsAsync();
            Rows.Clear();
            foreach (var p in playlists)
                Rows.Add(new DriveCopyPlaylistRow(p, ticked.Contains(p.Id), OnTicksChanged));
            Search = _search;
            _loadedOnce = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Copy to drive: loading playlists failed");
            ErrorText = "Couldn't load your playlists: " + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
        await RefreshPlanAsync();
    }

    private async Task ChooseDriveAsync()
    {
        var folder = await _dialogs.OpenFolderDialogAsync("Choose the drive or folder to copy playlists to");
        if (string.IsNullOrWhiteSpace(folder)) return;
        if (DriveCopyService.CheckDestination(folder) is { } problem)
        {
            ErrorText = problem;
            return;
        }
        ErrorText = null;
        ResultText = null;
        _destination = folder;
        var remembered = DriveCopyService.LoadRemembered(folder);
        if (remembered.Count > 0)
            foreach (var row in Rows) row.IsChecked = remembered.Contains(row.Id);
        RaiseAll();
        await RefreshPlanAsync();
    }

    private void OnTicksChanged()
    {
        ResultText = null;
        RaiseAll();
        _ = RefreshPlanAsync();
    }

    /// <summary>Re-measures the ticked playlists against the drive. A newer request wins over a slower older one.</summary>
    private async Task RefreshPlanAsync()
    {
        var version = ++_planVersion;
        if (_destination is not { } destination || CheckedCount == 0)
        {
            _plan = null;
            RaiseAll();
            return;
        }
        try
        {
            var chosen = await LoadChosenAsync();
            var plan = await Task.Run(() => DriveCopyService.Plan(destination, chosen));
            if (version != _planVersion) return;
            _plan = plan;
        }
        catch (Exception ex)
        {
            if (version != _planVersion) return;
            _logger.LogWarning(ex, "Copy to drive: measuring the copy failed");
            _plan = null;
            ErrorText = "Couldn't measure the copy: " + ex.Message;
        }
        RaiseAll();
    }

    private async Task<List<DriveCopyPlaylist>> LoadChosenAsync()
    {
        var chosen = new List<DriveCopyPlaylist>();
        foreach (var row in Rows.Where(r => r.IsChecked).ToList())
        {
            if (!_loaded.TryGetValue(row.Id, out var playlist))
                _loaded[row.Id] = playlist = await _service.LoadAsync(row.Playlist);
            chosen.Add(playlist);
        }
        return chosen;
    }

    private async Task CopyAsync()
    {
        if (_destination is not { } destination) return;
        ErrorText = null;
        ResultText = null;
        _cts = new CancellationTokenSource();
        IsBusy = true;
        ProgressText = "Getting ready…";
        Progress = 0;
        try
        {
            _loaded.Clear(); // copy what the playlists hold now, not what was read when they were ticked
            var chosen = await LoadChosenAsync();
            var progress = new Progress<VaultProgress>(p =>
            {
                Progress = p.Total == 0 ? 0 : (double)p.Done / p.Total;
                ProgressText = $"Copying {CountFormat.N(p.Done + 1)} of {CountFormat.N(p.Total)}";
                CurrentFile = p.Current ?? string.Empty;
            });
            var result = await _service.CopyAsync(destination, chosen, RekordboxFile, progress, _cts.Token);
            _resultIsWarning = !result.IsHealthy;
            ResultText = result.Summary + (RekordboxFile && result.RekordboxProblem == null
                ? " For CDJs, import PIONEER/rekordbox.xml into Rekordbox and use its Export to device."
                : string.Empty);
        }
        catch (OperationCanceledException)
        {
            _resultIsWarning = true;
            ResultText = "Paused. What was copied stays on the drive; copy again to finish.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Copy to drive {Destination} failed", destination);
            ErrorText = ex.Message;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
            await RefreshPlanAsync();
        }
    }

    private void RaiseAll()
    {
        foreach (var name in new[]
                 {
                     nameof(HasDrive), nameof(DriveText), nameof(HasPlaylists), nameof(HasNoPlaylists), nameof(CheckedCount),
                     nameof(HasChecked), nameof(CheckedText), nameof(HintText), nameof(HasHint), nameof(PlanText), nameof(HasPlan), nameof(PlanTooBig),
                     nameof(HasHealthyResult), nameof(HasWarningResult), nameof(HasError),
                 })
            this.RaisePropertyChanged(name);
        _chooseDriveCommand.RaiseCanExecuteChanged();
        _copyCommand.RaiseCanExecuteChanged();
        _pauseCommand.RaiseCanExecuteChanged();
        _clearCommand.RaiseCanExecuteChanged();
    }
}

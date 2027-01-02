using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.Utils;
using SLSKDONET.Services.Intake;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Intake;

/// <summary>One choice in a row's action menu.</summary>
public sealed record IntakeActionOption(IntakeAction Action, string Label)
{
    public static string LabelFor(IntakeAction action) => action switch
    {
        IntakeAction.Keep => "Add to library",
        IntakeAction.Replace => "Replace my copy",
        IntakeAction.Upgrade => "Find a better copy",
        IntakeAction.Skip => "Leave on drive",
        _ => "—",
    };
}

/// <summary>One lane in the filter strip.</summary>
public sealed class IntakeLaneFilter : ReactiveObject
{
    private int _count;
    private bool _isSelected;

    public IntakeLaneFilter(IntakeLane? lane, string label, bool failed = false)
    {
        Lane = lane;
        Label = label;
        IsFailedFilter = failed;
    }

    public IntakeLane? Lane { get; }
    public bool IsFailedFilter { get; }

    /// <summary>Shows only this lane (set by the page's view model).</summary>
    public System.Windows.Input.ICommand? SelectCommand { get; internal set; }
    public string Label { get; }
    public int Count { get => _count; set { this.RaiseAndSetIfChanged(ref _count, value); this.RaisePropertyChanged(nameof(Text)); } }
    public string Text => $"{Label} {CountFormat.N(Count)}";
    public bool IsSelected { get => _isSelected; set => this.RaiseAndSetIfChanged(ref _isSelected, value); }
}

/// <summary>One file in the review list.</summary>
public sealed class IntakeRowViewModel : ReactiveObject
{
    private readonly Func<IntakeRowViewModel, IntakeAction, Task> _setAction;
    private IntakeActionOption? _selectedAction;
    private bool _suppress;
    private bool _isPreviewing;

    public IntakeRowViewModel(IntakeItemEntity item, Func<IntakeRowViewModel, IntakeAction, Task> setAction,
        Action<IntakeRowViewModel>? togglePreview = null, Action<IntakeRowViewModel>? compare = null)
    {
        _setAction = setAction;
        if (togglePreview != null) PreviewCommand = new RelayCommand(() => togglePreview(this));
        if (compare != null && item.MatchKind != IntakeMatchKind.None && !string.IsNullOrEmpty(item.MatchedTrackHash)
            && item.Status != IntakeItemStatus.Failed)
            CompareCommand = new RelayCommand(() => compare(this));
        Item = item;
        TagCleanupPreview = IntakeTagCleanupPreview.Build(item);
        ActionOptions = IntakeApplyService.AllowedActions(item)
            .Select(a => new IntakeActionOption(a, IntakeActionOption.LabelFor(a)))
            .ToList();
        _selectedAction = ActionOptions.FirstOrDefault(o => o.Action == item.Action);
    }

    public IntakeItemEntity Item { get; }
    public string Id => Item.Id;

    /// <summary>Play / stop a preview of this file from the drive (null when no preview player).</summary>
    public RelayCommand? PreviewCommand { get; }
    public bool CanPreview => PreviewCommand != null && Item.Status != IntakeItemStatus.Failed;

    /// <summary>Opens your copy vs this file side by side (#653); only for files matching a library track.</summary>
    public RelayCommand? CompareCommand { get; }
    public bool CanCompare => CompareCommand != null;
    public bool IsPreviewing { get => _isPreviewing; set { this.RaiseAndSetIfChanged(ref _isPreviewing, value); this.RaisePropertyChanged(nameof(IsNotPreviewing)); } }
    public bool IsNotPreviewing => !_isPreviewing;
    public IntakeLane Lane => Item.Lane;

    public string TitleText => Item.Artist != null && Item.Title != null
        ? $"{Item.Artist} – {Item.Title}"
        : System.IO.Path.GetFileNameWithoutExtension(Item.SourcePath);

    public string PathText => Item.RelativePath;

    public string QualityText => IntakeClassifier.Format(Item.Extension).ToUpperInvariant()
        + (Item.BitrateKbps > 0 ? $" {Item.BitrateKbps}" : string.Empty);

    public string DurationText => Item.DurationSeconds > 0
        ? NumFormat.Duration(Item.DurationSeconds)
        : "–";

    public string ReasonText => Item.Status == IntakeItemStatus.Failed ? Item.Error ?? "Couldn't be checked" : Item.Reason ?? string.Empty;

    /// <summary>Preview of #550 tag-cleanup changes if this file is kept (#657); null when tags look clean.</summary>
    public string? TagCleanupPreview { get; }
    public bool HasTagCleanupPreview => !string.IsNullOrEmpty(TagCleanupPreview);

    public string LaneText => Item.Status == IntakeItemStatus.Failed ? "Failed" : Item.Lane switch
    {
        IntakeLane.BetterCopy => "Better copy",
        IntakeLane.Pending => "Waiting",
        var l => l.ToString(),
    };

    public bool IsDecided => Item.Status is IntakeItemStatus.Applied or IntakeItemStatus.Skipped;
    public bool CanChoose => Item.Status == IntakeItemStatus.Scanned;
    public string DoneText => Item.Status switch
    {
        IntakeItemStatus.Applied => Item.AppliedPath != null ? "Done · " + Item.AppliedPath : "Done",
        IntakeItemStatus.Skipped => "Left on the drive",
        _ => string.Empty,
    };

    public IReadOnlyList<IntakeActionOption> ActionOptions { get; }

    public IntakeActionOption? SelectedAction
    {
        get => _selectedAction;
        set
        {
            if (value == null || Equals(value, _selectedAction)) return;
            this.RaiseAndSetIfChanged(ref _selectedAction, value);
            if (!_suppress) _ = _setAction(this, value.Action);
        }
    }

    /// <summary>Shows an action the service saved, without saving it again.</summary>
    internal void ShowAction(IntakeAction action)
    {
        Item.Action = action;
        _suppress = true;
        try { SelectedAction = ActionOptions.FirstOrDefault(o => o.Action == action); }
        finally { _suppress = false; }
    }
}

/// <summary>How the review list is sorted (#656): by clicking a column caption.</summary>
public enum IntakeSort { Path, Track, Format, Time, Lane }

/// <summary>A place kept files can go (#654): the library's download folder, or another Library Source.</summary>
public sealed record IntakeDestinationOption(string Label, string? Path)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Intake page (epic #632): pick a drive or folder, watch it being checked, review each file's
/// lane and pre-ticked action, change what you disagree with, and Apply. One session is open at a
/// time; an unfinished one (scan cancelled, ORBIT closed, some files failed) is offered again.
/// </summary>
public sealed class IntakeViewModel : ReactiveObject, IDisposable
{
    private readonly SLSKDONET.Services.IO.ConnectedDrives? _drives;
    private readonly IntakeScanService _scan;
    private readonly IntakeApplyService _apply;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDialogService _dialogs;
    private readonly INotificationService? _notifications;
    private readonly ILogger<IntakeViewModel> _logger;
    private readonly INavigationService? _navigation;
    private readonly SLSKDONET.Services.Audio.ILibraryPreviewPlayer? _preview;
    private readonly IIntakeCompareService? _compare;
    private IntakeRowViewModel? _previewRow;
    private IntakeCompareViewModel? _comparison;
    private readonly AsyncRelayCommand _chooseSourceCommand;
    private readonly AsyncRelayCommand _resumeScanCommand;
    private readonly RelayCommand _cancelCommand;
    private readonly AsyncRelayCommand _applyCommand;
    private readonly AsyncRelayCommand _closeSessionCommand;
    private readonly AsyncRelayCommand _exportIssuesCsvCommand;
    private readonly AsyncRelayCommand _retryFailedCommand;
    private readonly RelayCommand _openBackupCommand;
    private string _spaceText = string.Empty;
    private bool _hasSpaceProblem;
    private bool _showBackupLink;
    private CancellationTokenSource? _workCts;
    private List<IntakeRowViewModel> _allRows = new();
    private IntakeSessionEntity? _session;
    private bool _isBusy;
    private bool _isScanning;
    private bool _isApplying;
    private bool _isLoading;
    private double _progress;
    private string _progressText = string.Empty;
    private string _currentFile = string.Empty;
    private string? _errorText;
    private string? _resultText;
    private bool _deepDecodeCheck = true;
    private IReadOnlyList<IntakeRowViewModel> _rows = Array.Empty<IntakeRowViewModel>();
    private bool _loaded;
    private bool _disposed;

    public IntakeViewModel(
        IntakeScanService scan,
        IntakeApplyService apply,
        IDbContextFactory<AppDbContext> dbFactory,
        IDialogService dialogs,
        ILogger<IntakeViewModel> logger,
        INotificationService? notifications = null,
        INavigationService? navigation = null,
        SLSKDONET.Services.Audio.ILibraryPreviewPlayer? preview = null,
        IIntakeCompareService? compare = null,
        SLSKDONET.Services.IO.ConnectedDrives? drives = null)
    {
        _drives = drives;
        RefreshSourcesCommand = new AsyncRelayCommand(RefreshSourcesAsync);
        _compare = compare;
        _scan = scan;
        _apply = apply;
        _dbFactory = dbFactory;
        _dialogs = dialogs;
        _logger = logger;
        _notifications = notifications;
        _navigation = navigation;
        _preview = preview;
        if (_preview != null) _preview.PreviewStopped += OnPreviewStopped;

        _chooseSourceCommand = new AsyncRelayCommand(ChooseSourceAsync, () => !IsBusy);
        _resumeScanCommand = new AsyncRelayCommand(() => RunScanAsync(_session!.Id), () => !IsBusy && HasUnfinishedScan);
        StartChosenCommand = new AsyncRelayCommand(StartChosenAsync);
        CancelChoiceCommand = new RelayCommand(() => FolderChoice = null);
        _cancelCommand = new RelayCommand(() => _workCts?.Cancel(), () => IsBusy);
        _applyCommand = new AsyncRelayCommand(ApplyAsync, () => !IsBusy && IsReviewing && DecisionsCount > 0);
        _closeSessionCommand = new AsyncRelayCommand(CloseSessionAsync, () => !IsBusy && HasSession);
        _exportIssuesCsvCommand = new AsyncRelayCommand(ExportIssuesCsvAsync, () => !IsBusy && HasSession);
        _retryFailedCommand = new AsyncRelayCommand(RetryFailedAsync, () => !IsBusy && FailedCount > 0);
        _openBackupCommand = new RelayCommand(() => _navigation?.NavigateTo("Vault"), () => _navigation != null);
        SetShownKeepCommand = new AsyncRelayCommand(() => SetShownAsync(IntakeAction.Keep), () => !IsBusy && ShownChoosableCount > 0);
        SetShownSkipCommand = new AsyncRelayCommand(() => SetShownAsync(IntakeAction.Skip), () => !IsBusy && ShownChoosableCount > 0);
        SetShownUpgradeCommand = new AsyncRelayCommand(() => SetShownAsync(IntakeAction.Upgrade), () => !IsBusy && ShownChoosableCount > 0);
        SetShownReplaceCommand = new AsyncRelayCommand(() => SetShownAsync(IntakeAction.Replace), () => !IsBusy && ShownChoosableCount > 0);

        LaneFilters = new ObservableCollection<IntakeLaneFilter>
        {
            new(null, "All"),
            new(IntakeLane.Good, "Good"),
            new(IntakeLane.BetterCopy, "Better copy"),
            new(IntakeLane.Duplicate, "Duplicate"),
            new(IntakeLane.Suspicious, "Suspicious"),
            new(IntakeLane.Reject, "Reject"),
            new(null, "Failed", failed: true),
        };
        LaneFilters[0].IsSelected = true;
        foreach (var f in LaneFilters)
        {
            var filter = f;
            filter.SelectCommand = new RelayCommand(() => SelectLane(filter));
        }
    }

    public AsyncRelayCommand ChooseSourceCommand => _chooseSourceCommand;
    public AsyncRelayCommand ResumeScanCommand => _resumeScanCommand;
    public RelayCommand CancelCommand => _cancelCommand;
    public AsyncRelayCommand ApplyCommand => _applyCommand;
    public AsyncRelayCommand CloseSessionCommand => _closeSessionCommand;
    public AsyncRelayCommand ExportIssuesCsvCommand => _exportIssuesCsvCommand;
    public AsyncRelayCommand RetryFailedCommand => _retryFailedCommand;
    public RelayCommand OpenBackupCommand => _openBackupCommand;
    public AsyncRelayCommand SetShownKeepCommand { get; }
    public AsyncRelayCommand SetShownSkipCommand { get; }
    public AsyncRelayCommand SetShownUpgradeCommand { get; }
    public AsyncRelayCommand SetShownReplaceCommand { get; }

    /// <summary>Files in the current lane whose action can still be changed.</summary>
    public int ShownChoosableCount => _rows.Count(r => r.CanChoose);
    public string SetShownText => $"Set all {CountFormat.N(ShownChoosableCount)} shown to";
    public int FailedCount => _allRows.Count(r => r.Item.Status == IntakeItemStatus.Failed);
    public bool HasFailed => FailedCount > 0;
    public string RetryFailedText => $"Retry {CountFormat.N(FailedCount)} failed";

    /// <summary>Where Apply puts added files.</summary>
    public string DestinationText => _session?.DestinationFolder is { Length: > 0 } dest
        ? $"Filed by your naming template under {dest}."
        : $"Filed by your naming template under {_apply.LibraryRoot}.";

    /// <summary>Where kept files go (#654): the download folder or another Library Source.</summary>
    public IReadOnlyList<IntakeDestinationOption> DestinationChoices { get => _destinationChoices; private set => this.RaiseAndSetIfChanged(ref _destinationChoices, value); }
    private IReadOnlyList<IntakeDestinationOption> _destinationChoices = Array.Empty<IntakeDestinationOption>();
    public bool HasDestinationChoice => _destinationChoices.Count > 1;

    public IntakeDestinationOption? SelectedDestination
    {
        get => _selectedDestination;
        set
        {
            if (value == null || Equals(value, _selectedDestination)) return;
            this.RaiseAndSetIfChanged(ref _selectedDestination, value);
            if (!_suppressOptions) _ = SaveOptionsAsync();
        }
    }
    private IntakeDestinationOption? _selectedDestination;

    /// <summary>Apply turns the source's folders into playlists (#654).</summary>
    public bool FoldersAsPlaylists
    {
        get => _foldersAsPlaylists;
        set
        {
            if (value == _foldersAsPlaylists) return;
            this.RaiseAndSetIfChanged(ref _foldersAsPlaylists, value);
            if (!_suppressOptions) _ = SaveOptionsAsync();
        }
    }
    private bool _foldersAsPlaylists;
    private bool _alsoUpdateRekordbox;
    private bool _shiftRekordboxCues = true;
    private string? _rekordboxPreviewText;
    private bool _suppressOptions;

    /// <summary>True when Rekordbox library write is enabled and at least one file is marked Replace (#678).</summary>
    public bool ShowRekordboxOption => _apply.CanUpdateRekordbox && _allRows.Any(r => r.Item.Status == IntakeItemStatus.Scanned && r.Item.Action == IntakeAction.Replace);

    /// <summary>Opt-in (off by default): after Replace swaps files, also re-point them in Rekordbox's master.db (#678).</summary>
    public bool AlsoUpdateRekordbox
    {
        get => _alsoUpdateRekordbox;
        set
        {
            if (value == _alsoUpdateRekordbox) return;
            this.RaiseAndSetIfChanged(ref _alsoUpdateRekordbox, value);
            if (!value) RekordboxPreviewText = null;
            else _ = PreviewRekordboxAsync();
        }
    }

    /// <summary>When <see cref="AlsoUpdateRekordbox"/> is on, also shift Rekordbox cues by the measured audio offset.</summary>
    public bool ShiftRekordboxCues
    {
        get => _shiftRekordboxCues;
        set => this.RaiseAndSetIfChanged(ref _shiftRekordboxCues, value);
    }

    public string? RekordboxPreviewText
    {
        get => _rekordboxPreviewText;
        private set
        {
            this.RaiseAndSetIfChanged(ref _rekordboxPreviewText, value);
            this.RaisePropertyChanged(nameof(HasRekordboxPreview));
        }
    }

    public bool HasRekordboxPreview => !string.IsNullOrEmpty(_rekordboxPreviewText);

    internal async Task PreviewRekordboxAsync()
    {
        if (_session == null || !_alsoUpdateRekordbox) return;
        RekordboxPreviewText = "Checking Rekordbox…";
        try
        {
            var report = await Task.Run(() => _apply.PreviewRekordboxRepointAsync(_session.Id));
            RekordboxPreviewText = report.Message;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Intake: Rekordbox preview failed");
            RekordboxPreviewText = "Couldn't preview Rekordbox: " + ex.Message;
        }
    }

    private async Task SaveOptionsAsync()
    {
        if (_session == null) return;
        var id = _session.Id;
        try
        {
            await _apply.SetSessionOptionsAsync(id, _foldersAsPlaylists, _selectedDestination?.Path);
            _session.FoldersAsPlaylists = _foldersAsPlaylists;
            _session.DestinationFolder = _selectedDestination?.Path;
            this.RaisePropertyChanged(nameof(DestinationText));
            await RefreshSpaceAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: saving the apply options failed");
            ErrorText = "Couldn't save that choice: " + ex.Message;
        }
    }

    /// <summary>Loads the destination choices and shows the session's saved options.</summary>
    private async Task LoadOptionsAsync()
    {
        var session = _session;
        if (session == null) return;
        var choices = new List<IntakeDestinationOption> { new($"Download folder ({_apply.LibraryRoot})", null) };
        try
        {
            foreach (var f in await _apply.GetDestinationChoicesAsync())
                if (!string.Equals(System.IO.Path.TrimEndingDirectorySeparator(f), System.IO.Path.TrimEndingDirectorySeparator(_apply.LibraryRoot), StringComparison.OrdinalIgnoreCase))
                    choices.Add(new IntakeDestinationOption(f, f));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Intake: listing library folders failed");
        }
        if (session.DestinationFolder is { Length: > 0 } saved && choices.All(c => !string.Equals(c.Path, saved, StringComparison.OrdinalIgnoreCase)))
            choices.Add(new IntakeDestinationOption(saved + " (not a library folder any more)", saved));

        _suppressOptions = true;
        try
        {
            DestinationChoices = choices;
            SelectedDestination = choices.FirstOrDefault(c => string.Equals(c.Path, session.DestinationFolder, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
            FoldersAsPlaylists = session.FoldersAsPlaylists;
        }
        finally
        {
            _suppressOptions = false;
        }
        this.RaisePropertyChanged(nameof(HasDestinationChoice));
    }
    public string SpaceText { get => _spaceText; private set => this.RaiseAndSetIfChanged(ref _spaceText, value); }
    public bool HasSpaceProblem { get => _hasSpaceProblem; private set => this.RaiseAndSetIfChanged(ref _hasSpaceProblem, value); }

    /// <summary>Shown after an Apply that added or replaced files: the natural next step is a backup.</summary>
    public bool ShowBackupLink { get => _showBackupLink; private set => this.RaiseAndSetIfChanged(ref _showBackupLink, value); }

    /// <summary>For a paused check: how far it got.</summary>
    public string PausedText
    {
        get
        {
            int done = _allRows.Count(r => r.Item.Status != IntakeItemStatus.Pending);
            return $"The check of this drive stopped at {CountFormat.N(done)} of {CountFormat.N(_allRows.Count)} files. Files already checked are kept.";
        }
    }

    public ObservableCollection<IntakeLaneFilter> LaneFilters { get; }

    public IReadOnlyList<IntakeRowViewModel> Rows { get => _rows; private set { this.RaiseAndSetIfChanged(ref _rows, value); this.RaisePropertyChanged(nameof(HasRows)); RaiseAll(); } }
    public bool HasRows => _rows.Count > 0;
    public bool IsFilterEmpty => IsReviewing && _allRows.Count > 0 && _rows.Count == 0;

    public bool DeepDecodeCheck { get => _deepDecodeCheck; set => this.RaiseAndSetIfChanged(ref _deepDecodeCheck, value); }

    public bool IsBusy { get => _isBusy; private set { this.RaiseAndSetIfChanged(ref _isBusy, value); RaiseAll(); } }
    public bool IsScanning { get => _isScanning; private set { this.RaiseAndSetIfChanged(ref _isScanning, value); RaiseAll(); } }
    public bool IsApplying { get => _isApplying; private set { this.RaiseAndSetIfChanged(ref _isApplying, value); RaiseAll(); } }
    public bool IsLoading { get => _isLoading; private set { this.RaiseAndSetIfChanged(ref _isLoading, value); RaiseAll(); } }
    public double Progress { get => _progress; private set => this.RaiseAndSetIfChanged(ref _progress, value); }
    public string ProgressText { get => _progressText; private set => this.RaiseAndSetIfChanged(ref _progressText, value); }
    public string CurrentFile { get => _currentFile; private set => this.RaiseAndSetIfChanged(ref _currentFile, value); }
    public string? ErrorText { get => _errorText; private set { this.RaiseAndSetIfChanged(ref _errorText, value); this.RaisePropertyChanged(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(_errorText);
    public string? ResultText { get => _resultText; private set { this.RaiseAndSetIfChanged(ref _resultText, value); this.RaisePropertyChanged(nameof(HasResult)); } }
    public bool HasResult => !string.IsNullOrEmpty(_resultText);

    public bool HasSession => _session != null;
    public bool HasUnfinishedScan => _session is { Status: IntakeSessionStatus.Scanning } && !IsBusy;
    public bool IsReviewing => _session is { Status: IntakeSessionStatus.Ready or IntakeSessionStatus.Applying or IntakeSessionStatus.Done } && !IsScanning && !IsLoading;
    public bool IsStart => _session == null && !IsBusy && !IsLoading && !IsChoosingFolders;
    public string SessionTitle => _session == null ? "Intake" : $"Intake · {_session.Label}";
    public string SessionSubtitle => _session == null
        ? "Check music from a drive or folder before any of it joins your library."
        : $"{_session.SourceRoot} · {CountFormat.N(_allRows.Count)} audio files"
          + (_session.JunkCount > 0 ? $" · {CountFormat.N(_session.JunkCount)} other files skipped" : string.Empty);

    public int DecisionsCount => _allRows.Count(r => r.CanChoose);
    public string ApplyText => DecisionsCount > 0 ? $"Apply {CountFormat.N(DecisionsCount)} decisions" : "Nothing left to apply";
    public string DecisionsSummary
    {
        get
        {
            var open = _allRows.Where(r => r.CanChoose).ToList();
            int Count(IntakeAction a) => open.Count(r => r.Item.Action == a);
            var parts = new[]
            {
                (Count(IntakeAction.Keep), "to add"),
                (Count(IntakeAction.Replace), "to replace"),
                (Count(IntakeAction.Upgrade), "to search for"),
                (Count(IntakeAction.Skip), "to leave"),
            }.Where(p => p.Item1 > 0).Select(p => $"{CountFormat.N(p.Item1)} {p.Item2}");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Called when the page is shown: reopens the newest unfinished session.</summary>
    public async Task LoadAsync()
    {
        if (_loaded && IsStart) await RefreshSourcesAsync(); // a drive may have been plugged in since
        if (_loaded || IsBusy) return;
        _loaded = true;
        IsLoading = true;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            var open = await db.IntakeSessions.AsNoTracking()
                .Where(s => s.Status != IntakeSessionStatus.Done)
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefaultAsync();
            _session = open;
            if (open != null) await ReloadRowsAsync();
            else await RefreshSourcesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: loading the open session failed");
            ErrorText = "Couldn't load your Intake session: " + ex.Message;
        }
        finally
        {
            IsLoading = false;
            RaiseAll();
        }
    }

    /// <summary>Connected drives and folders checked before, to start with one click.</summary>
    public StartSection Sources { get; } = new();
    public AsyncRelayCommand RefreshSourcesCommand { get; }

    private async Task RefreshSourcesAsync()
    {
        try
        {
            var drives = _drives == null ? Array.Empty<SLSKDONET.Services.IO.ConnectedDrive>() : await _drives.GetAsync();
            await using var db = await _dbFactory.CreateDbContextAsync();
            var before = (await db.IntakeSessions.AsNoTracking().OrderByDescending(s => s.CreatedAt)
                    .Select(s => new { s.SourceRoot, s.Label, s.CreatedAt }).Take(50).ToListAsync())
                .DistinctBy(s => s.SourceRoot, StringComparer.OrdinalIgnoreCase).ToList();
            var there = await Task.Run(() => before.Where(s => Directory.Exists(s.SourceRoot)).ToList());

            string Checked(DateTime utc) => $"last checked {utc.ToLocalTime().ToString("d MMM yyyy", NumFormat.Culture)}";
            StartOption Option(string title, string detail, string path) =>
                new(title, detail, new AsyncRelayCommand(() => OpenSourceAsync(path), () => !IsBusy));
            var options = drives.Select(d => Option(d.Name,
                before.FirstOrDefault(s => string.Equals(s.SourceRoot, d.Root, StringComparison.OrdinalIgnoreCase)) is { } last
                    ? $"{d.SpaceText} · {Checked(last.CreatedAt)}" : d.SpaceText, d.Root));
            Sources.Show(options.Concat(there
                .Where(s => !drives.Any(d => string.Equals(d.Root, s.SourceRoot, StringComparison.OrdinalIgnoreCase)))
                .Select(s => Option(s.Label, $"{s.SourceRoot} · {Checked(s.CreatedAt)}", s.SourceRoot))));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Intake: listing the connected drives failed"); // the button to choose one still works
        }
    }

    private async Task ChooseSourceAsync()
    {
        var folder = await _dialogs.OpenFolderDialogAsync("Choose the drive or folder to take in");
        if (!string.IsNullOrWhiteSpace(folder)) await OpenSourceAsync(folder);
    }

    private async Task OpenSourceAsync(string folder)
    {
        ErrorText = null;
        ResultText = null;

        IsBusy = true;
        IsScanning = true;
        ProgressText = "Listing files…";
        Progress = 0;
        IntakeFolderChoice? choice = null;
        _workCts = new CancellationTokenSource();
        _cancelCommand.RaiseCanExecuteChanged();
        try
        {
            var ct = _workCts.Token;
            choice = await Task.Run(async () =>
            {
                var listing = await _scan.ListAsync(folder, ct);
                return new IntakeFolderChoice(listing, await _scan.LastExcludedFoldersAsync(listing.Root, ct));
            }, ct);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Intake: listing {Folder} was stopped", folder);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: listing {Folder} failed", folder);
            ErrorText = ex.Message;
        }
        finally
        {
            _workCts.Dispose();
            _workCts = null;
            IsScanning = false;
            IsBusy = false;
        }
        if (choice == null) return;
        if (choice.HasChoice) FolderChoice = choice;
        else await StartSessionAsync(choice.Listing, Array.Empty<string>());
    }

    /// <summary>The folders of the chosen drive, while the user picks which ones to check (#691).</summary>
    public IntakeFolderChoice? FolderChoice
    {
        get => _folderChoice;
        private set { this.RaiseAndSetIfChanged(ref _folderChoice, value); RaiseAll(); }
    }

    public bool IsChoosingFolders => _folderChoice != null;
    public ICommand StartChosenCommand { get; }
    public ICommand CancelChoiceCommand { get; }
    private IntakeFolderChoice? _folderChoice;

    private async Task StartChosenAsync()
    {
        if (FolderChoice is not { CanStart: true } choice) return;
        FolderChoice = null;
        await StartSessionAsync(choice.Listing, choice.Excluded());
    }

    private async Task StartSessionAsync(IntakeListing listing, IReadOnlyCollection<string> excluded)
    {
        IsBusy = true;
        IsScanning = true;
        try
        {
            _session = await Task.Run(() => _scan.CreateSessionAsync(listing, DeepDecodeCheck, excluded));
            await ReloadRowsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: starting a session for {Folder} failed", listing.Root);
            ErrorText = ex.Message;
            IsScanning = false;
            IsBusy = false;
            return;
        }
        IsBusy = false;
        await RunScanAsync(_session!.Id);
    }

    private async Task RunScanAsync(string sessionId)
    {
        ErrorText = null;
        _workCts = new CancellationTokenSource();
        IsBusy = true;
        IsScanning = true;
        var progress = new Progress<IntakeScanProgress>(p =>
        {
            Progress = p.Total == 0 ? 0 : (double)p.Done / p.Total;
            ProgressText = $"Checked {CountFormat.N(p.Done)} of {CountFormat.N(p.Total)}"
                + (p.Failed > 0 ? $" · {p.Failed} couldn't be checked" : string.Empty);
            CurrentFile = p.CurrentFile ?? string.Empty;
        });
        try
        {
            await Task.Run(() => _scan.ScanAsync(sessionId, progress, _workCts.Token));
        }
        catch (OperationCanceledException)
        {
            _notifications?.Show("Intake paused", "Files already checked are kept. Resume any time.", NotificationType.Information);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: scan {Id} failed", sessionId);
            ErrorText = ex.Message;
        }
        finally
        {
            _workCts.Dispose();
            _workCts = null;
            await RefreshSessionAsync(sessionId);
            await ReloadRowsAsync();
            IsScanning = false;
            IsBusy = false;
        }
    }

    private async Task ApplyAsync()
    {
        if (_session == null) return;
        ErrorText = null;
        ResultText = null;
        ShowBackupLink = false;
        _workCts = new CancellationTokenSource();
        IsBusy = true;
        IsApplying = true;
        var progress = new Progress<IntakeApplyProgress>(p =>
        {
            Progress = p.Total == 0 ? 0 : (double)p.Done / p.Total;
            ProgressText = $"Applying {CountFormat.N(p.Done)} of {CountFormat.N(p.Total)}";
            CurrentFile = p.CurrentFile ?? string.Empty;
        });
        var sessionId = _session.Id;
        try
        {
            var updateRb = _alsoUpdateRekordbox && ShowRekordboxOption;
            var shiftRbCues = _shiftRekordboxCues;
            var result = await Task.Run(() => _apply.ApplyAsync(sessionId, progress, _workCts.Token, updateRb, shiftRbCues));
            ResultText = result.Summary + "."
                + (result.Kept > 0 ? " The added tracks are queued for analysis; follow it on the Analysis page." : string.Empty);
            ShowBackupLink = result.Kept + result.Replaced > 0;
            _notifications?.Show("Intake applied", result.Summary,
                result.HasProblems ? NotificationType.Warning : NotificationType.Success);
        }
        catch (OperationCanceledException)
        {
            ResultText = "Stopped. What was already applied stays; Apply again to carry on.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: apply {Id} failed", sessionId);
            ErrorText = ex.Message;
        }
        finally
        {
            _workCts.Dispose();
            _workCts = null;
            await RefreshSessionAsync(sessionId);
            await ReloadRowsAsync();
            IsApplying = false;
            IsBusy = false;
        }
    }

    /// <summary>Ends the session (files already applied stay); the page goes back to picking a drive.</summary>
    private async Task ExportIssuesCsvAsync()
    {
        if (_session is null) return;
        var issueItems = _allRows
            .Select(r => r.Item)
            .Where(i => i.Lane is IntakeLane.Reject or IntakeLane.Suspicious || i.Status == IntakeItemStatus.Failed)
            .ToList();
        if (issueItems.Count == 0)
        {
            _notifications?.Show("Nothing to export", "This session has no Reject, Suspicious or Failed files.", NotificationType.Information);
            return;
        }

        var defaultName = $"intake-issues-{DateTime.Now:yyyyMMdd-HHmm}.csv";
        var path = await _dialogs.SaveFileAsync("Export Rejects & Suspicious as CSV", defaultName, "csv");
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            int count = await Task.Run(() => IntakeCsvExporter.WriteToFile(path, issueItems));
            _notifications?.Show("CSV exported", $"Wrote {CountFormat.Of(count, "row")} to {System.IO.Path.GetFileName(path)}.", NotificationType.Success);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Intake CSV export failed for {Path}", path);
            _notifications?.Show("Couldn't export CSV", ex.Message, NotificationType.Warning);
        }
    }

    private async Task CloseSessionAsync()
    {
        if (_session == null) return;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            var s = await db.IntakeSessions.FirstOrDefaultAsync(x => x.Id == _session.Id);
            if (s != null)
            {
                s.Status = IntakeSessionStatus.Done;
                s.ClosedAt ??= DateTime.UtcNow;
                await db.SaveChangesAsync();
            }
            Comparison = null;
            StopPreview();
            _session = null;
            _allRows = new List<IntakeRowViewModel>();
            Rows = Array.Empty<IntakeRowViewModel>();
            ResultText = null;
            ErrorText = null;
            RaiseAll();
            await RefreshSourcesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: closing the session failed");
            ErrorText = "Couldn't close the session: " + ex.Message;
        }
    }

    private async Task SetActionAsync(IntakeRowViewModel row, IntakeAction action)
    {
        var changed = false;
        try
        {
            if (await _apply.SetActionAsync(new[] { row.Id }, action) > 0)
            {
                row.Item.Action = action;
                changed = true;
            }
            else
                row.ShowAction(row.Item.Action);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: saving the action for {Path} failed", row.Item.SourcePath);
            ErrorText = "Couldn't save that choice: " + ex.Message;
            row.ShowAction(row.Item.Action);
        }
        if (changed) await RefreshSpaceAsync();
        this.RaisePropertyChanged(nameof(DecisionsSummary));
    }

    private void SelectLane(IntakeLaneFilter filter)
    {
        foreach (var f in LaneFilters) f.IsSelected = ReferenceEquals(f, filter);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var f = LaneFilters.First(x => x.IsSelected);
        IEnumerable<IntakeRowViewModel> rows = f.IsFailedFilter
            ? _allRows.Where(r => r.Item.Status == IntakeItemStatus.Failed)
            : f.Lane is { } lane
                ? _allRows.Where(r => r.Item.Status != IntakeItemStatus.Failed && r.Lane == lane)
                : _allRows;
        var search = _searchText.Trim();
        if (HasActiveFilters)
            rows = rows.Where(r => Matches(r, search, _filterUntagged, _filterLossless, _filterInLibrary));
        Rows = Sorted(rows).ToList();
    }

    // ── list search, filters and sort (#656) ──
    private string _searchText = string.Empty;
    private bool _filterUntagged, _filterLossless, _filterInLibrary;
    private IntakeSort _sort = IntakeSort.Path;
    private bool _sortDescending;

    private CancellationTokenSource? _searchDebounceCts;
    internal TimeSpan SearchDebounceDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>Matches artist, title or path on the drive (debounced on UI input to avoid refiltering every keystroke).</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            var next = value ?? string.Empty;
            if (_searchText == next) return;
            this.RaiseAndSetIfChanged(ref _searchText, next);
            ScheduleSearchFilter();
        }
    }

    private void ScheduleSearchFilter()
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = null;

        // In headless unit tests (no Avalonia app) or when clearing, apply immediately so tests stay deterministic.
        if (SearchDebounceDelay <= TimeSpan.Zero || _searchText.Length == 0 || Avalonia.Application.Current == null)
        {
            FiltersChanged();
            return;
        }

        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        var token = cts.Token;
        _ = RunSearchDebounceAsync(token);
    }

    private async Task RunSearchDebounceAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(SearchDebounceDelay, ct);
            if (!ct.IsCancellationRequested && !_disposed)
                FiltersChanged();
        }
        catch (OperationCanceledException)
        {
            // intentional: newer search keystroke superseded debounce delay.
        }
    }
    public bool FilterUntagged { get => _filterUntagged; set { if (_filterUntagged == value) return; this.RaiseAndSetIfChanged(ref _filterUntagged, value); FiltersChanged(); } }
    public bool FilterLossless { get => _filterLossless; set { if (_filterLossless == value) return; this.RaiseAndSetIfChanged(ref _filterLossless, value); FiltersChanged(); } }
    public bool FilterInLibrary { get => _filterInLibrary; set { if (_filterInLibrary == value) return; this.RaiseAndSetIfChanged(ref _filterInLibrary, value); FiltersChanged(); } }
    public bool HasActiveFilters => _searchText.Length > 0 || _filterUntagged || _filterLossless || _filterInLibrary;
    public RelayCommand ClearFiltersCommand => _clearFiltersCommand ??= new RelayCommand(ClearFilters);
    private RelayCommand? _clearFiltersCommand;

    public RelayCommand<string> SortCommand => _sortCommand ??= new RelayCommand<string>(SortBy);
    private RelayCommand<string>? _sortCommand;
    public string SortTrackGlyph => Glyph(IntakeSort.Track);
    public string SortFormatGlyph => Glyph(IntakeSort.Format);
    public string SortTimeGlyph => Glyph(IntakeSort.Time);
    public string SortLaneGlyph => Glyph(IntakeSort.Lane);
    private string Glyph(IntakeSort column) => _sort != column ? string.Empty : _sortDescending ? " ↓" : " ↑";

    private void ClearFilters()
    {
        _searchText = string.Empty;
        _filterUntagged = _filterLossless = _filterInLibrary = false;
        this.RaisePropertyChanged(nameof(SearchText));
        this.RaisePropertyChanged(nameof(FilterUntagged));
        this.RaisePropertyChanged(nameof(FilterLossless));
        this.RaisePropertyChanged(nameof(FilterInLibrary));
        FiltersChanged();
    }

    /// <summary>Click a caption: sort by it; click again: reverse; a third time: back to path order.</summary>
    private void SortBy(string? column)
    {
        if (!Enum.TryParse<IntakeSort>(column, out var c)) return;
        if (_sort != c) { _sort = c; _sortDescending = false; }
        else if (!_sortDescending) _sortDescending = true;
        else { _sort = IntakeSort.Path; _sortDescending = false; }
        this.RaisePropertyChanged(nameof(SortTrackGlyph));
        this.RaisePropertyChanged(nameof(SortFormatGlyph));
        this.RaisePropertyChanged(nameof(SortTimeGlyph));
        this.RaisePropertyChanged(nameof(SortLaneGlyph));
        ApplyFilter();
    }

    private void FiltersChanged()
    {
        this.RaisePropertyChanged(nameof(HasActiveFilters));
        ApplyFilter();
    }

    internal static bool Matches(IntakeRowViewModel r, string search, bool untagged, bool lossless, bool inLibrary)
    {
        var i = r.Item;
        if (untagged && !string.IsNullOrWhiteSpace(i.Artist) && !string.IsNullOrWhiteSpace(i.Title)) return false;
        if (lossless && !SLSKDONET.Services.Audio.AudioFormats.LosslessTokenSet.Contains(IntakeClassifier.Format(i.Extension))) return false;
        if (inLibrary && (i.MatchKind == IntakeMatchKind.None || string.IsNullOrEmpty(i.MatchedTrackHash))) return false;
        if (search.Length == 0) return true;
        return (i.Artist?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
            || (i.Title?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
            || i.RelativePath.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private IEnumerable<IntakeRowViewModel> Sorted(IEnumerable<IntakeRowViewModel> rows)
    {
        IOrderedEnumerable<IntakeRowViewModel> ordered = _sort switch
        {
            IntakeSort.Track => Order(rows, r => r.TitleText),
            IntakeSort.Format => _sortDescending
                ? rows.OrderByDescending(r => IntakeClassifier.Format(r.Item.Extension)).ThenByDescending(r => r.Item.BitrateKbps)
                : rows.OrderBy(r => IntakeClassifier.Format(r.Item.Extension)).ThenBy(r => r.Item.BitrateKbps),
            IntakeSort.Time => _sortDescending ? rows.OrderByDescending(r => r.Item.DurationSeconds) : rows.OrderBy(r => r.Item.DurationSeconds),
            IntakeSort.Lane => _sortDescending ? rows.OrderByDescending(r => r.LaneText) : rows.OrderBy(r => r.LaneText),
            _ => rows.OrderBy(r => r.Item.RelativePath, StringComparer.OrdinalIgnoreCase),
        };
        return ordered.ThenBy(r => r.Item.RelativePath, StringComparer.OrdinalIgnoreCase);

        IOrderedEnumerable<IntakeRowViewModel> Order(IEnumerable<IntakeRowViewModel> src, Func<IntakeRowViewModel, string> key) =>
            _sortDescending ? src.OrderByDescending(key, StringComparer.OrdinalIgnoreCase) : src.OrderBy(key, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The open comparison (your copy vs the incoming file), or null.</summary>
    public IntakeCompareViewModel? Comparison
    {
        get => _comparison;
        private set
        {
            if (ReferenceEquals(_comparison, value)) return;
            var previous = _comparison;
            this.RaiseAndSetIfChanged(ref _comparison, value);
            this.RaisePropertyChanged(nameof(IsComparing));
            previous?.Dispose();
        }
    }

    public bool IsComparing => _comparison != null;

    private void OpenComparison(IntakeRowViewModel row)
    {
        if (_compare == null) return;
        StopPreview();
        var vm = new IntakeCompareViewModel(row, _preview, SetActionAsync, () => Comparison = null, _logger);
        Comparison = vm;
        _ = vm.LoadAsync(_compare);
    }

    /// <summary>Plays a file from about a third in (past most intros), or stops it.</summary>
    private void TogglePreview(IntakeRowViewModel row)
    {
        if (_preview == null) return;
        if (ReferenceEquals(_previewRow, row) && row.IsPreviewing)
        {
            StopPreview();
            return;
        }
        if (_previewRow != null) _previewRow.IsPreviewing = false;
        _previewRow = row;
        row.IsPreviewing = true;
        try
        {
            _preview.RequestPreview(row.Item.SourcePath, null, row.Item.DurationSeconds > 0 ? row.Item.DurationSeconds * 0.35 : 0);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Intake: preview of {Path} failed", row.Item.SourcePath);
            row.IsPreviewing = false;
            ErrorText = "Couldn't play that file: " + ex.Message;
        }
    }

    /// <summary>Stops any preview (the page calls this when it is left).</summary>
    public void StopPreview()
    {
        if (_previewRow != null) _previewRow.IsPreviewing = false;
        _previewRow = null;
        try { _preview?.StopPreview(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Intake: stopping the preview failed"); }
    }

    private void OnPreviewStopped(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_previewRow != null && !string.Equals(_preview?.CurrentPreviewPath, _previewRow.Item.SourcePath, StringComparison.OrdinalIgnoreCase))
            {
                _previewRow.IsPreviewing = false;
                _previewRow = null;
            }
            _comparison?.OnPreviewStopped(_preview?.IsPreviewPlaying == true ? _preview.CurrentPreviewPath : null);
        });

    private async Task SetShownAsync(IntakeAction action)
    {
        var rows = _rows.Where(r => r.CanChoose && r.ActionOptions.Any(o => o.Action == action)).ToList();
        if (rows.Count == 0) return;
        try
        {
            await _apply.SetActionAsync(rows.Select(r => r.Id).ToList(), action);
            foreach (var r in rows) r.ShowAction(action);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: setting {Count} files to {Action} failed", rows.Count, action);
            ErrorText = "Couldn't save that choice: " + ex.Message;
        }
        await RefreshSpaceAsync();
        RaiseAll();
    }

    private async Task RetryFailedAsync()
    {
        if (_session == null) return;
        try
        {
            var (recheck, _) = await _apply.RetryFailedAsync(_session.Id);
            await RefreshSessionAsync(_session.Id);
            await ReloadRowsAsync();
            if (recheck > 0) await RunScanAsync(_session.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: retrying failed files failed");
            ErrorText = "Couldn't retry: " + ex.Message;
        }
    }

    private async Task RefreshSpaceAsync()
    {
        if (_session == null) { SpaceText = string.Empty; HasSpaceProblem = false; return; }
        try
        {
            var (needed, free) = await _apply.CheckSpaceAsync(_session.Id);
            HasSpaceProblem = free is long f && needed > f;
            SpaceText = needed == 0 ? string.Empty
                : $"Needs {NumFormat.Size(needed)}" + (free is long fr ? $" · {NumFormat.Size(fr)} free" : string.Empty)
                  + (HasSpaceProblem ? " · not enough space" : string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Intake: checking free space failed");
            SpaceText = string.Empty;
        }
    }

    private async Task RefreshSessionAsync(string sessionId)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            _session = await db.IntakeSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: refreshing session {Id} failed", sessionId);
        }
    }

    private async Task ReloadRowsAsync()
    {
        var session = _session;
        if (session == null) return;
        List<IntakeItemEntity> items;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            items = await db.IntakeItems.AsNoTracking()
                .Where(i => i.SessionId == session.Id)
                .OrderBy(i => i.RelativePath)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: loading files for session {Id} failed", session.Id);
            ErrorText = "Couldn't load the files: " + ex.Message;
            return;
        }
        var rows = items.Select(i => new IntakeRowViewModel(i, SetActionAsync, _preview != null ? TogglePreview : null,
            _compare != null ? OpenComparison : null)).ToList();
        if (_comparison != null && rows.All(r => r.Id != _comparison.Row.Id)) Comparison = null;
        _allRows = rows;
        foreach (var f in LaneFilters)
            f.Count = f.IsFailedFilter
                ? rows.Count(r => r.Item.Status == IntakeItemStatus.Failed)
                : f.Lane is { } lane ? rows.Count(r => r.Item.Status != IntakeItemStatus.Failed && r.Lane == lane) : rows.Count;
        ApplyFilter();
        await LoadOptionsAsync();
        await RefreshSpaceAsync();
        RaiseAll();
    }

    private void RaiseAll()
    {
        this.RaisePropertyChanged(nameof(HasSession));
        this.RaisePropertyChanged(nameof(HasUnfinishedScan));
        this.RaisePropertyChanged(nameof(IsReviewing));
        this.RaisePropertyChanged(nameof(IsStart));
        this.RaisePropertyChanged(nameof(IsChoosingFolders));
        this.RaisePropertyChanged(nameof(SessionTitle));
        this.RaisePropertyChanged(nameof(SessionSubtitle));
        this.RaisePropertyChanged(nameof(DecisionsCount));
        this.RaisePropertyChanged(nameof(ApplyText));
        this.RaisePropertyChanged(nameof(DecisionsSummary));
        this.RaisePropertyChanged(nameof(IsFilterEmpty));
        this.RaisePropertyChanged(nameof(ShownChoosableCount));
        this.RaisePropertyChanged(nameof(SetShownText));
        this.RaisePropertyChanged(nameof(FailedCount));
        this.RaisePropertyChanged(nameof(HasFailed));
        this.RaisePropertyChanged(nameof(RetryFailedText));
        this.RaisePropertyChanged(nameof(PausedText));
        this.RaisePropertyChanged(nameof(DestinationText));
        this.RaisePropertyChanged(nameof(ShowRekordboxOption));
        _retryFailedCommand.RaiseCanExecuteChanged();
        _openBackupCommand.RaiseCanExecuteChanged();
        SetShownKeepCommand.RaiseCanExecuteChanged();
        SetShownSkipCommand.RaiseCanExecuteChanged();
        SetShownUpgradeCommand.RaiseCanExecuteChanged();
        SetShownReplaceCommand.RaiseCanExecuteChanged();
        _chooseSourceCommand.RaiseCanExecuteChanged();
        _resumeScanCommand.RaiseCanExecuteChanged();
        _cancelCommand.RaiseCanExecuteChanged();
        _applyCommand.RaiseCanExecuteChanged();
        _closeSessionCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Comparison = null;
        StopPreview();
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = null;
        if (_preview != null) _preview.PreviewStopped -= OnPreviewStopped;
        _workCts?.Cancel();
        _workCts?.Dispose();
    }
}

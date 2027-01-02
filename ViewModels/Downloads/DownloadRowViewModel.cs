using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using ReactiveUI;
using SLSKDONET.Models;

namespace SLSKDONET.ViewModels.Downloads;

public enum DownloadRowPriority
{
    Active,
    Attention,
    Completed,
}

public enum DownloadRowStatus
{
    Queued,
    Searching,
    Downloading,
    Verifying,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>
/// One track row in the Download Center. Wraps UnifiedTrackViewModel into a stable, cell-sized
/// row contract (short status label + tooltip detail, tone for the status dot, which actions
/// apply right now). Tracks the underlying UnifiedTrackViewModel live — an earlier version
/// snapshotted everything at construction, which froze every row.
/// </summary>
public sealed class DownloadRowViewModel : ReactiveObject, IDisposable, IHubRowDisplay
{
    private readonly Func<DownloadRowViewModel, Task>? _onRemove;
    private readonly bool _underItsPlaylist;

    public DownloadRowViewModel(
        UnifiedTrackViewModel track,
        Action<DownloadRowViewModel>? onSelect = null,
        Func<DownloadRowViewModel, Task>? onRemove = null,
        bool underItsPlaylist = false)
    {
        _underItsPlaylist = underItsPlaylist;
        Track = track ?? throw new ArgumentNullException(nameof(track));
        _onRemove = onRemove;

        SelectCommand = ReactiveCommand.Create(() => onSelect?.Invoke(this));
        RemoveCommand = ReactiveCommand.CreateFromTask(() => _onRemove?.Invoke(this) ?? Task.CompletedTask);

        RefreshFromTrack();
        Track.PropertyChanged += OnTrackPropertyChanged;
    }

    public UnifiedTrackViewModel Track { get; }
    public ICommand SelectCommand { get; }

    /// <summary>Cancel (if still in flight) and remove the row from the Download Center. Files stay on disk.</summary>
    public ICommand RemoveCommand { get; }
    public bool CanRemove => _onRemove != null;

    private string _title = string.Empty;
    public string Title { get => _title; private set => this.RaiseAndSetIfChanged(ref _title, value); }

    private DownloadRowStatus _status;
    public DownloadRowStatus Status { get => _status; private set => this.RaiseAndSetIfChanged(ref _status, value); }

    private DownloadRowPriority _priority;
    public DownloadRowPriority Priority { get => _priority; private set => this.RaiseAndSetIfChanged(ref _priority, value); }

    private double _progress;
    public double Progress { get => _progress; private set => this.RaiseAndSetIfChanged(ref _progress, value); }

    private string _statusText = string.Empty;
    /// <summary>The engine's own (often long) status line. Shown in the details panel, not in the row.</summary>
    public string StatusText { get => _statusText; private set => this.RaiseAndSetIfChanged(ref _statusText, value); }

    private string _statusLabel = string.Empty;
    /// <summary>2–3 word status for the row cell ("Downloading", "No results", "Peer queue #4").</summary>
    public string StatusLabel { get => _statusLabel; private set => this.RaiseAndSetIfChanged(ref _statusLabel, value); }

    private string _statusDetail = string.Empty;
    /// <summary>Full human explanation for the status-cell tooltip.</summary>
    public string StatusDetail { get => _statusDetail; private set => this.RaiseAndSetIfChanged(ref _statusDetail, value); }

    private DownloadStatusTone _tone;
    public DownloadStatusTone Tone
    {
        get => _tone;
        private set
        {
            if (_tone == value) return;
            this.RaiseAndSetIfChanged(ref _tone, value);
            this.RaisePropertyChanged(nameof(IsToneAccent));
            this.RaisePropertyChanged(nameof(IsToneInfo));
            this.RaisePropertyChanged(nameof(IsToneSuccess));
            this.RaisePropertyChanged(nameof(IsToneWarning));
            this.RaisePropertyChanged(nameof(IsToneError));
        }
    }
    public bool IsToneAccent => Tone == DownloadStatusTone.Accent;
    public bool IsToneInfo => Tone == DownloadStatusTone.Info;
    public bool IsToneSuccess => Tone == DownloadStatusTone.Success;
    public bool IsToneWarning => Tone == DownloadStatusTone.Warning;
    public bool IsToneError => Tone == DownloadStatusTone.Error;

    private DateTime _lastUpdatedUtc = DateTime.UtcNow;
    public DateTime LastUpdatedUtc { get => _lastUpdatedUtc; private set => this.RaiseAndSetIfChanged(ref _lastUpdatedUtc, value); }

    private string _primaryActionLabel = string.Empty;
    public string PrimaryActionLabel { get => _primaryActionLabel; private set => this.RaiseAndSetIfChanged(ref _primaryActionLabel, value); }

    private ICommand? _primaryAction;
    public ICommand? PrimaryAction { get => _primaryAction; private set => this.RaiseAndSetIfChanged(ref _primaryAction, value); }

    private bool _isProgressVisible;
    public bool IsProgressVisible { get => _isProgressVisible; private set => this.RaiseAndSetIfChanged(ref _isProgressVisible, value); }

    private bool _isSpeedVisible;
    public bool IsSpeedVisible { get => _isSpeedVisible; private set => this.RaiseAndSetIfChanged(ref _isSpeedVisible, value); }

    private string _peerSummary = string.Empty;
    public string PeerSummary { get => _peerSummary; private set => this.RaiseAndSetIfChanged(ref _peerSummary, value); }

    private string _retrySummary = string.Empty;
    public string RetrySummary { get => _retrySummary; private set => this.RaiseAndSetIfChanged(ref _retrySummary, value); }

    private string _diagnosticsSummary = string.Empty;
    public string DiagnosticsSummary { get => _diagnosticsSummary; private set => this.RaiseAndSetIfChanged(ref _diagnosticsSummary, value); }

    private string _filePathSummary = string.Empty;
    public string FilePathSummary { get => _filePathSummary; private set => this.RaiseAndSetIfChanged(ref _filePathSummary, value); }

    private string _speedSummary = string.Empty;
    public string SpeedSummary { get => _speedSummary; private set => this.RaiseAndSetIfChanged(ref _speedSummary, value); }

    private string? _sizeDisplay;
    /// <summary>
    /// File size for completed rows. Lazy: the first read stats the file once, so only rows that
    /// are actually realised on screen pay the disk hit (not every hydrated row at startup).
    /// </summary>
    public string SizeDisplay
    {
        get
        {
            if (Status != DownloadRowStatus.Completed) return string.Empty;
            _sizeDisplay ??= Track.FileSizeDisplay;
            return _sizeDisplay == "—" ? string.Empty : _sizeDisplay;
        }
    }

    private bool _isInspected;
    /// <summary>True while this row is open in the details panel (drives the selected-row highlight).</summary>
    public bool IsInspected
    {
        get => _isInspected;
        set
        {
            this.RaiseAndSetIfChanged(ref _isInspected, value);
            RefreshDetails();
        }
    }

    // ── What the row says (see DownloadRowInfo) ──
    private string _subtitle = string.Empty;
    /// <summary>"Artist · Album"</summary>
    public string Subtitle { get => _subtitle; private set => this.RaiseAndSetIfChanged(ref _subtitle, value); }

    private string _activity = string.Empty;
    /// <summary>The line under the status: bytes and time left, offers so far, why it failed, when it finished.</summary>
    public string Activity { get => _activity; private set => this.RaiseAndSetIfChanged(ref _activity, value); }

    /// <summary>In the details panel a failure has its own box, and a finished file its own lines.</summary>
    public bool IsActivityInDetails => !IsToneError && Status != DownloadRowStatus.Completed;

    private string _headline = string.Empty;
    /// <summary>First line of the status cell: the status, or while a bar shows that, how far it is.</summary>
    public string Headline { get => _headline; private set => this.RaiseAndSetIfChanged(ref _headline, value); }

    private string _failureExtra = string.Empty;
    public string FailureExtra { get => _failureExtra; private set => this.RaiseAndSetIfChanged(ref _failureExtra, value); }

    private string _percent = string.Empty;
    public string Percent { get => _percent; private set => this.RaiseAndSetIfChanged(ref _percent, value); }

    private string _quality = string.Empty;
    /// <summary>"FLAC 16/44.1", "MP3 320"</summary>
    public string Quality { get => _quality; private set { this.RaiseAndSetIfChanged(ref _quality, value); this.RaisePropertyChanged(nameof(HasQuality)); } }
    public bool HasQuality => Quality.Length > 0;

    private bool _isQualityDoubtful;
    /// <summary>The spectral check says this "lossless" file was made from a lossy one.</summary>
    public bool IsQualityDoubtful { get => _isQualityDoubtful; private set => this.RaiseAndSetIfChanged(ref _isQualityDoubtful, value); }

    private bool _isQualityConfirmed;
    public bool IsQualityConfirmed { get => _isQualityConfirmed; private set => this.RaiseAndSetIfChanged(ref _isQualityConfirmed, value); }

    public bool HasBpm => Track.Model.BPM is > 0;
    public string BpmText => Utils.NumFormat.Bpm(Track.Model.BPM);
    public bool HasKey => !string.IsNullOrWhiteSpace(Track.Model.MusicalKey);
    public string KeyText => Track.CamelotDisplay;
    public bool HasDuration => Track.Model.CanonicalDuration is > 0;
    public string DurationText => Track.Model.CanonicalDuration is { } ms ? Utils.NumFormat.Duration(ms / 1000.0) : string.Empty;

    /// <summary>Who sends or sent it.</summary>
    private string _source = string.Empty;
    public string Source { get => _source; private set => this.RaiseAndSetIfChanged(ref _source, value); }

    // ── Details panel only: kept up to date while the row is open there ──
    public ObservableCollection<DownloadFactViewModel> Facts { get; } = new();
    private IReadOnlyList<RejectionReason> _rejections = Array.Empty<RejectionReason>();
    public IReadOnlyList<RejectionReason> Rejections { get => _rejections; private set { this.RaiseAndSetIfChanged(ref _rejections, value); this.RaisePropertyChanged(nameof(HasRejections)); } }
    public bool HasRejections => Rejections.Count > 0;

    private void RefreshInfo()
    {
        Subtitle = DownloadRowInfo.Subtitle(Track.Model);
        Activity = DownloadRowInfo.Activity(Track, Status, DateTime.Now, _underItsPlaylist);
        this.RaisePropertyChanged(nameof(IsActivityInDetails));
        Headline = IsProgressVisible ? Activity : StatusLabel;
        FailureExtra = IsToneError ? DownloadRowInfo.FailureExtra(Track) : string.Empty;
        Percent = IsProgressVisible ? Utils.NumFormat.Percent(Progress) : string.Empty;
        Quality = DownloadRowInfo.Quality(Track, Status);
        IsQualityDoubtful = Status == DownloadRowStatus.Completed && Track.Model.Integrity == Data.IntegrityLevel.Suspicious;
        IsQualityConfirmed = Status == DownloadRowStatus.Completed && Track.Model.Integrity == Data.IntegrityLevel.Gold;
        Source = Track.PeerName ?? Track.LastPeerName ?? string.Empty;
        RefreshDetails();
    }

    private void RefreshMusicFacts()
    {
        this.RaisePropertyChanged(nameof(HasBpm));
        this.RaisePropertyChanged(nameof(BpmText));
        this.RaisePropertyChanged(nameof(HasKey));
        this.RaisePropertyChanged(nameof(KeyText));
    }

    private void RefreshDetails()
    {
        if (!IsInspected) return;

        var facts = DownloadRowInfo.Facts(Track, Status, SizeDisplay, DateTime.Now);
        if (facts.Select(f => f.Label).SequenceEqual(Facts.Select(f => f.Label)))
        {
            for (var i = 0; i < facts.Count; i++) Facts[i].Value = facts[i].Value;
        }
        else
        {
            Facts.Clear();
            foreach (var (label, value) in facts) Facts.Add(new DownloadFactViewModel(label, value));
        }

        var rejections = DownloadRowInfo.Rejections(Track);
        if (!rejections.SequenceEqual(Rejections)) Rejections = rejections;
    }

    // ── Which actions apply right now (drive context-menu item visibility) ──
    private bool _canPause, _canResume, _canStartNow, _canRetry, _canReveal, _canCancel, _canForceDownload;
    public bool CanPause { get => _canPause; private set => this.RaiseAndSetIfChanged(ref _canPause, value); }
    public bool CanResume { get => _canResume; private set => this.RaiseAndSetIfChanged(ref _canResume, value); }
    public bool CanStartNow { get => _canStartNow; private set => this.RaiseAndSetIfChanged(ref _canStartNow, value); }
    public bool CanRetry { get => _canRetry; private set => this.RaiseAndSetIfChanged(ref _canRetry, value); }
    public bool CanReveal { get => _canReveal; private set => this.RaiseAndSetIfChanged(ref _canReveal, value); }
    public bool CanCancel { get => _canCancel; private set => this.RaiseAndSetIfChanged(ref _canCancel, value); }
    public bool CanForceDownload { get => _canForceDownload; private set => this.RaiseAndSetIfChanged(ref _canForceDownload, value); }

    /// <summary>
    /// "Force download" skips quality rules but not the format, so it can't help when only other formats were
    /// found; "Get the MP3" takes its place there, keeping the action bar at three.
    /// </summary>
    private void RefreshFailedActions()
    {
        CanGetMp3 = Track.CanGetMp3;
        CanForceDownload = Track.State is PlaylistTrackState.Failed or PlaylistTrackState.Cancelled && !CanGetMp3;
    }

    private bool _canGetMp3;
    /// <summary>Only other formats were found on a lossless-only profile: offer the MP3 of this track (plan S13).</summary>
    public bool CanGetMp3 { get => _canGetMp3; private set => this.RaiseAndSetIfChanged(ref _canGetMp3, value); }

    private void OnTrackPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(UnifiedTrackViewModel.State):
                RetrySummary = BuildRetrySummary(Track);
                var newStatus = MapStatus(Track.State);
                if (newStatus != Status)
                {
                    LastUpdatedUtc = DateTime.UtcNow;
                }
                ApplyStatus(newStatus);
                break;
            case nameof(UnifiedTrackViewModel.Progress):
                Progress = NormalizeProgress(Track.Progress);
                break;
            case nameof(UnifiedTrackViewModel.CurrentSpeedBytes):   // a progress update, or the speed dropped to nothing
            case nameof(UnifiedTrackViewModel.SearchDurationDisplay): // every second while searching
            case nameof(UnifiedTrackViewModel.SearchKnowledgeSummary): // a new search result
            case nameof(UnifiedTrackViewModel.SearchSent):
            case nameof(UnifiedTrackViewModel.AlbumName):
            case nameof(UnifiedTrackViewModel.HasSpectralVerdict):
                RefreshInfo();
                break;
            case nameof(UnifiedTrackViewModel.BpmDisplay):
            case nameof(UnifiedTrackViewModel.CamelotDisplay):
                RefreshMusicFacts();
                break;
            case nameof(UnifiedTrackViewModel.StatusText):
                StatusText = Track.StatusText;
                RefreshStatusLabel();
                break;
            case nameof(UnifiedTrackViewModel.FailureEnum):
                RefreshFailedActions();
                RefreshStatusLabel();
                break;
            case nameof(UnifiedTrackViewModel.FailureReason):
            case nameof(UnifiedTrackViewModel.RemoteQueuePosition):
            case nameof(UnifiedTrackViewModel.HasRejectionDetails):
                RefreshStatusLabel();
                break;
            case nameof(UnifiedTrackViewModel.DownloadSpeed):
            case nameof(UnifiedTrackViewModel.SpeedDisplay):
                SpeedSummary = Track.SpeedDisplay;
                break;
            case nameof(UnifiedTrackViewModel.PeerName):
                PeerSummary = BuildPeerSummary(Track);
                RefreshInfo();
                break;
            case nameof(UnifiedTrackViewModel.SearchAttemptCount):
                RetrySummary = BuildRetrySummary(Track);
                break;
            case nameof(UnifiedTrackViewModel.DetailedSearchStatus):
                DiagnosticsSummary = BuildDiagnosticsSummary(Track);
                RefreshStatusLabel();
                break;
        }
    }

    private void RefreshFromTrack()
    {
        Title = BuildTitle(Track);
        // Rows restored at startup: sorted by when they ended, not by when this object was made.
        if (Track.Model.CompletedAt is { } ended && MapStatus(Track.State) is DownloadRowStatus.Completed or DownloadRowStatus.Failed or DownloadRowStatus.Cancelled)
            LastUpdatedUtc = DateTime.SpecifyKind(ended, DateTimeKind.Utc);
        ApplyStatus(MapStatus(Track.State));
        Progress = NormalizeProgress(Track.Progress);
        StatusText = Track.StatusText;
        SpeedSummary = Track.SpeedDisplay;
        PeerSummary = BuildPeerSummary(Track);
        RetrySummary = BuildRetrySummary(Track);
        DiagnosticsSummary = BuildDiagnosticsSummary(Track);
    }

    private void ApplyStatus(DownloadRowStatus status)
    {
        Status = status;
        Priority = MapPriority(status);
        PrimaryActionLabel = ResolvePrimaryActionLabel(Track, status);
        PrimaryAction = ResolvePrimaryAction(Track, status);
        IsProgressVisible = status is DownloadRowStatus.Downloading or DownloadRowStatus.Verifying;
        IsSpeedVisible = status == DownloadRowStatus.Downloading;

        var state = Track.State;
        CanPause = status is DownloadRowStatus.Searching or DownloadRowStatus.Downloading or DownloadRowStatus.Verifying
                   || state is PlaylistTrackState.Queued or PlaylistTrackState.WaitingForConnection;
        CanResume = state == PlaylistTrackState.Paused;
        CanStartNow = state is PlaylistTrackState.Pending or PlaylistTrackState.Stalled or PlaylistTrackState.Paused;
        CanRetry = status is DownloadRowStatus.Failed or DownloadRowStatus.Cancelled;
        RefreshFailedActions();
        CanReveal = status == DownloadRowStatus.Completed;
        CanCancel = status is not (DownloadRowStatus.Completed or DownloadRowStatus.Failed or DownloadRowStatus.Cancelled);

        // File path resolves when the download lands — refresh alongside status flips.
        FilePathSummary = string.IsNullOrWhiteSpace(Track.Model.ResolvedFilePath)
            ? "Not resolved yet"
            : Track.Model.ResolvedFilePath;
        _sizeDisplay = null;
        this.RaisePropertyChanged(nameof(SizeDisplay));

        RefreshStatusLabel();
        RefreshMusicFacts();
    }

    private void RefreshStatusLabel()
    {
        var (label, detail, tone) = BuildStatusLabel(Track, Status);
        StatusLabel = label;
        StatusDetail = detail;
        Tone = tone;
        RefreshInfo();
    }

    /// <summary>Short label + tooltip detail + dot tone for a row. Pure, so it is unit-tested directly.</summary>
    public static (string Label, string Detail, DownloadStatusTone Tone) BuildStatusLabel(UnifiedTrackViewModel track, DownloadRowStatus status)
    {
        switch (status)
        {
            case DownloadRowStatus.Searching:
                return ("Searching", track.StatusText, DownloadStatusTone.Info);
            case DownloadRowStatus.Downloading:
                return ("Downloading", track.StatusText, DownloadStatusTone.Accent);
            case DownloadRowStatus.Verifying:
                return ("Verifying", "Checking the downloaded file", DownloadStatusTone.Accent);
            case DownloadRowStatus.Completed:
                return ("Done", track.FilePathOrEmpty(), DownloadStatusTone.Success);
            case DownloadRowStatus.Cancelled:
                return ("Cancelled", "Cancelled. Retry to search again.", DownloadStatusTone.Neutral);
            case DownloadRowStatus.Failed:
                if (track.State == PlaylistTrackState.Stalled)
                {
                    return ("Stalled", track.StatusText, DownloadStatusTone.Warning);
                }

                var label = track.FailureEnum.ToShortLabel(track.HasRejectionDetails);
                var parts = new System.Collections.Generic.List<string> { track.FailureDisplayMessage };
                if (!string.IsNullOrWhiteSpace(track.FailureActionSuggestion)) parts.Add(track.FailureActionSuggestion);
                if (!string.IsNullOrWhiteSpace(track.FailureReason) && track.FailureReason != track.FailureDisplayMessage) parts.Add(track.FailureReason!);
                return (label, string.Join("\n", parts), DownloadStatusTone.Error);
            default:
                var waitingPeer = !string.IsNullOrWhiteSpace(track.PeerName)
                    ? track.PeerName
                    : track.Model.ChosenSource?.Username;
                return track.State switch
                {
                    PlaylistTrackState.Paused => ("Paused", "Paused. Resume to put it back in the queue.", DownloadStatusTone.Warning),
                    PlaylistTrackState.WaitingForConnection => (
                        "Waiting",
                        !string.IsNullOrWhiteSpace(waitingPeer) ? $"Waiting for {waitingPeer}" : "Waiting for the peer to connect",
                        DownloadStatusTone.Info),
                    PlaylistTrackState.Queued => (
                        WaitingLabel(track, waitingPeer, DateTime.UtcNow),
                        track.StatusText, DownloadStatusTone.Neutral),
                    PlaylistTrackState.Pending when !string.IsNullOrWhiteSpace(track.Model.ChosenSource?.Username) => (
                        "Waiting",
                        $"Waiting for {track.Model.ChosenSource.Username}",
                        DownloadStatusTone.Info),
                    _ => ("Queued", "Waiting for a free download slot", DownloadStatusTone.Neutral),
                };
        }
    }

    private static string BuildPeerSummary(UnifiedTrackViewModel track)
        => string.IsNullOrWhiteSpace(track.PeerName) ? string.Empty : track.PeerName;

    private static string BuildRetrySummary(UnifiedTrackViewModel track)
        => track.Model.SearchRetryCount <= 0 ? "No retries yet" : SLSKDONET.Utils.CountFormat.Of(track.Model.SearchRetryCount, "retry", "retries");

    private static string BuildDiagnosticsSummary(UnifiedTrackViewModel track)
        => string.IsNullOrWhiteSpace(track.DetailedSearchStatus) ? track.TechnicalSummary : track.DetailedSearchStatus;

    private static string BuildTitle(UnifiedTrackViewModel track)
    {
        if (!string.IsNullOrWhiteSpace(track.ArtistName) && !string.IsNullOrWhiteSpace(track.TrackTitle))
        {
            return $"{track.ArtistName} – {track.TrackTitle}";
        }

        return track.TrackTitle;
    }

    public static DownloadRowStatus MapStatus(PlaylistTrackState state)
    {
        return state switch
        {
            PlaylistTrackState.Pending => DownloadRowStatus.Queued,
            PlaylistTrackState.Searching => DownloadRowStatus.Searching,
            PlaylistTrackState.Queued => DownloadRowStatus.Queued,
            PlaylistTrackState.WaitingForConnection => DownloadRowStatus.Queued,
            PlaylistTrackState.Paused => DownloadRowStatus.Queued,
            PlaylistTrackState.Downloading => DownloadRowStatus.Downloading,
            PlaylistTrackState.Converting => DownloadRowStatus.Verifying,
            PlaylistTrackState.Completed => DownloadRowStatus.Completed,
            PlaylistTrackState.Failed => DownloadRowStatus.Failed,
            PlaylistTrackState.Stalled => DownloadRowStatus.Failed,
            PlaylistTrackState.Cancelled => DownloadRowStatus.Cancelled,
            _ => DownloadRowStatus.Queued,
        };
    }

    private static DownloadRowPriority MapPriority(DownloadRowStatus status)
    {
        return status switch
        {
            DownloadRowStatus.Completed => DownloadRowPriority.Completed,
            DownloadRowStatus.Failed => DownloadRowPriority.Attention,
            DownloadRowStatus.Cancelled => DownloadRowPriority.Attention,
            _ => DownloadRowPriority.Active,
        };
    }

    private static double NormalizeProgress(double progress)
    {
        if (progress <= 1.0)
        {
            return Math.Clamp(progress, 0.0, 1.0);
        }

        return Math.Clamp(progress / 100.0, 0.0, 1.0);
    }

    /// <summary>
    /// "Waiting · place 415 · 6 min" for a track in a peer's queue (plan S12). Peers report a place, not a
    /// time, so no estimate is shown.
    /// </summary>
    public static string WaitingLabel(UnifiedTrackViewModel track, string? peer, DateTime utcNow)
    {
        if (track.RemoteQueuePosition <= 0)
            return !string.IsNullOrWhiteSpace(peer) ? $"Waiting for {peer}" : "In peer queue";
        var label = $"Waiting · place {SLSKDONET.Utils.CountFormat.N(track.RemoteQueuePosition)}";
        var minutes = track.QueuedSince is { } since ? (int)(utcNow - since).TotalMinutes : 0;
        return minutes >= 1 ? $"{label} · {SLSKDONET.Utils.CountFormat.N(minutes)} min" : label;
    }

    private static string ResolvePrimaryActionLabel(UnifiedTrackViewModel track, DownloadRowStatus status)
    {
        if (track.State == PlaylistTrackState.Queued)
            return "Try another source";
        return status switch
        {
            DownloadRowStatus.Completed => "Reveal",
            DownloadRowStatus.Failed => "Retry",
            DownloadRowStatus.Cancelled => "Retry",
            DownloadRowStatus.Searching => "Pause",
            DownloadRowStatus.Downloading => "Pause",
            DownloadRowStatus.Verifying => "Pause",
            _ => "Start now",
        };
    }

    private static ICommand ResolvePrimaryAction(UnifiedTrackViewModel track, DownloadRowStatus status)
    {
        // A peer's queue can't be skipped, so "Start now" never applied here.
        if (track.State == PlaylistTrackState.Queued)
            return track.TryAnotherSourceCommand;
        return status switch
        {
            DownloadRowStatus.Completed => track.RevealFileCommand,
            DownloadRowStatus.Failed => track.RetryCommand,
            DownloadRowStatus.Cancelled => track.RetryCommand,
            DownloadRowStatus.Searching => track.PauseCommand,
            DownloadRowStatus.Downloading => track.PauseCommand,
            DownloadRowStatus.Verifying => track.PauseCommand,
            _ => track.ForceStartCommand,
        };
    }

    public void Dispose()
    {
        Track.PropertyChanged -= OnTrackPropertyChanged;
    }
}

internal static class UnifiedTrackRowExtensions
{
    public static string FilePathOrEmpty(this UnifiedTrackViewModel track)
        => track.Model.ResolvedFilePath ?? string.Empty;
}

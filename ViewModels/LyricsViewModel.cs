using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services.Lyrics;

namespace SLSKDONET.ViewModels;

/// <summary>One line in the lyrics panel.</summary>
public sealed class LyricLineViewModel : ReactiveObject
{
    private bool _isCurrent;

    public LyricLineViewModel(LyricLine line, bool isTimed, Action<double> seek)
    {
        Seconds = line.Seconds;
        Text = line.Text.Length > 0 ? line.Text : "♪";
        IsTimed = isTimed;
        SeekCommand = ReactiveCommand.Create(() => seek(line.Seconds));
    }

    public double Seconds { get; }
    public string Text { get; }
    public bool IsTimed { get; }
    public ReactiveCommand<Unit, Unit> SeekCommand { get; }
    public bool IsCurrent { get => _isCurrent; set { this.RaiseAndSetIfChanged(ref _isCurrent, value); this.RaisePropertyChanged(nameof(IsDimmed)); } }
    /// <summary>Timed lines other than the current one step back; untimed words are all equally readable.</summary>
    public bool IsDimmed => IsTimed && !IsCurrent;
}

/// <summary>
/// The lyrics panel next to the player (#676). Looks lyrics up only while it is open and the user has turned lyrics
/// on, and follows the playhead. <see cref="PlayerViewModel"/> tells it the track and position.
/// </summary>
public sealed class LyricsViewModel : ReactiveObject, IDisposable
{
    private readonly ILyricsService _service;
    private readonly AppConfig _config;
    private readonly ConfigManager? _configManager;
    private readonly ILogger<LyricsViewModel> _logger;

    private CancellationTokenSource? _cts;
    private PlaylistTrack? _track;
    private string? _shownHash;
    private bool _isOpen, _isLoading, _canRetry;
    private string _status = string.Empty;
    private IReadOnlyList<LyricLineViewModel> _lines = Array.Empty<LyricLineViewModel>();
    private int _currentIndex = -1;

    public LyricsViewModel(ILyricsService service, AppConfig config, ILogger<LyricsViewModel> logger, ConfigManager? configManager = null)
    {
        _service = service;
        _config = config;
        _logger = logger;
        _configManager = configManager;
        TurnOnCommand = ReactiveCommand.Create(TurnOn);
        RetryCommand = ReactiveCommand.Create(() => { _shownHash = null; Refresh(); });
    }

    /// <summary>Jumps the player to a line; set by the player.</summary>
    public Action<double>? Seek { get; set; }

    public ReactiveCommand<Unit, Unit> TurnOnCommand { get; }
    public ReactiveCommand<Unit, Unit> RetryCommand { get; }

    public bool IsOpen
    {
        get => _isOpen;
        set { if (_isOpen == value) return; this.RaiseAndSetIfChanged(ref _isOpen, value); Refresh(); }
    }

    /// <summary>The user hasn't agreed to lookups yet: say what is sent and offer to turn lyrics on.</summary>
    public bool NeedsConsent => !_config.LyricsEnabled;

    public bool IsLoading { get => _isLoading; private set => this.RaiseAndSetIfChanged(ref _isLoading, value); }
    public bool CanRetry { get => _canRetry; private set => this.RaiseAndSetIfChanged(ref _canRetry, value); }

    /// <summary>What the panel says instead of, or above, the lyrics.</summary>
    public string Status { get => _status; private set { this.RaiseAndSetIfChanged(ref _status, value); this.RaisePropertyChanged(nameof(HasStatus)); this.RaisePropertyChanged(nameof(IsStatusAlone)); } }
    public bool HasStatus => Status.Length > 0;
    /// <summary>There is a message and no words to show it above.</summary>
    public bool IsStatusAlone => HasStatus && !HasLines;

    public IReadOnlyList<LyricLineViewModel> Lines
    {
        get => _lines;
        private set
        {
            this.RaiseAndSetIfChanged(ref _lines, value);
            this.RaisePropertyChanged(nameof(HasLines));
            this.RaisePropertyChanged(nameof(IsTimed));
            RaiseLineTexts();
        }
    }
    public bool HasLines => Lines.Count > 0;
    /// <summary>The words follow the music. False without lyrics, or when only the words were found.</summary>
    public bool IsTimed => HasLines && Lines[0].IsTimed;

    /// <summary>The line at the playhead, or -1. The panel scrolls to it.</summary>
    public int CurrentIndex
    {
        get => _currentIndex;
        private set
        {
            if (_currentIndex == value) return;
            this.RaiseAndSetIfChanged(ref _currentIndex, value);
            RaiseLineTexts();
        }
    }

    /// <summary>The line being sung; a note before the first one.</summary>
    public string CurrentText => !IsTimed ? string.Empty : CurrentIndex >= 0 ? Lines[CurrentIndex].Text : "♪";
    public string NextText => IsTimed && CurrentIndex + 1 < Lines.Count ? Lines[CurrentIndex + 1].Text : string.Empty;

    private void RaiseLineTexts()
    {
        this.RaisePropertyChanged(nameof(CurrentText));
        this.RaisePropertyChanged(nameof(NextText));
    }

    public void SetTrack(PlaylistTrack? track)
    {
        _track = track;
        Refresh();
    }

    public void SetPosition(double seconds)
    {
        if (Lines.Count == 0 || !Lines[0].IsTimed) return;
        int index = -1;
        for (int i = 0; i < Lines.Count && Lines[i].Seconds <= seconds; i++) index = i;
        if (index == CurrentIndex) return;
        if (CurrentIndex >= 0) Lines[CurrentIndex].IsCurrent = false;
        if (index >= 0) Lines[index].IsCurrent = true;
        CurrentIndex = index;
    }

    private void TurnOn()
    {
        _config.LyricsEnabled = true;
        try { _configManager?.Save(_config); }
        catch (Exception ex) { _logger.LogWarning(ex, "[Lyrics] Couldn't save the setting; it applies until ORBIT closes"); }
        Refresh();
    }

    /// <summary>Re-reads the setting and shows the current track's lyrics if the panel is open.</summary>
    public void Refresh()
    {
        this.RaisePropertyChanged(nameof(NeedsConsent));
        if (!IsOpen || NeedsConsent)
        {
            _cts?.Cancel();
            if (IsLoading) { IsLoading = false; _shownHash = null; } // look it up again when the panel reopens
            return;
        }
        var hash = _track?.TrackUniqueHash;
        if (hash == _shownHash && hash != null) return;
        _cts?.Cancel();
        Show(Array.Empty<LyricLineViewModel>(), string.Empty);
        _shownHash = hash;
        if (_track is not { } track || string.IsNullOrEmpty(hash))
        {
            Status = "Play a track to see its lyrics.";
            return;
        }
        var cts = _cts = new CancellationTokenSource();
        Loading = LoadAsync(track, hash, cts.Token);
    }

    /// <summary>The lookup in progress, for tests.</summary>
    internal Task Loading { get; private set; } = Task.CompletedTask;

    private async Task LoadAsync(PlaylistTrack track, string hash, CancellationToken ct)
    {
        IsLoading = true;
        try
        {
            var lyrics = await Task.Run(() => _service.GetAsync(hash, track.Artist ?? string.Empty, track.Title ?? string.Empty, track.ResolvedFilePath, ct), ct);
            if (ct.IsCancellationRequested) return;
            if (lyrics == null) Status = "No lyrics found.";
            else if (lyrics.IsInstrumental) Status = "This track is instrumental.";
            else Show(lyrics.Lines.Select(l => new LyricLineViewModel(l, lyrics.IsTimed, s => Seek?.Invoke(s))).ToList(),
                lyrics.IsTimed ? string.Empty : "Words only. No timing was found for this version.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return; // another track started or the panel was closed
        }
        catch (Exception ex)
        {
            // No connection, the site is down, or a time-out: not the same as "no lyrics".
            _logger.LogWarning(ex, "[Lyrics] Lookup failed for {Hash}", hash);
            if (ct.IsCancellationRequested) return;
            Status = ex is HttpRequestException or TaskCanceledException ? "lrclib.net can't be reached right now." : "The lyrics couldn't be loaded.";
            CanRetry = true;
            _shownHash = null; // reopening the panel tries again too
        }
        finally
        {
            if (!ct.IsCancellationRequested) IsLoading = false;
        }
    }

    private void Show(IReadOnlyList<LyricLineViewModel> lines, string status)
    {
        CurrentIndex = -1;
        Lines = lines;
        Status = status;
        CanRetry = false;
        IsLoading = false;
    }

    public void Dispose() => _cts?.Cancel();
}

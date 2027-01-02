using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReactiveUI;
using SLSKDONET.Configuration;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Engine.Cueing;
using SLSKDONET.Models;
using SLSKDONET.Services;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Cue Forge — the dedicated workspace for placing, editing and auditioning a track's cues and loops.
///
/// Architecture:
///   • All cue editing (working set, selection, pads, loops, drops, snapping, undo, save) lives in
///     <see cref="Session"/>, the same <see cref="CueEditorSession"/> engine Flow Builder's decks use.
///     This class is the host: track picker, waveform data, transport, zoom and the page chrome.
///   • Switching tracks auto-saves a dirty draft first so work is never silently lost.
///   • Audio: Cue Forge only borrows the shared player when you actually audition (play, pad, nudge
///     replay). Opening or browsing tracks never interrupts what's playing, and leaving the page
///     hands the player back to the track it had before (see <see cref="OnViewDeactivated"/>).
///   • Grid: snapping, bar numbers and the drawn beat grid all use the precise BPM anchored at the
///     downbeat (<see cref="CueForgeGrid"/>).
/// </summary>
public sealed partial class CueForgeViewModel : ReactiveObject, IDisposable
{
    private readonly ICuePointService _cueService;
    private readonly ILibraryService? _libraryService;
    private readonly Engine.Cueing.CueGenerationService? _engineCueService;
    private readonly ICueForgeTransport _transport;
    private readonly CamelotKeyDisplayService? _camelotKeyService;
    private readonly ILogger _logger;
    private readonly AppConfig _config;
    private readonly ConfigManager? _configManager;
    private readonly IDialogService? _dialogService;
    private readonly IEventBus? _eventBus;
    private readonly Services.Rekordbox.RekordboxLibraryService? _rekordbox;
    private Services.Rekordbox.RekordboxSendService? _rekordboxSend;
    private readonly Services.AudioAnalysis.IBeatGridEditService? _gridEditService;
    private readonly Func<Action, Task> _ui;
    private readonly CompositeDisposable _disposables = new();

    /// <summary>The cue editor for the open track (shared engine; see <see cref="CueEditorSession"/>).</summary>
    public CueEditorSession Session { get; }

    public ObservableCollection<PhraseSegment> PhraseSegments { get; } = new();

    /// <summary>The phrase list resolved for the open track (TrackPhrases when fresh, otherwise the
    /// legacy JSON column when its provenance is trusted). The phrase map, the section suggestions
    /// and Auto-generate all use this one list, so what you see and what gets cued can never come
    /// from two different analyses.</summary>
    private IReadOnlyList<PhraseSegment> _resolvedPhrases = Array.Empty<PhraseSegment>();

    // ── Cue generation profiles ─────────────────────────────────────────────
    private CueGenerationProfile _selectedCueGenerationProfile = CueGenerationProfiles.Balanced;

    /// <summary>Profiles available in the Cue Lab picker. The selected one is sticky (AppConfig).</summary>
    public IReadOnlyList<CueGenerationProfile> AvailableCueGenerationProfiles => CueGenerationProfiles.All;

    public CueGenerationProfile SelectedCueGenerationProfile
    {
        get => _selectedCueGenerationProfile;
        set
        {
            if (value is null || ReferenceEquals(value, _selectedCueGenerationProfile)) return;
            this.RaiseAndSetIfChanged(ref _selectedCueGenerationProfile, value);
            _config.CueGenerationProfile = value.Id;
            try { _configManager?.Save(_config); }
            catch (Exception ex) { _logger.LogWarning(ex, "CueForge: could not save cue-generation profile"); }
        }
    }

    /// <summary>Checkbox list for the read-only multi-profile comparison.</summary>
    public ObservableCollection<CueGenerationProfileOption> ProfileComparisonOptions { get; } = new();

    /// <summary>One rendered line per selected profile after Compare.</summary>
    public ObservableCollection<string> ProfileComparisonRows { get; } = new();

    private string? _profileComparisonStatus;
    public string? ProfileComparisonStatus
    {
        get => _profileComparisonStatus;
        private set => this.RaiseAndSetIfChanged(ref _profileComparisonStatus, value);
    }

    private bool _isComparingProfiles;
    public bool IsComparingProfiles
    {
        get => _isComparingProfiles;
        private set => this.RaiseAndSetIfChanged(ref _isComparingProfiles, value);
    }

    // ── Track Context ──────────────────────────────────────────────────────

    private string? _trackHash;
    public string? TrackHash
    {
        get => _trackHash;
        private set
        {
            this.RaiseAndSetIfChanged(ref _trackHash, value);
            this.RaisePropertyChanged(nameof(HasTrackLoaded));
            this.RaisePropertyChanged(nameof(IsWaveformLoading));
            this.RaisePropertyChanged(nameof(HasNoTrack));
            this.RaisePropertyChanged(nameof(CurrentBrowserItem));
        }
    }

    /// <summary>Gates the BPM/duration/energy header readouts so they don't show stale defaults.</summary>
    public bool HasTrackLoaded => TrackHash != null;
    public bool HasNoTrack => TrackHash == null;

    /// <summary>True between a track being selected and its waveform bytes arriving.</summary>
    public bool IsWaveformLoading => HasTrackLoaded && WaveformLow == null && !_waveformMissing;

    private bool _waveformMissing;
    /// <summary>The track loaded but has no waveform data (not analysed yet).</summary>
    public bool IsWaveformMissing
    {
        get => _waveformMissing;
        private set
        {
            this.RaiseAndSetIfChanged(ref _waveformMissing, value);
            this.RaisePropertyChanged(nameof(IsWaveformLoading));
            RaiseWaveformRefreshStateChanged();
        }
    }

    private bool _isWaveformOutdated;
    /// <summary>The cached blob predates full-duration, shared-scale tri-band extraction.</summary>
    public bool IsWaveformOutdated
    {
        get => _isWaveformOutdated;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isWaveformOutdated, value);
            RaiseWaveformRefreshStateChanged();
        }
    }

    private bool _isWaveformRefreshPending;
    public bool IsWaveformRefreshPending
    {
        get => _isWaveformRefreshPending;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isWaveformRefreshPending, value);
            RaiseWaveformRefreshStateChanged();
        }
    }

    private string? _waveformRefreshError;
    private string _waveformRefreshStatus = "";

    // "Force full re-analysis" runs are independent of which track is open: the queue keeps going
    // when you switch. Keyed by hash so switching back restores the live status (and a finished
    // run reloads the track), instead of the state being cleared with the selection.
    private readonly Dictionary<string, string> _pendingAnalysis = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Live queue/progress detail, or the reason a manually requested analysis failed.</summary>
    public string WaveformRefreshStatus
    {
        get => _waveformRefreshStatus;
        private set
        {
            this.RaiseAndSetIfChanged(ref _waveformRefreshStatus, value);
            this.RaisePropertyChanged(nameof(WaveformRefreshNoticeText));
        }
    }

    public bool HasWaveformRefreshNotice => IsWaveformOutdated || IsWaveformRefreshPending || _waveformRefreshError != null;
    public bool ShowWaveformRefreshAction => !IsWaveformRefreshPending && (IsWaveformOutdated || _waveformRefreshError != null);
    public string WaveformRefreshActionLabel => IsWaveformRefreshPending ? "Analysing…"
        : IsWaveformOutdated || IsWaveformMissing ? "Refresh full analysis" : "Re-analyse track";
    public string WaveformRefreshNoticeText => IsWaveformRefreshPending || _waveformRefreshError != null
        ? WaveformRefreshStatus
        : "This waveform uses the old analysis. Refresh the full analysis for accurate timing, bass detail and drop contrast.";

    private void RaiseWaveformRefreshStateChanged()
    {
        this.RaisePropertyChanged(nameof(HasWaveformRefreshNotice));
        this.RaisePropertyChanged(nameof(ShowWaveformRefreshAction));
        this.RaisePropertyChanged(nameof(WaveformRefreshActionLabel));
        this.RaisePropertyChanged(nameof(WaveformRefreshNoticeText));
    }

    private void SetWaveformRefreshError(string? error)
    {
        _waveformRefreshError = error;
        RaiseWaveformRefreshStateChanged();
    }

    private string _trackTitle = "No track loaded";
    /// <summary>"Artist — Title" (kept for callers that show one line).</summary>
    public string TrackTitle { get => _trackTitle; private set => this.RaiseAndSetIfChanged(ref _trackTitle, value); }

    private string _trackName = "";
    public string TrackName { get => _trackName; private set => this.RaiseAndSetIfChanged(ref _trackName, value); }

    private string _trackArtist = "";
    public string TrackArtist { get => _trackArtist; private set => this.RaiseAndSetIfChanged(ref _trackArtist, value); }

    private double _trackDuration = 300.0;
    public double TrackDuration
    {
        get => _trackDuration;
        private set
        {
            this.RaiseAndSetIfChanged(ref _trackDuration, value);
            this.RaisePropertyChanged(nameof(TrackDurationDisplay));
            this.RaisePropertyChanged(nameof(PlayerSeconds));
            Session.UpdateDuration(value);
        }
    }

    private bool _durationKnown;

    public string TrackDurationDisplay => CueForgeGrid.FormatTime(TrackDuration);

    private int _bpm = 120;
    /// <summary>Rounded BPM (header + legacy bindings). The grid uses <see cref="GridBpm"/>.</summary>
    public int Bpm { get => _bpm; private set => this.RaiseAndSetIfChanged(ref _bpm, value); }

    private double _preciseBpm;
    /// <summary>Precise tempo the beat grid, snapping and bar numbers use.</summary>
    public double GridBpm => _preciseBpm > 0 ? _preciseBpm : Bpm;

    private double _downbeat;
    /// <summary>Downbeat offset (seconds) the grid is anchored at.</summary>
    public double GridOffset => _downbeat;

    private IReadOnlyList<double> _beatGrid = Array.Empty<double>();

    private double? _musicStartSeconds;
    /// <summary>First audible sound (seconds), for the waveform shading and the Intro anchor (#224).</summary>
    public double? MusicStartSeconds
    {
        get => _musicStartSeconds;
        private set => this.RaiseAndSetIfChanged(ref _musicStartSeconds, value);
    }

    private bool _metronomeEnabled;
    /// <summary>Mixes a metronome click into Cue Forge playback, scheduled from the beat grid (#222).</summary>
    public bool MetronomeEnabled
    {
        get => _metronomeEnabled;
        set
        {
            if (_metronomeEnabled == value) return;
            this.RaiseAndSetIfChanged(ref _metronomeEnabled, value);
            _transport.SetMetronome(_beatGrid, _downbeat, value);
        }
    }

    private string? _gridSource;
    private float? _gridConfidence;
    private bool _hasGridSuggestion;
    private string _gridSuggestionSource = "";

    /// <summary>True when a not-applied analysis/Rekordbox grid suggestion is available (#221).</summary>
    public bool HasGridSuggestion => _hasGridSuggestion;

    /// <summary>Human description of the pending grid suggestion (#221).</summary>
    public string GridSuggestionDisplay => _gridSuggestionSource == "Rekordbox"
        ? "Rekordbox has a different grid for this track."
        : "Analysis suggests a different grid for this track.";

    /// <summary>Grid provenance + confidence, shown in the grid tools (#221).</summary>
    public string GridStatusDisplay => _gridSource switch
    {
        "User" => "Grid: edited by you",
        "Rekordbox" => "Grid: from Rekordbox",
        _ => _gridConfidence is { } c
            ? "Grid: analysis · " + SLSKDONET.Utils.NumFormat.Percent(c) + " confidence"
              + (c < SLSKDONET.Services.AudioAnalysis.GridWriteRules.ReviewThreshold ? " · needs review" : "")
            : "Grid: analysis",
    };

    public string BpmDisplay => !HasTrackLoaded || GridBpm <= 0 ? "—"
        : Math.Abs(GridBpm - Math.Round(GridBpm)) < 0.05
            ? Math.Round(GridBpm).ToString(CultureInfo.InvariantCulture)
            : GridBpm.ToString("F1", CultureInfo.InvariantCulture);

    private string _manualBpmInput = "";
    /// <summary>User-typed BPM for the manual tempo override.</summary>
    public string ManualBpmInput
    {
        get => _manualBpmInput;
        set => this.RaiseAndSetIfChanged(ref _manualBpmInput, value);
    }

    // ── Playback State ─────────────────────────────────────────────────────

    private double _currentPlayPosition;
    public double CurrentPlayPosition
    {
        get => _currentPlayPosition;
        set
        {
            this.RaiseAndSetIfChanged(ref _currentPlayPosition, value);
            this.RaisePropertyChanged(nameof(ShownPlayPosition));
            this.RaisePropertyChanged(nameof(CurrentPlayPositionDisplay));
            this.RaisePropertyChanged(nameof(CurrentBarBeatDisplay));
            if (FollowsPlayerPosition) this.RaisePropertyChanged(nameof(PlayerSeconds));
        }
    }

    // ── The player's own line ──────────────────────────────────────────────

    private Services.Audio.NowPlayingSample _nowPlaying = Services.Audio.NowPlayingSample.Nothing;

    /// <summary>The playhead is the player's: it has this track and Cue Forge hasn't taken over.</summary>
    private bool FollowsPlayerPosition => IsAttachedToPlayer && !_transport.IsInterrupted;

    /// <summary>Where the player is in the open track: playing it, mixing it in, or paused in it while you
    /// listen here. Null when it is on another track.</summary>
    public double? PlayerSeconds => FollowsPlayerPosition ? CurrentPlayPosition : _nowPlaying.SecondsOf(TrackHash, TrackDuration);
    public bool IsPlayerPlaying => _nowPlaying.IsPlaying;

    private readonly List<CueBrowserItem> _playingRows = new();
    private (object? List, string? Current, string? Incoming) _playingRowsFor;

    internal void ApplyNowPlaying(Services.Audio.NowPlayingSample sample)
    {
        _nowPlaying = sample;
        this.RaisePropertyChanged(nameof(PlayerSeconds));
        this.RaisePropertyChanged(nameof(IsPlayerPlaying));

        // The list: which rows is it, looked up only when the track or the list changed.
        var shown = sample.IsPlaying ? (BrowserTracks, sample.CurrentHash, sample.IncomingHash) : ((object?)null, (string?)null, (string?)null);
        if (shown != _playingRowsFor)
        {
            _playingRowsFor = shown;
            foreach (var row in _playingRows) row.ShowPlaying(null);
            _playingRows.Clear();
            if (sample.IsPlaying) _playingRows.AddRange(BrowserTracks.Where(t => sample.FractionOf(t.GlobalId) != null));
        }
        foreach (var row in _playingRows) row.ShowPlaying(sample.FractionOf(row.GlobalId));
    }

    public string CurrentPlayPositionDisplay => CueForgeGrid.FormatTime(CurrentPlayPosition);
    public string CurrentBarBeatDisplay => CueForgeGrid.FormatBarBeat(CurrentPlayPosition, GridBpm, GridOffset);

    /// <summary>True while the shared player is playing THIS track.</summary>
    public bool IsPlaying => IsAttachedToPlayer && _transport.IsPlaying;

    // ── Live incoming crossfade visibility ─────────────────────────────────

    private bool _isMixingIncoming;
    public bool IsMixingIncoming
    {
        get => _isMixingIncoming;
        private set
        {
            if (this.RaiseAndSetIfChanged(ref _isMixingIncoming, value) == value)
                this.RaisePropertyChanged(nameof(CanOpenIncomingMixTrack));
        }
    }

    private double _incomingMixProgressPercent;
    public double IncomingMixProgressPercent
    {
        get => _incomingMixProgressPercent;
        private set
        {
            this.RaiseAndSetIfChanged(ref _incomingMixProgressPercent, value);
            this.RaisePropertyChanged(nameof(IncomingMixSummary));
        }
    }

    private string? _incomingMixPresetName;
    private CueForgeTrackRef? _incomingMixTrack;

    public bool CanOpenIncomingMixTrack =>
        IsMixingIncoming
        && _incomingMixTrack?.Hash is { Length: > 0 } h
        && !string.Equals(h, TrackHash, StringComparison.OrdinalIgnoreCase);

    public string IncomingMixSummary
    {
        get
        {
            if (!IsMixingIncoming) return string.Empty;
            var trackLabel = _incomingMixTrack is { } t
                ? (!string.IsNullOrWhiteSpace(t.Artist) ? $"{t.Artist} — {t.Title}" : t.Title ?? "Next track")
                : "Next track";
            var preset = !string.IsNullOrWhiteSpace(_incomingMixPresetName) ? $" · {_incomingMixPresetName}" : string.Empty;
            return $"Mixing in: {trackLabel}{preset} · {Math.Round(IncomingMixProgressPercent):F0}%";
        }
    }

    public ReactiveCommand<Unit, Unit> OpenIncomingMixTrackCommand { get; }

    // ── The player is on another track ────────────────────────────────────

    private bool _isPlayingOtherTrack;
    /// <summary>The player is playing a track other than the one open here. Its playhead can't be
    /// drawn on this waveform, so a strip names it and shows how far it is.</summary>
    public bool IsPlayingOtherTrack
    {
        get => _isPlayingOtherTrack;
        private set => this.RaiseAndSetIfChanged(ref _isPlayingOtherTrack, value);
    }

    private string _playingOtherTrackSummary = string.Empty;
    public string PlayingOtherTrackSummary
    {
        get => _playingOtherTrackSummary;
        private set => this.RaiseAndSetIfChanged(ref _playingOtherTrackSummary, value);
    }

    private double _playingOtherTrackProgressPercent;
    public double PlayingOtherTrackProgressPercent
    {
        get => _playingOtherTrackProgressPercent;
        private set => this.RaiseAndSetIfChanged(ref _playingOtherTrackProgressPercent, value);
    }

    private bool _canOpenPlayingTrack;
    public bool CanOpenPlayingTrack
    {
        get => _canOpenPlayingTrack;
        private set => this.RaiseAndSetIfChanged(ref _canOpenPlayingTrack, value);
    }

    public ReactiveCommand<Unit, Unit> OpenPlayingTrackCommand { get; }

    private void RefreshPlayingOtherTrack(double fraction, double lengthSeconds)
    {
        bool other = _transport.IsPlaying && TrackHash is not null && !IsAttachedToPlayer;
        IsPlayingOtherTrack = other;
        if (!other)
        {
            CanOpenPlayingTrack = false;
            return;
        }
        string title = string.IsNullOrWhiteSpace(_transport.Title) ? "Another track" : _transport.Title;
        string label = string.IsNullOrWhiteSpace(_transport.Artist) ? title : $"{_transport.Artist} — {title}";
        double length = Math.Max(0, lengthSeconds);
        double at = Math.Clamp(fraction, 0, 1) * length;
        PlayingOtherTrackSummary = length > 0
            ? $"Playing: {label} · {SLSKDONET.Utils.NumFormat.DurationMs((long)(at * 1000))} / {SLSKDONET.Utils.NumFormat.DurationMs((long)(length * 1000))}"
            : $"Playing: {label}";
        PlayingOtherTrackProgressPercent = Math.Clamp(fraction, 0, 1) * 100;
        CanOpenPlayingTrack = _transport.CurrentTrackHash is { Length: > 0 } hash
            && !string.Equals(hash, TrackHash, StringComparison.OrdinalIgnoreCase);
    }

    // ── Waveform Data ──────────────────────────────────────────────────────

    private byte[]? _waveformLow;
    public byte[]? WaveformLow
    {
        get => _waveformLow;
        private set
        {
            this.RaiseAndSetIfChanged(ref _waveformLow, value);
            this.RaisePropertyChanged(nameof(MaxZoomLevel));
            this.RaisePropertyChanged(nameof(IsWaveformLoading));
        }
    }

    /// <summary>Caps zoom to what the waveform's sample resolution can usefully show.</summary>
    public double MaxZoomLevel => WaveformDetail != null && TrackDuration > 0
        ? Math.Clamp(TrackDuration / ClosestViewSeconds, 32.0, 128.0)
        : WaveformLow is { Length: > 0 } arr
        ? Math.Clamp(arr.Length / 40.0, 4.0, 32.0)
        : 16.0;

    private byte[]? _waveformMid;
    public byte[]? WaveformMid { get => _waveformMid; private set => this.RaiseAndSetIfChanged(ref _waveformMid, value); }

    private byte[]? _waveformHigh;
    public byte[]? WaveformHigh { get => _waveformHigh; private set => this.RaiseAndSetIfChanged(ref _waveformHigh, value); }

    private float[]? _energyCurveData;
    public float[]? EnergyCurveData { get => _energyCurveData; set => this.RaiseAndSetIfChanged(ref _energyCurveData, value); }


    private float[]? _onsetDensityCurveData;
    public float[]? OnsetDensityCurveData { get => _onsetDensityCurveData; set => this.RaiseAndSetIfChanged(ref _onsetDensityCurveData, value); }

    // ── Waveform layers / workspace ────────────────────────────────────────

    private double? _timeTillDropSeconds;
    public double? TimeTillDropSeconds
    {
        get => _timeTillDropSeconds;
        private set
        {
            this.RaiseAndSetIfChanged(ref _timeTillDropSeconds, value);
            this.RaisePropertyChanged(nameof(TimeTillDropBars));
            this.RaisePropertyChanged(nameof(TimeTillDropDisplay));
            this.RaisePropertyChanged(nameof(HasTimeTillDrop));
        }
    }

    public double? TimeTillDropBars => IntroTiming.CalculateBars(TimeTillDropSeconds, GridBpm);
    public bool HasTimeTillDrop => TimeTillDropSeconds.HasValue && TimeTillDropBars.HasValue;
    public string TimeTillDropDisplay => IntroTiming.DescribeDrop(TimeTillDropSeconds, GridBpm);

    private readonly SLSKDONET.Services.Components.ComponentManager? _componentManager;
    internal Func<string?> OptionalModelsHintProvider { get; set; } =
        () => SLSKDONET.Services.Components.OptionalModelsAdvisor.BuildCueForgeRecommendation();
    private bool _optionalModelsHintDismissed;
    private string? _optionalModelsHintText;
    public string? OptionalModelsHintText
    {
        get => _optionalModelsHintText;
        private set
        {
            this.RaiseAndSetIfChanged(ref _optionalModelsHintText, value);
            this.RaisePropertyChanged(nameof(ShowOptionalModelsHint));
        }
    }
    public bool ShowOptionalModelsHint => !_optionalModelsHintDismissed
        && _componentManager?.IsModelsHintDismissed != true
        && !string.IsNullOrEmpty(_optionalModelsHintText);
    public ReactiveCommand<Unit, Unit> DismissOptionalModelsHintCommand { get; }

    private bool _showEnergyCurve;
    public bool ShowEnergyCurve
    {
        get => _showEnergyCurve;
        set { if (_showEnergyCurve == value) return; this.RaiseAndSetIfChanged(ref _showEnergyCurve, value); SaveWaveformPreferences(); }
    }

    private bool _showOnsetDensity;
    public bool ShowOnsetDensity
    {
        get => _showOnsetDensity;
        set { if (_showOnsetDensity == value) return; this.RaiseAndSetIfChanged(ref _showOnsetDensity, value); SaveWaveformPreferences(); }
    }

    private bool _showPhraseSections;
    public bool ShowPhraseSections
    {
        get => _showPhraseSections;
        set { if (_showPhraseSections == value) return; this.RaiseAndSetIfChanged(ref _showPhraseSections, value); SaveWaveformPreferences(); }
    }

    private bool _showBeatGrid;
    public bool ShowBeatGrid
    {
        get => _showBeatGrid;
        set { if (_showBeatGrid == value) return; this.RaiseAndSetIfChanged(ref _showBeatGrid, value); SaveWaveformPreferences(); }
    }

    private bool _showLyrics;
    public bool ShowLyrics
    {
        get => _showLyrics;
        set { if (_showLyrics == value) return; this.RaiseAndSetIfChanged(ref _showLyrics, value); SaveWaveformPreferences(); RefreshLyrics(); }
    }

    private bool _showVocals;
    public bool ShowVocals
    {
        get => _showVocals;
        set { if (_showVocals == value) return; this.RaiseAndSetIfChanged(ref _showVocals, value); SaveWaveformPreferences(); RaiseVocalStatus(); }
    }

    private double _waveformGain = 1.0;
    public double WaveformGain
    {
        get => _waveformGain;
        private set => this.RaiseAndSetIfChanged(ref _waveformGain, value);
    }

    public ReactiveCommand<double, Unit> SetWaveformGainCommand { get; }

    private bool _isPreparationDockOpen = true;
    public bool IsPreparationDockOpen { get => _isPreparationDockOpen; set => this.RaiseAndSetIfChanged(ref _isPreparationDockOpen, value); }

    /// <summary>The dock height you last dragged to; kept across restarts. 0 until you drag it (the
    /// dock then sizes itself to the window). The page shrinks the dock below this when the window is
    /// short, but never under <see cref="CueForgeResponsiveLayout.MinDockHeight"/>.</summary>
    public double PreferredDockHeight
    {
        get => _config.CueForgeDockHeight;
        set
        {
            int height = (int)Math.Round(Math.Clamp(value, CueForgeResponsiveLayout.MinDockHeight, CueForgeResponsiveLayout.MaxDockHeight));
            if (height == _config.CueForgeDockHeight) return;
            _config.CueForgeDockHeight = height;
            this.RaisePropertyChanged();
            try { _configManager?.Save(_config); }
            catch (Exception ex) { _logger.LogWarning(ex, "CueForge: could not save the dock height"); }
        }
    }

    /// <summary>The same for V2's tools of one track.</summary>
    public double PreferredBoardHeight
    {
        get => _config.CueForgeBoardHeight;
        set
        {
            int height = (int)Math.Round(Math.Clamp(value, CueForgeResponsiveLayout.MinDockHeight, CueForgeResponsiveLayout.MaxDockHeight));
            if (height == _config.CueForgeBoardHeight) return;
            _config.CueForgeBoardHeight = height;
            this.RaisePropertyChanged();
            SaveLayoutChoice();
        }
    }

    // ── Side panel: Cue | Generate | Grid ───────────────────────────────────
    private readonly CueForgeSidePanelState _sidePanel = new();

    /// <summary>The selected cue's tab. Selecting a cue opens it (see <see cref="CueForgeSidePanelState"/>).</summary>
    public bool IsCueTab { get => _sidePanel.Tab == CueForgeSideTab.Cue; set { if (value) ChooseSideTab(CueForgeSideTab.Cue); } }

    /// <summary>Everything that decides what Generate does: profile and drop rules.</summary>
    public bool IsGenerateTab { get => _sidePanel.Tab == CueForgeSideTab.Generate; set { if (value) ChooseSideTab(CueForgeSideTab.Generate); } }

    /// <summary>Beat grid and tempo repair.</summary>
    public bool IsGridTab { get => _sidePanel.Tab == CueForgeSideTab.Grid; set { if (value) ChooseSideTab(CueForgeSideTab.Grid); } }

    private void ChooseSideTab(CueForgeSideTab tab)
    {
        if (_sidePanel.Tab == tab) return;
        _sidePanel.Choose(tab);
        RaiseSideTabs();
    }

    private void RaiseSideTabs()
    {
        this.RaisePropertyChanged(nameof(IsCueTab));
        this.RaisePropertyChanged(nameof(IsGenerateTab));
        this.RaisePropertyChanged(nameof(IsGridTab));
    }

    private void SaveWaveformPreferences()
    {
        _config.WaveformShowEnergyCurve = ShowEnergyCurve;
        _config.WaveformShowOnsetDensity = ShowOnsetDensity;
        _config.WaveformShowPhraseSections = ShowPhraseSections;
        _config.WaveformShowBeatGrid = ShowBeatGrid;
        _config.WaveformShowLyrics = ShowLyrics;
        _config.WaveformShowVocals = ShowVocals;
        _config.WaveformShowCueSpots = ShowCueSpots;
        _config.WaveformGain = (float)WaveformGain;
        try { _configManager?.Save(_config); }
        catch (Exception ex) { _logger.LogWarning(ex, "CueForge: couldn't save waveform appearance preferences"); }
    }

    // ── Harmonic / Vocal Context ───────────────────────────────────────────

    private string _currentCamelotKey = "—";
    public string CurrentCamelotKey { get => _currentCamelotKey; private set => this.RaiseAndSetIfChanged(ref _currentCamelotKey, value); }

    private string _compatibleCamelotKeys = "";
    public string CompatibleCamelotKeys { get => _compatibleCamelotKeys; private set => this.RaiseAndSetIfChanged(ref _compatibleCamelotKeys, value); }

    private bool _isInVocalRegion;
    public bool IsInVocalRegion { get => _isInVocalRegion; private set => this.RaiseAndSetIfChanged(ref _isInVocalRegion, value); }

    private bool _isGenerating;
    public bool IsGenerating
    {
        get => _isGenerating;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isGenerating, value);
            Session.IsLocked = value;
        }
    }

    // ── Loop audition ──────────────────────────────────────────────────────

    private bool _isAuditioningLoop;
    /// <summary>When on, playback wraps from the active loop's end back to its start.</summary>
    public bool IsAuditioningLoop
    {
        get => _isAuditioningLoop;
        set
        {
            var loop = Session.ActiveLoop;
            if (value && loop == null) value = false;
            if (value == _isAuditioningLoop) { this.RaisePropertyChanged(); return; }
            this.RaiseAndSetIfChanged(ref _isAuditioningLoop, value);
            if (value && loop != null) PlayFrom(loop.Timestamp);
        }
    }

    // ── Track picker ───────────────────────────────────────────────────────

    public ObservableCollection<PlaylistJob> Playlists { get; } = new();

    /// <summary>Picker entry listing every track in the library (A–Z by artist), so a track that is
    /// in no playlist (e.g. downloaded on its own from Search) can still be opened here (#847).</summary>
    public static readonly Guid AllTracksListId = new("5f1c2a0e-7d4b-4c41-9a63-0c847a11a001");

    /// <summary>Picker entry listing the newest library tracks first (#847).</summary>
    public static readonly Guid RecentlyAddedListId = new("5f1c2a0e-7d4b-4c41-9a63-0c847a11a002");

    /// <summary>How many tracks "Recently added" shows.</summary>
    internal const int RecentlyAddedCount = 200;

    private readonly PlaylistJob _recentlyAddedList = new() { Id = RecentlyAddedListId, SourceTitle = "Recently added" };
    private readonly PlaylistJob _allTracksList = new() { Id = AllTracksListId, SourceTitle = "All tracks" };

    /// <summary>The Library's smart playlists, after the playlists in the picker. They fill themselves, so like the
    /// library lists they have no order of their own to plan transitions in.</summary>
    private readonly Dictionary<Guid, Library.SmartPlaylist> _smartLists = new();
    internal Func<Task<List<Library.SmartPlaylist>>>? LoadSmartLists { get; set; }
    internal Func<Library.SmartPlaylist, Task<List<PlaylistTrack>>>? LoadSmartListTracks { get; set; }

    private bool IsLibraryList(Guid id) => id == AllTracksListId || id == RecentlyAddedListId || _smartLists.ContainsKey(id);

    /// <summary>Puts the smart playlists in the picker as they are now: made, renamed or deleted in the Library meanwhile.</summary>
    internal async Task RefreshSmartListsAsync()
    {
        if (LoadSmartLists is not { } load) return;
        try
        {
            var lists = await load();
            await _ui(() =>
            {
                foreach (var gone in Playlists.Where(p => _smartLists.ContainsKey(p.Id) && lists.All(l => l.Id != p.Id)).ToList())
                {
                    if (ReferenceEquals(SelectedPlaylist, gone)) SelectedPlaylist = _allTracksList;
                    Playlists.Remove(gone);
                    _smartLists.Remove(gone.Id);
                }
                foreach (var list in lists)
                {
                    _smartLists[list.Id] = list;
                    string title = $"{list.Name} (smart playlist)";
                    if (Playlists.FirstOrDefault(p => p.Id == list.Id) is { } shown) shown.SourceTitle = title;
                    else Playlists.Add(new PlaylistJob { Id = list.Id, SourceTitle = title });
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: failed to load the smart playlists");
        }
    }

    private PlaylistJob? _selectedPlaylist;
    public PlaylistJob? SelectedPlaylist
    {
        get => _selectedPlaylist;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedPlaylist, value);
            if (value != null) _ = LoadPlaylistBrowserAsync(value.Id);
        }
    }

    private readonly List<CueBrowserItem> _allPlaylistTracks = new();

    private ObservableCollection<CueBrowserItem> _browserTracks = new();
    /// <summary>The rows of the docked list. Replaced as a whole on every reload or filter change,
    /// so "All tracks" on a large library is one list change instead of one per row.</summary>
    public ObservableCollection<CueBrowserItem> BrowserTracks
    {
        get => _browserTracks;
        private set => this.RaiseAndSetIfChanged(ref _browserTracks, value);
    }

    /// <summary>The docked track browser on the left (playlist + its tracks, current one highlighted). Closed until
    /// you open it, then as you left it, also after a restart.</summary>
    public bool IsBrowserOpen
    {
        get => _config.CueForgeTracksOpen;
        set
        {
            if (_config.CueForgeTracksOpen == value) return;
            _config.CueForgeTracksOpen = value;
            this.RaisePropertyChanged();
            SaveLayoutChoice();
        }
    }

    /// <summary>True while the docked list's items are being replaced programmatically. The ListBox
    /// reports its transient selection back through the two-way binding during a rebuild (often
    /// row 1), and that is not a user click — it must never open a track.</summary>
    private bool _suppressBrowserSelection;

    /// <summary>The open track's row in the browser list (highlighted), or null when it isn't in the
    /// playlist. Selecting another row opens that track.</summary>
    public CueBrowserItem? CurrentBrowserItem
    {
        get => BrowserTracks.FirstOrDefault(t => string.Equals(t.GlobalId, TrackHash, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (_suppressBrowserSelection) return;
            if (value == null || string.Equals(value.GlobalId, TrackHash, StringComparison.OrdinalIgnoreCase)) return;
            // In the Mix view a row opens the transition out of that track (OnMixPairOpened follows).
            if (Transitions is { IsMixView: true } mix && value.PlaylistTrackId != null) { _ = OpenMixAtAsync(mix, value.GlobalId); return; }
            _ = LoadTrackAsync(value.GlobalId, value.Title, value.Artist);
        }
    }

    public ReactiveCommand<Unit, Unit> ToggleBrowserCommand { get; }

    /// <summary>"Track 3 of 24", or why previous/next can't step.</summary>
    public string BrowserPosition
    {
        get
        {
            if (SelectedPlaylist == null || _allPlaylistTracks.Count == 0) return "";
            int idx = _allPlaylistTracks.FindIndex(t => string.Equals(t.GlobalId, TrackHash, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(TrackHash)) return $"{Utils.CountFormat.N(_allPlaylistTracks.Count)} tracks";
            return idx < 0
                ? string.Create(CultureInfo.InvariantCulture, $"{_allPlaylistTracks.Count} tracks · the open track isn't in this list")
                : string.Create(CultureInfo.InvariantCulture, $"Track {idx + 1} of {_allPlaylistTracks.Count}");
        }
    }

    private void RaiseBrowserPosition()
    {
        this.RaisePropertyChanged(nameof(CurrentBrowserItem));
        this.RaisePropertyChanged(nameof(BrowserPosition));
        this.RaisePropertyChanged(nameof(IsTrackChecked));
        RaiseReviewStop();
    }

    /// <summary>
    /// After a track opens from outside the browser (restored session, Library, player): show a
    /// playlist that contains it, so previous / next step through that playlist. Keeps the current
    /// playlist when it already holds the track.
    /// </summary>
    private async Task SelectPlaylistContainingAsync(string trackHash)
    {
        if (_libraryService == null) return;
        if (_allPlaylistTracks.Any(t => string.Equals(t.GlobalId, trackHash, StringComparison.OrdinalIgnoreCase)))
        {
            await _ui(RaiseBrowserPosition);
            return;
        }
        try
        {
            var ids = await _libraryService.GetPlaylistIdsContainingTrackAsync(trackHash);
            PlaylistJob? match = null;
            var hasLibraryLists = false;
            await _ui(() =>
            {
                match = Playlists.Where(p => !IsLibraryList(p.Id) && ids.Contains(p.Id))
                    .FirstOrDefault(); // Playlists is already in the Library's canonical order.
                hasLibraryLists = Playlists.Contains(_allTracksList);
                if (match != null) SelectedPlaylist = match;
                else if (!hasLibraryLists) RaiseBrowserPosition();
            });
            if (match != null || !hasLibraryLists) return;

            // In no playlist (e.g. a single download from Search, #847): show it in "Recently
            // added" when it's among the newest tracks, otherwise in "All tracks".
            var recent = await LoadLibraryListAsync(RecentlyAddedListId);
            var target = recent.Any(t => string.Equals(t.GlobalId, trackHash, StringComparison.OrdinalIgnoreCase))
                ? _recentlyAddedList
                : _allTracksList;
            if (ReferenceEquals(SelectedPlaylist, target))
                await LoadPlaylistBrowserAsync(target.Id); // re-read: the track may be new since the last read
            else
                await _ui(() => SelectedPlaylist = target);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: couldn't look up the playlists of {Hash}", trackHash);
        }
    }

    private string _browserQuery = "";
    public string BrowserQuery
    {
        get => _browserQuery;
        set { this.RaiseAndSetIfChanged(ref _browserQuery, value ?? ""); ApplyBrowserFilter(_browserQuery); }
    }

    private string _browserStatus = "Loading playlists…";
    /// <summary>Empty/loading/error text for the track picker; empty when tracks are listed.</summary>
    public string BrowserStatus { get => _browserStatus; private set => this.RaiseAndSetIfChanged(ref _browserStatus, value); }
    public bool HasBrowserStatus => !string.IsNullOrEmpty(BrowserStatus);

    public ReactiveCommand<Unit, Unit> PreviousTrackCommand { get; }
    public ReactiveCommand<Unit, Unit> NextTrackCommand { get; }

    private ReactiveCommand<CueBrowserItem, Unit>? _playMixFromHereCommand;
    /// <summary>The track list's "Play mix from here": shared by every playlist row (the row is the parameter).</summary>
    private ReactiveCommand<CueBrowserItem, Unit> PlayMixFromHereCommand =>
        _playMixFromHereCommand ??= ReactiveCommand.CreateFromTask<CueBrowserItem>(PlayMixFromHereAsync);

    /// <summary>
    /// Plays the playlist as a mix starting at <paramref name="item"/>: its downloaded tracks in
    /// playlist order, Mix on — the same request as the Library's playlist Play with Mix, so every
    /// following pair mixes with its saved or planned transition.
    /// </summary>
    internal async Task PlayMixFromHereAsync(CueBrowserItem item)
    {
        if (_libraryService == null || item.PlaylistTrackId is not Guid start) return;
        try
        {
            var tracks = await _libraryService.LoadPlaylistTracksAsync(item.PlaylistId);
            var playable = tracks.Where(t => !string.IsNullOrEmpty(t.ResolvedFilePath)).ToList();
            if (!playable.Any(t => t.Id == start))
            {
                _eventBus?.Publish(new NotificationEvent("Play mix from here",
                    $"'{item.Title}' has no file to play yet.", SLSKDONET.Views.NotificationType.Warning));
                return;
            }
            _eventBus?.Publish(new PlayAlbumRequestEvent(playable, MixModeEnabled: true, StartTrackId: start));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: couldn't start the mix from {Hash}", item.GlobalId);
            _eventBus?.Publish(new NotificationEvent("Play mix from here",
                $"Couldn't start the mix: {ex.Message}", SLSKDONET.Views.NotificationType.Error));
        }
    }

    /// <summary>Called by TrackOperationsViewModel when opening from a specific playlist context.</summary>
    public void SetPlaylistContext(PlaylistJob? playlist)
    {
        if (playlist == null) return;
        var existing = Playlists.FirstOrDefault(p => p.Id == playlist.Id);
        if (existing != null)
            SelectedPlaylist = existing;
        else
            _ = LoadPlaylistBrowserAsync(playlist.Id);
    }

    // ── Where this visit came from (the "← Back to …" link) ───────────────

    private CueForgeReturnPoint? _returnPoint;
    /// <summary>Set until this is the instant of the matching page open, so a return point set right
    /// before navigating here survives that open, while a later plain visit (sidebar) drops it.</summary>
    private DateTime _returnPointArmedUntilUtc;

    /// <summary>The page this track was opened from, if any. Shown as "← Back to …".</summary>
    public CueForgeReturnPoint? ReturnPoint
    {
        get => _returnPoint;
        private set
        {
            this.RaiseAndSetIfChanged(ref _returnPoint, value);
            this.RaisePropertyChanged(nameof(HasReturnPoint));
            this.RaisePropertyChanged(nameof(ReturnLabel));
            this.RaisePropertyChanged(nameof(HasMixOrigin));
        }
    }

    /// <summary>The page navigation came from (CueForgeVisitStartedEvent), used when no explicit
    /// return point was set for this visit.</summary>
    private CueForgeReturnPoint? _previousPageReturn;

    public bool HasReturnPoint => _returnPoint != null;
    public string ReturnLabel => _returnPoint is { } r ? $"Back to {r.Label}" : string.Empty;

    /// <summary>Kept for older callers: true while a way back exists.</summary>
    public bool HasMixOrigin => HasReturnPoint;

    /// <summary>
    /// Records where this visit came from. Call right before navigating to Cue Forge; the next page
    /// open keeps it, and leaving Cue Forge (or a later plain visit) drops it.
    /// </summary>
    public void SetReturnPoint(CueForgeReturnPoint? returnPoint)
    {
        ReturnPoint = returnPoint;
        _returnPointArmedUntilUtc = returnPoint != null ? DateTime.UtcNow.AddSeconds(15) : default;
    }

    /// <summary>The Library Mix sidepanel's way back: reopen that playlist and pair.</summary>
    public void SetMixTransitionOrigin(Guid playlistId, Guid outgoingTrackId, Guid incomingTrackId, string? label = null) =>
        SetReturnPoint(new CueForgeReturnPoint(label ?? "mix transition",
            () => _eventBus?.Publish(new OpenLibraryForPlaylistEvent(playlistId, outgoingTrackId, incomingTrackId))));

    private void ReturnToOrigin()
    {
        var target = _returnPoint;
        if (target == null) return;
        ReturnPoint = null;
        _returnPointArmedUntilUtc = default;
        try { target.Return(); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cue Forge: going back to {Origin} failed", target.Label);
            _eventBus?.Publish(new NotificationEvent("Cue Forge", $"Couldn't go back to {target.Label}: {ex.Message}", SLSKDONET.Views.NotificationType.Error));
        }
    }

    /// <summary>Selects the cue at <paramref name="seconds"/> (within 50 ms) and moves the playhead
    /// there — "Edit in Cue Forge" on a specific cue lands on that cue.</summary>
    public void FocusCueAt(double seconds)
    {
        var cue = Session.Cues
            .Where(c => Math.Abs(c.Timestamp - seconds) < 0.05)
            .OrderBy(c => Math.Abs(c.Timestamp - seconds))
            .FirstOrDefault();
        if (cue != null) Session.SelectedCue = cue;
        SetPlayhead(seconds);
    }

    private async Task LoadAllPlaylistsAsync()
    {
        if (_libraryService == null) { BrowserStatus = ""; return; }
        try
        {
            var jobs = await _libraryService.LoadAllPlaylistJobsAsync();
            await _ui(() =>
            {
                Playlists.Clear();
                // The whole library first, so tracks that are in no playlist can be reached (#847).
                Playlists.Add(_recentlyAddedList);
                Playlists.Add(_allTracksList);
                // Same order as the Library sidebar: manual arrangement first, creation time
                // as the stable tie-breaker for legacy rows.
                foreach (var job in jobs.OrderBy(j => j.ManualSortOrder).ThenByDescending(j => j.CreatedAt))
                    Playlists.Add(job);
            });
            // Open on a playlist that holds the open track; otherwise the Library's first playlist, or
            // "Recently added" when there are no playlists yet.
            if (TrackHash is { } open) await SelectPlaylistContainingAsync(open);
            await _ui(() =>
            {
                if (SelectedPlaylist == null)
                    SelectedPlaylist = Playlists.FirstOrDefault(p => !IsLibraryList(p.Id)) ?? _recentlyAddedList;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: failed to load playlist list");
            BrowserStatus = "Couldn't load playlists. See the log for details.";
        }
        this.RaisePropertyChanged(nameof(HasBrowserStatus));
    }

    /// <summary>Set by every browser read; a read that finishes after a newer one started is
    /// discarded so a slow response can never put the list back on an older order.</summary>
    private int _browserLoadVersion;

    private async Task LoadPlaylistBrowserAsync(Guid playlistId)
    {
        if (_libraryService == null) return;
        var version = ++_browserLoadVersion;
        BrowserStatus = "Loading tracks…";
        this.RaisePropertyChanged(nameof(HasBrowserStatus));
        try
        {
            List<CueBrowserItem> items;
            if (_smartLists.TryGetValue(playlistId, out var smart) && LoadSmartListTracks is { } loadTracks)
            {
                items = (await loadTracks(smart)).Where(t => !string.IsNullOrEmpty(t.TrackUniqueHash)).DistinctBy(t => t.TrackUniqueHash).Select(t => new CueBrowserItem
                {
                    GlobalId = t.TrackUniqueHash,
                    Title = string.IsNullOrEmpty(t.Title) ? "Unknown" : t.Title,
                    Artist = t.Artist ?? "",
                    CheckAgain = CheckAgainCommand,
                }).ToList();
            }
            else if (IsLibraryList(playlistId))
            {
                items = await LoadLibraryListAsync(playlistId);
            }
            else
            {
                var tracks = await _libraryService.GetPagedPlaylistTracksAsync(
                    playlistId, skip: 0, take: 2000, downloadedOnly: true);
                items = tracks
                    .Where(t => !string.IsNullOrEmpty(t.TrackUniqueHash))
                    .Select(t => new CueBrowserItem
                    {
                        GlobalId = t.TrackUniqueHash,
                        Title    = string.IsNullOrEmpty(t.Title) ? "Unknown" : t.Title,
                        Artist   = t.Artist ?? "",
                        PlaylistTrackId = t.Id,
                        PlaylistId = t.PlaylistId,
                        PlayMixFromHere = PlayMixFromHereCommand,
                        CheckAgain = CheckAgainCommand,
                        MusicalKey = t.MusicalKey,
                        Energy = t.Energy,
                        Bpm = t.BPM,
                    })
                    .ToList();
            }
            if (version != _browserLoadVersion) return;

            _allPlaylistTracks.Clear();
            _allPlaylistTracks.AddRange(items);
            ApplyBrowserFilter(_browserQuery);

            // Connectors between neighbouring tracks, planned off the UI thread (a library list has no order).
            if (Transitions is { } transitions)
            {
                if (!IsLibraryList(playlistId))
                {
                    // Claim the generation here on the UI thread before dispatching the worker.
                    // A worker-side increment lets an older queued list become the "newest".
                    var refresh = transitions.BeginRefresh(playlistId, items);
                    _ = Task.Run(() => transitions.RefreshAsync(refresh));
                }
                else transitions.Clear();
            }
        }
        catch (Exception ex)
        {
            if (version != _browserLoadVersion) return;
            _logger.LogWarning(ex, "CueForge: failed to load browser tracks for playlist {Id}", playlistId);
            BrowserStatus = "Couldn't load this playlist's tracks. See the log for details.";
            this.RaisePropertyChanged(nameof(HasBrowserStatus));
        }
    }

    /// <summary>"All tracks" (A–Z by artist, then title) or "Recently added" (newest first) from the
    /// library index, which only holds tracks with a file.</summary>
    private async Task<List<CueBrowserItem>> LoadLibraryListAsync(Guid listId)
    {
        if (_libraryService == null) return new List<CueBrowserItem>();
        var entries = (IEnumerable<LibraryEntry>?)await _libraryService.LoadAllLibraryEntriesAsync()
                      ?? Enumerable.Empty<LibraryEntry>();
        entries = entries.Where(e => !string.IsNullOrEmpty(e.UniqueHash));
        entries = listId == RecentlyAddedListId
            ? entries.OrderByDescending(e => e.AddedAt).Take(RecentlyAddedCount)
            : entries.OrderBy(e => e.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase);
        return entries.Select(e => new CueBrowserItem
        {
            GlobalId = e.UniqueHash,
            Title    = string.IsNullOrEmpty(e.Title) ? "Unknown" : e.Title,
            Artist   = e.Artist ?? "",
            CheckAgain = CheckAgainCommand,
        }).ToList();
    }

    /// <summary>A playlist was reordered somewhere in the app (see
    /// <see cref="PlaylistTrackOrderChangedEvent"/>). If it's the one the browser is showing,
    /// re-read it — the open track, the selection and Next/Previous must follow the new order.</summary>
    private async Task OnPlaylistOrderChangedAsync(PlaylistTrackOrderChangedEvent evt)
    {
        if (_libraryService == null) return;
        if (SelectedPlaylist is not { } selected || selected.Id != evt.PlaylistId) return;
        await LoadPlaylistBrowserAsync(selected.Id);
    }

    /// <summary>The Library's playlist cards were rearranged: puts the selector in the same order.</summary>
    internal async Task RefreshPlaylistSelectorAsync()
    {
        if (_libraryService == null) return;
        try
        {
            var jobs = await _libraryService.LoadAllPlaylistJobsAsync();
            await _ui(() =>
            {
                int first = Playlists.IndexOf(_allTracksList) + 1;
                if (first == 0) return; // not loaded yet: the first load reads the new order itself
                // Moved in place, never cleared: a cleared list makes the ComboBox drop its selection
                // (and write that back late), and reselecting would reload the open track list.
                int at = first;
                foreach (var job in jobs.OrderBy(j => j.ManualSortOrder).ThenByDescending(j => j.CreatedAt))
                {
                    int current = Playlists.ToList().FindIndex(p => p.Id == job.Id);
                    if (current < 0) Playlists.Insert(at, job);
                    else if (current != at) Playlists.Move(current, at);
                    at++;
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: failed to refresh playlist order");
        }
    }

    private void ApplyBrowserFilter(string query)
    {
        var filtered = (string.IsNullOrWhiteSpace(query)
            ? _allPlaylistTracks
            : _allPlaylistTracks.Where(t =>
                t.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.Artist.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();

        _ = _ui(() =>
        {
            // Replacing the items makes the ListBox re-report a selection (typically the first row).
            // That is bookkeeping, not a click, so it must not open a track — see CurrentBrowserItem.
            // Filtered, the row below isn't the next track, so its connector would mislead.
            bool connectors = string.IsNullOrWhiteSpace(query)
                && SelectedPlaylist is { } selectedList && !IsLibraryList(selectedList.Id);
            foreach (var item in _allPlaylistTracks) item.ConnectorsShown = connectors;
            ShowChecks();
            _suppressBrowserSelection = true;
            try
            {
                // One new collection instead of a Clear + Add per row: "All tracks" can be tens of
                // thousands of rows.
                BrowserTracks = new ObservableCollection<CueBrowserItem>(filtered);
            }
            finally { _suppressBrowserSelection = false; }
            this.RaisePropertyChanged(nameof(ReviewCount));

            var isLibraryList = SelectedPlaylist is { } list && IsLibraryList(list.Id);
            var smartEmpty = SelectedPlaylist is { } open && _smartLists.TryGetValue(open.Id, out var smart) ? smart.EmptyText : null;
            BrowserStatus = filtered.Count > 0 ? ""
                : _allPlaylistTracks.Count == 0
                    ? smartEmpty ?? (isLibraryList ? "No tracks in the library yet." : "No downloaded tracks in this playlist.")
                : "No tracks match the filter.";
            this.RaisePropertyChanged(nameof(HasBrowserStatus));
            RaiseBrowserPosition();
        });
    }

    private async Task StepTrackAsync(int direction)
    {
        var list = BrowserTracks.Count > 0 ? BrowserTracks.ToList() : _allPlaylistTracks;
        if (list.Count == 0) return;
        int idx = list.FindIndex(t => string.Equals(t.GlobalId, TrackHash, StringComparison.OrdinalIgnoreCase));
        int next = idx < 0 ? (direction > 0 ? 0 : list.Count - 1) : idx + direction;
        if (next < 0 || next >= list.Count) return;
        var item = list[next];
        await LoadTrackAsync(item.GlobalId, item.Title, item.Artist);
    }

    // ── Commands (host: transport, view, generation) ───────────────────────

    public ReactiveCommand<Unit, Unit> AutoGenerateCuesCommand { get; }

    /// <summary>Runs every checked profile against the current track and lists the results
    /// without changing the cue set.</summary>
    public ReactiveCommand<Unit, Unit> CompareProfilesCommand { get; }

    /// <summary>One click: empties the working set and resets the waveform view (zoom and scroll)
    /// so the track is a blank slate again. Undoable like every other cue edit.</summary>
    public ReactiveCommand<Unit, Unit> ClearCuesCommand { get; }

    /// <summary>Replaces a legacy cached waveform through the normal high-priority analysis queue.</summary>
    public ReactiveCommand<Unit, Unit> RefreshWaveformCommand { get; }

    /// <summary>Loads this track's hot and memory cues from Rekordbox's own library (read-only).</summary>
    public ReactiveCommand<Unit, Unit> ImportRekordboxCuesCommand { get; }

    /// <summary>Saves, then opens "Send to Rekordbox" for this track.</summary>
    public ReactiveCommand<Unit, Unit> SendToRekordboxCommand { get; }
    public bool CanSendToRekordbox => _rekordboxSend != null && _dialogService != null;

    /// <summary>Only offered when a Rekordbox 6/7 library and the reader are present.</summary>
    public bool CanImportRekordbox => _rekordbox?.IsAvailable == true;

    /// <summary>Beat jump: moves the playhead by <see cref="BeatJumpBars"/> bars (parameter −1 / +1),
    /// so "[IN -16] + 16 bars lands on the drop" can be checked without listening through the build.</summary>
    public ReactiveCommand<int, Unit> BeatJumpCommand { get; }
    public static IReadOnlyList<int> BeatJumpSizes { get; } = new[] { 1, 4, 8, 16, 32 };

    private int _beatJumpBars = 16;
    public int BeatJumpBars
    {
        get => _beatJumpBars;
        set => this.RaiseAndSetIfChanged(ref _beatJumpBars, BeatJumpSizes.Contains(value) ? value : 16);
    }

    /// <summary>Makes the grid beat nearest the playhead the "1" of a bar (fixes a downbeat on beat 3).</summary>
    public ReactiveCommand<Unit, Unit> SetDownbeatAtPlayheadCommand { get; }
    /// <summary>Slips the whole grid by 10 ms ("-" earlier, "+" later).</summary>
    public ReactiveCommand<string, Unit> SlipGridCommand { get; }
    /// <summary>Slips the whole grid by 1 ms ("-" earlier, "+" later) — fine control.</summary>
    public ReactiveCommand<string, Unit> SlipGridFineCommand { get; }
    /// <summary>Puts the downbeat back where the analysis had it when the track was opened.</summary>
    public ReactiveCommand<Unit, Unit> ResetGridCommand { get; }
    /// <summary>Corrects a wrong detected tempo: double / halve the grid BPM.</summary>
    public ReactiveCommand<Unit, Unit> DoubleBpmCommand { get; }
    public ReactiveCommand<Unit, Unit> HalveBpmCommand { get; }
    /// <summary>Applies the manually-typed BPM in <see cref="ManualBpmInput"/>.</summary>
    public ReactiveCommand<Unit, Unit> ApplyManualBpmCommand { get; }
    /// <summary>Registers a tap for tap tempo.</summary>
    public ReactiveCommand<Unit, Unit> TapTempoCommand { get; }
    /// <summary>Applies the tapped BPM through the grid edit service.</summary>
    public ReactiveCommand<Unit, Unit> ApplyTappedBpmCommand { get; }
    /// <summary>Marks the current playhead as the first or second downbeat for two-point BPM.</summary>
    public ReactiveCommand<Unit, Unit> TwoPointBpmMarkCommand { get; }
    /// <summary>Applies the BPM computed from the two marked downbeats.</summary>
    public ReactiveCommand<Unit, Unit> ApplyTwoPointBpmCommand { get; }
    /// <summary>Marks the current grid as verified without changing it (#221).</summary>
    public ReactiveCommand<Unit, Unit> MarkGridCorrectCommand { get; }
    /// <summary>Sets the "music starts here" marker at the playhead (#224).</summary>
    public ReactiveCommand<Unit, Unit> SetMusicStartAtPlayheadCommand { get; }
    /// <summary>Applies the stored grid suggestion (#221).</summary>
    public ReactiveCommand<Unit, Unit> UseGridSuggestionCommand { get; }
    /// <summary>Discards the stored grid suggestion (#221).</summary>
    public ReactiveCommand<Unit, Unit> DismissGridSuggestionCommand { get; }

    private double _analysedDownbeat;
    private double _analysedBpm;
    private bool _isGridEdited;
    public bool IsGridEdited { get => _isGridEdited; private set => this.RaiseAndSetIfChanged(ref _isGridEdited, value); }

    private readonly Services.AudioAnalysis.TapTempoTracker _tapTempo = new();
    private double? _tappedBpm;
    private double? _twoPointBarOneSeconds;
    private double? _twoPointSecondBarOneSeconds;

    /// <summary>The current tapped BPM, or "—" before the first two taps.</summary>
    public string TappedBpmDisplay => _tappedBpm is { } b
        ? b.ToString("0.#", CultureInfo.InvariantCulture)
        : "—";
    public bool HasTappedBpm => _tappedBpm.HasValue;

    /// <summary>Cumulative grid offset versus the analysed grid, in milliseconds (e.g. "+23 ms").</summary>
    public string GridOffsetDisplay => Math.Abs(GridOffset - _analysedDownbeat) < 1e-4
        ? "0 ms"
        : SLSKDONET.Utils.NumFormat.Signed((GridOffset - _analysedDownbeat) * 1000, 0) + " ms";

    /// <summary>Two-point BPM workflow status.</summary>
    public string TwoPointBpmStatus =>
        _twoPointBarOneSeconds is null ? "Mark Bar 1 at the playhead"
        : _twoPointSecondBarOneSeconds is null ? "Jump N bars, then mark that bar's 1"
        : "BPM from two downbeats: " + SLSKDONET.Utils.NumFormat.F(TwoPointBpmValue, 2);

    /// <summary>Both downbeats are marked and they give a usable BPM: shows the Set BPM action.</summary>
    public bool HasTwoPointBpm => TwoPointBpmValue > 0;

    public double TwoPointBpmValue =>
        _twoPointBarOneSeconds is { } t1 && _twoPointSecondBarOneSeconds is { } t2
            ? Services.AudioAnalysis.TwoPointBpm.Calculate(t1, t2, BarsBetweenMarkedDownbeats(t1, t2))
            : 0;

    private int BarsBetweenMarkedDownbeats(double t1, double t2)
    {
        if (GridBpm <= 0) return 0;
        double bar = 240.0 / GridBpm;
        return Math.Max(1, (int)Math.Round((t2 - t1) / bar));
    }

    public ReactiveCommand<Unit, Unit> ZoomInCommand { get; }
    public ReactiveCommand<Unit, Unit> ZoomOutCommand { get; }
    public ReactiveCommand<Unit, Unit> ZoomToFitCommand { get; }
    public ReactiveCommand<Unit, Unit> PreviousCueCommand { get; }
    public ReactiveCommand<Unit, Unit> NextCueCommand { get; }
    public ReactiveCommand<double, Unit> SeekPlayheadCommand { get; }

    /// <summary>The bar ruler's precise cursor: pauses, then puts the playhead exactly there.</summary>
    public ReactiveCommand<double, Unit> PlaceCursorCommand { get; }
    public ReactiveCommand<OrbitCue, Unit> AuditionCueCommand { get; }

    /// <summary>CF1 (#603): Auto cues lacking CUE-DETR ±1 beat agreement, sorted with Drops first.</summary>
    public ObservableCollection<OrbitCue> CuesToCheckFirst { get; } = new();
    public bool HasCuesToCheckFirst => CuesToCheckFirst.Count > 0;
    public string CuesToCheckFirstHeader => $"CHECK THESE FIRST ({CuesToCheckFirst.Count})";
    public ReactiveCommand<OrbitCue, Unit> JumpToCheckCueCommand { get; }
    private IReadOnlyList<Engine.Analysis.CueDetr.CueDetrPoint>? _cachedCueDetrPoints;
    public ReactiveCommand<Unit, Unit> BackToMixTransitionCommand { get; }
    /// <summary>"← Back to …": returns to the page this track was opened from.</summary>
    public ReactiveCommand<Unit, Unit> ReturnToOriginCommand => BackToMixTransitionCommand;
    public ReactiveCommand<Unit, Unit> PlayPauseCommand { get; }
    /// <summary>CDJ-style CUE: playing → back to the cue point and pause; paused → set the cue point here.</summary>
    public ReactiveCommand<Unit, Unit> CueButtonCommand { get; }

    // ── Waveform Navigation State ──────────────────────────────────────────

    private double _waveformZoom = 1.0;
    public double WaveformZoom
    {
        get => _waveformZoom;
        set
        {
            this.RaiseAndSetIfChanged(ref _waveformZoom, Math.Clamp(value, CueForgeGrid.MinZoom, MaxZoomLevel));
            this.RaisePropertyChanged(nameof(WaveformScrollMaximum));
            this.RaisePropertyChanged(nameof(ZoomDisplay));
            WaveformScroll = _waveformScroll;
        }
    }

    /// <summary>"Fit" when the whole track shows, else the zoom factor (between the zoom buttons).</summary>
    public string ZoomDisplay => WaveformZoom <= CueForgeGrid.MinZoom + 0.001
        ? "Fit"
        : $"{WaveformZoom.ToString("F1", CultureInfo.InvariantCulture)}×";

    private double _waveformScroll;
    /// <summary>Fraction of the track at the left edge of the detail view.</summary>
    public double WaveformScroll
    {
        get => _waveformScroll;
        set => this.RaiseAndSetIfChanged(ref _waveformScroll, Stage is { HasFreeView: true } ? CueForgeGrid.ClampLinkedScroll(value, _waveformZoom) : CueForgeGrid.ClampScroll(value, _waveformZoom));
    }

    public double WaveformScrollMaximum => CueForgeGrid.MaxScroll(_waveformZoom);

    private bool _followPlayhead = true;
    /// <summary>Page the detail view along with playback so the playhead stays visible.</summary>
    public bool FollowPlayhead
    {
        get => _followPlayhead;
        set { _follower.Reset(); this.RaiseAndSetIfChanged(ref _followPlayhead, value); }
    }
    private readonly PlayheadFollower _follower = new();

    private void Follow(double seconds)
    {
        if (FollowPlayhead && TrackDuration > 0)
            WaveformScroll = _follower.Follow(seconds / TrackDuration, WaveformScroll, WaveformZoom, Stage is { IsLinked: true });
    }

    /// <summary>Zooms around a point of the view (0..1 across), keeping that point fixed.</summary>
    public void ZoomAt(double factor, double anchor)
    {
        double oldZoom = WaveformZoom;
        double newZoom = Math.Clamp(oldZoom * factor, CueForgeGrid.MinZoom, MaxZoomLevel);
        if (Math.Abs(newZoom - oldZoom) < 1e-9) return;
        double scroll = CueForgeGrid.ZoomAround(WaveformScroll, oldZoom, newZoom, anchor);
        WaveformZoom = newZoom;
        WaveformScroll = scroll;
    }

    private void ZoomAroundPlayhead(double factor)
    {
        double window = 1.0 / Math.Max(1.0, WaveformZoom);
        double playFrac = TrackDuration > 0 ? CurrentPlayPosition / TrackDuration : 0;
        double anchor = (playFrac - WaveformScroll) / window;
        ZoomAt(factor, anchor is >= 0 and <= 1 ? anchor : 0.5);
    }

    // ── Track Metadata Extras ──────────────────────────────────────────────

    private int _trackEnergyScore;
    public int TrackEnergyScore { get => _trackEnergyScore; private set => this.RaiseAndSetIfChanged(ref _trackEnergyScore, value); }

    private string? _trackLoadError;
    /// <summary>Set when <see cref="LoadTrackAsync"/> fails partway through so the UI isn't left silently half-loaded.</summary>
    public string? TrackLoadError { get => _trackLoadError; private set => this.RaiseAndSetIfChanged(ref _trackLoadError, value); }

    // ── Vocals (#673) ──────────────────────────────────────────────────────

    private readonly Services.AudioAnalysis.IVocalActivityService? _vocalActivity;
    private CancellationTokenSource? _vocalCts;
    private bool _isMeasuringVocals;
    private IReadOnlyList<Engine.Analysis.VocalSection>? _vocalSections;

    /// <summary>Where the vocals are on the open track; null when not measured yet.</summary>
    public IReadOnlyList<Engine.Analysis.VocalSection>? VocalSections
    {
        get => _vocalSections;
        private set { this.RaiseAndSetIfChanged(ref _vocalSections, value); RaiseVocalStatus(); }
    }

    /// <summary>True while the open track's vocals are being measured in the background.</summary>
    public bool IsMeasuringVocals
    {
        get => _isMeasuringVocals;
        private set { this.RaiseAndSetIfChanged(ref _isMeasuringVocals, value); RaiseVocalStatus(); }
    }

    /// <summary>The same singing as the parts a DJ thinks in: short rests don't split a part.</summary>
    public IReadOnlyList<Engine.Analysis.VocalSection> VocalParts => _vocalParts;
    private IReadOnlyList<Engine.Analysis.VocalSection> _vocalParts = Array.Empty<Engine.Analysis.VocalSection>();

    public bool HasVocals => _vocalParts.Count > 0;
    public bool IsVocalLaneVisible => ShowVocals && HasVocals;

    public ReactiveCommand<Unit, Unit> PreviousVocalCommand { get; }
    public ReactiveCommand<Unit, Unit> NextVocalCommand { get; }
    public ReactiveCommand<Unit, Unit> MarkVocalsCommand { get; }

    private void MarkVocals() => Session.MarkVocalParts(_vocalParts);

    private void GoToVocal(bool next)
    {
        // "Previous" from just inside a part goes to its own start first, like a CD player's back button.
        double at = CurrentPlayPosition;
        var starts = _vocalParts.Select(p => p.Start);
        double? target = next
            ? starts.Where(s => s > at + 0.1).Cast<double?>().FirstOrDefault()
            : starts.Where(s => s < at - 1).Cast<double?>().LastOrDefault();
        if (target is { } t) SetPlayhead(t);
        else Session.SetStatus(next ? "No more vocals after the playhead." : "No vocals before the playhead.");
    }

    /// <summary>What's known about the open track's vocals.</summary>
    public string VocalStatus =>
        IsMeasuringVocals ? "Measuring vocals…"
        : VocalSections is not { } sections ? "Not measured"
        : sections.Count == 0 ? "No vocals found"
        : $"{_vocalParts.Count} vocal {(_vocalParts.Count == 1 ? "part" : "parts")} · {SungTime(sections)}";

    private string SungTime(IReadOnlyList<Engine.Analysis.VocalSection> sections)
    {
        double sung = sections.Sum(s => s.Length);
        string time = $"{(int)(sung / 60)}:{(int)sung % 60:00}";
        return TrackDuration > 0 ? $"{time} ({Utils.NumFormat.Percent(Math.Min(1, sung / TrackDuration))})" : time;
    }

    private bool VocalsUnknown => !string.IsNullOrEmpty(TrackHash) && VocalSections == null && !IsMeasuringVocals;

    /// <summary>Offer "Measure": not measured yet and a stem model is installed.</summary>
    public bool CanMeasureVocals => VocalsUnknown && _vocalActivity is { IsAvailable: true };

    /// <summary>Offer "Get the stem model": nothing can be measured without one.</summary>
    public bool NeedsStemModel => VocalsUnknown && _vocalActivity is { IsAvailable: false };

    public ReactiveCommand<Unit, Unit> MeasureVocalsCommand { get; }
    public ReactiveCommand<Unit, Unit> GetStemModelCommand { get; }

    /// <summary>Re-reads the vocal status; also called when the Layers menu opens (a model may have been downloaded).</summary>
    public void RaiseVocalStatus()
    {
        var parts = VocalSections is { Count: > 0 } sections
            ? Engine.Analysis.VocalActivity.Parts(sections, GridBpm)
            : Array.Empty<Engine.Analysis.VocalSection>();
        if (!parts.SequenceEqual(_vocalParts))
        {
            _vocalParts = parts;
            this.RaisePropertyChanged(nameof(VocalParts));
            this.RaisePropertyChanged(nameof(HasVocals));
        }
        this.RaisePropertyChanged(nameof(IsVocalLaneVisible));
        this.RaisePropertyChanged(nameof(VocalStatus));
        this.RaisePropertyChanged(nameof(CanMeasureVocals));
        this.RaisePropertyChanged(nameof(NeedsStemModel));
    }

    /// <summary>Called for every track that opens: the previous track's measurement stops and its state is cleared.</summary>
    private void StopVocalMeasurement()
    {
        _vocalCts?.Cancel();
        _vocalCts = null;
        IsMeasuringVocals = false;
    }

    /// <summary>
    /// Measures the open track's vocals in the background. Opening another track cancels it, so browsing
    /// doesn't queue a minute of CPU work per track; a finished measurement is stored either way.
    /// </summary>
    private void StartVocalMeasurement(string hash)
    {
        StopVocalMeasurement();
        if (_vocalActivity is not { IsAvailable: true } vocal) return;
        var cts = _vocalCts = new CancellationTokenSource();
        IsMeasuringVocals = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await vocal.EnsureVocalDataAsync(new[] { hash }, cts.Token);
                if (cts.IsCancellationRequested || TrackHash != hash || _libraryService == null) return;
                var features = await _libraryService.GetAudioFeaturesByHashAsync(hash);
                if (features == null || TrackHash != hash) return;
                await _ui(() =>
                {
                    if (cts.IsCancellationRequested || !ReferenceEquals(_vocalCts, cts) || TrackHash != hash) return;
                    VocalSections = Engine.Analysis.VocalActivity.ParseSections(features.VocalSectionsJson);
                });
            }
            catch (OperationCanceledException)
            {
                // intentional: another track was opened, cancelling stale vocal-section load.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[CueForge] Measuring vocals for {Hash} failed", hash);
            }
            finally
            {
                if (ReferenceEquals(_vocalCts, cts))
                    await _ui(() => { if (ReferenceEquals(_vocalCts, cts)) IsMeasuringVocals = false; });
            }
        });
    }

    // ── Lyrics (#676) ──────────────────────────────────────────────────────

    private readonly Services.Lyrics.ILyricsService? _lyricsService;
    private CancellationTokenSource? _lyricsCts;
    private string? _lyricsHash;
    private bool _isLoadingLyrics;
    private bool _canRetryLyrics;
    private string _lyricsStatus = string.Empty;
    private IReadOnlyList<Services.Lyrics.LyricLine>? _timedLyricLines;

    /// <summary>Timed lyric lines for the open track's waveform lane; null when none are available.</summary>
    public IReadOnlyList<Services.Lyrics.LyricLine>? TimedLyricLines
    {
        get => _timedLyricLines;
        private set { this.RaiseAndSetIfChanged(ref _timedLyricLines, value); this.RaisePropertyChanged(nameof(IsLyricLaneVisible)); }
    }

    /// <summary>The lane shows only when there are timed lines; what's wrong otherwise is said next to the switch.</summary>
    public bool IsLyricLaneVisible => ShowLyrics && TimedLyricLines is { Count: > 0 };

    /// <summary>Offer "Turn on lyrics": the lane is wanted but looking lyrics up hasn't been agreed to.</summary>
    public bool IsLyricsOfferVisible => ShowLyrics && NeedsLyricsConsent;

    public bool IsLoadingLyrics
    {
        get => _isLoadingLyrics;
        private set => this.RaiseAndSetIfChanged(ref _isLoadingLyrics, value);
    }

    public bool CanRetryLyrics
    {
        get => _canRetryLyrics;
        private set => this.RaiseAndSetIfChanged(ref _canRetryLyrics, value);
    }

    /// <summary>True until the user agrees to lyrics lookups on lrclib.net.</summary>
    public bool NeedsLyricsConsent => !_config.LyricsEnabled;

    /// <summary>What's known about the open track's lyrics.</summary>
    public string LyricsStatus
    {
        get => _lyricsStatus;
        private set => this.RaiseAndSetIfChanged(ref _lyricsStatus, value);
    }

    public ReactiveCommand<Unit, Unit> EnableLyricsCommand { get; }
    public ReactiveCommand<Unit, Unit> RetryLyricsCommand { get; }

    /// <summary>The lyrics lookup in progress, for tests.</summary>
    internal Task LyricsLoading { get; private set; } = Task.CompletedTask;

    /// <summary>Re-reads the lyrics setting; also called when the Layers menu opens.</summary>
    public void RaiseLyricsStatus()
    {
        this.RaisePropertyChanged(nameof(NeedsLyricsConsent));
        RefreshLyrics();
    }

    private void EnableLyrics()
    {
        _config.LyricsEnabled = true;
        try { _configManager?.Save(_config); }
        catch (Exception ex) { _logger.LogWarning(ex, "[CueForge] Couldn't save LyricsEnabled; it applies until ORBIT closes"); }
        this.RaisePropertyChanged(nameof(NeedsLyricsConsent));
        if (!ShowLyrics) ShowLyrics = true;
        else RefreshLyrics();
    }

    private void StopLyricsLookup(bool clear = true)
    {
        _lyricsCts?.Cancel();
        _lyricsCts = null;
        IsLoadingLyrics = false;
        if (clear)
        {
            _lyricsHash = null;
            TimedLyricLines = null;
            CanRetryLyrics = false;
            LyricsStatus = string.Empty;
        }
    }

    private void RefreshLyrics()
    {
        this.RaisePropertyChanged(nameof(NeedsLyricsConsent));
        this.RaisePropertyChanged(nameof(IsLyricsOfferVisible));
        this.RaisePropertyChanged(nameof(IsLyricLaneVisible));
        if (!ShowLyrics)
        {
            _lyricsCts?.Cancel();
            if (IsLoadingLyrics) { IsLoadingLyrics = false; _lyricsHash = null; }
            return;
        }
        if (NeedsLyricsConsent)
        {
            StopLyricsLookup(clear: true);
            LyricsStatus = "Looks lyrics up on lrclib.net (sends artist and title only).";
            return;
        }
        var hash = TrackHash;
        if (string.IsNullOrEmpty(hash))
        {
            StopLyricsLookup(clear: true);
            LyricsStatus = "Open a track to see its lyrics.";
            return;
        }
        if (_lyricsService == null)
        {
            StopLyricsLookup(clear: true);
            LyricsStatus = "No lyrics found.";
            return;
        }
        if (hash == _lyricsHash && !CanRetryLyrics) return;

        StopLyricsLookup(clear: true);
        _lyricsHash = hash;
        var cts = _lyricsCts = new CancellationTokenSource();
        IsLoadingLyrics = true;
        LyricsStatus = "Looking for lyrics…";
        string artist = TrackArtist, title = TrackName;
        string? filePath = _trackFilePath;
        LyricsLoading = LoadLyricsAsync(hash, artist, title, filePath, cts);
    }

    private async Task LoadLyricsAsync(string hash, string artist, string title, string? filePath, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            var lyrics = await Task.Run(() => _lyricsService!.GetAsync(hash, artist, title, filePath, ct), ct);
            if (ct.IsCancellationRequested || TrackHash != hash) return;
            await _ui(() =>
            {
                if (ct.IsCancellationRequested || TrackHash != hash) return;
                if (lyrics == null)
                {
                    TimedLyricLines = null;
                    LyricsStatus = "No lyrics found.";
                }
                else if (lyrics.IsInstrumental)
                {
                    TimedLyricLines = null;
                    LyricsStatus = "This track is instrumental.";
                }
                else if (!lyrics.IsTimed || lyrics.Lines.Count == 0)
                {
                    TimedLyricLines = null;
                    bool sings = Engine.Analysis.LyricTiming.HasSungText(string.Join('\n', lyrics.Lines.Select(l => l.Text)));
                    LyricsStatus = sings && VocalSections == null
                        ? "Words only: this track sings, but not known where. Measure its vocals to find out."
                        : "Words only — no timing was found for this version.";
                }
                else
                {
                    TimedLyricLines = lyrics.Lines;
                    LyricsStatus = $"{lyrics.Lines.Count} timed {(lyrics.Lines.Count == 1 ? "line" : "lines")}";
                }
                CanRetryLyrics = false;
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[CueForge] Lyrics lookup failed for {Hash}", hash);
            if (ct.IsCancellationRequested || TrackHash != hash) return;
            await _ui(() =>
            {
                if (ct.IsCancellationRequested || TrackHash != hash) return;
                TimedLyricLines = null;
                LyricsStatus = ex is System.Net.Http.HttpRequestException or TaskCanceledException
                    ? "lrclib.net can't be reached right now."
                    : "The lyrics couldn't be loaded.";
                CanRetryLyrics = true;
                _lyricsHash = null;
            });
        }
        finally
        {
            if (ReferenceEquals(_lyricsCts, cts))
                await _ui(() => IsLoadingLyrics = false);
        }
    }

    // ── Constructors ───────────────────────────────────────────────────────

    public CueForgeViewModel(
        ICuePointService cueService,
        ILibraryService libraryService,
        Engine.Cueing.CueGenerationService engineCueService,
        PlayerViewModel playerViewModel,
        CamelotKeyDisplayService camelotKeyService,
        ILogger<CueForgeViewModel> logger,
        AppConfig config,
        ConfigManager configManager,
        DatabaseService databaseService,
        IDialogService dialogService,
        IEventBus eventBus,
        CueSessionRegistry cueSessions,
        Services.Rekordbox.RekordboxLibraryService rekordbox,
        Services.AudioAnalysis.IBeatGridEditService gridEditService,
        Services.AudioAnalysis.IVocalActivityService? vocalActivity = null,
        Services.Lyrics.ILyricsService? lyricsService = null,
        SLSKDONET.Services.Components.ComponentManager? componentManager = null,
        Services.Transitions.ITransitionResolver? transitionResolver = null,
        Services.Repositories.ITransitionRepository? transitionRepository = null,
        Services.Transitions.TransitionPlanService? transitionPlanService = null,
        IServiceProvider? serviceProvider = null)
        : this(cueService, new PlayerViewModelCueForgeTransport(playerViewModel, databaseService), config,
               libraryService, engineCueService, camelotKeyService, logger, configManager, dialogService, eventBus,
               cueSessions, ui: null, restoreSession: true, rekordbox: rekordbox, gridEditService: gridEditService,
               vocalActivity: vocalActivity, lyricsService: lyricsService, componentManager: componentManager)
    {
        _rekordboxSend = serviceProvider?.GetService(typeof(Services.Rekordbox.RekordboxSendService)) as Services.Rekordbox.RekordboxSendService;
        if (serviceProvider?.GetService(typeof(Library.SmartPlaylistViewModel)) is Library.SmartPlaylistViewModel smartLists)
        {
            LoadSmartLists = smartLists.LoadAsync;
            LoadSmartListTracks = list => smartLists.LoadTracksAsync(list, libraryService);
        }
        if (serviceProvider?.GetService(typeof(Services.Audio.NowPlayingClock)) is Services.Audio.NowPlayingClock clock)
            clock.Samples.ObserveOn(RxApp.MainThreadScheduler).Subscribe(ApplyNowPlaying).DisposeWith(_disposables);
        // Transitions between the playlist's tracks (#911): the same decision playback makes.
        if (transitionResolver != null || transitionRepository != null)
        {
            var decider = new Services.Transitions.PlaybackTransitionDecider(transitionResolver, transitionRepository, transitionPlanService);
            Transitions = new CueForgeTransitionsViewModel(
                (outgoing, incoming, ct) => decider.DecideAsync(outgoing, incoming, ct),
                decider.BeginPlanningScope,
                serviceProvider == null ? null : () => (MixTransitionViewModel)serviceProvider.GetService(typeof(MixTransitionViewModel))!,
                logger, _ui)
            {
                OpenTrackHash = () => TrackHash,
                BeforeOpen = SaveCuesBeforeMixViewAsync,
                AskToSave = pair => dialogService.ConfirmAsync("Save this transition?",
                    $"You changed the transition {pair} and haven't saved it.", "Save", "Don't save"),
                PairOpened = OnMixPairOpened,
            };
            Stage = new CueForgeStageViewModel(this, Transitions, logger);
            Stage.StartWithOneTrack(config.CueForgeOneTrack);
            Stage.IsEnabled = config.CueForgeV2;
            Stage.EnabledChanged = SaveStageChoice;
            Stage.OneTrackChanged = on => { _config.CueForgeOneTrack = on; SaveLayoutChoice(); };
            Stage.PropertyChanged += OnStageChanged;
            UseCueChecks(serviceProvider?.GetService(typeof(ICueCheckStore)) as ICueCheckStore);
        }
    }

    /// <summary>The Mix view reads the stored cues, so edits made here are saved first. A failed save
    /// stays on the Cues view, where its message is.</summary>
    private async Task<bool> SaveCuesBeforeMixViewAsync()
    {
        IsAuditioningLoop = false;
        LeavePlayer();
        return !Session.IsDirty || await Session.SaveAsync();
    }

    /// <summary>Cue Forge V2: this track with the mix before or after it on one page. Null without transition services.</summary>
    public CueForgeStageViewModel? Stage { get; private set; }

    private void SaveStageChoice(bool on)
    {
        _config.CueForgeV2 = on;
        SaveLayoutChoice();
        if (!on) WaveformScroll = _waveformScroll; // back inside the track
    }

    private void SaveLayoutChoice()
    {
        try { _configManager?.Save(_config); }
        catch (Exception ex) { _logger.LogWarning(ex, "CueForge: could not save the layout choice"); }
    }

    private void OnStageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CueForgeStageViewModel.TestSeconds) or nameof(CueForgeStageViewModel.IsTesting))
        {
            this.RaisePropertyChanged(nameof(ShownPlayPosition));
            if (Stage is { IsOpen: true, TestSeconds: { } at }) Follow(at);
            else if (!IsPlaying) _follower.Reset();
        }
        else if (e.PropertyName is nameof(CueForgeStageViewModel.ArrangesTrack)) this.RaisePropertyChanged(nameof(WaveformCueClickedCommand));
        else if (e.PropertyName is nameof(CueForgeStageViewModel.IsEnabled)) ShowChecks();
    }

    /// <summary>The playhead on the waveform: the mix test while that plays, else this track's own.</summary>
    public double ShownPlayPosition => Stage?.TestSeconds ?? CurrentPlayPosition;

    /// <summary>A click on a cue plays it; in V2's Mix tab the tracks meet there.</summary>
    public System.Windows.Input.ICommand WaveformCueClickedCommand => Stage is { ArrangesTrack: true } ? _meetAtCueCommand ??= ReactiveCommand.Create<OrbitCue>(c => Stage?.MeetTrackAt(c.Timestamp)) : Session.PrelistenCueCommand;
    private System.Windows.Input.ICommand? _meetAtCueCommand;

    private System.Windows.Input.ICommand? _trackMovedCommand, _mixStartMovedCommand;
    public System.Windows.Input.ICommand TrackMovedCommand => _trackMovedCommand ??= ReactiveCommand.Create<double>(s => Stage?.TrackDropped(s));
    public System.Windows.Input.ICommand MixStartMovedCommand => _mixStartMovedCommand ??= ReactiveCommand.Create<double>(s => Stage?.StartTrackAt(s));

    /// <summary>The mix test takes the speakers: listening to this track stops, and the player gets its own track back.</summary>
    internal void StopForMixTest()
    {
        IsAuditioningLoop = false;
        LeavePlayer();
    }

    private async Task OpenMixAtAsync(CueForgeTransitionsViewModel mix, string trackHash)
    {
        await mix.OpenAroundAsync(trackHash);
        this.RaisePropertyChanged(nameof(CurrentBrowserItem)); // the click may not have moved the open track
    }

    /// <summary>The Cues view and the highlighted row follow the transition, so switching back shows one of its tracks.</summary>
    private void OnMixPairOpened(CueBrowserItem outgoing, CueBrowserItem incoming)
    {
        if (!string.Equals(TrackHash, outgoing.GlobalId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(TrackHash, incoming.GlobalId, StringComparison.OrdinalIgnoreCase))
        {
            Stage?.ShowAfterNext(); // a mix picked in the list is the one out of its first track
            _ = LoadTrackAsync(outgoing.GlobalId, outgoing.Title, outgoing.Artist);
        }
        this.RaisePropertyChanged(nameof(CurrentBrowserItem));
    }

    /// <summary>Transition connectors between the playlist's tracks and the overlay they open
    /// (#911 HC1/HC2); null when no transition services are available (unit tests).</summary>
    public CueForgeTransitionsViewModel? Transitions { get; internal set; }

    /// <summary>Core constructor; the optional services are null in unit tests. <paramref name="ui"/>
    /// marshals collection updates to the UI thread (tests pass an inline runner).</summary>
    internal CueForgeViewModel(
        ICuePointService cueService,
        ICueForgeTransport transport,
        AppConfig config,
        ILibraryService? libraryService = null,
        Engine.Cueing.CueGenerationService? engineCueService = null,
        CamelotKeyDisplayService? camelotKeyService = null,
        ILogger? logger = null,
        ConfigManager? configManager = null,
        IDialogService? dialogService = null,
        IEventBus? eventBus = null,
        CueSessionRegistry? cueSessions = null,
        Func<Action, Task>? ui = null,
        bool restoreSession = false,
        Services.Rekordbox.RekordboxLibraryService? rekordbox = null,
        Services.AudioAnalysis.IBeatGridEditService? gridEditService = null,
        Services.AudioAnalysis.IVocalActivityService? vocalActivity = null,
        Services.Lyrics.ILyricsService? lyricsService = null,
        SLSKDONET.Services.Components.ComponentManager? componentManager = null)
    {
        _vocalActivity = vocalActivity;
        _lyricsService = lyricsService;
        _componentManager = componentManager;
        var hasVocals = this.WhenAnyValue(x => x.HasVocals);
        PreviousVocalCommand = ReactiveCommand.Create(() => GoToVocal(next: false), hasVocals);
        NextVocalCommand = ReactiveCommand.Create(() => GoToVocal(next: true), hasVocals);
        MarkVocalsCommand = ReactiveCommand.Create(MarkVocals, hasVocals);
        MeasureVocalsCommand = ReactiveCommand.Create(() => { if (TrackHash is { Length: > 0 } hash) StartVocalMeasurement(hash); });
        GetStemModelCommand = ReactiveCommand.Create(() => _eventBus?.Publish(new NavigateToPageEvent("Settings")));
        DismissOptionalModelsHintCommand = ReactiveCommand.Create(() =>
        {
            _optionalModelsHintDismissed = true;
            this.RaisePropertyChanged(nameof(ShowOptionalModelsHint));
            _componentManager?.DismissModelsHint();
        });
        OptionalModelsHintText = OptionalModelsHintProvider();
        if (_componentManager is not null)
        {
            _componentManager.Changed += OnComponentChanged;
            _componentManager.ModelsHintDismissed += OnModelsHintDismissed;
        }
        EnableLyricsCommand = ReactiveCommand.Create(EnableLyrics);
        RetryLyricsCommand = ReactiveCommand.Create(() => { _lyricsHash = null; CanRetryLyrics = false; RefreshLyrics(); });
        _cueService = cueService;
        _transport = transport;
        _config = config;
        _libraryService = libraryService;
        _engineCueService = engineCueService;
        _camelotKeyService = camelotKeyService;
        _logger = logger ?? NullLogger.Instance;
        _configManager = configManager;
        _dialogService = dialogService;
        _eventBus = eventBus;
        _rekordbox = rekordbox;
        _gridEditService = gridEditService;
        _ui = ui ?? RunOnUiThread;
        _selectedCueGenerationProfile = CueGenerationProfiles.Find(config.CueGenerationProfile);
        foreach (var profile in CueGenerationProfiles.All)
            ProfileComparisonOptions.Add(new CueGenerationProfileOption(profile, isSelected: true));
        _showEnergyCurve = config.WaveformShowEnergyCurve;
        _showOnsetDensity = config.WaveformShowOnsetDensity;
        _showPhraseSections = config.WaveformShowPhraseSections;
        _showBeatGrid = config.WaveformShowBeatGrid;
        _showLyrics = config.WaveformShowLyrics;
        _showVocals = config.WaveformShowVocals;
        WaveformGain = Math.Clamp((double)config.WaveformGain, 1.0, 2.0);

        Session = new CueEditorSession(cueService, new SharedPlayerAudition(this),
            cueSessions ?? new CueSessionRegistry(config, configManager), _logger)
        {
            EditorName = "Cue Forge",
            // The detail waveform snaps live while dragging (Shift places freely), so no re-snap on release.
            SnapOnDragRelease = false,
            AuditionAfterEdits = false,
        };
        InitializeCueSpots();
        InitializeCloseUp();
        Session.ConfirmRevert = ConfirmRevertAsync;
        Session.ActiveLoopRemoved += (_, _) => IsAuditioningLoop = false;
        // Saving is the end of the edit session: hand the player back so the playlist track that
        // was interrupted keeps playing (paused only while the cue was auditioned). Without this,
        // the mix stayed silent on the inspected track until the page was left.
        Session.CueDragStartedCommand.Subscribe(_ => PauseMixForEditing());
        Session.Saved += (_, _) => HandBackPlayer(resumePlayback: true);

        var hasTrack = this.WhenAnyValue(x => x.TrackHash, h => !string.IsNullOrEmpty(h));
        var notGenerating = this.WhenAnyValue(x => x.IsGenerating, g => !g);
        var notRefreshing = this.WhenAnyValue(x => x.IsWaveformRefreshPending, p => !p);
        var canAct = hasTrack.CombineLatest(notGenerating, (h, g) => h && g);
        var canRefresh = hasTrack.CombineLatest(notRefreshing, (h, r) => h && r);
        var canChangeCues = canAct.CombineLatest(this.WhenAnyValue(x => x.Session.IsCueSetProtected),
            (can, locked) => can && !locked);
        var canGenerate = canAct.CombineLatest(this.WhenAnyValue(x => x.Session.IsRegenerationBlocked),
            (can, blocked) => can && !blocked);

        AutoGenerateCuesCommand = ReactiveCommand.CreateFromTask(AutoGenerateCuesAsync, canGenerate);
        CompareProfilesCommand = ReactiveCommand.CreateFromTask(CompareProfilesAsync, canAct);
        ClearCuesCommand = ReactiveCommand.Create(ClearCues, canChangeCues);
        RefreshWaveformCommand = ReactiveCommand.CreateFromTask(RefreshWaveformAsync, canRefresh);
        ImportRekordboxCuesCommand = ReactiveCommand.CreateFromTask(ImportRekordboxCuesAsync, canChangeCues);

        SendToRekordboxCommand = ReactiveCommand.CreateFromTask(SendToRekordboxAsync, hasTrack);

        BeatJumpCommand = ReactiveCommand.Create<int>(dir => BeatJump(dir), hasTrack);
        SetDownbeatAtPlayheadCommand = ReactiveCommand.CreateFromTask(SetDownbeatAtPlayheadAsync, canAct);
        SlipGridCommand = ReactiveCommand.CreateFromTask<string>(dir => SlipGridByAsync(dir == "-" ? -0.010 : 0.010), canAct);
        SlipGridFineCommand = ReactiveCommand.CreateFromTask<string>(dir => SlipGridByAsync(dir == "-" ? -0.001 : 0.001), canAct);
        ResetGridCommand = ReactiveCommand.CreateFromTask(ResetGridAsync, this.WhenAnyValue(x => x.IsGridEdited));
        DoubleBpmCommand = ReactiveCommand.CreateFromTask(() => ScaleTempoAsync(2.0), hasTrack);
        HalveBpmCommand = ReactiveCommand.CreateFromTask(() => ScaleTempoAsync(0.5), hasTrack);
        ApplyManualBpmCommand = ReactiveCommand.CreateFromTask(ApplyManualBpmAsync, hasTrack);
        TapTempoCommand = ReactiveCommand.Create(TapTempo, hasTrack);
        ApplyTappedBpmCommand = ReactiveCommand.CreateFromTask(ApplyTappedBpmAsync, this.WhenAnyValue(x => x.HasTappedBpm));
        TwoPointBpmMarkCommand = ReactiveCommand.Create(TwoPointBpmMark, canAct);
        ApplyTwoPointBpmCommand = ReactiveCommand.CreateFromTask(ApplyTwoPointBpmAsync, this.WhenAnyValue(x => x.TwoPointBpmValue, bpm => bpm is > 40 and < 400));
        MarkGridCorrectCommand = ReactiveCommand.CreateFromTask(MarkGridCorrectAsync, hasTrack);
        InitGridCommands(hasTrack);
        InitPhraseCommands(hasTrack);
        SetMusicStartAtPlayheadCommand = ReactiveCommand.CreateFromTask(SetMusicStartAtPlayheadAsync, canAct);
        UseGridSuggestionCommand = ReactiveCommand.CreateFromTask(UseGridSuggestionAsync, this.WhenAnyValue(x => x.HasGridSuggestion));
        DismissGridSuggestionCommand = ReactiveCommand.CreateFromTask(DismissGridSuggestionAsync, this.WhenAnyValue(x => x.HasGridSuggestion));

        ZoomInCommand     = ReactiveCommand.Create(() => ZoomAroundPlayhead(1.5));
        ZoomOutCommand    = ReactiveCommand.Create(() => ZoomAroundPlayhead(1 / 1.5));
        ZoomToFitCommand  = ReactiveCommand.Create(() => { WaveformZoom = 1.0; WaveformScroll = 0; });

        PreviousCueCommand = ReactiveCommand.Create(NavigateToPreviousCue, canAct);
        NextCueCommand     = ReactiveCommand.Create(NavigateToNextCue, canAct);
        BackToMixTransitionCommand = ReactiveCommand.Create(ReturnToOrigin, this.WhenAnyValue(x => x.HasReturnPoint));
        SeekPlayheadCommand = ReactiveCommand.Create<double>(SetPlayhead);
        PlaceCursorCommand = ReactiveCommand.Create<double>(PlaceCursor);
        AuditionCueCommand = ReactiveCommand.Create<OrbitCue>(AuditionCue);
        JumpToCheckCueCommand = ReactiveCommand.Create<OrbitCue>(cue =>
        {
            if (cue == null) return;
            Session.SelectedCue = cue;
            SetPlayhead(cue.Timestamp);
        });
        Session.Cues.CollectionChanged += (_, _) => RefreshCueConfidenceAndCheckList();
        PlayPauseCommand = ReactiveCommand.Create(TogglePlayPause, hasTrack);
        CueButtonCommand = ReactiveCommand.Create(CueButton, hasTrack);
        SetWaveformGainCommand = ReactiveCommand.Create<double>(gain =>
        {
            WaveformGain = Math.Clamp(gain, 1.0, 2.0);
            SaveWaveformPreferences();
        });
        ToggleBrowserCommand = ReactiveCommand.Create(() => { IsBrowserOpen = !IsBrowserOpen; });
        PreviousTrackCommand = ReactiveCommand.CreateFromTask(() => StepTrackAsync(-1), hasTrack);
        NextTrackCommand = ReactiveCommand.CreateFromTask(() => StepTrackAsync(1), hasTrack);
        InitializeReview(hasTrack);
        OpenIncomingMixTrackCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (_incomingMixTrack is { Hash.Length: > 0 } incoming)
                await LoadTrackAsync(incoming.Hash, incoming.Title, incoming.Artist);
        }, this.WhenAnyValue(x => x.CanOpenIncomingMixTrack));

        OpenPlayingTrackCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (_transport.CurrentTrackHash is { Length: > 0 } hash)
                await LoadTrackAsync(hash, _transport.Title, _transport.Artist);
        }, this.WhenAnyValue(x => x.CanOpenPlayingTrack));

        _transport.CurrentTrackChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(track => _ = OnPlayerTrackChangedAsync(track))
            .DisposeWith(_disposables);

        // Selecting a cue opens the Cue tab; Esc goes back to where you were.
        this.WhenAnyValue(x => x.Session.SelectedCue)
            .Subscribe(cue => { if (_sidePanel.OnSelectionChanged(cue)) RaiseSideTabs(); })
            .DisposeWith(_disposables);

        (_transport.IncomingMixChanged ?? Observable.Never<CueForgeIncomingMixInfo>())
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(ApplyIncomingMixState)
            .DisposeWith(_disposables);

        _transport.IsPlayingChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                this.RaisePropertyChanged(nameof(IsPlaying));
                RefreshPlayingOtherTrack(_transport.PositionFraction, _transport.LengthSeconds);
            })
            .DisposeWith(_disposables);

        // Playhead sync at ~30 fps — only while the player actually holds this track, so the
        // playhead never shows some other song's position.
        _transport.PositionChanged
            .Sample(TimeSpan.FromMilliseconds(33))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(p => OnPlayerPosition(p.Fraction, p.LengthSeconds))
            .DisposeWith(_disposables);

        if (_eventBus != null)
        {
            // Synchronous on purpose: it arrives before the page attaches and activates.
            _eventBus.GetEvent<SLSKDONET.Events.CueForgeVisitStartedEvent>()
                .Subscribe(evt => _previousPageReturn = evt.PreviousPage)
                .DisposeWith(_disposables);
            _eventBus.GetEvent<TrackAnalysisUpdatedEvent>()
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(evt => _ = OnWaveformRefreshCompletedAsync(evt))
                .DisposeWith(_disposables);
            _eventBus.GetEvent<TrackAnalysisFailedEvent>()
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(OnWaveformRefreshFailed)
                .DisposeWith(_disposables);
            _eventBus.GetEvent<AnalysisProgressEvent>()
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(OnWaveformRefreshProgress)
                .DisposeWith(_disposables);
            // The docked browser is a snapshot of one playlist. When that playlist is reordered
            // by any surface (Library's Reorder for better flow / Auto-Arrange, Flow Builder's
            // "Save order", Automix), re-read it so the list, the highlighted row, "Track N of M"
            // and Previous/Next all follow the playlist's current order.
            _eventBus.GetEvent<PlaylistTrackOrderChangedEvent>()
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(evt => _ = OnPlaylistOrderChangedAsync(evt))
                .DisposeWith(_disposables);
            _eventBus.GetEvent<SLSKDONET.Events.CueSetProtectionChangedEvent>()
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(evt =>
                {
                    if (string.Equals(evt.TrackUniqueHash, TrackHash, StringComparison.OrdinalIgnoreCase))
                        _ = Session.RefreshCueSetProtectionAsync();
                })
                .DisposeWith(_disposables);
            _eventBus.GetEvent<PlaylistOrderChangedEvent>()
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(evt => _ = RefreshPlaylistSelectorAsync())
                .DisposeWith(_disposables);
        }

        if (libraryService != null) _ = LoadAllPlaylistsAsync();
        else BrowserStatus = "";

        if (restoreSession)
        {
            // Follow whatever the player is already on; otherwise reopen the last Cue Forge track
            // without auto-starting a heavy Demucs vocal separation before the user even visits Cue Forge.
            if (_transport.CurrentTrackHash is { Length: > 0 } current)
                _ = LoadTrackAsync(current, _transport.Title, _transport.Artist, autoMeasureVocals: false);
            else if (!string.IsNullOrEmpty(_config.CueForgeLastTrackHash))
            {
                _ = LoadTrackAsync(_config.CueForgeLastTrackHash,
                                   _config.CueForgeLastTrackTitle,
                                   _config.CueForgeLastTrackArtist,
                                   autoMeasureVocals: false);
                _followsPlayer = true; // reopened from last time, not chosen now
            }
        }
    }

    private static Task RunOnUiThread(Action action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) { action(); return Task.CompletedTask; }
        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private Task RefreshWaveformAsync()
    {
        if (TrackHash == null || IsWaveformRefreshPending) return Task.CompletedTask;
        if (_eventBus == null)
        {
            const string message = "Full analysis isn't available in this session.";
            WaveformRefreshStatus = message;
            SetWaveformRefreshError(message);
            Session.SetStatus(message, isError: true);
            return Task.CompletedTask;
        }

        SetWaveformRefreshError(null);
        WaveformRefreshStatus = "Queued for full analysis…";
        IsWaveformRefreshPending = true;
        _pendingAnalysis[TrackHash] = WaveformRefreshStatus;
        Session.SetStatus("Full analysis queued: waveform, loudness, tempo/key/grid, cues and available AI metrics. Your ORBIT cues stay local; nothing is written to Rekordbox.");
        _eventBus.Publish(new TrackAnalysisRequestedEvent(TrackHash, AnalysisTier.Tier1, IsHighPriority: true));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Public entry point for hosts (e.g. the Mix sidepanel's "Fix and analyse") that open Cue
    /// Forge on a track and want a full re-analysis queued for it immediately.
    /// </summary>
    public Task StartFullAnalysisAsync() => RefreshWaveformAsync();

    private void OnWaveformRefreshProgress(AnalysisProgressEvent evt)
    {
        if (TrackHash == null || !_pendingAnalysis.ContainsKey(evt.TrackGlobalId)) return;

        var text = evt.StageCount > 0
            ? $"Stage {evt.StageIndex}/{evt.StageCount} · {evt.CurrentStep} · {evt.ProgressPercent}%"
            : $"{evt.CurrentStep} · {evt.ProgressPercent}%";
        _pendingAnalysis[evt.TrackGlobalId] = text;

        // Only the open track has a visible banner; the others keep their latest status for when
        // the user switches back (the run itself is never cancelled by a track switch).
        if (string.Equals(evt.TrackGlobalId, TrackHash, StringComparison.OrdinalIgnoreCase))
            WaveformRefreshStatus = text;
    }

    private async Task OnWaveformRefreshCompletedAsync(TrackAnalysisUpdatedEvent evt)
    {
        if (TrackHash == null || !_pendingAnalysis.ContainsKey(evt.TrackGlobalId)) return;

        _pendingAnalysis.Remove(evt.TrackGlobalId);

        // The run finished for a track that is no longer open: just drop its pending state. When
        // the user returns, LoadTrackAsync reads the fresh features from the database.
        if (!string.Equals(evt.TrackGlobalId, TrackHash, StringComparison.OrdinalIgnoreCase))
            return;

        // Reloading the track also reloads its cue session. Save a draft first, exactly as a manual
        // track switch would; if saving fails, keep the current editor and its unsaved work intact.
        if (Session.IsDirty && !await Session.SaveAsync())
        {
            IsWaveformRefreshPending = false;
            const string message = "Analysis finished, but Cue Forge couldn't reload it because saving your cue edits failed.";
            WaveformRefreshStatus = message;
            SetWaveformRefreshError(message);
            return;
        }

        SetWaveformRefreshError(null);
        IsWaveformRefreshPending = false;
        await LoadTrackAsync(TrackHash, TrackName, TrackArtist);
        Session.SetStatus("Full analysis refreshed: waveform, loudness, tempo/key/grid, cues and available AI metrics.");
    }

    private void OnWaveformRefreshFailed(TrackAnalysisFailedEvent evt)
    {
        if (TrackHash == null || !_pendingAnalysis.ContainsKey(evt.TrackGlobalId)) return;

        _pendingAnalysis.Remove(evt.TrackGlobalId);
        if (!string.Equals(evt.TrackGlobalId, TrackHash, StringComparison.OrdinalIgnoreCase))
            return;

        IsWaveformRefreshPending = false;
        WaveformRefreshStatus = $"Full analysis failed: {evt.Error}";
        SetWaveformRefreshError(evt.Error);
        Session.SetStatus(WaveformRefreshStatus, isError: true);
    }

    /// <summary>Revert is undoable, but it still throws away a working set the user may not expect
    /// to lose in one click, so Cue Forge asks first.</summary>
    private async Task<bool> ConfirmRevertAsync()
    {
        if (_dialogService == null) return true;
        return await _dialogService.ConfirmAsync(
            "Revert to saved",
            "This replaces every unsaved cue and loop edit for this track with the saved cues. Ctrl+Z brings them back. Continue?",
            confirmLabel: "Revert",
            cancelLabel: "Cancel");
    }

    // ── Player track changes ───────────────────────────────────────────────

    /// <summary>The player's queue moved to another track (natural advance or the user playing
    /// something). Cue Forge follows it, auto-saving the previous draft first so work is never lost,
    /// unless you opened a track here yourself.</summary>
    private void ApplyIncomingMixState(CueForgeIncomingMixInfo info)
    {
        _incomingMixPresetName = info.PresetName;
        _incomingMixTrack = info.IncomingTrack;
        IsMixingIncoming = info.IsActive;
        IncomingMixProgressPercent = info.IsActive ? Math.Clamp(info.ProgressPercent, 0, 100) : 0;
        this.RaisePropertyChanged(nameof(IncomingMixSummary));
        this.RaisePropertyChanged(nameof(CanOpenIncomingMixTrack));
    }

    private async Task OnPlayerTrackChangedAsync(CueForgeTrackRef? track)
    {
        // Whoever changed tracks owns the player now; never "hand back" over their choice.
        _borrow = null;
        this.RaisePropertyChanged(nameof(IsPlaying));
        if (track == null) return; // player stopped: keep the current draft open
        if (string.Equals(track.Hash, TrackHash, StringComparison.OrdinalIgnoreCase)) return;
        // Nor under the Mix view: it stays on its transition, so the list must too.
        if (TrackHash is not null && (!_followsPlayer || Transitions is { IsMixView: true } || Stage is { IsEditing: true }))
        {
            RefreshPlayingOtherTrack(_transport.PositionFraction, _transport.LengthSeconds);
            return;
        }
        // Playing a track is not consent to download/run a neural stem model. Vocal measurement
        // starts only from the explicit Measure vocals action.
        await LoadTrackAsync(track.Hash, track.Title, track.Artist, autoMeasureVocals: false);
        if (string.Equals(TrackHash, track.Hash, StringComparison.OrdinalIgnoreCase)) _followsPlayer = true;
    }

    // ── Public API ─────────────────────────────────────────────────────────

    private int _loadVersion;
    private string? _trackFilePath;

    public async Task LoadTrackAsync(string trackHash, string? title = null, string? artist = null, bool autoMeasureVocals = false)
    {
        // Reopening the track that is already open (Flow Builder's or the Library's "Open in Cue
        // Forge") must not reload the stored cues over an unsaved draft — that silently threw the
        // user's edits away. Keep the draft; Save stays highlighted as the reminder.
        if (Session.IsDirty && string.Equals(Session.TrackHash, trackHash, StringComparison.OrdinalIgnoreCase))
        {
            Session.SetStatus("Your unsaved edits for this track are still here. Press Save (Ctrl+S) to keep them.");
            return;
        }

        // If Cue Forge borrowed the shared player for the track being left, give it back before
        // opening the next track. Otherwise the player keeps playing the auditioned file while the
        // page shows a different track, and the next cue click seeks/plays the wrong audio.
        if (!string.Equals(Session.TrackHash, trackHash, StringComparison.OrdinalIgnoreCase))
            LeavePlayer();

        // Never silently drop unsaved edits for the track being left.
        string? autoSaved = null;
        if (Session.IsDirty && Session.TrackHash is not null &&
            !string.Equals(Session.TrackHash, trackHash, StringComparison.OrdinalIgnoreCase))
        {
            string previousTitle = TrackTitle;
            if (!await Session.SaveAsync())
            {
                // The save error is on the status line; stay on this track so the edits survive.
                Session.SetStatus($"Couldn't save the cues for \"{previousTitle}\", so Cue Forge stayed on it. Fix the problem (see the log), save, then switch.", isError: true);
                return;
            }
            autoSaved = $"Auto-saved cues for \"{previousTitle}\" before switching tracks.";
        }

        int version = ++_loadVersion;
        _followsPlayer = string.Equals(trackHash, _transport.CurrentTrackHash, StringComparison.OrdinalIgnoreCase);
        IsAuditioningLoop = false;
        Session.Unload();
        TrackHash = trackHash;
        TrackName = string.IsNullOrWhiteSpace(title) ? "Unknown track" : title!;
        TrackArtist = artist ?? "";
        TrackTitle = string.IsNullOrWhiteSpace(title) ? "Unknown track"
            : string.IsNullOrWhiteSpace(artist) ? title!
            : $"{artist} — {title}";

        WaveformLow = null; WaveformMid = null; WaveformHigh = null;
        IsWaveformMissing = false;
        IsWaveformOutdated = false;
        // A run started on this track keeps going when the selection moves away; restore it.
        IsWaveformRefreshPending = _pendingAnalysis.TryGetValue(trackHash, out var pendingStatus);
        SetWaveformRefreshError(null);
        WaveformRefreshStatus = pendingStatus ?? "";
        WaveformZoom = 1.0; WaveformScroll = 0;
        CurrentPlayPosition = 0;
        TimeTillDropSeconds = null;
        _resolvedPhrases = Array.Empty<PhraseSegment>();
        _trackFilePath = null;
        _durationKnown = false;
        TrackLoadError = null;
        if (autoSaved != null) Session.SetStatus(autoSaved);

        // Resolve the audio file but don't load it into the shared player yet: Cue Forge only takes
        // the player over when you audition, so opening a track never interrupts other playback.
        try
        {
            _trackFilePath = await _transport.ResolveFilePathAsync(trackHash);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: could not resolve audio for {Hash}", trackHash);
        }
        if (version == _loadVersion) _ = _ui(() => { if (version == _loadVersion) _ = _detail.ShowAsync(_trackFilePath); });
        if (version != _loadVersion) return;
        if (IsAttachedToPlayer) OnPlayerPosition(_transport.PositionFraction, _transport.LengthSeconds);
        this.RaisePropertyChanged(nameof(IsPlaying));

        try
        {
            var entities = await _cueService.GetByTrackIdAsync(trackHash);
            if (version != _loadVersion) return;
            CueSetProtectionInfo? cueProtection = null;
            if (_cueService is ICueSetProtectionStore protectionStore)
            {
                try { cueProtection = await protectionStore.GetCueSetProtectionAsync(trackHash); }
                catch (Exception ex) { _logger.LogWarning(ex, "CueForge: couldn't read cue protection for {Hash}", trackHash); }
                if (version != _loadVersion) return;
            }

            StopVocalMeasurement();
            VocalSections = null;
            StopLyricsLookup(clear: true);
            RefreshLyrics();
            var features = _libraryService == null ? null : await _libraryService.GetAudioFeaturesByHashAsync(trackHash);
            if (version != _loadVersion) return;
            string? genre = null;
            if (features is not null)
            {
                Bpm = (int)Math.Round(Math.Max(60, features.Bpm));
                _preciseBpm = features.Bpm > 0 ? features.Bpm : Bpm;
                _downbeat = features.DownbeatOffsetSeconds > 0 ? features.DownbeatOffsetSeconds : 0.0;
                _analysedDownbeat = _downbeat;
                _analysedBpm = _preciseBpm;
                IsGridEdited = false;
                MusicStartSeconds = features.MusicStartSeconds is { } ms && ms >= 0 ? ms : null;
                _gridSource = features.GridSource;
                _gridConfidence = features.GridConfidence;
                this.RaisePropertyChanged(nameof(GridStatusDisplay));
                var suggestion = Services.AudioAnalysis.GridWriteRules.ParseSuggestion(features.AnalysedGridJson);
                _hasGridSuggestion = suggestion is not null;
                _gridSuggestionSource = suggestion?.Source ?? "";
                this.RaisePropertyChanged(nameof(HasGridSuggestion));
                this.RaisePropertyChanged(nameof(GridSuggestionDisplay));
                // Your library's genre first, as Generate uses it; the audio model's label when that's all there is.
                genre = await ResolveGenreTextAsync(_libraryService!, trackHash, features);
                if (version != _loadVersion) return;
                _durationKnown = features.TrackDuration > 0;
                TrackDuration = features.TrackDuration > 0 ? features.TrackDuration : 300.0;
                TrackEnergyScore = features.EnergyScore;
                TimeTillDropSeconds = features.TimeTillDropSeconds is { } firstDrop && float.IsFinite(firstDrop) && firstDrop >= 0
                    ? firstDrop
                    : null;

                // Decode waveform blob: [low₀…lowN | mid₀…midN | high₀…highN]
                if (features.WaveformBlob is { Length: > 0 } blob && features.WaveformBlobSampleCount > 0 &&
                    blob.Length >= features.WaveformBlobSampleCount * 3)
                {
                    // Same rule the Analysis page's coverage card counts "outdated" waveforms by.
                    IsWaveformOutdated = Services.AudioAnalysis.AnalysisCoverageAnalyzer.IsWaveformOutdated(features);
                    int n = features.WaveformBlobSampleCount;
                    var low = new byte[n]; var mid = new byte[n]; var high = new byte[n];
                    Buffer.BlockCopy(blob, 0, low, 0, n);
                    Buffer.BlockCopy(blob, n, mid, 0, n);
                    Buffer.BlockCopy(blob, n * 2, high, 0, n);
                    WaveformLow = low; WaveformMid = mid; WaveformHigh = high;
                }
                else IsWaveformMissing = true;

                EnergyCurveData = ParseJsonFloatArray(features.EnergyCurveJson);
                VocalSections = Engine.Analysis.VocalActivity.ParseSections(features.VocalSectionsJson);
                // Automatic measurement is opt-in. Passive browsing/playback must not launch a
                // multi-gigabyte Demucs separation; the explicit Measure vocals command does that.
                if (autoMeasureVocals && !Engine.Analysis.VocalActivity.IsMeasured(features))
                    StartVocalMeasurement(trackHash);

                var beatGrid = ParseJsonFloatArray(features.BeatGridJson)?.Select(f => (double)f).ToList()
                               ?? new List<double>();
                _beatGrid = beatGrid;
                ApplyDerivedGridState(features);
                if (_metronomeEnabled) _transport.SetMetronome(_beatGrid, _downbeat, true);
                OnsetDensityCurveData = beatGrid.Count > 0
                    ? new OnsetDensityEngine().ComputeOnsetDensityCurve(beatGrid, TrackDuration)
                    : null;

                // The phrase map, the section suggestions and Auto-generate all read this one list,
                // resolved from the single TrackPhrases store (User > RekordboxPSSI > Heuristic).
                _resolvedPhrases = new List<PhraseSegment>();
                SelectedPhraseIndex = -1;
                HasUserPhrases = false;
                if (_libraryService is not null)
                {
                    try
                    {
                        var phraseRows = await _libraryService.GetPhrasesByHashAsync(trackHash);
                        _resolvedPhrases = PhraseSourceResolver.Resolve(phraseRows, features.TrackDuration);
                        HasUserPhrases = phraseRows.Count(r => string.Equals(r.Source, UserPhraseSource, StringComparison.Ordinal)) >= 2;
                    }
                    catch (Exception ex) { _logger.LogWarning(ex, "CueForge: couldn't load stored phrase data for {Hash}", trackHash); }
                    if (version != _loadVersion) return;
                }

                var segments = _resolvedPhrases;
                await _ui(() =>
                {
                    PhraseSegments.Clear();
                    foreach (var s in segments) PhraseSegments.Add(s);
                });

                UpdateCamelotKeyDisplay(features.CamelotKey);
            }
            else
            {
                IsWaveformMissing = true;
                _preciseBpm = 0; _downbeat = 0; Bpm = 120;
                _analysedBpm = 0; _analysedDownbeat = 0;
                TrackDuration = 300.0;
                UpdateCamelotKeyDisplay("");
                EnergyCurveData = null; OnsetDensityCurveData = null;
                await _ui(() => PhraseSegments.Clear());
                TrackLoadError = "This track hasn't been analysed yet. Use Analyse track now below, or Re-analyse track in Preparation, to generate its complete analysis here.";
            }
            RaiseGridChanged();

            _cachedCueDetrPoints = features != null
                ? Engine.Analysis.CueDetr.CueDetrFusion.ParseCachedPoints(features.CueDetrJson)
                : null;

            var info = new CueTrackInfo(trackHash, TrackTitle, _trackFilePath, GridBpm, _downbeat, TrackDuration, genre);
            await _ui(() =>
            {
                Session.Load(info, entities, cueProtection);
                RefreshCueConfidenceAndCheckList();
                // Phrase analysis + energy curve (read-only) feed Intro/Outro suggestions and Drop 2 fallback.
                Session.SetStructureHints(PhraseSegments.ToList(), EnergyCurveData);
                if (autoSaved != null && !Session.IsStatusError) Session.SetStatus(autoSaved);
            });
            _logger.LogInformation("CueForge: loaded {Count} cues for {Hash} (BPM={Bpm} Dur={Dur:F0}s)",
                entities.Count, trackHash, GridBpm, TrackDuration);

            // Persist last-opened track so we can restore it on next launch
            _config.CueForgeLastTrackHash = trackHash;
            _config.CueForgeLastTrackTitle = title;
            _config.CueForgeLastTrackArtist = artist;
            try { _configManager?.Save(_config); }
            catch (Exception ex) { _logger.LogWarning(ex, "CueForge: couldn't remember the last opened track"); }

            // The browser follows the open track (its playlist, highlighted row, "Track 3 of 24").
            if (Playlists.Count > 0) await SelectPlaylistContainingAsync(trackHash);
        }
        catch (Exception ex)
        {
            // The session stays unloaded, so nothing can be edited or saved over the track's real cues.
            _logger.LogError(ex, "CueForge: failed to load cues/features for {Hash}", trackHash);
            TrackLoadError = $"Couldn't fully load this track's cue data: {ex.Message}";
        }
    }

    private void RefreshCueConfidenceAndCheckList()
    {
        Engine.Analysis.CueDetr.CueDetrFusion.ApplyAgreement(Session.Cues, _cachedCueDetrPoints, GridBpm);

        var toCheck = Session.Cues
            .Where(c => c.NeedsCheck)
            .OrderBy(c => c.Role == CueRole.Drop ? 0 : 1)
            .ThenBy(c => c.Timestamp)
            .ToList();

        CuesToCheckFirst.Clear();
        foreach (var cue in toCheck)
            CuesToCheckFirst.Add(cue);

        this.RaisePropertyChanged(nameof(HasCuesToCheckFirst));
        this.RaisePropertyChanged(nameof(CuesToCheckFirstHeader));
        Session.RefreshCueStrip(); // which cues say "check"
    }

    private void RaiseGridChanged()
    {
        this.RaisePropertyChanged(nameof(GridBpm));
        RaiseVocalStatus(); // what counts as one vocal part depends on the tempo
        RefreshCueSpots(); // they stand on the grid
        this.RaisePropertyChanged(nameof(GridOffset));
        this.RaisePropertyChanged(nameof(GridOffsetDisplay));
        this.RaisePropertyChanged(nameof(BpmDisplay));
        this.RaisePropertyChanged(nameof(CurrentBarBeatDisplay));
        this.RaisePropertyChanged(nameof(TimeTillDropBars));
        this.RaisePropertyChanged(nameof(TimeTillDropDisplay));
        this.RaisePropertyChanged(nameof(HasTimeTillDrop));
    }

    /// <summary>Applies a corrected tempo through the beat-grid edit service so the grid BPM, the beat
    /// list and the library BPM stay in agreement (regenerates a constant grid from Bar 1).</summary>
    private async Task ApplyBpmAsync(double newBpm)
    {
        if (newBpm is < 40 or > 400) return; // sanity bound
        if (TrackHash is not { } hash) return;

        if (_gridEditService is not null)
        {
            var result = await EditGridAsync(hash, "BPM change", g => g.SetBpmAsync(hash, newBpm, CancellationToken.None));
            if (!result.Success)
            {
                Session.SetStatus(result.Reason ?? "Couldn't save the BPM; nothing was changed.", isError: true);
                return;
            }
        }
        else if (_libraryService is not null)
        {
            // Unit-test fallback when the edit service is not wired in (production always wires it).
            try
            {
                await _libraryService.UpdateBpmAsync(hash, newBpm);
                _eventBus?.Publish(new TrackMetadataUpdatedEvent(hash));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CueForge: failed to save BPM for {Hash}", hash);
                Session.SetStatus("Couldn't save the BPM; nothing was changed. See the log for details.", isError: true);
                return;
            }
        }
        else
        {
            Session.SetStatus("The beat-grid editor is unavailable.", isError: true);
            return;
        }

        _preciseBpm = newBpm;
        Bpm = (int)Math.Round(newBpm);
        RaiseGridChanged();
        ManualBpmInput = newBpm.ToString("0.#", CultureInfo.InvariantCulture);
        IsGridEdited = Math.Abs(newBpm - _analysedBpm) > 1e-4 || Math.Abs(_downbeat - _analysedDownbeat) > 1e-4;
        if (_gridEditService is not null) await ReloadGridFromStoreAsync(hash);
        Session.SetStatus("Tempo updated. Re-run Auto-generate to re-place the auto cues.");
    }

    /// <summary>Doubles or halves the grid tempo, keeping Bar 1 on a beat (the beat list changes, not
    /// just the number).</summary>
    private async Task ScaleTempoAsync(double factor)
    {
        if (TrackHash is not { } hash) return;
        double newBpm = GridBpm * factor;
        if (newBpm is < 40 or > 400) return;

        if (_gridEditService is not null)
        {
            var result = await EditGridAsync(hash, factor > 1.0 ? "×2" : "÷2", g => g.ScaleTempoAsync(hash, factor, CancellationToken.None));
            if (!result.Success)
            {
                Session.SetStatus(result.Reason ?? "Couldn't save the tempo change; nothing was changed.", isError: true);
                return;
            }
        }
        else if (_libraryService is not null)
        {
            try
            {
                await _libraryService.UpdateBpmAsync(hash, newBpm);
                _eventBus?.Publish(new TrackMetadataUpdatedEvent(hash));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CueForge: failed to scale BPM for {Hash}", hash);
                Session.SetStatus("Couldn't save the tempo change; nothing was changed. See the log for details.", isError: true);
                return;
            }
        }
        else
        {
            Session.SetStatus("The beat-grid editor is unavailable.", isError: true);
            return;
        }

        _preciseBpm = newBpm;
        Bpm = (int)Math.Round(newBpm);
        RaiseGridChanged();
        ManualBpmInput = newBpm.ToString("0.#", CultureInfo.InvariantCulture);
        IsGridEdited = Math.Abs(newBpm - _analysedBpm) > 1e-4 || Math.Abs(_downbeat - _analysedDownbeat) > 1e-4;
        if (_gridEditService is not null) await ReloadGridFromStoreAsync(hash);
        Session.SetStatus($"Tempo {(factor > 1.0 ? "doubled" : "halved")}. Re-run Auto-generate to re-place the auto cues.");
    }

    private async Task ApplyManualBpmAsync()
    {
        if (!double.TryParse(ManualBpmInput, NumberStyles.Float, CultureInfo.InvariantCulture, out var bpm))
            return;
        await ApplyBpmAsync(bpm);
    }

    private void TapTempo()
    {
        var tapped = _tapTempo.Tap(DateTime.UtcNow);
        if (tapped is { } bpm && bpm is >= 40 and <= 400)
        {
            _tappedBpm = bpm;
            this.RaisePropertyChanged(nameof(TappedBpmDisplay));
            this.RaisePropertyChanged(nameof(HasTappedBpm));
        }
    }

    private async Task ApplyTappedBpmAsync()
    {
        if (_tappedBpm is not { } bpm) return;
        await ApplyBpmAsync(bpm);
        _tapTempo.Reset();
        _tappedBpm = null;
        this.RaisePropertyChanged(nameof(TappedBpmDisplay));
        this.RaisePropertyChanged(nameof(HasTappedBpm));
    }

    private void TwoPointBpmMark()
    {
        if (_twoPointBarOneSeconds is null)
        {
            _twoPointBarOneSeconds = CurrentPlayPosition;
        }
        else if (_twoPointSecondBarOneSeconds is null && CurrentPlayPosition > _twoPointBarOneSeconds)
        {
            _twoPointSecondBarOneSeconds = CurrentPlayPosition;
        }
        else
        {
            // Start over.
            _twoPointBarOneSeconds = CurrentPlayPosition;
            _twoPointSecondBarOneSeconds = null;
        }
        this.RaisePropertyChanged(nameof(TwoPointBpmStatus));
        this.RaisePropertyChanged(nameof(HasTwoPointBpm));
        this.RaisePropertyChanged(nameof(TwoPointBpmValue));
    }

    private async Task ApplyTwoPointBpmAsync()
    {
        double bpm = TwoPointBpmValue;
        if (bpm is < 40 or > 400) return;
        await ApplyBpmAsync(bpm);
        _twoPointBarOneSeconds = null;
        _twoPointSecondBarOneSeconds = null;
        this.RaisePropertyChanged(nameof(TwoPointBpmStatus));
        this.RaisePropertyChanged(nameof(HasTwoPointBpm));
    }

    private async Task MarkGridCorrectAsync()
    {
        if (TrackHash is not { } hash) return;
        if (_gridEditService is null)
        {
            Session.SetStatus("The beat-grid editor is unavailable.", isError: true);
            return;
        }
        var result = await EditGridAsync(hash, "Mark grid correct", g => g.MarkGridCorrectAsync(hash, CancellationToken.None));
        if (!result.Success)
        {
            Session.SetStatus(result.Reason ?? "Couldn't mark the grid correct.", isError: true);
            return;
        }
        Session.SetStatus("Grid marked correct — re-analysis and Rekordbox will keep it.");
    }

    private async Task SetMusicStartAtPlayheadAsync()
    {
        if (TrackHash is not { } hash || _libraryService is null) return;
        try
        {
            var features = await _libraryService.GetAudioFeaturesByHashAsync(hash);
            if (features is null)
            {
                Session.SetStatus("This track has no analysis to store the music start in. Analyse it first.", isError: true);
                return;
            }
            features.MusicStartSeconds = (float)Math.Max(0, CurrentPlayPosition);
            features.MusicStartSource = "User";
            await _libraryService.UpdateAudioFeaturesAsync(features);
            MusicStartSeconds = features.MusicStartSeconds;
            Session.SetStatus($"Music starts at {CueForgeGrid.FormatTime((double)features.MusicStartSeconds)}.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueForge: saving music start failed for {Hash}", hash);
            Session.SetStatus("Couldn't save the music start; nothing was changed.", isError: true);
        }
    }

    private async Task UseGridSuggestionAsync()
    {
        if (TrackHash is not { } hash) return;
        if (_gridEditService is null) { Session.SetStatus("The beat-grid editor is unavailable.", isError: true); return; }
        var result = await EditGridAsync(hash, "use grid suggestion", g => g.UseSuggestionAsync(hash, CancellationToken.None));
        if (!result.Success) { Session.SetStatus(result.Reason ?? "Couldn't apply the grid suggestion.", isError: true); return; }

        _hasGridSuggestion = false;
        _gridSuggestionSource = "";
        this.RaisePropertyChanged(nameof(HasGridSuggestion));
        this.RaisePropertyChanged(nameof(GridSuggestionDisplay));
        // Reload the grid from the newly-applied values (in place, so the step stays undoable).
        await ReloadGridFromStoreAsync(hash);
        Session.SetStatus("Suggested grid applied. Ctrl+Z puts your grid back.");
    }

    private async Task DismissGridSuggestionAsync()
    {
        if (TrackHash is not { } hash) return;
        if (_gridEditService is null) { Session.SetStatus("The beat-grid editor is unavailable.", isError: true); return; }
        var result = await EditGridAsync(hash, "keep my grid", g => g.DismissSuggestionAsync(hash, CancellationToken.None));
        if (!result.Success) { Session.SetStatus(result.Reason ?? "Couldn't dismiss the grid suggestion.", isError: true); return; }

        _hasGridSuggestion = false;
        _gridSuggestionSource = "";
        this.RaisePropertyChanged(nameof(HasGridSuggestion));
        this.RaisePropertyChanged(nameof(GridSuggestionDisplay));
        Session.SetStatus("Grid suggestion dismissed.");
    }

    public void UpdateCamelotKeyDisplay(string camelotKey)
    {
        if (string.IsNullOrEmpty(camelotKey)) { CurrentCamelotKey = "—"; CompatibleCamelotKeys = ""; return; }
        CurrentCamelotKey = camelotKey;
        var compatible = _camelotKeyService?.GetCompatibleKeys(camelotKey) ?? new List<string>();
        var others = compatible.Where(k => k != camelotKey).ToList();
        CompatibleCamelotKeys = others.Count > 0 ? $"Mixes with {string.Join(", ", others)}" : "";
    }

    // ── Shared player (borrow / hand back) ─────────────────────────────────

    /// <summary>The session plays through the shared player, borrowed only while auditioning.</summary>
    private sealed class SharedPlayerAudition : ICueAudition
    {
        private readonly CueForgeViewModel _vm;
        public SharedPlayerAudition(CueForgeViewModel vm) => _vm = vm;
        public double PositionSeconds => _vm.CurrentPlayPosition;
        public bool IsPlaying => _vm.IsPlaying;
        public void PlayFrom(double seconds) => _vm.PlayFrom(seconds);
        public void JumpToCue(OrbitCue cue)
        {
            _vm._transportCue = cue.Timestamp;
            _vm.PlayFrom(cue.Timestamp);
        }
        /// <summary>Pauses the shared player, only when it holds this track (never someone else's audio).</summary>
        public void Stop()
        {
            if (!_vm.IsAttachedToPlayer) return;
            _vm._transport.Pause();
            _vm.RaisePropertyChanged(nameof(IsPlaying));
        }
    }

    private sealed record PlayerBorrow(
        string? PreviousPath, string PreviousTitle, string PreviousArtist, double PreviousFraction, bool WasPlaying);
    private PlayerBorrow? _borrow;

    /// <summary>True when the shared player currently holds this track's audio.</summary>
    public bool IsAttachedToPlayer
    {
        get
        {
            if (TrackHash is null) return false;

            // The loaded file is the authority on what Play/Seek will act on. CurrentTrackHash is
            // QUEUE identity, not audio identity: while Cue Forge has borrowed the player for the
            // incoming track (or the engine is mid-crossfade), the queue still names the outgoing
            // track. Trusting the hash first made the outgoing track look attached while the player
            // actually held the incoming file, so clicking an outgoing cue seeked and played the
            // incoming track instead of the one on screen.
            // Only a file the audio engine really has open counts. Right after startup the player
            // shows the restored queue track without having opened it: treating that as attached
            // made the first cue click seek an empty engine (ignored) and then Play loaded the file
            // from 0:00 — "the first cue I click plays from the start". Not attached → the click
            // borrows the player: load, seek, then play.
            if (_transport.LoadedFilePath is not { Length: > 0 } loaded) return false;
            if (SameAudioFile(loaded, _trackFilePath)) return true;
            // The library's copy of this track can be a different file from the playlist row the
            // queue plays (same audio hash, e.g. a FLAC in Downloads and one in the library). The
            // engine holding exactly the queue track's file, and that track being this one, is
            // still this track playing.
            return string.Equals(_transport.CurrentTrackHash, TrackHash, StringComparison.OrdinalIgnoreCase)
                && SameAudioFile(loaded, _transport.CurrentTrackFilePath);
        }
    }

    private static bool SameAudioFile(string? loaded, string? ours)
    {
        if (string.IsNullOrEmpty(loaded) || string.IsNullOrEmpty(ours)) return false;
        if (string.Equals(loaded, ours, StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            return string.Equals(
                System.IO.Path.GetFullPath(loaded), System.IO.Path.GetFullPath(ours),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false; // malformed path — fall back to the hash check above
        }
    }

    /// <summary>Loads this track into the shared player if it isn't there yet, remembering what
    /// was loaded before so <see cref="OnViewDeactivated"/> can hand it back.</summary>
    private bool EnsurePlayerHasTrack()
    {
        if (TrackHash is null) return false;
        if (IsAttachedToPlayer)
        {
            // Bookmark while the shared deck is still playing, then disarm any scheduled mix so
            // this audition cannot start the preloaded incoming track.
            _transport.MarkInterrupted();
            _transport.SuspendMixForCueEditing();
            return true;
        }
        if (string.IsNullOrEmpty(_trackFilePath))
        {
            Session.SetStatus("Can't play this track: its audio file wasn't found on disk.", isError: true);
            return false;
        }
        // Remember where the playlist was before taking the player over ("Resume playlist").
        _transport.MarkInterrupted();
        if (_borrow == null)
        {
            var prev = _transport.CurrentFilePath;
            _borrow = new PlayerBorrow(prev, _transport.Title, _transport.Artist, _transport.PositionFraction, _transport.IsPlaying);
        }
        _transport.SuspendMixForCueEditing();
        _transport.Pause();
        _transport.LoadPaused(_trackFilePath!, TrackName, TrackArtist);
        this.RaisePropertyChanged(nameof(IsPlaying));
        return true;
    }

    /// <summary>Whether the open track is simply the one the player is on. Then Cue Forge moves along
    /// with the player. A track you opened yourself stays open, with its zoom, until you open another
    /// one; "Playing: … Open" goes to the player's track.</summary>
    private bool _followsPlayer = true;

    /// <summary>Marks the track currently loaded as deliberately chosen, so it stays open instead
    /// of following the player, also when it happens to be the playing track.</summary>
    public void KeepLoadedTrack()
    {
        _followsPlayer = false;
        // "Open this track" is about its cues, also when the page was left on the Mix view.
        if (Transitions is { IsMixView: true } mix) mix.IsCuesView = true;
        if (Stage is { IsEnabled: true } stage) stage.Tool = CueForgeTool.Cues;
    }

    /// <summary>
    /// The page was opened. Coming back from another page must show the work you left: the same track,
    /// zoom and place. Only when no track was chosen here does the page show what is playing now.
    /// </summary>
    public async Task OnViewActivatedAsync()
    {
        _ = RefreshSmartListsAsync(); // logs its own failures; the page needn't wait for it

        // A return point is only valid for the visit it was set for; a plain visit gets the
        // generic "Back to <previous page>" (see CueForgeVisitStartedEvent).
        if (DateTime.UtcNow >= _returnPointArmedUntilUtc) ReturnPoint = _previousPageReturn;
        _returnPointArmedUntilUtc = default;
        _previousPageReturn = null;

        if ((TrackHash is null || (_followsPlayer && _transport.IsPlaying)) &&
            _transport.CurrentTrackHash is { Length: > 0 } playing &&
            !string.Equals(playing, TrackHash, StringComparison.OrdinalIgnoreCase))
        {
            var playlistBefore = SelectedPlaylist?.Id;
            await LoadTrackAsync(playing, _transport.Title, _transport.Artist);
            // Loading the playing track follows it into its own playlist, and that switch already
            // read the browser fresh — don't read it a second time.
            if (SelectedPlaylist?.Id != playlistBefore) return;
        }
        else
        {
            // The open track stays: re-read the player straight
            // away so the playhead and the play/pause icon are right the moment the page comes back
            // — even if the track was paused, seeked or advanced while another page was open.
            if (IsAttachedToPlayer)
                OnPlayerPosition(_transport.PositionFraction, _transport.LengthSeconds);
            this.RaisePropertyChanged(nameof(IsPlaying));
        }

        // The view model is a singleton, so the browser list is whatever the playlist looked like
        // the last time this page was open. Re-read it on every visit: a playlist reordered (or
        // edited) while Cue Forge was closed must show its current order here too — the list, the
        // highlighted row, "Track N of M" and Previous/Next.
        if (_libraryService != null && SelectedPlaylist is { } selected)
            await LoadPlaylistBrowserAsync(selected.Id);
    }

    /// <summary>
    /// The page was navigated away from. Stops loop audition and, if Cue Forge borrowed the shared
    /// player, gives it back to the playlist track it interrupted (at its old position) and lets it
    /// keep playing if it was playing before.
    /// </summary>
    public void OnViewDeactivated()
    {
        _returnPointArmedUntilUtc = default;
        ReturnPoint = null;
        IsAuditioningLoop = false;
        LeavePlayer();
        _ = Transitions?.LeaveAsync();
        // Leaving with unsaved edits: they are kept (the view model outlives the page), but say so,
        // so the user comes back and saves instead of assuming they were saved.
        if (Session.IsDirty && Session.TrackHash != null)
        {
            _eventBus?.Publish(new NotificationEvent("Cue Forge: unsaved edits",
                $"Your cue edits for \"{TrackTitle}\" are not saved yet. They are kept; open Cue Forge and press Save (Ctrl+S).",
                SLSKDONET.Views.NotificationType.Warning) { OpenPage = "CueForge" });
        }
    }

    /// <summary>This track or page is left: hand the player back, and never leave the audition of the
    /// playlist's own track sounding. The player shows that one as paused, and its play button goes on.</summary>
    private void LeavePlayer()
    {
        bool ownTrack = _borrow == null;
        HandBackPlayer(resumePlayback: true);
        if (ownTrack && _transport.IsInterrupted) _transport.Pause();
    }

    /// <summary>
    /// Gives the shared player back to the track Cue Forge borrowed it from (the playlist's current
    /// track), at the position it had. With <paramref name="resumePlayback"/> the playlist carries on
    /// playing when it was playing before the audition — saving an edit no longer leaves the mix
    /// silent on the track that was just inspected. The queue is untouched: only the borrowed file
    /// was ever replaced, <c>CurrentTrack</c> still points at the playlist track.
    /// </summary>
    private void HandBackPlayer(bool resumePlayback)
    {
        if (_borrow is not { } borrow) return;
        _borrow = null;
        if (!IsAttachedToPlayer) return; // someone else already took the player over
        // Through the queue when the player remembered the interrupted playlist: that also re-arms
        // the next transition with the cues just edited.
        if (_transport.TryResumeInterrupted(resumePlayback))
        {
            this.RaisePropertyChanged(nameof(IsPlaying));
            return;
        }
        _transport.Pause();
        if (!string.IsNullOrEmpty(borrow.PreviousPath))
        {
            _transport.LoadPaused(borrow.PreviousPath!, borrow.PreviousTitle, borrow.PreviousArtist);
            _transport.SeekFraction(borrow.PreviousFraction);
            if (resumePlayback && borrow.WasPlaying) _transport.Play();
        }
        this.RaisePropertyChanged(nameof(IsPlaying));
    }

    /// <summary>Length to map player fractions with: the player's own once it matches this track,
    /// else the analysed duration (right after loading, the player still reports the old file's).</summary>
    private double EffectiveLength(double playerLengthSeconds)
    {
        if (playerLengthSeconds <= 0) return TrackDuration;
        if (!_durationKnown) return playerLengthSeconds;
        double tolerance = Math.Max(2.0, TrackDuration * 0.02);
        return Math.Abs(playerLengthSeconds - TrackDuration) <= tolerance ? playerLengthSeconds : TrackDuration;
    }

    internal void OnPlayerPosition(double fraction, double lengthSeconds)
    {
        RefreshPlayingOtherTrack(fraction, lengthSeconds);
        if (!IsAttachedToPlayer || _isScrubbing) return;
        if (!_durationKnown && lengthSeconds > 0 && Math.Abs(TrackDuration - lengthSeconds) > 0.5)
            TrackDuration = lengthSeconds;
        CurrentPlayPosition = fraction * EffectiveLength(lengthSeconds);
        UpdateVocalWarning();

        // The loop jump acts on the audio, so it goes by the decoder: on a delayed (Bluetooth)
        // output the shown position trails it, and jumping by that would overshoot the loop end.
        double loopClock = _transport.OutputDelaySeconds > 0 ? _transport.DecoderPositionSeconds : CurrentPlayPosition;
        if (IsAuditioningLoop && Session.ActiveLoop is { } loop && loop.LoopEndSeconds > loop.Timestamp &&
            loopClock >= loop.LoopEndSeconds)
        {
            SeekPlayer(loop.Timestamp);
        }

        if (_transport.IsPlaying) Follow(CurrentPlayPosition);
        else _follower.Reset();
    }

    private bool _isScrubbing;
    /// <summary>Set by the waveform while the mouse is held down scrubbing, so player position
    /// updates don't fight the pointer.</summary>
    public void SetScrubbing(bool scrubbing) => _isScrubbing = scrubbing;

    /// <summary>Waveform click / scrub: moves the playhead. Seeks the player only if it already
    /// holds this track — clicking never interrupts other playback.</summary>
    private double BarSeconds => GridBpm > 0 ? 240.0 / GridBpm : 0;

    internal void BeatJump(int direction)
    {
        if (BarSeconds <= 0 || direction == 0) return;
        SetPlayhead(CurrentPlayPosition + Math.Sign(direction) * BeatJumpBars * BarSeconds);
        if (WaveformZoom > CueForgeGrid.MinZoom) WaveformScroll = CueForgeGrid.CenterOn(CurrentPlayPosition / TrackDuration, WaveformZoom);
    }

    /// <summary>
    /// "Bar 1 here" (B): anchors the grid exactly on the playhead — put it on the bass hit of the drop,
    /// the most reliable bar line in a dance track. The whole grid shifts (by less than half a beat) so
    /// a beat lands exactly there, and that beat becomes the 1 of its bar; tempo and beat spacing stay.
    /// Earlier this only picked which existing beat was the 1, so a grid a few ms off the kick stayed off.
    /// </summary>
    internal async Task SetDownbeatAtPlayheadAsync()
    {
        if (GridBpm <= 0 || TrackHash is not { } hash) return;
        double anchor = Math.Clamp(CurrentPlayPosition, 0, TrackDuration);
        double bar = 240.0 / GridBpm;
        double beat = bar / 4;
        double oldNearest = _downbeat + Math.Round((anchor - _downbeat) / beat) * beat;
        double shiftMs = (anchor - oldNearest) * 1000;
        string moved = Math.Abs(shiftMs) < 0.5 ? "" : $" (grid moved {Math.Abs(shiftMs):0} ms {(shiftMs < 0 ? "earlier" : "later")})";
        string status = $"A bar now starts exactly at {CueForgeGrid.FormatTime(anchor)}{moved}. Re-run Auto-generate to re-place the auto cues.";

        if (_gridEditService is not null)
        {
            var result = await EditGridAsync(hash, "Bar 1 here", g => g.AnchorBarAsync(hash, anchor, CancellationToken.None));
            if (!result.Success)
            {
                Session.SetStatus(result.Reason ?? "Couldn't move the grid; nothing was changed.", isError: true);
                return;
            }
            await ReloadGridFromStoreAsync(hash);
            await _ui(() => { Session.UpdateGrid(_downbeat); Session.SetStatus(status); });
            return;
        }

        // Legacy path (no grid service): only Bar 1 is stored, so put it exactly on the anchor,
        // moved by whole bars to stay near where the analysis started the grid.
        double barOne = anchor + Math.Round((_analysedDownbeat - anchor) / bar) * bar;
        if (barOne < 0) barOne += bar;
        await ApplyGridAsync(barOne, status);
    }

    private async Task SlipGridByAsync(double delta)
    {
        if (TrackHash is not { } hash) return;
        double next = _downbeat + delta;
        if (next < 0) next += BarSeconds;
        string message = $"Grid moved {Math.Abs(delta) * 1000:0} ms {(delta < 0 ? "earlier" : "later")}.";

        if (_gridEditService is not null)
        {
            var result = await EditGridAsync(hash, "grid slip", g => g.SlipAsync(hash, delta, CancellationToken.None));
            if (!result.Success)
            {
                Session.SetStatus(result.Reason ?? "Couldn't save the grid slip; nothing was changed.", isError: true);
                return;
            }
            await _ui(() =>
            {
                _downbeat = next;
                IsGridEdited = Math.Abs(next - _analysedDownbeat) > 1e-4;
                RaiseGridChanged();
                Session.UpdateGrid(next);
                Session.SetStatus(message);
            });
            await ReloadGridFromStoreAsync(hash);
            return;
        }

        // Unit-test fallback: the legacy path only moves the downbeat, not the beat list.
        await ApplyGridAsync(next, message);
    }

    internal async Task ResetGridAsync()
    {
        if (TrackHash is not { } hash) return;

        if (_gridEditService is not null)
        {
            var result = await EditGridAsync(hash, "grid reset", g => g.ResetToAnalysedAsync(hash, _analysedBpm, _analysedDownbeat, CancellationToken.None));
            if (!result.Success)
            {
                Session.SetStatus(result.Reason ?? "Couldn't reset the beat grid; nothing was changed.", isError: true);
                return;
            }
            await _ui(() =>
            {
                _preciseBpm = _analysedBpm;
                Bpm = (int)Math.Round(Math.Max(60, _analysedBpm));
                _downbeat = _analysedDownbeat;
                IsGridEdited = false;
                RaiseGridChanged();
                Session.UpdateGrid(_analysedDownbeat);
                Session.SetStatus("Beat grid back to the analysed BPM and downbeat.");
            });
            await ReloadGridFromStoreAsync(hash);
            return;
        }

        await ApplyGridAsync(_analysedDownbeat, "Beat grid back to the analysed downbeat.");
    }

    /// <summary>Saves the corrected downbeat to the track's analysis, so exports, mixing and the next
    /// auto-generate all use it. Cues are left where they are.</summary>
    private async Task ApplyGridAsync(double downbeat, string status)
    {
        if (TrackHash is not { } hash) return;

        if (_gridEditService is not null)
        {
            var result = await EditGridAsync(hash, "Bar 1 move", g => g.SetDownbeatAsync(hash, downbeat, CancellationToken.None));
            if (!result.Success)
            {
                Session.SetStatus(result.Reason ?? "Couldn't save the beat grid change; nothing was changed.", isError: true);
                return;
            }
            await _ui(() =>
            {
                _downbeat = downbeat;
                IsGridEdited = Math.Abs(downbeat - _analysedDownbeat) > 1e-4;
                RaiseGridChanged();
                Session.UpdateGrid(downbeat);
                Session.SetStatus(status);
            });
            await ReloadGridFromStoreAsync(hash);
            return;
        }

        if (_libraryService == null) return;
        try
        {
            var features = await _libraryService.GetAudioFeaturesByHashAsync(hash);
            if (features is null)
            {
                Session.SetStatus("This track has no analysis to store a beat grid in. Analyse it first.", isError: true);
                return;
            }
            features.DownbeatOffsetSeconds = downbeat;
            await _libraryService.UpdateAudioFeaturesAsync(features);
            _logger.LogInformation("CueForge: downbeat for {Hash} set to {Downbeat:F4}s (analysed {Analysed:F4}s)", hash, downbeat, _analysedDownbeat);

            await _ui(() =>
            {
                _downbeat = downbeat;
                IsGridEdited = Math.Abs(downbeat - _analysedDownbeat) > 1e-4;
                RaiseGridChanged();
                Session.UpdateGrid(downbeat);
                Session.SetStatus(status);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueForge: saving the beat grid failed for {Hash}", hash);
            Session.SetStatus("Couldn't save the beat grid change; nothing was changed. See the log for details.", isError: true);
        }
    }

    private void PlaceCursor(double seconds)
    {
        // SetPlayhead pauses, after remembering that it was playing; pausing here first made Resume come back paused.
        SetPlayhead(seconds);
    }

    /// <summary>A cue is dragged while the mix plays: pause it, ready to resume. An audition of this track plays on.</summary>
    private void PauseMixForEditing()
    {
        if (!_transport.IsPlaying || _transport.IsInterrupted) return;
        _transport.MarkInterrupted();
        _transport.SuspendMixForCueEditing();
        this.RaisePropertyChanged(nameof(IsPlaying));
    }

    private void SetPlayhead(double seconds)
    {
        _follower.Reset();
        // Waveform clicks/scrubs own the transport. This also covers the incoming track while the
        // shared player is still mixing two other decks, where IsAttachedToPlayer is false.
        if (IsAttachedToPlayer || _transport.IsPlaying) _transport.MarkInterrupted();
        _transport.SuspendMixForCueEditing();
        this.RaisePropertyChanged(nameof(IsPlaying));
        seconds = Math.Clamp(seconds, 0, TrackDuration);
        CurrentPlayPosition = seconds;
        UpdateVocalWarning();
        if (IsAttachedToPlayer) SeekPlayer(seconds);
    }

    private void SeekPlayer(double seconds)
    {
        // Seeking the playlist's own track moves the mix: remember where it was first.
        _transport.MarkInterrupted();
        seconds = Math.Clamp(seconds, 0, TrackDuration);
        double length = EffectiveLength(_transport.LengthSeconds);
        if (length > 0) _transport.SeekFraction(seconds / length);
        CurrentPlayPosition = seconds;
    }

    /// <summary>Takes the player if needed, seeks and plays.</summary>
    private void PlayFrom(double seconds)
    {
        _follower.Reset();
        if (!EnsurePlayerHasTrack()) return;

        // Re-check before seeking: loading is asynchronous in the real player and a racing track
        // change must never turn a cue audition into a seek of somebody else's audio.
        if (!IsAttachedToPlayer) return;

        SeekPlayer(seconds);
        _transport.Play();
        this.RaisePropertyChanged(nameof(IsPlaying));
    }

    private void TogglePlayPause()
    {
        if (_isMomentaryCuePreview)
        {
            // CDJ/Rekordbox handoff: pressing Play while holding CUE latches continuous playback.
            _isMomentaryCuePreview = false;
            return;
        }
        if (IsPlaying)
        {
            _transport.Pause();
        }
        else
        {
            if (!EnsurePlayerHasTrack()) return;
            _follower.Reset();
            SeekPlayer(CurrentPlayPosition);
            _transport.Play();
        }
        this.RaisePropertyChanged(nameof(IsPlaying));
    }

    private double _transportCue;
    private bool _isMomentaryCuePreview;
    private double _momentaryReturnSeconds;

    /// <summary>True while holding CUE or a hot-cue pad in momentary preview mode (#617).</summary>
    public bool IsMomentaryCuePreview => _isMomentaryCuePreview;

    /// <summary>
    /// CDJ/Rekordbox momentary CUE press (#617):
    /// - Playing: pauses and returns to the transport cue.
    /// - Paused away from cue: moves the transport cue to the snapped playhead.
    /// - Paused at cue: starts momentary preview playback until <see cref="EndMomentaryCuePreview"/>.
    /// </summary>
    public void BeginMomentaryCuePreview()
    {
        if (!HasTrackLoaded || _isMomentaryCuePreview) return;

        if (IsPlaying)
        {
            _transport.MarkInterrupted(); // before pausing, so Resume knows it was playing
            _transport.Pause();
            SeekPlayer(_transportCue);
            this.RaisePropertyChanged(nameof(IsPlaying));
            return;
        }

        if (Math.Abs(CurrentPlayPosition - _transportCue) > 0.05)
        {
            _transportCue = Session.SnapTime(CurrentPlayPosition);
            SetPlayhead(_transportCue);
            return;
        }

        _isMomentaryCuePreview = true;
        _momentaryReturnSeconds = _transportCue;
        PlayFrom(_transportCue);
    }

    /// <summary>
    /// CDJ/Rekordbox momentary hot-cue pad press (#617):
    /// - Paused on an assigned pad: previews from the cue until <see cref="EndMomentaryCuePreview"/>.
    /// - Playing or empty pad: delegates to normal <see cref="CueEditorSession.TriggerPadCommand"/>.
    /// </summary>
    public void BeginMomentaryPadPreview(HotCuePadInfo pad)
    {
        if (!HasTrackLoaded || pad == null || _isMomentaryCuePreview) return;

        if (!IsPlaying && pad.Cue is { } cue && Session.Cues.Contains(cue))
        {
            Session.SelectedCue = cue;
            _isMomentaryCuePreview = true;
            _momentaryReturnSeconds = cue.Timestamp;
            PlayFrom(cue.Timestamp);
            return;
        }

        Session.TriggerPadCommand.Execute(pad).Subscribe();
    }

    /// <summary>Ends an active momentary cue/pad preview, pausing and snapping back to the cue (#617).</summary>
    public void EndMomentaryCuePreview()
    {
        if (!_isMomentaryCuePreview) return;
        _isMomentaryCuePreview = false;
        _transport.Pause();
        SeekPlayer(_momentaryReturnSeconds);
        this.RaisePropertyChanged(nameof(IsPlaying));
    }

    private void CueButton()
    {
        if (IsPlaying)
        {
            _transport.MarkInterrupted(); // before pausing, so Resume knows it was playing
            _transport.Pause();
            SeekPlayer(_transportCue);
        }
        else
        {
            _transportCue = Session.SnapTime(CurrentPlayPosition);
            SetPlayhead(_transportCue);
        }
        this.RaisePropertyChanged(nameof(IsPlaying));
    }

    // ── Auto-generate ──────────────────────────────────────────────────────

    internal async Task SendToRekordboxAsync()
    {
        if (_rekordboxSend == null || _dialogService == null || _libraryService == null || TrackHash is not { } hash) return;
        if (Session.IsDirty && !await Session.SaveAsync()) return; // the session says why it couldn't save
        try
        {
            var entry = await _libraryService.FindLibraryEntryAsync(hash);
            var track = new PlaylistTrack
            {
                TrackUniqueHash = hash, Title = entry?.Title ?? TrackName, Artist = entry?.Artist ?? TrackArtist, Album = entry?.Album ?? "",
                ResolvedFilePath = entry?.FilePath ?? _trackFilePath ?? "",
                // For the countdown cues, and for a track that is new in Rekordbox.
                BPM = entry?.ManualBPM ?? entry?.BPM, MusicalKey = entry?.ManualKey ?? entry?.MusicalKey, Genres = entry?.Genres, Label = entry?.Label,
                Comments = entry?.Comments, ReleaseDate = entry?.ReleaseDate, CanonicalDuration = entry?.CanonicalDuration, ActualDurationSeconds = entry?.DurationSeconds,
            };
            await _dialogService.ShowRekordboxSendAsync(new RekordboxSendViewModel(_rekordboxSend, null, new[] { track }, _logger));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueForge: opening Send to Rekordbox failed for {Hash}", hash);
            Session.SetStatus("Couldn't open Send to Rekordbox. See the log for details.", isError: true);
        }
    }

    internal async Task ImportRekordboxCuesAsync()
    {
        if (_rekordbox == null || Session.TrackHash is null) return;
        if (Session.IsCueSetProtected)
        {
            Session.SetStatus("You locked these cues. Unlock them before importing changes.", isError: true);
            return;
        }
        if (string.IsNullOrEmpty(_trackFilePath))
        {
            Session.SetStatus("This track's file location is unknown, so it can't be matched in Rekordbox.", isError: true);
            return;
        }
        try
        {
            var read = await _rekordbox.ReadCuesAsync();
            if (!read.Success)
            {
                Session.SetStatus(read.Message, isError: true);
                return;
            }
            var track = await _rekordbox.FindByPathAsync(_trackFilePath);
            if (track is not { Cues.Count: > 0 })
            {
                Session.SetStatus("Rekordbox has no cues for this file (matched by file path).");
                return;
            }
            var imported = Services.Rekordbox.RekordboxCueImport.ToOrbitCues(track);
            int hot = imported.Count(c => c.SlotIndex >= 0), loops = imported.Count(c => c.IsLoop);
            await _ui(() => Session.ReplaceAllCues(
                Services.Rekordbox.RekordboxCueImport.Merge(Session.Cues.ToList(), imported),
                $"Loaded {imported.Count} cues from Rekordbox ({hot} hot, {imported.Count - hot - loops} memory, {loops} loops). Save to keep them; Ctrl+Z undoes."));
            _logger.LogInformation("CueForge: imported {Count} Rekordbox cues for {Hash}", imported.Count, TrackHash);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueForge: importing Rekordbox cues failed for {Hash}", TrackHash);
            Session.SetStatus("Couldn't load cues from Rekordbox; your cues are unchanged. See the log for details.", isError: true);
        }
    }

    private void ClearCues()
    {
        if (TrackHash is null) return;
        if (Session.IsCueSetProtected)
        {
            Session.SetStatus("You locked these cues. Unlock them before clearing them.", isError: true);
            return;
        }
        Session.ReplaceAllCues(Array.Empty<OrbitCue>(),
            "Cleared every cue. Ctrl+Z puts them back.");
        // "Reset the waveform" too: back to the whole-track view and the top of the track, so the
        // slate is visually clean, not just the cue list.
        WaveformZoom = 1.0;
        WaveformScroll = 0;
        if (!IsPlaying) SetPlayhead(0);
    }

    private async Task CompareProfilesAsync()
    {
        if (TrackHash is null || _engineCueService is null || _libraryService is null) return;

        var selected = ProfileComparisonOptions.Where(o => o.IsSelected).Select(o => o.Profile).ToList();
        if (selected.Count == 0)
        {
            ProfileComparisonStatus = "Select at least one profile to compare.";
            return;
        }

        IsComparingProfiles = true;
        ProfileComparisonStatus = "Comparing…";
        try
        {
            var features = await _libraryService.GetAudioFeaturesByHashAsync(TrackHash);
            if (features is null)
            {
                ProfileComparisonStatus = "No analysis data for this track.";
                return;
            }

            var analysis = BuildAnalysisResultFromFeatures(features, _resolvedPhrases, await ResolveGenreAsync(features));
            analysis.DropRuleGenre = Session.PickedRuleGenre;
            double downbeat = features.DownbeatOffsetSeconds > 0 ? features.DownbeatOffsetSeconds : 0.0;
            var rows = new List<string>();

            foreach (var profile in selected)
            {
                var (cues, path) = _engineCueService.GenerateCuesWithPath(
                    trackHash: TrackHash,
                    analysis: analysis,
                    downbeatAnchor: downbeat,
                    vocalStart: features.VocalStartSeconds.HasValue ? (double?)features.VocalStartSeconds.Value : null,
                    vocalEnd: features.VocalEndSeconds.HasValue ? (double?)features.VocalEndSeconds.Value : null,
                    vocalIntensity: features.VocalIntensity > 0 ? (double?)features.VocalIntensity : null,
                    profile: profile);

                var drops = cues.Where(c => c.Type == CuePointType.Drop)
                    .OrderBy(c => c.TimestampInSeconds).ToList();
                string d1 = drops.Count > 0 ? drops[0].TimestampInSeconds.ToString("0.00", CultureInfo.InvariantCulture) : "-";
                string d2 = drops.Count > 1 ? drops[1].TimestampInSeconds.ToString("0.00", CultureInfo.InvariantCulture) : "-";
                rows.Add($"{profile.Name,-22} {path,-15} D1 {d1,7}  D2 {d2,7}  {cues.Count} cues");
            }

            await _ui(() =>
            {
                ProfileComparisonRows.Clear();
                foreach (var row in rows) ProfileComparisonRows.Add(row);
                ProfileComparisonStatus = $"Compared {SLSKDONET.Utils.CountFormat.Of(rows.Count, "profile")}; cues were not changed.";
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueForge: profile comparison failed for {Hash}", TrackHash);
            ProfileComparisonStatus = "Comparison failed; the cue set was not changed.";
        }
        finally { IsComparingProfiles = false; }
    }

    private async Task AutoGenerateCuesAsync()

    {
        if (TrackHash is null || Session.TrackHash is null) return;
        if (_libraryService == null || _engineCueService == null) return;
        if (Session.IsRegenerationBlocked)
        {
            Session.SetStatus($"{Session.CueSetProtectionText} Unlock the cues before regenerating.", isError: true);
            return;
        }
        int version = _loadVersion;
        string trackHash = TrackHash;
        var phrases = _resolvedPhrases.ToList();

        var userCues = Session.Cues.Where(c => c.Source == CueSource.User).ToList();
        if (userCues.Count > 0 && _dialogService is not null)
        {
            bool confirmed = await _dialogService.ConfirmAsync(
                "Re-detect cues?",
                $"This track has {SLSKDONET.Utils.CountFormat.Of(userCues.Count, "locked cue", "locked cues")} you placed or imported. Re-detecting will keep your locked cues unchanged and regenerate only auto cues. Continue?",
                confirmLabel: "Re-detect",
                cancelLabel: "Cancel");
            if (!confirmed) return;
            if (version != _loadVersion || !string.Equals(TrackHash, trackHash, StringComparison.OrdinalIgnoreCase)) return;
        }

        IsGenerating = true;
        try
        {
            _logger.LogInformation("CueForge: auto-generating cues for {Hash}", trackHash);

            var features = await _libraryService.GetAudioFeaturesByHashAsync(trackHash);
            if (version != _loadVersion || !string.Equals(TrackHash, trackHash, StringComparison.OrdinalIgnoreCase)) return;
            if (features is null)
            {
                _logger.LogWarning("CueForge: no features found for {Hash}", trackHash);
                Session.SetStatus("No analysis data for this track. Analyse it from the Library first.", isError: true);
                return;
            }

            var analysis = BuildAnalysisResultFromFeatures(features, phrases, await ResolveGenreAsync(features, trackHash));
            if (version != _loadVersion || !string.Equals(TrackHash, trackHash, StringComparison.OrdinalIgnoreCase)) return;
            analysis.DropRuleGenre = Session.PickedRuleGenre;
            double downbeat = features.DownbeatOffsetSeconds > 0 ? features.DownbeatOffsetSeconds : 0.0;

            var generatedEntities = _engineCueService.GenerateCues(
                trackHash: trackHash,
                analysis: analysis,
                downbeatAnchor: downbeat,
                vocalStart: features.VocalStartSeconds.HasValue ? (double?)features.VocalStartSeconds.Value : null,
                vocalEnd: features.VocalEndSeconds.HasValue ? (double?)features.VocalEndSeconds.Value : null,
                vocalIntensity: features.VocalIntensity > 0 ? (double?)features.VocalIntensity : null,
                profile: SelectedCueGenerationProfile);

            await _ui(() =>
            {
                if (version != _loadVersion || !string.Equals(TrackHash, trackHash, StringComparison.OrdinalIgnoreCase)) return;
                var lockedSectionRoles = userCues.Where(u => u.IsSectionMarker).Select(u => u.Role).ToHashSet();
                var merged = new List<OrbitCue>(userCues);
                foreach (var auto in generatedEntities.Select(OrbitCue.FromEntity))
                {
                    if (auto.IsSectionMarker && lockedSectionRoles.Contains(auto.Role)) continue;
                    bool collidesWithUser = !auto.IsSectionMarker &&
                        userCues.Any(u => u.IsLoop == auto.IsLoop && Math.Abs(u.Timestamp - auto.Timestamp) < 1.0);
                    if (!collidesWithUser) merged.Add(auto);
                }
                ResolvePadConflicts(merged);
                ApplyRekordboxColors(merged);
                Session.ReplaceAllCues(merged, $"Generated {generatedEntities.Count} cues. Your own cues were kept. Ctrl+Z to undo.");
            });

            _logger.LogInformation("CueForge: generated {Count} cues", generatedEntities.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueForge: auto-generate failed for {Hash}", trackHash);
            if (version == _loadVersion && string.Equals(TrackHash, trackHash, StringComparison.OrdinalIgnoreCase))
                Session.SetStatus("Auto-generate failed; your cues are unchanged. See the log for details.", isError: true);
        }
        finally { IsGenerating = false; }
    }

    /// <summary>
    /// Generated cues keep the pads the shared drop layout gave them (A B C / D E F / G, or no pad for
    /// countdowns routed to memory cues), so Cue Forge, the background generator and the other editors
    /// agree. Your own cues win a contested pad; the generated cue then becomes a memory cue.
    /// (This used to re-pack every generated cue by role, putting the drops on A and B here only.)
    /// </summary>
    internal static void ResolvePadConflicts(List<OrbitCue> cues)
    {
        var userPads = cues.Where(c => c.Source == CueSource.User && !c.IsLoop && c.SlotIndex >= 0)
            .Select(c => c.SlotIndex).ToHashSet();
        foreach (var c in cues.Where(c => c.Source == CueSource.Auto && !c.IsLoop && userPads.Contains(c.SlotIndex)))
            c.SlotIndex = -1;
    }

    /// <summary>Role colours for generated cues, except drops, countdowns and [OUT], which keep the
    /// layout's per-drop colours (Drop 1 and Drop 2 groups stay distinguishable).</summary>
    private static void ApplyRekordboxColors(List<OrbitCue> cues)
    {
        foreach (var c in cues.Where(c => c.Source == CueSource.Auto && !Engine.Cueing.DropCountdownCues.IsLayoutCue(c.Name)))
            c.Color = CueEditorSession.RekordboxColorForRole(c.Role);
    }

    // ── Vocal Warning ──────────────────────────────────────────────────────

    private void UpdateVocalWarning()
    {
        // The measured sections of the CURRENT track; unmeasured tracks never warn.
        double position = CurrentPlayPosition;
        IsInVocalRegion = VocalSections is { } sections && sections.Any(v => position >= v.Start && position < v.End);
    }

    // ── Fast-path AnalysisPipelineResult reconstruction ────────────────────

    // Delegates to Engine.Analysis.AnalysisPipelineResultBuilder, which AnalyzeTrackStructureJob's
    // background pipeline also calls, so both routes score cues against identical signals. The
    // phrase list is passed explicitly because the view model resolves it from TrackPhrases, which
    // the builder cannot reach on its own.
    internal static Engine.Analysis.AnalysisPipelineResult BuildAnalysisResultFromFeatures(
        AudioFeaturesEntity f, IReadOnlyList<PhraseSegment>? phrases = null,
        Engine.Analysis.GenreFusion.ResolvedGenre? genre = null) =>
        Engine.Analysis.AnalysisPipelineResultBuilder.Build(f, phrases, genre);

    /// <summary>The genre the drop rules go by in every cue editor.</summary>
    internal static async Task<string?> ResolveGenreTextAsync(ILibraryService library, string hash, AudioFeaturesEntity features)
    {
        var resolved = Engine.Analysis.GenreFusion.TrackGenreResolver.Resolve(
            await library.GetTrackGenreContextAsync(hash), Engine.Analysis.GenreFusion.AudioGenreOpinion.FromFeatures(features));
        if (resolved.Decision != Engine.Analysis.GenreFusion.GenreDecision.None) return resolved.DisplayText;
        return !string.IsNullOrWhiteSpace(features.DetectedSubGenre) ? features.DetectedSubGenre : features.ElectronicSubgenre;
    }

    /// <summary>The metadata-first genre (GA8 #253): the library genre is read on every Auto-generate,
    /// so a genre the user just edited is used straight away.</summary>
    private async Task<Engine.Analysis.GenreFusion.ResolvedGenre?> ResolveGenreAsync(AudioFeaturesEntity features, string? trackHash = null)
    {
        string? hash = trackHash ?? TrackHash;
        if (_libraryService is null || hash is null) return null;
        var context = await _libraryService.GetTrackGenreContextAsync(hash);
        return Engine.Analysis.GenreFusion.TrackGenreResolver.Resolve(
            context, Engine.Analysis.GenreFusion.AudioGenreOpinion.FromFeatures(features));
    }

    // ── Utility ────────────────────────────────────────────────────────────

    private float[]? ParseJsonFloatArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]") return null;
        try { return JsonSerializer.Deserialize<float[]>(json); }
        catch (Exception ex) { _logger.LogWarning(ex, "CueForge: ignoring unreadable curve data"); return null; }
    }

    // ── Transport navigation ───────────────────────────────────────────────

    private void NavigateToPreviousCue()
    {
        var prev = Session.Cues
            .Where(c => !c.IsLoop && c.Timestamp < CurrentPlayPosition - 0.1)
            .OrderByDescending(c => c.Timestamp)
            .FirstOrDefault();
        if (prev == null) return;
        Session.SelectedCue = prev;
        SetPlayhead(prev.Timestamp);
    }

    private void NavigateToNextCue()
    {
        var next = Session.Cues
            .Where(c => !c.IsLoop && c.Timestamp > CurrentPlayPosition + 0.1)
            .OrderBy(c => c.Timestamp)
            .FirstOrDefault();
        if (next == null) return;
        Session.SelectedCue = next;
        SetPlayhead(next.Timestamp);
    }

    // ── Audition with pre-roll ─────────────────────────────────────────────

    private void AuditionCue(OrbitCue? cue)
    {
        if (cue == null) return;
        double preRoll = GridBpm > 0 ? 4.0 * 60.0 / GridBpm : 2.0; // 4 beats before cue
        PlayFrom(Math.Max(0, cue.Timestamp - preRoll));
    }

    private void OnComponentChanged(string _) => RefreshOptionalModelsHint();

    private void OnModelsHintDismissed() => _ = _ui(() => this.RaisePropertyChanged(nameof(ShowOptionalModelsHint)));

    public void RefreshOptionalModelsHint()
    {
        var next = OptionalModelsHintProvider();
        _ = _ui(() => OptionalModelsHintText = next);
    }

    public void Dispose()
    {
        if (_componentManager is not null)
        {
            _componentManager.Changed -= OnComponentChanged;
            _componentManager.ModelsHintDismissed -= OnModelsHintDismissed;
        }
        _vocalCts?.Cancel();
        _lyricsCts?.Cancel();
        _detail.Dispose();
        Session.Dispose();
        if (Stage is not null) Stage.PropertyChanged -= OnStageChanged;
        Stage?.Dispose();
        Transitions?.Dispose();
        _disposables.Dispose();
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reactive;
using ReactiveUI;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;

namespace SLSKDONET.ViewModels;

/// <summary>
/// One track of Cue Forge's Mix view (#911 CM1), working like the Cues view's waveform: a click moves
/// the playhead, holding scrubs, cues and loop edges are dragged on the grid, pads and C play while held.
/// The cues are the deck's <see cref="TrackCueEditorViewModel"/>; the mix point, zoom and scroll belong to
/// the <see cref="MixTransitionViewModel"/> it is made by. The view calls <see cref="Tick"/> while it is shown.
/// </summary>
public sealed class MixDeckViewModel : ReactiveObject, IDisposable
{
    private const int BeatJumpBars = 4; // Cue Forge's default
    private readonly MixTransitionViewModel _mix;

    internal MixDeckViewModel(MixTransitionViewModel mix, TrackCueEditorViewModel editor, bool isOutgoing)
    {
        _mix = mix;
        Editor = editor;
        IsOutgoing = isOutgoing;
        SeekCommand = ReactiveCommand.Create<double>(Seek);
        MoveMixPointCommand = ReactiveCommand.Create<double>(s =>
        {
            Activate();
            if (Lane is { } lane) lane.StartAt(s); else _mix.MoveMixPointExactly(IsOutgoing, s);
        });
        TrackMovedCommand = ReactiveCommand.Create<double>(s => Lane?.MeetAt(s));
        CueClickedCommand = ReactiveCommand.Create<SLSKDONET.Models.OrbitCue>(cue =>
        {
            if (Lane is { } lane) lane.MeetAt(cue.Timestamp); else Session.PrelistenCueCommand.Execute(cue).Subscribe();
        });
        TogglePlayCommand = ReactiveCommand.Create(TogglePlay);
        _mix.PropertyChanged += OnMixChanged;
        _detail = new WaveformDetailLoader(mix.Logger, () => this.RaisePropertyChanged(nameof(Detail)));
    }

    private readonly WaveformDetailLoader _detail;
    /// <summary>This track's sound in fine steps, for when you zoom in.</summary>
    public SLSKDONET.Services.Audio.WaveformDetail? Detail => _detail.Detail;

    public TrackCueEditorViewModel Editor { get; }
    public CueEditorSession Session => Editor.Session;
    public bool IsOutgoing { get; }

    // ── The waveform ──────────────────────────────────────────────────────

    private WaveformAnalysisData? Waveform => IsOutgoing ? _mix.WaveformDataA : _mix.WaveformDataB;
    public byte[]? WaveformLow => Waveform?.LowData;
    public byte[]? WaveformMid => Waveform?.MidData;
    public byte[]? WaveformHigh => Waveform?.HighData;
    public double TrackDuration => IsOutgoing ? _mix.OutgoingDurationSeconds : _mix.IncomingDurationSeconds;
    public IReadOnlyList<VocalSection>? VocalSections => IsOutgoing ? _mix.OutgoingVocalSections : _mix.IncomingVocalSections;

    public double ZoomLevel
    {
        get => Lane?.Zoom ?? (IsOutgoing ? _mix.OutgoingZoomLevel : _mix.IncomingZoomLevel);
        set { if (Lane is { } lane) lane.Zoom = value; else if (IsOutgoing) _mix.OutgoingZoomLevel = value; else _mix.IncomingZoomLevel = value; }
    }

    public double ScrollOffset
    {
        get => Lane?.Scroll ?? (IsOutgoing ? _mix.OutgoingViewOffset : _mix.IncomingViewOffset);
        set { if (Math.Abs(value - ScrollOffset) > 1e-9) { if (Lane is { } lane) lane.Scroll = value; else if (IsOutgoing) _mix.OutgoingViewOffset = value; else _mix.IncomingViewOffset = value; } }
    }

    // ── Beside the open track (Cue Forge V2) ──────────────────────────────

    private IMixLane? _lane;
    /// <summary>Set while this deck stands beside the open track: one time scale, and one place where they meet.</summary>
    internal IMixLane? Lane
    {
        get => _lane;
        set { if (!ReferenceEquals(_lane, value)) { _lane = value; this.RaisePropertyChanged(string.Empty); } }
    }

    public bool IsLinked => Lane != null;
    public double MinZoom => Lane?.MinZoom ?? 1;
    public double MaxZoom => Lane?.MaxZoom ?? 16;
    public double? MeetSeconds => Lane?.MeetSeconds;
    /// <summary>The track was dragged: this moment is on the meeting line now.</summary>
    public ReactiveCommand<double, Unit> TrackMovedCommand { get; }
    /// <summary>A click on a cue: plays it, or beside the open track makes them meet there.</summary>
    public ReactiveCommand<SLSKDONET.Models.OrbitCue, Unit> CueClickedCommand { get; }

    internal void RaiseView()
    {
        foreach (var name in new[] { nameof(ZoomLevel), nameof(ScrollOffset), nameof(MinZoom), nameof(MaxZoom), nameof(MeetSeconds) })
            this.RaisePropertyChanged(name);
    }

    /// <summary>The page's playhead in this track, for what is placed "at the playhead" here.</summary>
    internal void ShowPlayhead(double seconds)
    {
        _placed = true;
        if (Math.Abs(Editor.LastAuditionSeconds - seconds) > 1e-6) Place(seconds);
    }

    public string MixPointLabel => IsLinked ? "Mix starts" : IsOutgoing ? "Mix out" : "Mix in";
    public double? MixPointSeconds => _mix.HasLoadedPair ? MixPoint : null;
    public double MixRegionEndSeconds => IsOutgoing ? _mix.OutgoingRegionEndSeconds : _mix.IncomingRegionEndSeconds;
    public SLSKDONET.Engine.Transitions.HoldLoopSpan? MixLoop => IsOutgoing ? _mix.LoopSpan : null;
    private double MixPoint => IsOutgoing ? _mix.EffectiveSourceTriggerSeconds : _mix.TargetTriggerSeconds;

    /// <summary>The mix point handle was dropped, already snapped by the waveform.</summary>
    public ReactiveCommand<double, Unit> MoveMixPointCommand { get; }

    // ── Playhead ──────────────────────────────────────────────────────────

    private bool _scrubbing, _resumeAfterScrub;
    private bool _placed;                 // the user put the playhead somewhere on this pair
    private double? _heard;               // last position heard, so a stop leaves the playhead there
    private double _startedAt;            // where the last playback was asked to start…
    private DateTime _startedUtc;         // …and when: the player needs a moment to get there

    private bool PlayerPlays => ((ICueAudition)Editor).IsPlaying;
    private double? Preview => IsOutgoing ? _mix.PreviewPlayheadOutgoingSeconds : _mix.PreviewPlayheadIncomingSeconds;
    private bool Starting => (DateTime.UtcNow - _startedUtc).TotalMilliseconds < 700;

    /// <summary>This track is being played on its own.</summary>
    public bool IsPlaying => PlayerPlays || Starting;

    /// <summary>The playhead: this track's own playback, the transition preview, the player's mix, or where it was put.</summary>
    public double PlayPosition
    {
        get
        {
            if (_scrubbing) return Editor.LastAuditionSeconds;
            if (IsPlaying) return PlayerPlays && !(Starting && Math.Abs(Editor.ListenSeconds - _startedAt) > 1) ? Editor.ListenSeconds : _startedAt;
            if (_mix.IsPlaying && Preview is { } preview) return preview;
            if (!_placed && (IsOutgoing ? _mix.LiveOutgoingSeconds : _mix.LiveIncomingSeconds) is { } live) return live;
            return Editor.LastAuditionSeconds;
        }
    }

    /// <summary>Where the app's player is in this track, also when paused there; null on another track.
    /// Its own line: placing the playhead or listening here doesn't move it, nor the other way round.</summary>
    public double? PlayerSeconds => IsOutgoing ? _mix.PlayerOutgoingSeconds : _mix.PlayerIncomingSeconds;
    public bool IsPlayerPlaying => _mix.IsPlayerPlaying;

    public ReactiveCommand<double, Unit> SeekCommand { get; }
    public ReactiveCommand<Unit, Unit> TogglePlayCommand { get; }

    private bool _followPlayhead = true;
    /// <summary>The view turns the page when playback runs out of it (F).</summary>
    public bool FollowPlayhead
    {
        get => Lane?.FollowsPlayhead ?? _followPlayhead;
        set
        {
            _follower.Reset();
            if (Lane is { } lane) lane.FollowsPlayhead = value; else _followPlayhead = value;
            this.RaisePropertyChanged();
        }
    }
    private readonly PlayheadFollower _follower = new();

    /// <summary>Moves the playhead. A playing track goes on from there once the mouse is released.</summary>
    public void Seek(double seconds)
    {
        Activate();
        _placed = true;
        Place(seconds);
        if (!_scrubbing && PlayerPlays) PlayFrom(Editor.LastAuditionSeconds);
    }

    private void Place(double seconds)
    {
        _follower.Reset();
        _heard = null;
        Editor.LastAuditionSeconds = Math.Clamp(seconds, 0, Math.Max(0, TrackDuration));
        RaisePlayhead();
    }

    public void SetScrubbing(bool scrubbing)
    {
        if (_scrubbing == scrubbing) return;
        if (scrubbing) _resumeAfterScrub = IsPlaying;
        _scrubbing = scrubbing;
        if (!scrubbing && _resumeAfterScrub) PlayFrom(Editor.LastAuditionSeconds);
        RaisePlayhead();
    }

    public void PlayFrom(double seconds)
    {
        Activate();
        _placed = true;
        Editor.Audition(Math.Clamp(seconds, 0, Math.Max(0, TrackDuration)));
    }

    /// <summary>Stops this track; the playhead stays where it was heard. False when it wasn't playing.</summary>
    public bool Stop()
    {
        if (!IsPlaying) return false;
        double at = PlayPosition;
        _startedUtc = default;
        Session.StopPrelisten();
        Editor.EndAudition();
        Place(at);
        return true;
    }

    private void TogglePlay() { if (!Stop()) PlayFrom(PlayPosition); }

    private void OnAuditioned(object? sender, EventArgs e)
    {
        _placed = true;
        _heard = null;
        (_startedAt, _startedUtc) = (Editor.LastAuditionSeconds, DateTime.UtcNow);
        RaisePlayhead();
    }

    private bool _shownPlaying;
    private double _shownPosition = -1;
    private bool _onOverlay;
    private double? _livePageFrom;

    /// <summary>The view's timer: playhead, following, and remembering where playback stopped.</summary>
    public void Tick()
    {
        if (PlayerPlays && !Starting) _heard = Editor.ListenSeconds;
        else if (!IsPlaying && !_scrubbing && _heard is { } heard) Place(heard);
        double at = PlayPosition;
        bool previewed = _mix.IsPlaying && Lane is not { LeadsTest: true } && Preview is { } p && p >= 0 && p <= TrackDuration;
        if (FollowPlayhead && !_scrubbing && (IsPlaying || previewed) && TrackDuration > 0)
            ScrollOffset = _follower.Follow(at / TrackDuration, ScrollOffset, ZoomLevel, IsLinked);
        else
        {
            _follower.Reset();
            FollowPlayer();
        }
        if (IsPlaying != _shownPlaying || Math.Abs(at - _shownPosition) > 1e-6) RaisePlayhead();
        // Listening here shows on the overlay too, and once more when it stops.
        if (IsPlaying || _onOverlay) _mix.RaiseOverlayPlayhead();
        _onOverlay = IsPlaying;
    }

    /// <summary>The player's line runs out of the view: turn the page with it. Not when you looked elsewhere
    /// first, and not once you put the playhead somewhere: then the view is yours.</summary>
    private void FollowPlayer()
    {
        double? now = FollowPlayhead && !_scrubbing && !_placed && IsPlayerPlaying && TrackDuration > 0 ? PlayerSeconds / TrackDuration : null;
        if (now is { } to && _livePageFrom is { } from && InView(from) && !InView(to))
            ScrollOffset = IsLinked ? CueForgeGrid.FollowLinkedScroll(to, ScrollOffset, ZoomLevel) : CueForgeGrid.FollowScroll(to, ScrollOffset, ZoomLevel);
        _livePageFrom = now;
    }

    private bool InView(double fraction) => fraction >= ScrollOffset && fraction <= ScrollOffset + 1 / ZoomLevel;

    private void RaisePlayhead()
    {
        _shownPosition = PlayPosition;
        this.RaisePropertyChanged(nameof(PlayPosition));
        if (_shownPlaying == IsPlaying) return;
        _shownPlaying = IsPlaying;
        this.RaisePropertyChanged(nameof(IsPlaying));
    }

    // ── Playing while a key is held (C and the pads, as on a CDJ) ─────────

    private double _cuePoint;
    private object? _heldKey;
    private double? _returnTo;

    /// <summary>C: plays from the cue point while held. Away from it, the first press moves the cue point here.</summary>
    public void HoldCue(object key)
    {
        if (!Hold(key)) return;
        if (IsPlaying) { Stop(); Seek(_cuePoint); return; }
        if (Math.Abs(PlayPosition - _cuePoint) > 0.05)
        {
            _cuePoint = Session.SnapTime(PlayPosition);
            Seek(_cuePoint);
            return;
        }
        _returnTo = _cuePoint;
        PlayFrom(_cuePoint);
    }

    /// <summary>1–8: a set pad plays while held, or jumps there during playback; an empty one sets a cue at the playhead.</summary>
    public void HoldPad(object key, HotCuePadInfo pad)
    {
        if (!Hold(key)) return;
        if (pad.Cue is { } cue && !IsPlaying && Session.Cues.Contains(cue))
        {
            Session.SelectedCue = cue;
            _returnTo = cue.Timestamp;
            PlayFrom(cue.Timestamp);
            return;
        }
        Session.TriggerPadCommand.Execute(pad).Subscribe();
    }

    // A held key repeats; only its first press counts.
    private bool Hold(object key)
    {
        if (Equals(_heldKey, key)) return false;
        Release(_heldKey);
        _heldKey = key;
        return true;
    }

    /// <summary>The key was let go: what it played stops, and the playhead goes back to the cue.</summary>
    public bool Release(object? key)
    {
        if (key is null || !Equals(_heldKey, key)) return false;
        _heldKey = null;
        if (_returnTo is not { } back) return true;
        _returnTo = null;
        Stop();
        Place(back);
        return true;
    }

    // ── Stepping ──────────────────────────────────────────────────────────

    public void StepCue(int direction)
    {
        double at = PlayPosition;
        var points = Session.Cues.Where(c => !c.IsLoop);
        var cue = direction > 0
            ? points.Where(c => c.Timestamp > at + 0.1).MinBy(c => c.Timestamp)
            : points.Where(c => c.Timestamp < at - 0.1).MaxBy(c => c.Timestamp);
        if (cue == null) return;
        Session.SelectedCue = cue;
        SeekIntoView(cue.Timestamp);
    }

    public void StepVocal(int direction)
    {
        double at = PlayPosition;
        var starts = VocalSections is { Count: > 0 } s ? VocalActivity.Parts(s, Session.Bpm).Select(p => p.Start).ToList() : new List<double>();
        double? to = direction > 0
            ? starts.Where(t => t > at + 0.1).Cast<double?>().FirstOrDefault()
            : starts.Where(t => t < at - 1).Cast<double?>().LastOrDefault();
        if (to is { } t2) SeekIntoView(t2);
        else _mix.StatusMessage = starts.Count == 0 ? "No vocals measured in this track" : direction > 0 ? "No more vocals after the playhead" : "No vocals before the playhead";
    }

    public void BeatJump(int direction)
    {
        if (Session.Bpm > 0) SeekIntoView(PlayPosition + direction * BeatJumpBars * 240.0 / Session.Bpm);
    }

    private void SeekIntoView(double seconds)
    {
        Seek(seconds);
        if (TrackDuration <= 0) return;
        double at = Editor.LastAuditionSeconds / TrackDuration;
        if (at < ScrollOffset || at > ScrollOffset + 1 / ZoomLevel) ScrollOffset = CueForgeGrid.CenterOn(at, ZoomLevel);
    }

    /// <summary>Zooms around the playhead when it is in view, else around the middle.</summary>
    public void Zoom(double factor)
    {
        double old = ZoomLevel, scroll = ScrollOffset;
        double anchor = TrackDuration > 0 ? (PlayPosition / TrackDuration - scroll) * old : 0.5;
        ZoomLevel = old * factor;
        ScrollOffset = CueForgeGrid.ZoomAround(scroll, old, ZoomLevel, anchor is >= 0 and <= 1 ? anchor : 0.5);
    }

    /// <summary>Opens the cue tools with the name ready to type over.</summary>
    public void Rename(OrbitCue cue)
    {
        Activate();
        _mix.IsCueEditMode = true;
        Session.RequestRename(cue);
    }

    // ── Which track the keys act on ───────────────────────────────────────

    /// <summary>The track last touched: shortcuts act on it.</summary>
    public bool IsActive => ReferenceEquals(_mix.ActiveDeck, this);

    public void Activate() => _mix.ActivateDeck(this);
    internal void RaiseIsActive() => this.RaisePropertyChanged(nameof(IsActive));

    // ── Wiring ────────────────────────────────────────────────────────────

    /// <summary>A new pair: the playhead waits at the mix point.</summary>
    internal void OnPairLoaded()
    {
        _heldKey = null;
        _returnTo = null;
        _startedUtc = default;
        _scrubbing = _placed = false;
        Editor.Auditioned -= OnAuditioned;
        Editor.Auditioned += OnAuditioned;
        _cuePoint = MixPoint;
        Place(MixPoint);
        this.RaisePropertyChanged(string.Empty);
    }

    private void OnMixChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MixTransitionViewModel.WaveformDataA) when IsOutgoing:
            case nameof(MixTransitionViewModel.WaveformDataB) when !IsOutgoing:
            case nameof(MixTransitionViewModel.OutgoingDurationSeconds) when IsOutgoing:
            case nameof(MixTransitionViewModel.IncomingDurationSeconds) when !IsOutgoing:
                foreach (var name in new[] { nameof(WaveformLow), nameof(WaveformMid), nameof(WaveformHigh), nameof(TrackDuration) })
                    this.RaisePropertyChanged(name);
                _ = _detail.ShowAsync((IsOutgoing ? _mix.OutgoingTrack : _mix.IncomingTrack)?.Model.ResolvedFilePath);
                break;
            case nameof(MixTransitionViewModel.OutgoingRegionEndSeconds) when IsOutgoing:
            case nameof(MixTransitionViewModel.IncomingRegionEndSeconds) when !IsOutgoing:
                this.RaisePropertyChanged(nameof(MixPointSeconds));
                this.RaisePropertyChanged(nameof(MixRegionEndSeconds));
                this.RaisePropertyChanged(nameof(MixLoop));
                if (!_placed && !IsPlaying) Place(MixPoint);
                break;
            case nameof(MixTransitionViewModel.OutgoingZoomLevel) when IsOutgoing:
            case nameof(MixTransitionViewModel.IncomingZoomLevel) when !IsOutgoing:
                this.RaisePropertyChanged(nameof(ZoomLevel));
                break;
            case nameof(MixTransitionViewModel.OutgoingViewOffset) when IsOutgoing:
            case nameof(MixTransitionViewModel.IncomingViewOffset) when !IsOutgoing:
                this.RaisePropertyChanged(nameof(ScrollOffset));
                break;
            case nameof(MixTransitionViewModel.OutgoingVocalSections) when IsOutgoing:
            case nameof(MixTransitionViewModel.IncomingVocalSections) when !IsOutgoing:
                this.RaisePropertyChanged(nameof(VocalSections));
                break;
            case nameof(MixTransitionViewModel.OverlayPlayerSeconds):
                this.RaisePropertyChanged(nameof(PlayerSeconds));
                this.RaisePropertyChanged(nameof(IsPlayerPlaying));
                break;
            case nameof(MixTransitionViewModel.OverlayPlayheadSeconds):
                RaisePlayhead();
                break;
        }
    }

    public void Dispose()
    {
        _mix.PropertyChanged -= OnMixChanged;
        _detail.Dispose();
        Editor.Auditioned -= OnAuditioned;
    }
}

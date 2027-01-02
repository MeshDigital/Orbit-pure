using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Models;

namespace SLSKDONET.ViewModels;

/// <summary>
/// One cue on a deck's cue rail in the transition editor. Every cue of the track is listed (hot
/// cues, memory cues, loops, section markers), not just the mix cues the waveform filter shows,
/// so any cue is one click away: mix here, play from here, or edit it in Cue Forge.
/// </summary>
public sealed class DeckCueItem : ReactiveObject
{
    public DeckCueItem(OrbitCue cue, bool isOutgoing, MixTransitionViewModel owner)
    {
        Cue = cue;
        IsOutgoing = isOutgoing;
        ClickCommand = ReactiveCommand.Create(() => owner.ClickDeckCue(isOutgoing, cue));
        MixHereCommand = ReactiveCommand.Create(() => owner.SetMixPointOnCue(isOutgoing, cue));
        EditInCueForgeCommand = ReactiveCommand.CreateFromTask(() => owner.EditDeckCueInCueForgeAsync(isOutgoing, cue));
    }

    public OrbitCue Cue { get; }
    public bool IsOutgoing { get; }

    public string Name => string.IsNullOrWhiteSpace(Cue.Name) ? Cue.KindDisplay : Cue.Name;
    public string TimeDisplay => Cue.TimestampDisplay;
    public string Color => Cue.Color;

    /// <summary>"Hot A", "Memory", "Loop", "Section" or "Mix" — what kind of cue this is.</summary>
    public string KindDisplay =>
        Cue.IsLoop ? "Loop"
        : Cue.IsSectionMarker ? "Section"
        : Cue.HasSlot && Cue.SlotIndex <= 7 ? $"Hot {Cue.SlotLabel}"
        : Cue.IsMixPoint ? "Mix"
        : "Memory";

    public string MixHereLabel => IsOutgoing ? "Mix out here" : "Mix in here";

    public string Tip => $"{Name} · {KindDisplay} · {TimeDisplay}\nClick to play from here. Right-click to {MixHereLabel.ToLowerInvariant()}.";

    private bool _isCurrentMixPoint;
    /// <summary>The deck's mix point sits on this cue.</summary>
    public bool IsCurrentMixPoint
    {
        get => _isCurrentMixPoint;
        set => this.RaiseAndSetIfChanged(ref _isCurrentMixPoint, value);
    }

    /// <summary>Plain click: same as clicking the cue's flag (select it and play from it).</summary>
    public ReactiveCommand<Unit, Unit> ClickCommand { get; }
    public ReactiveCommand<Unit, Unit> MixHereCommand { get; }
    public ReactiveCommand<Unit, Unit> EditInCueForgeCommand { get; }
}

/// <summary>Deck controls of the transition editor: per-deck zoom, the draggable mix-out / mix-in
/// markers (snapped to a cue or the beat), the all-cues rails and "Edit in Cue Forge" at a cue.</summary>
public partial class MixTransitionViewModel
{
    private const double ZoomStep = 1.5;

    /// <summary>
    /// Where Cue Forge's "← Back to …" link returns to when a track of this pair is opened there.
    /// Flow Builder sets this (back to the same playlist and transition); when null the Library
    /// Mix sidepanel's round trip is used.
    /// </summary>
    public Func<CueForgeReturnPoint?>? CueForgeReturnFactory { get; set; }

    private IReadOnlyList<DeckCueItem> _outgoingCueRail = Array.Empty<DeckCueItem>();
    /// <summary>Every cue of the outgoing track, in time order (regardless of the waveform's cue filter).</summary>
    public IReadOnlyList<DeckCueItem> OutgoingCueRail { get => _outgoingCueRail; private set => this.RaiseAndSetIfChanged(ref _outgoingCueRail, value); }

    private IReadOnlyList<DeckCueItem> _incomingCueRail = Array.Empty<DeckCueItem>();
    public IReadOnlyList<DeckCueItem> IncomingCueRail { get => _incomingCueRail; private set => this.RaiseAndSetIfChanged(ref _incomingCueRail, value); }

    private IReadOnlyList<OrbitCue> _outgoingPickableCues = Array.Empty<OrbitCue>();
    /// <summary>The mix-out picker's choices: every non-loop cue of the outgoing track.</summary>
    public IReadOnlyList<OrbitCue> OutgoingPickableCues { get => _outgoingPickableCues; private set => this.RaiseAndSetIfChanged(ref _outgoingPickableCues, value); }

    private IReadOnlyList<OrbitCue> _incomingPickableCues = Array.Empty<OrbitCue>();
    public IReadOnlyList<OrbitCue> IncomingPickableCues { get => _incomingPickableCues; private set => this.RaiseAndSetIfChanged(ref _incomingPickableCues, value); }

    public bool OutgoingHasCues => _outgoingCueRail.Count > 0;
    public bool IncomingHasCues => _incomingCueRail.Count > 0;

    public ReactiveCommand<Unit, Unit> ZoomOutgoingInCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> ZoomOutgoingOutCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> ZoomIncomingInCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> ZoomIncomingOutCommand { get; private set; } = null!;
    /// <summary>Re-centers the outgoing deck on its mix-out (drops a manual pan).</summary>
    public ReactiveCommand<Unit, Unit> CenterOutgoingOnMixPointCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> CenterIncomingOnMixPointCommand { get; private set; } = null!;
    /// <summary>Waveform marker drag / right-click "Mix out here": seconds in A, snapped (cue, else beat).</summary>
    public ReactiveCommand<double, Unit> SetMixOutAtCommand { get; private set; } = null!;
    public ReactiveCommand<double, Unit> SetMixInAtCommand { get; private set; } = null!;
    /// <summary>Waveform right-click on a cue → "Edit in Cue Forge" (the cue's seconds).</summary>
    public ReactiveCommand<double, Unit> EditOutgoingInCueForgeAtCommand { get; private set; } = null!;
    public ReactiveCommand<double, Unit> EditIncomingInCueForgeAtCommand { get; private set; } = null!;
    /// <summary>Measures vocal sections for the outgoing / incoming deck track on demand (#690).</summary>
    public ReactiveCommand<Unit, Unit> MeasureOutgoingVocalsCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> MeasureIncomingVocalsCommand { get; private set; } = null!;

    private bool _isMeasuringOutgoingVocals;
    public bool IsMeasuringOutgoingVocals
    {
        get => _isMeasuringOutgoingVocals;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isMeasuringOutgoingVocals, value);
            this.RaisePropertyChanged(nameof(CanMeasureOutgoingVocals));
        }
    }

    private bool _isMeasuringIncomingVocals;
    public bool IsMeasuringIncomingVocals
    {
        get => _isMeasuringIncomingVocals;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isMeasuringIncomingVocals, value);
            this.RaisePropertyChanged(nameof(CanMeasureIncomingVocals));
        }
    }

    private SLSKDONET.Services.AudioAnalysis.IVocalActivityService? VocalService =>
        _serviceProvider?.GetService(typeof(SLSKDONET.Services.AudioAnalysis.IVocalActivityService)) as SLSKDONET.Services.AudioAnalysis.IVocalActivityService;

    public bool CanMeasureOutgoingVocals =>
        !IsMeasuringOutgoingVocals
        && OutgoingVocalSections is null
        && !string.IsNullOrWhiteSpace(OutgoingTrack?.Model?.TrackUniqueHash)
        && VocalService?.IsAvailable == true;

    public bool CanMeasureIncomingVocals =>
        !IsMeasuringIncomingVocals
        && IncomingVocalSections is null
        && !string.IsNullOrWhiteSpace(IncomingTrack?.Model?.TrackUniqueHash)
        && VocalService?.IsAvailable == true;

    private void InitDeckControls()
    {
        ZoomOutgoingInCommand = ReactiveCommand.Create(() => { OutgoingZoomLevel *= ZoomStep; });
        ZoomOutgoingOutCommand = ReactiveCommand.Create(() => { OutgoingZoomLevel /= ZoomStep; });
        ZoomIncomingInCommand = ReactiveCommand.Create(() => { IncomingZoomLevel *= ZoomStep; });
        ZoomIncomingOutCommand = ReactiveCommand.Create(() => { IncomingZoomLevel /= ZoomStep; });
        CenterOutgoingOnMixPointCommand = ReactiveCommand.Create(() =>
        {
            _outgoingManualOffset = null;
            this.RaisePropertyChanged(nameof(OutgoingViewOffset));
        });
        CenterIncomingOnMixPointCommand = ReactiveCommand.Create(() =>
        {
            _incomingManualOffset = null;
            this.RaisePropertyChanged(nameof(IncomingViewOffset));
        });
        SetMixOutAtCommand = ReactiveCommand.Create<double>(s => SetMixPointAt(isOutgoing: true, s));
        SetMixInAtCommand = ReactiveCommand.Create<double>(s => SetMixPointAt(isOutgoing: false, s));
        EditOutgoingInCueForgeAtCommand = ReactiveCommand.CreateFromTask<double>(s => OpenTrackInCueForgeAsync(OutgoingTrack, focusSeconds: s));
        EditIncomingInCueForgeAtCommand = ReactiveCommand.CreateFromTask<double>(s => OpenTrackInCueForgeAsync(IncomingTrack, focusSeconds: s));
        MeasureOutgoingVocalsCommand = ReactiveCommand.CreateFromTask(() => MeasureDeckVocalsAsync(isOutgoing: true));
        MeasureIncomingVocalsCommand = ReactiveCommand.CreateFromTask(() => MeasureDeckVocalsAsync(isOutgoing: false));

        // The rails' "this is the mix point" highlight follows every mix-point change.
        this.WhenAnyValue(x => x.SourceTriggerSeconds, x => x.NudgeSeconds).Subscribe(_ => MarkRailMixPoints(_outgoingCueRail, EffectiveSourceTriggerSeconds));
        this.WhenAnyValue(x => x.TargetTriggerSeconds).Subscribe(_ => MarkRailMixPoints(_incomingCueRail, TargetTriggerSeconds));
    }

    internal async System.Threading.Tasks.Task MeasureDeckVocalsAsync(bool isOutgoing)
    {
        var track = isOutgoing ? OutgoingTrack : IncomingTrack;
        var hash = track?.Model?.TrackUniqueHash;
        var vocalService = VocalService;
        if (string.IsNullOrWhiteSpace(hash) || vocalService is not { IsAvailable: true }) return;
        if (isOutgoing ? IsMeasuringOutgoingVocals : IsMeasuringIncomingVocals) return;

        if (isOutgoing) IsMeasuringOutgoingVocals = true;
        else IsMeasuringIncomingVocals = true;

        try
        {
            await vocalService.EnsureVocalDataAsync(new[] { hash });
            if (_serviceProvider?.GetService(typeof(SLSKDONET.Services.Transitions.TransitionPlanService)) is SLSKDONET.Services.Transitions.TransitionPlanService planService)
            {
                var updated = await planService.LoadStructureAsync(hash);
                var currentHash = (isOutgoing ? OutgoingTrack : IncomingTrack)?.Model?.TrackUniqueHash;
                if (string.Equals(currentHash, hash, StringComparison.Ordinal))
                {
                    if (isOutgoing) _outStructure = updated;
                    else _inStructure = updated;
                    ApplyStructureToDecks();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MixTransitionVM] Measuring vocals failed for {Hash}", hash);
        }
        finally
        {
            if (isOutgoing) IsMeasuringOutgoingVocals = false;
            else IsMeasuringIncomingVocals = false;
        }
    }

    // ── Cue Forge's Mix view: two waveforms that work like the Cues view's (#911 CM1) ─────

    public MixDeckViewModel OutgoingDeck { get; private set; } = null!;
    public MixDeckViewModel IncomingDeck { get; private set; } = null!;

    /// <summary>The track last touched; the shortcuts act on it.</summary>
    public MixDeckViewModel ActiveDeck => ReferenceEquals(ActiveEditor, IncomingEditor) ? IncomingDeck : OutgoingDeck;

    internal void ActivateDeck(MixDeckViewModel deck) => ActiveEditor = deck.Editor;

    public string ZoomInTip => IsInCueForge ? "Zoom in (this deck), or use the mouse wheel over the waveform"
        : "Zoom in (this deck). Ctrl+wheel over the waveform zooms too.";

    /// <summary>A mix point that moves within the view leaves the view alone in Cue Forge, so nothing jumps
    /// under the mouse; elsewhere, or out of view, the deck centers on it (null).</summary>
    private double? KeptView(double view, double zoom, double mixPoint, double duration)
    {
        if (!IsInCueForge || duration <= 0) return null;
        double at = mixPoint / duration;
        return at >= view && at <= view + 1 / zoom ? view : null;
    }

    private void ShowDecksAtMixPoints()
    {
        if (!IsInCueForge) return;
        _outgoingManualOffset = _incomingManualOffset = null;
        ActiveEditor = OutgoingEditor;
        OutgoingDeck.OnPairLoaded();
        IncomingDeck.OnPairLoaded();
    }

    /// <summary>The mix-point handle's drop: the waveform already snapped it.</summary>
    internal void MoveMixPointExactly(bool isOutgoing, double seconds)
    {
        if (!HasLoadedPair) return;
        seconds = Math.Clamp(seconds, 0, isOutgoing ? OutgoingDurationSeconds : IncomingDurationSeconds);
        if (Math.Abs(seconds - (isOutgoing ? EffectiveSourceTriggerSeconds : TargetTriggerSeconds)) < 1e-6) return;
        RecordMixPointUndo();
        MoveMixPoint(isOutgoing, seconds);
        MatchLengthToMixPoints();
        StatusMessage = $"{(isOutgoing ? "Mix-out" : "Mix-in")} at {FormatTimestamp(seconds)} · Ctrl+Z to undo";
    }

    // Undo steps of the mix point (null) and of both cue sessions, oldest first.
    private readonly List<CueEditorSession?> _undoOrder = new();

    private void TrackUndoOrder(TrackCueEditorViewModel editor)
    {
        // What a cue edit did (it may also have cleared the automatic cues) is told where it happened:
        // under the decks, or in the cue strip when that is open.
        editor.Session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CueEditorSession.StatusText) && IsInCueForge && !IsCueEditMode && editor.Session.StatusText is { Length: > 0 } text)
                StatusMessage = text;
        };
        TrackUndoOrder(editor.Session);
    }

    private Action TrackUndoOrder(CueEditorSession session)
    {
        int depth = session.UndoDepth;
        void OnDepth(int now)
        {
            for (; depth < now; depth++) _undoOrder.Add(session);
            for (; depth > now; depth--)
                if (_undoOrder.LastIndexOf(session) is var i and >= 0) _undoOrder.RemoveAt(i);
        }
        session.UndoDepthChanged += OnDepth;
        return () => { session.UndoDepthChanged -= OnDepth; _undoOrder.RemoveAll(s => ReferenceEquals(s, session)); };
    }

    // ── Cue Forge V2: the open track's cues and grid are edited on the page itself ────────

    /// <summary>Shown on Cue Forge V2's stage.</summary>
    public bool InStage { get; internal set; }

    /// <summary>Decides what a moved cue does to the mix; true when it was handled.</summary>
    internal Func<bool, double, double, bool>? CueMoveFollower { get; set; }

    private CueEditorSession? _hostSession;
    private Action? _releaseHostUndo;

    /// <summary>Puts the page's own cue edits in the same undo order.</summary>
    internal void TrackHostUndo(CueEditorSession? session)
    {
        if (ReferenceEquals(_hostSession, session)) return;
        _releaseHostUndo?.Invoke();
        _releaseHostUndo = session == null ? null : TrackUndoOrder(session);
        _hostSession = session;
    }

    /// <summary>The page corrected this track's grid.</summary>
    internal void SetDeckGrid(bool isOutgoing, double bpm, double downbeat)
    {
        var session = (isOutgoing ? OutgoingEditor : IncomingEditor).Session;
        if (bpm <= 0 || (Math.Abs(session.Bpm - bpm) < 1e-6 && Math.Abs(session.GridOffset - downbeat) < 1e-6)) return;
        session.UpdateGrid(downbeat, bpm);
        if (isOutgoing) OutgoingBpm = bpm; else IncomingBpm = bpm;
        RefreshOverlay();
    }

    /// <summary>Both mix points at once, as one undo step.</summary>
    internal void SetMixPoints(double source, double target, bool undoable)
    {
        if (!HasLoadedPair || (Math.Abs(source - EffectiveSourceTriggerSeconds) < 1e-6 && Math.Abs(target - TargetTriggerSeconds) < 1e-6)) return;
        if (undoable) RecordMixPointUndo();
        MoveMixPoint(isOutgoing: true, source);
        MoveMixPoint(isOutgoing: false, target);
        if (undoable) MatchLengthToMixPoints();
    }

    /// <summary>Undoes whatever was done last: a cue edit on either track, or a mix-point change.</summary>
    public bool UndoLastEdit()
    {
        while (_undoOrder.Count > 0)
        {
            var last = _undoOrder[^1];
            int count = _undoOrder.Count;
            if (last == null)
            {
                _undoOrder.RemoveAt(count - 1);
                if (!CanUndoMixPoint) continue; // dropped from the bounded history
                UndoMixPoint();
                return true;
            }
            if (!ReferenceEquals(last, _hostSession)) ActiveEditor = ReferenceEquals(last, IncomingEditor.Session) ? IncomingEditor : OutgoingEditor;
            if (last.CanUndo) { last.UndoCommand.Execute().Subscribe(); return true; }
            _undoOrder.RemoveAt(count - 1);
        }
        if (!CanUndoMixPoint) return false;
        UndoMixPoint();
        return true;
    }

    /// <summary>Rebuilds both rails and pickers from the decks' cue sessions (every cue edit).</summary>
    private void RefreshCueRails()
    {
        OutgoingCueRail = BuildRail(OutgoingEditor.Session.Cues, isOutgoing: true);
        IncomingCueRail = BuildRail(IncomingEditor.Session.Cues, isOutgoing: false);
        OutgoingPickableCues = OutgoingEditor.Session.Cues.Where(c => !c.IsLoop).OrderBy(c => c.Timestamp).ToList();
        IncomingPickableCues = IncomingEditor.Session.Cues.Where(c => !c.IsLoop).OrderBy(c => c.Timestamp).ToList();
        MarkRailMixPoints(_outgoingCueRail, EffectiveSourceTriggerSeconds);
        MarkRailMixPoints(_incomingCueRail, TargetTriggerSeconds);
        // The pickers' item lists were just replaced, which clears a ComboBox's selection: say
        // again which cue each mix point sits on, or the header shows "between cues" while the
        // mix point is on a cue (2026-11-28 test-drive).
        this.RaisePropertyChanged(nameof(OutgoingMixCue));
        this.RaisePropertyChanged(nameof(IncomingMixCue));
        // ...and again once the ComboBoxes have processed their new item lists: they clear their
        // selection after this point without writing back, so the synchronous raise above is lost.
        RestatePickerSelection(nameof(OutgoingMixCue));
        RestatePickerSelection(nameof(IncomingMixCue));
        this.RaisePropertyChanged(nameof(OutgoingHasCues));
        this.RaisePropertyChanged(nameof(IncomingHasCues));
    }

    private IReadOnlyList<DeckCueItem> BuildRail(IEnumerable<OrbitCue> cues, bool isOutgoing) =>
        cues.OrderBy(c => c.Timestamp).Select(c => new DeckCueItem(c, isOutgoing, this)).ToList();

    private static void MarkRailMixPoints(IReadOnlyList<DeckCueItem>? rail, double mixPoint)
    {
        if (rail == null) return;
        foreach (var item in rail)
            item.IsCurrentMixPoint = !item.Cue.IsLoop && Math.Abs(item.Cue.Timestamp - mixPoint) < 0.05;
    }

    /// <summary>
    /// Snaps a hand-placed mix point: onto a cue when it is (already) exactly on one — the waveform
    /// snaps a marker dropped near a cue flag onto it — otherwise onto the nearest beat of the
    /// deck's grid, so a dragged mix point stays phrase-countable. Unknown BPM: left as is.
    /// </summary>
    internal static double SnapMixPoint(double seconds, IEnumerable<OrbitCue> cues, double bpm, double gridOffset, double duration)
    {
        var onCue = cues.FirstOrDefault(c => !c.IsLoop && Math.Abs(c.Timestamp - seconds) < 0.001);
        double snapped = onCue != null ? onCue.Timestamp
            : bpm > 0 ? CueForgeGrid.Snap(seconds, bpm, gridOffset, 1)
            : seconds;
        return duration > 0 ? Math.Clamp(snapped, 0, duration) : Math.Max(0, snapped);
    }

    /// <summary>Drag of a deck's mix marker or its right-click "Mix out/in here". Undoable.</summary>
    internal void SetMixPointAt(bool isOutgoing, double seconds)
    {
        if (!HasLoadedPair) return;
        var deck = isOutgoing ? OutgoingEditor : IncomingEditor;
        double bpm = deck.Session.Bpm > 0 ? deck.Session.Bpm : (isOutgoing ? OutgoingBpm : IncomingBpm);
        double duration = isOutgoing ? OutgoingDurationSeconds : IncomingDurationSeconds;
        double target = SnapMixPoint(seconds, deck.Session.Cues, bpm, deck.Session.GridOffset, duration);
        double current = isOutgoing ? EffectiveSourceTriggerSeconds : TargetTriggerSeconds;
        if (Math.Abs(target - current) < 1e-6) return;

        RecordMixPointUndo();
        if (isOutgoing)
        {
            _nudgeSeconds = 0;
            this.RaisePropertyChanged(nameof(NudgeSeconds));
            SourceTriggerSeconds = target;
        }
        else TargetTriggerSeconds = target;
        MatchLengthToMixPoints();

        var cue = deck.Session.Cues.FirstOrDefault(c => !c.IsLoop && Math.Abs(c.Timestamp - target) < 0.001);
        string where = cue != null ? $"on {cue.Name}" : bpm > 0 ? "on the beat" : string.Empty;
        StatusMessage = $"{(isOutgoing ? "Mix-out" : "Mix-in")} at {FormatTimestamp(target)} {where} · Ctrl+Z to undo".Replace("  ", " ");
    }

    /// <summary>Rail menu "Mix out/in here": the mix point goes exactly on the cue (no playback).</summary>
    internal void SetMixPointOnCue(bool isOutgoing, OrbitCue cue)
    {
        if (!HasLoadedPair) return;
        double current = isOutgoing ? EffectiveSourceTriggerSeconds : TargetTriggerSeconds;
        if (Math.Abs(cue.Timestamp - current) < 1e-6) return;
        RecordMixPointUndo();
        if (isOutgoing)
        {
            _nudgeSeconds = 0;
            this.RaisePropertyChanged(nameof(NudgeSeconds));
            SourceTriggerSeconds = cue.Timestamp;
        }
        else TargetTriggerSeconds = cue.Timestamp;
        MatchLengthToMixPoints();
        StatusMessage = $"{(isOutgoing ? "Mix-out" : "Mix-in")} on {cue.Name} ({FormatTimestamp(cue.Timestamp)}) · Ctrl+Z to undo";
    }

    internal void ClickDeckCue(bool isOutgoing, OrbitCue cue) =>
        OnCueClicked(isOutgoing ? OutgoingEditor : IncomingEditor, cue);

    internal System.Threading.Tasks.Task EditDeckCueInCueForgeAsync(bool isOutgoing, OrbitCue cue) =>
        OpenTrackInCueForgeAsync(isOutgoing ? OutgoingTrack : IncomingTrack, focusSeconds: cue.Timestamp);
}

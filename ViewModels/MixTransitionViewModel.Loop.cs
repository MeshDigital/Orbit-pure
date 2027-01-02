using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using ReactiveUI;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models;
using SLSKDONET.Services.Transitions;

namespace SLSKDONET.ViewModels;

/// <summary>A place for the loop: none, before the mix, during it, or a saved loop cue.</summary>
public sealed record LoopOption(string Label, HoldLoopPlacement? Placement, double? CueStart = null, double? CueEnd = null);

/// <summary>How long the loop holds the track: "+8 bars".</summary>
public sealed record LoopHoldOption(string Label, int Repeats);

/// <summary>The loop that holds the outgoing track (#911 CM3), and what it means for the mixes on both sides.</summary>
public partial class MixTransitionViewModel
{
    private static readonly LoopOption NoLoop = new("No loop", null);
    private static readonly LoopOption LoopBefore = new("Before the mix", HoldLoopPlacement.Before);
    private static readonly LoopOption LoopDuring = new("During the mix", HoldLoopPlacement.During);

    private HoldLoopSettings? _holdLoop;
    /// <summary>The loop as chosen; null without one.</summary>
    public HoldLoopSettings? HoldLoop => _holdLoop;

    /// <summary>The part of the outgoing track that repeats; null without a loop, or when it doesn't fit.</summary>
    public HoldLoopSpan? LoopSpan =>
        _holdLoop?.Resolve(EffectiveSourceTriggerSeconds, TransitionWindowSeconds, ProjectBpm, OutgoingDurationSeconds);

    public double LoopStartSeconds => LoopSpan?.Start ?? 0;
    public double LoopEndSeconds => LoopSpan?.End ?? 0;
    public bool HasLoopRegion => LoopSpan != null;

    /// <summary>Seconds a loop during the mix keeps the outgoing track on longer.</summary>
    private double HeldSeconds => LoopSpan is { } l && l.Start >= EffectiveSourceTriggerSeconds - HoldLoopSpan.Tolerance ? l.Extra : 0;

    /// <summary>The whole mix, with the time a loop during it adds.</summary>
    public double MixSeconds => TransitionWindowSeconds + HeldSeconds;

    private IReadOnlyList<LoopOption> _loopOptions = [NoLoop, LoopBefore, LoopDuring];
    /// <summary>The choices, with the outgoing track's saved loops that lie before or inside the mix.</summary>
    public IReadOnlyList<LoopOption> LoopOptions { get => _loopOptions; private set => this.RaiseAndSetIfChanged(ref _loopOptions, value); }

    public LoopOption? SelectedLoopOption
    {
        get => _holdLoop is not { } l ? NoLoop
            : LoopOptions.FirstOrDefault(o => o.Placement == l.Placement && Same(o.CueStart, l.CueStart) && Same(o.CueEnd, l.CueEnd));
        set
        {
            if (value is null || value == SelectedLoopOption) return; // null: the list is being replaced
            if (value.Placement is not { } placement) { SetLoop(null); return; }
            int bars = value.CueStart is { } start ? CueBars(value.CueEnd!.Value - start) : _holdLoop is { CueStart: null } now ? now.Bars : 4;
            // A loop during the mix can't be longer than the mix.
            if (placement == HoldLoopPlacement.During && value.CueStart is null) bars = Math.Min(bars, Math.Max(1, DurationBars));
            SetLoop(new HoldLoopSettings(placement, bars, _holdLoop?.Repeats ?? 2, value.CueStart, value.CueEnd));
        }
    }

    public bool HasLoop => _holdLoop != null;
    /// <summary>A saved loop has its own length.</summary>
    public bool CanChooseLoopLength => _holdLoop is { CueStart: null };
    public static IReadOnlyList<int> LoopLengths { get; } = [1, 2, 4, 8, 16];

    public int LoopLengthBars
    {
        get => _holdLoop?.Bars ?? 4;
        set
        {
            if (_holdLoop is not { } l || !LoopLengths.Contains(value) || value == l.Bars) return;
            // The added time stays about the same: that is what the next mix depends on.
            SetLoop(l with { Bars = value, Repeats = Math.Clamp((int)Math.Round(l.Bars * l.Repeats / (double)value), 1, HoldLoopSettings.MaxRepeats) });
        }
    }

    private static readonly int[] LoopRepeatChoices = [1, 2, 3, 4, 6, 8, 16];
    private IReadOnlyList<LoopHoldOption> _loopHoldOptions = [];
    public IReadOnlyList<LoopHoldOption> LoopHoldOptions { get => _loopHoldOptions; private set => this.RaiseAndSetIfChanged(ref _loopHoldOptions, value); }

    public LoopHoldOption? SelectedLoopHold
    {
        get => LoopHoldOptions.FirstOrDefault(o => o.Repeats == _holdLoop?.Repeats);
        set { if (value != null && _holdLoop is { } l && value.Repeats != l.Repeats) SetLoop(l with { Repeats = value.Repeats }); }
    }

    /// <summary>Why the chosen loop isn't played, or empty.</summary>
    public string LoopMessage => !HasLoadedPair || _holdLoop is not { } l || LoopSpan != null ? string.Empty
        : l.CueStart != null ? "This loop crosses the start or end of the mix, so it won't play. Move the mix-out or pick another loop."
        : l.Placement == HoldLoopPlacement.During ? "The loop is longer than the mix, so it won't play. Pick a shorter loop."
        : "There isn't enough of the track before the mix-out for this loop, so it won't play. Pick a shorter loop.";

    private void SetLoop(HoldLoopSettings? loop)
    {
        if (loop == _holdLoop) return;
        RecordMixPointUndo();
        ApplyLoop(loop);
        StatusMessage = loop is null ? "Loop removed · Ctrl+Z to undo" : LoopSpan is null ? LoopMessage : $"{Overlay?.LoopLabel} · Ctrl+Z to undo";
    }

    private void ApplyLoop(HoldLoopSettings? loop)
    {
        _holdLoop = loop;
        RebuildLiveModel();
        RefreshLoopOptions();
    }

    private int CueBars(double seconds) => Math.Max(1, (int)Math.Round(seconds * ProjectBpm / 240));

    private static bool Same(double? a, double? b) => a is null ? b is null : b is { } y && Math.Abs(a.Value - y) < 0.01;

    /// <summary>Which saved loops can be offered depends on the mix point, the length and the cues.</summary>
    private void RefreshLoopOptions()
    {
        var options = new List<LoopOption> { NoLoop, LoopBefore, LoopDuring };
        if (HasLoadedPair)
        {
            foreach (var cue in OutgoingEditor.Session.Cues.Where(c => c.IsLoop && c.LoopEndSeconds > c.Timestamp).OrderBy(c => c.Timestamp))
                foreach (var placement in new[] { HoldLoopPlacement.Before, HoldLoopPlacement.During })
                    if (new HoldLoopSettings(placement, 1, 1, cue.Timestamp, cue.LoopEndSeconds)
                            .Resolve(EffectiveSourceTriggerSeconds, TransitionWindowSeconds, ProjectBpm, OutgoingDurationSeconds) != null)
                    {
                        options.Add(new LoopOption($"{cue.Name} · {cue.TimestampDisplay}", placement, cue.Timestamp, cue.LoopEndSeconds));
                        break;
                    }
            // The chosen one stays in the list when it no longer fits; LoopMessage says so.
            if (_holdLoop is { CueStart: not null } l && !options.Any(o => Same(o.CueStart, l.CueStart) && Same(o.CueEnd, l.CueEnd) && o.Placement == l.Placement))
                options.Add(new LoopOption($"Saved loop · {FormatTimestamp(l.CueStart.Value)}", l.Placement, l.CueStart, l.CueEnd));
        }
        if (!options.SequenceEqual(_loopOptions)) LoopOptions = options;

        double pass = _holdLoop is { CueStart: { } a, CueEnd: { } b } ? (b - a) * ProjectBpm / 240 : LoopLengthBars;
        var repeats = LoopRepeatChoices.Append(_holdLoop?.Repeats ?? 1).Distinct().Order();
        var holds = repeats.Select(r => new LoopHoldOption($"+{TransitionOverlayModel.DescribeBars(pass * r)}", r)).ToList();
        if (!holds.SequenceEqual(_loopHoldOptions)) LoopHoldOptions = holds;

        foreach (var name in new[] { nameof(SelectedLoopOption), nameof(HasLoop), nameof(CanChooseLoopLength), nameof(LoopLengthBars), nameof(SelectedLoopHold), nameof(LoopMessage), nameof(LoopStartSeconds), nameof(LoopEndSeconds), nameof(HasLoopRegion) })
            this.RaisePropertyChanged(name);
    }

    // ── The mixes on both sides ──────────────────────────────────────────────────────────

    private MixNeighbours? _neighbours;
    /// <summary>Opens the next transition of the playlist; set by the host that has a list.</summary>
    public Action? OpenNextTransition { get; set; }
    public ReactiveCommand<Unit, Unit> OpenNextTransitionCommand => _openNext ??= ReactiveCommand.Create(() => OpenNextTransition?.Invoke());
    private ReactiveCommand<Unit, Unit>? _openNext;
    public ReactiveCommand<Unit, Unit> UseNextFittingCueCommand => _useNextCue ??= ReactiveCommand.Create(() =>
    {
        if (NextFittingCue is not { } cue) return;
        RecordMixPointUndo();
        NudgeSeconds = 0;
        SourceTriggerSeconds = cue.Timestamp;
        StatusMessage = $"Mix-out moved to {cue.Name} · Ctrl+Z to undo";
    });
    private ReactiveCommand<Unit, Unit>? _useNextCue;

    /// <summary>The playlist's mixes before and after this one, for the pair that is loaded.</summary>
    public void SetNeighbours(MixNeighbours? neighbours)
    {
        _neighbours = neighbours;
        RaiseChain();
    }

    private bool StartsTooEarly => HasLoadedPair && _neighbours?.PreviousEnd is { } end && FirstMoment(EffectiveSourceTriggerSeconds) < end - 0.05;
    private bool EndsTooLate => HasLoadedPair && _neighbours?.NextStart is { } start && TargetTriggerSeconds + MixSeconds * IncomingPlaybackRate > start + 0.05;

    /// <summary>The first moment of the outgoing track this mix needs when it mixes out at <paramref name="mixOut"/>.</summary>
    private double FirstMoment(double mixOut) =>
        _holdLoop?.Resolve(mixOut, TransitionWindowSeconds, ProjectBpm, OutgoingDurationSeconds) is { } l ? Math.Min(l.Start, mixOut) : mixOut;

    /// <summary>The first cue of the outgoing track where the previous mix is over and this one still fits.</summary>
    private OrbitCue? NextFittingCue => _neighbours?.PreviousEnd is not { } end ? null
        : OutgoingPickableCues.OrderBy(c => c.Timestamp).FirstOrDefault(c => FirstMoment(c.Timestamp) >= end - 0.05
            && (OutgoingDurationSeconds <= 0 || c.Timestamp + TransitionWindowSeconds <= OutgoingDurationSeconds));

    /// <summary>This mix runs into the one before or after it, or empty.</summary>
    public string ChainMessage =>
        StartsTooEarly ? $"{OutgoingTrack?.Title} is still being mixed in when this mix starts: that takes until {FormatTimestamp(_neighbours!.PreviousEnd!.Value)}."
            + (NextFittingCue is null ? " No later cue leaves enough room." : string.Empty)
        : EndsTooLate ? $"This mix ends at {FormatTimestamp(TargetTriggerSeconds + MixSeconds * IncomingPlaybackRate)} in {IncomingTrack?.Title}, after the next mix has started ({FormatTimestamp(_neighbours!.NextStart!.Value)})."
        : string.Empty;

    public bool CanUseNextFittingCue => StartsTooEarly && NextFittingCue != null;
    public string NextFittingCueText => NextFittingCue is { } cue ? $"Mix out at {cue.Name} · {cue.TimestampDisplay}" : string.Empty;
    public bool CanOpenNextTransition => !StartsTooEarly && EndsTooLate && OpenNextTransition != null;

    private void RaiseChain()
    {
        foreach (var name in new[] { nameof(ChainMessage), nameof(CanUseNextFittingCue), nameof(NextFittingCueText), nameof(CanOpenNextTransition) })
            this.RaisePropertyChanged(name);
    }
}

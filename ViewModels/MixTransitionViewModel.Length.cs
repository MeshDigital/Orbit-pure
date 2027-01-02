using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ReactiveUI;
using SLSKDONET.Models;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Length is one setting for the whole mix. In a mix that lands on the drop it is the number of bars before the drop:
/// choosing 32 starts both tracks 32 bars before theirs, and putting both tracks on their 32-bar cue chooses 32.
/// The bars after the drop follow from it. <see cref="DurationBars"/> stays the whole window, as it is saved and played.
/// </summary>
public partial class MixTransitionViewModel
{
    private const double LengthTolerance = 0.08;
    private bool _lengthBlank;

    /// <summary>The bass swaps on the drop with a part of the mix still to come.</summary>
    private bool PlaysOnAfterTheDrop => SelectedPreset is "Drop Sync" or "Rolling" && LiveModel.EqDjShape != null;

    /// <summary>The technique is timed on the incoming drop.</summary>
    public bool LandsOnTheDrop => PlaysOnAfterTheDrop || SelectedPreset is "Drop Handover" or "1-Bar Drop Swap";

    public string LengthLabel => LandsOnTheDrop ? "Before the drop" : "Length";
    public string LengthTip => LandsOnTheDrop
        ? "Bars before the drop where both tracks start the mix. Changing it moves the mix-out and the mix-in."
        : "Bars the two tracks play together";

    public int LengthBars
    {
        get => _lengthBlank ? 0 : PlaysOnAfterTheDrop ? (int)Math.Round(LiveModel.EqDjShape!.BassSwap * DurationBars) : DurationBars;
        set => ChangeLength(value);
    }

    private void ChangeLength(int bars)
    {
        if (bars <= 0 || bars == LengthBars) return;
        if (!HasLoadedPair) { DurationBars = WindowBars(bars, 16); return; }

        double bar = 4 * BeatSeconds(ProjectBpm), inBar = bar * IncomingPlaybackRate;
        if (Landing(isOutgoing: true, bar) is not { } outDrop || Landing(isOutgoing: false, inBar) is not { } inDrop)
        {
            var before = CaptureMixPoints();
            DurationBars = bars;
            PushMixPointUndo(before);
            return;
        }

        double source = OnCue(OutgoingEditor, outDrop - (bars * bar)), target = OnCue(IncomingEditor, inDrop - (bars * inBar));
        double left = OutgoingDurationSeconds > 0 ? (OutgoingDurationSeconds - outDrop) / bar : double.MaxValue;
        int window = WindowBars(bars, left >= 16 ? 16 : 8);
        string? refusal =
            source < -LengthTolerance ? NoRoom(OutgoingTrack?.Title, outDrop / bar, "before")
            : target < -LengthTolerance ? NoRoom(IncomingTrack?.Title, inDrop / inBar, "before")
            : window - bars > left + 0.1 ? NoRoom(OutgoingTrack?.Title, left, "after") : null;
        if (refusal != null)
        {
            StatusMessage = refusal;
            if (Avalonia.Application.Current == null) RestateLength();
            else Avalonia.Threading.Dispatcher.UIThread.Post(RestateLength, Avalonia.Threading.DispatcherPriority.Background);
            return;
        }

        var was = CaptureMixPoints();
        MoveMixPoint(isOutgoing: true, Math.Max(0, source));
        MoveMixPoint(isOutgoing: false, Math.Max(0, target));
        DurationBars = window;
        PushMixPointUndo(was);
        StatusMessage = string.Create(CultureInfo.InvariantCulture, $"Both tracks start {bars} bars before the drop · Ctrl+Z to undo");
    }

    private static string NoRoom(string? title, double bars, string side) =>
        string.Create(CultureInfo.InvariantCulture, $"{title} has only {Math.Max(0, Math.Floor(bars + 0.1)):0} bars {side} its drop, so the length stays as it is.");

    /// <summary>The whole window for a run-up: as much again after the drop, at most <paramref name="after"/> for a long one
    /// (<see cref="Services.Timeline.TransitionPresetLibrary.HardLowSwapPointFor"/> reads it back the same way).</summary>
    private int WindowBars(int runUp, int after) => !PlaysOnAfterTheDrop ? runUp : runUp > 16 ? runUp + after : 2 * runUp;

    /// <summary>The moment of the track that the mix lands on, in its own seconds; null when this mix isn't about a drop.</summary>
    private double? Landing(bool isOutgoing, double bar)
    {
        double start = isOutgoing ? EffectiveSourceTriggerSeconds : TargetTriggerSeconds, at = start + (LengthBars * bar);
        var drops = Drops(isOutgoing).Where(d => d > start + LengthTolerance).ToList();
        if (!LandsOnTheDrop) return drops.Any(d => Math.Abs(d - at) <= LengthTolerance) ? at : null;

        // Mixing out where the main part ends: that place is meant, not the drop before it.
        if (isOutgoing && (SelectedPreset == "Rolling" || (_outStructure is { } s
                && Math.Abs(SLSKDONET.Engine.Transitions.TransitionPlanner.ComputeSections(s).OutroStart - at) < bar)))
            return at;
        // Both tracks can stand 32 bars before their drops while the mix counts 16: then the drop is what counts.
        foreach (double drop in drops.OrderBy(d => Math.Abs(d - at)))
        {
            double off = (drop - at) / bar;
            if (Math.Abs(off) <= 32 && Math.Abs(off - Math.Round(off)) * bar <= LengthTolerance) return drop;
        }
        return at;
    }

    private IEnumerable<double> Drops(bool isOutgoing)
    {
        var cues = (isOutgoing ? OutgoingEditor : IncomingEditor).Session.Cues.Where(c => !c.IsLoop && c.Role == CueRole.Drop).Select(c => c.Timestamp).ToList();
        if (cues.Count > 0) return cues;
        var structure = isOutgoing ? _outStructure : _inStructure;
        return new[] { structure?.Drop1, structure?.Drop2 }.OfType<double>();
    }

    private static double OnCue(TrackCueEditorViewModel deck, double seconds) =>
        deck.Session.Cues.Where(c => !c.IsLoop && Math.Abs(c.Timestamp - seconds) < LengthTolerance)
            .OrderBy(c => Math.Abs(c.Timestamp - seconds)).FirstOrDefault()?.Timestamp ?? seconds;

    /// <summary>A mix point was put somewhere by hand. When both tracks now stand equally far before their drops, that is the length.</summary>
    private void MatchLengthToMixPoints()
    {
        if (!HasLoadedPair || !LandsOnTheDrop) return;
        double bar = 4 * BeatSeconds(ProjectBpm);
        var both = BarsBeforeDrops(true, bar).Intersect(BarsBeforeDrops(false, bar * IncomingPlaybackRate)).ToList();
        if (both.Count == 0 || both.Contains(LengthBars)) return;
        bool undoable = _mixPointUndo.TryPeek(out var last);
        DurationBars = WindowBars(both.Max(), 16);
        if (undoable && !CanUndoMixPoint) PushMixPointUndo(last); // the old shape's points were cleared; this step also brings the length back
    }

    private IEnumerable<int> BarsBeforeDrops(bool isOutgoing, double bar)
    {
        double start = isOutgoing ? EffectiveSourceTriggerSeconds : TargetTriggerSeconds;
        var drops = Drops(isOutgoing).ToList();
        return DurationBarOptions.Where(n => drops.Any(d => Math.Abs(d - (n * bar) - start) <= LengthTolerance)).ToList();
    }

    private void RaiseLength()
    {
        foreach (var name in new[] { nameof(LengthBars), nameof(IsBars4), nameof(IsBars8), nameof(IsBars16), nameof(IsBars32),
                     nameof(LandsOnTheDrop), nameof(LengthLabel), nameof(LengthTip) })
            this.RaisePropertyChanged(name);
    }

    /// <summary>The clicked button is down although the length stayed. A binding skips a value it already sent, so say "none" first.</summary>
    private void RestateLength()
    {
        _lengthBlank = true;
        try { RaiseLength(); }
        finally { _lengthBlank = false; }
        RaiseLength();
    }
}

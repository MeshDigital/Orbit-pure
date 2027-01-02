using System;
using System.Collections.Generic;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models.Timeline;

namespace SLSKDONET.ViewModels;

/// <summary>A labelled point on the overlay timeline (EQ swap, bass swap).</summary>
public readonly record struct OverlayMarker(double Seconds, string Label);

/// <summary>One track's cue on the overlay timeline; <paramref name="EndSeconds"/> is set for a loop.</summary>
public readonly record struct OverlayCue(double Seconds, string Label, string Color, double? EndSeconds = null);

/// <summary>A point of the cue-timed fader shape the DJ can drag on the overlay.</summary>
public enum OverlayFaderPoint
{
    /// <summary>Where B's rise reaches full level (RiseEnd).</summary>
    IncomingFullLevel,
    /// <summary>Where the bass moves from A to B.</summary>
    BassSwap,
    /// <summary>Where A starts fading out (OutgoingFadeStart).</summary>
    OutgoingFadeStart,
}

/// <summary>A finished fader-handle drag: the point and its new share of the blend window (0–1, bar-snapped).</summary>
public readonly record struct OverlayFaderDrag(OverlayFaderPoint Point, double Share);

/// <summary>
/// The transition editor's overlay view as numbers: one shared timeline (seconds at the project
/// tempo, 0 = the mix-out point = where B comes in) on which the outgoing track A and the incoming
/// track B are laid over each other, aligned by their mix points and tempo-corrected to the
/// project BPM (B plays at <see cref="IncomingRate"/>× its native speed, as in auto-mix playback).
///
/// Shown range: <see cref="PreSeconds"/> of A alone, the blend window (<see cref="WindowSeconds"/>,
/// the Length in bars), then <see cref="PostSeconds"/> of B alone — the same layout as Preview, so
/// the preview position maps straight onto it. Immutable; the editor builds a new one whenever a
/// mix point, nudge, length, preset or tempo changes.
/// </summary>
public sealed record TransitionOverlayModel
{
    public double ProjectBpm { get; init; } = 128;
    public double OutgoingBpm { get; init; }
    public double IncomingBpm { get; init; }
    /// <summary>Mix-out point in A (seconds, nudge included).</summary>
    public double SourceTrigger { get; init; }
    /// <summary>Mix-in point in B (seconds).</summary>
    public double TargetTrigger { get; init; }
    public double WindowSeconds { get; init; }
    /// <summary>The loop the outgoing track is held in (its own seconds); null without one.</summary>
    public HoldLoopSpan? Loop { get; init; }
    /// <summary>The part of <see cref="WindowSeconds"/> a loop during the mix adds; 0 for a loop before it.</summary>
    public double HeldSeconds => Loop is { } l && l.Start >= SourceTrigger - HoldLoopSpan.Tolerance ? l.Extra / Math.Max(1e-6, OutgoingRate) : 0;
    /// <summary>The mix as long as its bars say: what the points of a cue-timed fader shape are shares of.</summary>
    public double ShapeSeconds => Math.Max(0, WindowSeconds - HeldSeconds);
    public int ShapeBars => (int)Math.Round(ShapeSeconds / BarSeconds);
    public double PreSeconds { get; init; }
    public double PostSeconds { get; init; }
    public double OutgoingDuration { get; init; }
    public double IncomingDuration { get; init; }
    /// <summary>B's first downbeat (seconds in B), for snapping a dragged mix-in onto B's grid.</summary>
    public double IncomingDownbeat { get; init; }
    /// <summary>A's / B's gain across the window (0..1, evenly sampled; same automation as playback).</summary>
    public IReadOnlyList<float> OutgoingGain { get; init; } = Array.Empty<float>();
    public IReadOnlyList<float> IncomingGain { get; init; } = Array.Empty<float>();
    public IReadOnlyList<OverlayMarker> Markers { get; init; } = Array.Empty<OverlayMarker>();
    /// <summary>A's / B's cues that fall where that track is heard; empty outside the editor.</summary>
    public IReadOnlyList<OverlayCue> OutgoingCues { get; init; } = Array.Empty<OverlayCue>();
    public IReadOnlyList<OverlayCue> IncomingCues { get; init; } = Array.Empty<OverlayCue>();
    /// <summary>The cue-timed fader shape currently drawn, whose points are the drag handles; null for
    /// techniques that use the engine's own curves (crossfade, echo-out, …).</summary>
    public DjFaderShape? FaderShape { get; init; }
    /// <summary>B's cue/phrase markers (B's own seconds) for magnetic snap during drag (issue #241).</summary>
    public IReadOnlyList<SnapCandidate> IncomingSnapCandidates { get; init; } = Array.Empty<SnapCandidate>();

    /// <summary>The technique a live mix plays; null in the editor and for the plain fade.</summary>
    public SLSKDONET.Services.Audio.TransitionType? Technique { get; init; }
    /// <summary>False for a cut: only one track sounds at any time, so there is no blend to shade.</summary>
    public bool HasBlendZone => Technique != SLSKDONET.Services.Audio.TransitionType.Cut;

    public double StartTime => -PreSeconds;
    public double EndTime => WindowSeconds + PostSeconds;
    public double SpanSeconds => Math.Max(1e-6, EndTime - StartTime);

    public double BarSeconds => 240.0 / (ProjectBpm > 0 ? ProjectBpm : 128.0);

    /// <summary>Track-seconds of A per shared second (1 when A sets the project tempo).</summary>
    public double OutgoingRate => OutgoingPlaybackRate ?? (OutgoingBpm > 0 && ProjectBpm > 0 ? ProjectBpm / OutgoingBpm : 1.0);
    /// <summary>The speed A really plays at (live mixes only); null derives it from the tempos.</summary>
    public double? OutgoingPlaybackRate { get; init; }
    /// <summary>The actual tempo-sync rate used by playback and preview. Null retains the unconstrained
    /// mathematical rate for standalone overlay calculations; the editor always supplies the live rate.</summary>
    public double? IncomingPlaybackRate { get; init; }
    /// <summary>Track-seconds of B per shared second: B is sped up / slowed to the project tempo.</summary>
    public double IncomingRate => IncomingPlaybackRate ?? (IncomingBpm > 0 && ProjectBpm > 0 ? ProjectBpm / IncomingBpm : 1.0);

    /// <summary>Where A is (its own seconds) at shared time <paramref name="t"/>.</summary>
    public double OutgoingTrackTime(double t) => Loop is { } loop
        ? loop.TrackTime(loop.PlayedTime(SourceTrigger) + t * OutgoingRate)
        : SourceTrigger + t * OutgoingRate;
    /// <summary>When a moment of A sounds on the shared timeline (the first time, inside a loop).
    /// <paramref name="looped"/>: seconds the loop has already added there.</summary>
    public double OutgoingSharedTime(double track, double looped = 0)
    {
        double played = track, start = SourceTrigger;
        if (Loop is { } loop) (played, start) = (Math.Max(loop.PlayedTime(track), track + looped), loop.PlayedTime(SourceTrigger));
        return (played - start) / Math.Max(1e-6, OutgoingRate);
    }
    /// <summary>Where the loop starts, stops and how long one pass is, on the shared timeline.</summary>
    public (double Start, double End, double Pass)? LoopRegion => Loop is not { } l ? null
        : (OutgoingSharedTime(l.Start), OutgoingSharedTime(l.Start) + (l.Length + l.Extra) / OutgoingRate, l.Length / OutgoingRate);
    /// <summary>"Loop · 4 bars · +12 bars".</summary>
    public string LoopLabel => Loop is not { } l ? string.Empty
        : $"Loop · {DescribeBars(l.Length / OutgoingRate / BarSeconds)} · +{DescribeBars(l.Extra / OutgoingRate / BarSeconds)}";

    internal static string DescribeBars(double bars) =>
        SLSKDONET.Utils.NumFormat.F(Math.Round(bars * 4) / 4, 2).TrimEnd('0').TrimEnd('.', ',') is "1" ? "1 bar"
            : SLSKDONET.Utils.NumFormat.F(Math.Round(bars * 4) / 4, 2).TrimEnd('0').TrimEnd('.', ',') + " bars";
    /// <summary>Where B is (its own seconds) at shared time <paramref name="t"/>.</summary>
    public double IncomingTrackTime(double t) => TargetTrigger + t * IncomingRate;

    /// <summary>A sounds from the start of the view to the end of the window (and while it has audio).</summary>
    public bool OutgoingSoundsAt(double t) => t <= WindowSeconds + 1e-9 && OutgoingTrackTime(t) is var a && a >= 0 && (OutgoingDuration <= 0 || a <= OutgoingDuration);
    /// <summary>B sounds from the start of the window on (and while it has audio).</summary>
    public bool IncomingSoundsAt(double t) => t >= -1e-9 && IncomingTrackTime(t) is var b && b >= 0 && (IncomingDuration <= 0 || b <= IncomingDuration);

    /// <summary>The overlap (blend) window on the shared timeline.</summary>
    public (double Start, double End) Overlap => (0, WindowSeconds);

    public int WindowBars => (int)Math.Round(WindowSeconds / BarSeconds);

    public double OutgoingGainAt(double t) => t < 0 ? 1 : t > WindowSeconds ? 0 : Sample(OutgoingGain, t / Math.Max(1e-9, WindowSeconds), 1.0 - t / Math.Max(1e-9, WindowSeconds));
    public double IncomingGainAt(double t) => t < 0 ? 0 : t > WindowSeconds ? 1 : Sample(IncomingGain, t / Math.Max(1e-9, WindowSeconds), t / Math.Max(1e-9, WindowSeconds));

    /// <summary>One track's cues on the shared timeline, in time order: only those inside the part of the
    /// track that is heard here (a loop is cut off at its edges).</summary>
    public IReadOnlyList<OverlayCue> PlaceCues(IEnumerable<SLSKDONET.Models.OrbitCue> cues, bool outgoing)
    {
        double trigger = outgoing ? SourceTrigger : TargetTrigger, rate = outgoing ? OutgoingRate : IncomingRate;
        double first = outgoing ? StartTime : 0, last = outgoing ? WindowSeconds : EndTime;
        var placed = new List<OverlayCue>();
        if (rate <= 0) return placed;
        foreach (var cue in cues)
        {
            double at = outgoing ? OutgoingSharedTime(cue.Timestamp) : (cue.Timestamp - trigger) / rate;
            double? end = cue.IsLoop && cue.LoopEndSeconds > cue.Timestamp ? at + (cue.LoopEndSeconds - cue.Timestamp) / rate : null;
            if ((end ?? at) < first - 1e-6 || at > last + 1e-6) continue;
            placed.Add(new OverlayCue(Math.Max(at, first), cue.Name, cue.Color, end is { } e ? Math.Min(e, last) : null));
        }
        placed.Sort((x, y) => x.Seconds.CompareTo(y.Seconds));
        return placed;
    }

    private static double Sample(IReadOnlyList<float> curve, double fraction, double fallback)
    {
        if (curve.Count == 0) return Math.Clamp(fallback, 0, 1);
        double pos = Math.Clamp(fraction, 0, 1) * (curve.Count - 1);
        int i = (int)Math.Floor(pos);
        int j = Math.Min(i + 1, curve.Count - 1);
        return curve[i] + (curve[j] - curve[i]) * (pos - i);
    }

    /// <summary>Bar label on the shared grid: 1 is the first bar of the blend, -1 the bar before it.</summary>
    public static int BarLabel(int barIndexFromMixOut) => barIndexFromMixOut >= 0 ? barIndexFromMixOut + 1 : barIndexFromMixOut;

    /// <summary>
    /// The mix-in point after dragging B by <paramref name="dragSharedSeconds"/> on the shared
    /// timeline (to the right = B comes in from an earlier point of B, since its content moves later),
    /// snapped to B's own bar (or beat) grid and kept inside B.
    /// </summary>
    public double ShiftedTargetTrigger(double dragSharedSeconds, bool snapToBar = true)
    {
        double raw = TargetTrigger - dragSharedSeconds * IncomingRate;
        double beat = 60.0 / (IncomingBpm > 0 ? IncomingBpm : (ProjectBpm > 0 ? ProjectBpm : 128.0));
        double unit = snapToBar ? 4 * beat : beat;
        double snapped = IncomingDownbeat + Math.Round((raw - IncomingDownbeat) / unit) * unit;
        if (snapped < 0) snapped += Math.Ceiling(-snapped / unit) * unit;
        if (IncomingDuration > 0) snapped = Math.Min(snapped, Math.Max(0, IncomingDuration - unit));
        return Math.Max(0, snapped);
    }

    /// <summary>Shared-time offset at which B is drawn for a mix-in of <paramref name="targetTrigger"/>
    /// (0 for the current one): the ghost position while dragging.</summary>
    public double DrawOffsetFor(double targetTrigger) => (TargetTrigger - targetTrigger) / IncomingRate;

    /// <summary>Snaps a share of the blend window (0–1) to the nearest bar line (0 = mix-out).</summary>
    public double SnapFaderShare(double share)
    {
        int bars = Math.Max(1, ShapeBars);
        return Math.Clamp(Math.Round(Math.Clamp(share, 0, 1) * bars, MidpointRounding.AwayFromZero), 0, bars) / bars;
    }

    /// <summary>
    /// Magnetic snap of B's drag: cue/phrase markers first, then bar, then beat. Alt disables
    /// snapping for fine adjustment (issue #241).
    /// </summary>
    public SnapResult SnapTargetTrigger(double dragSharedSeconds, double pixelsPerSecond, double tolerancePx, bool altHeld, bool shiftHeld)
    {
        double raw = TargetTrigger - dragSharedSeconds * IncomingRate;
        if (altHeld)
        {
            double free = Math.Max(0, raw);
            if (IncomingDuration > 0) free = Math.Min(free, IncomingDuration);
            return new SnapResult(free, SnapKind.None, null);
        }

        double beat = 60.0 / (IncomingBpm > 0 ? IncomingBpm : (ProjectBpm > 0 ? ProjectBpm : 128.0));
        // pixelsPerSecond is shared (screen) time; one second of B spans 1/IncomingRate shared seconds.
        var result = TransitionSnap.Resolve(raw, IncomingSnapCandidates, new BarGrid(IncomingDownbeat, beat),
            pixelsPerSecond / IncomingRate, tolerancePx, shiftHeld ? SnapMode.Beat : SnapMode.Bar);
        if (result.Kind is SnapKind.IncomingCue or SnapKind.AlignedCue)
            return result; // candidates are built inside B already

        // No cue in reach: the existing bar/beat snap, with its clamping into B.
        return new SnapResult(ShiftedTargetTrigger(dragSharedSeconds, snapToBar: !shiftHeld),
            shiftHeld ? SnapKind.Beat : SnapKind.Bar, null);
    }

    /// <summary>Bars of each track shown alone around a live mix.</summary>
    public const int LiveContextBars = 20;

    /// <summary>When the mix is B's (shared seconds): the last bass swap or cut to it, else where it gets louder than A.</summary>
    public double TakeoverSeconds
    {
        get
        {
            for (int i = Markers.Count - 1; i >= 0; i--)
                if (Markers[i].Label is "Bass swap" or "Cut") return Markers[i].Seconds;
            const int steps = 64;
            for (int i = 0; i <= steps; i++)
                if (WindowSeconds * i / steps is var t && IncomingGainAt(t) > OutgoingGainAt(t)) return t;
            return WindowSeconds;
        }
    }

    /// <summary>
    /// The overlay for the mix the player has armed or is playing. Everything about the sound comes from
    /// <paramref name="mix"/>; the structures only add where each track's drops fall. No fader shape or
    /// snap points: a live mix can't be dragged.
    /// </summary>
    public static TransitionOverlayModel FromLiveMix(SLSKDONET.Services.Audio.LiveMixPlan mix,
        TrackStructure? outgoing = null, TrackStructure? incoming = null)
    {
        double beat = mix.BeatSeconds > 0 ? mix.BeatSeconds : 60.0 / 128.0;
        var model = new TransitionOverlayModel
        {
            ProjectBpm = 60.0 / beat,
            OutgoingBpm = mix.OutgoingBpm,
            IncomingBpm = mix.IncomingBpm,
            OutgoingPlaybackRate = mix.OutgoingSpeed,
            IncomingPlaybackRate = mix.IncomingSpeed,
            SourceTrigger = mix.OutgoingStartSeconds,
            TargetTrigger = mix.IncomingStartSeconds,
            WindowSeconds = Math.Max(0, mix.DurationSeconds),
            Loop = mix.Loop,
            PreSeconds = LiveContextBars * 4 * beat,
            PostSeconds = LiveContextBars * 4 * beat,
            OutgoingDuration = mix.OutgoingDuration,
            IncomingDuration = mix.IncomingDuration,
            IncomingDownbeat = Math.Max(0, incoming?.FirstDownbeat ?? 0),
            OutgoingGain = mix.Shape.OutgoingGain,
            IncomingGain = mix.Shape.IncomingGain,
            Technique = mix.Technique,
        };

        var markers = new List<OverlayMarker>();
        foreach (var h in mix.Shape.Handovers) markers.Add(new OverlayMarker(h.Share * model.WindowSeconds, h.Label));
        double? dropA = DropInWindow(outgoing, d => model.OutgoingSharedTime(d), model.WindowSeconds, beat);
        double? dropB = DropInWindow(incoming, d => (d - model.TargetTrigger) / model.IncomingRate, model.WindowSeconds, beat);
        if (dropA is double a && dropB is double b && Math.Abs(a - b) < beat / 2)
            markers.Add(new OverlayMarker(b, "Double drop"));
        else
        {
            if (dropA is double onlyA) markers.Add(new OverlayMarker(onlyA, "Drop out"));
            if (dropB is double onlyB) markers.Add(new OverlayMarker(onlyB, "Drop in"));
        }
        markers.Sort((x, y) => x.Seconds.CompareTo(y.Seconds));
        return model with { Markers = markers };
    }

    /// <summary>When a track's first drop inside the blend lands (shared seconds); half a beat of slack at both ends.</summary>
    private static double? DropInWindow(TrackStructure? track, Func<double, double> at, double window, double beat)
    {
        foreach (var drop in new[] { track?.Drop1, track?.Drop2 })
            if (drop is double d && at(d) is var t && t >= -beat / 2 && t <= window + beat / 2)
                return Math.Clamp(t, 0, window);
        return null;
    }

    /// <summary>Builds the overlay for the editor's current state.</summary>
    public static TransitionOverlayModel Build(
        double outgoingBpm, double incomingBpm, double sourceTrigger, double targetTrigger, double windowSeconds,
        double contextSeconds, double outgoingDuration, double incomingDuration, double incomingDownbeat,
        IReadOnlyList<float>? outgoingGain, IReadOnlyList<float>? incomingGain, IReadOnlyList<OverlayMarker>? markers,
        double? incomingPlaybackRate = null, IReadOnlyList<SnapCandidate>? incomingSnapCandidates = null,
        DjFaderShape? faderShape = null, HoldLoopSpan? loop = null)
    {
        double project = outgoingBpm > 0 ? outgoingBpm : 128.0;
        var model = new TransitionOverlayModel
        {
            ProjectBpm = project,
            OutgoingBpm = outgoingBpm,
            IncomingBpm = incomingBpm,
            IncomingPlaybackRate = incomingPlaybackRate is > 0 ? incomingPlaybackRate : null,
            SourceTrigger = sourceTrigger,
            TargetTrigger = targetTrigger,
            WindowSeconds = Math.Max(0, windowSeconds),
            Loop = loop,
            PreSeconds = Math.Max(0, contextSeconds),
            PostSeconds = Math.Max(0, contextSeconds),
            OutgoingDuration = outgoingDuration,
            IncomingDuration = incomingDuration,
            IncomingDownbeat = Math.Max(0, incomingDownbeat),
            OutgoingGain = outgoingGain ?? Array.Empty<float>(),
            IncomingGain = incomingGain ?? Array.Empty<float>(),
            Markers = markers ?? Array.Empty<OverlayMarker>(),
            IncomingSnapCandidates = incomingSnapCandidates ?? Array.Empty<SnapCandidate>(),
            FaderShape = faderShape,
        };
        // The whole loop is shown, with the bar before it (as the preview plays it).
        return model.LoopRegion is { } region ? model with { PreSeconds = Math.Max(model.PreSeconds, model.BarSeconds - region.Start) } : model;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace SLSKDONET.Engine.Transitions;

/// <summary>What the planner needs to know about one track. Times in seconds.</summary>
public sealed record TrackStructure
{
    public double DurationSeconds { get; init; }
    public double Bpm { get; init; }
    public double FirstDownbeat { get; init; }
    /// <summary>First "Intro"-type cue (usually the first downbeat).</summary>
    public double? IntroCue { get; init; }
    public double? Drop1 { get; init; }
    public double? Drop2 { get; init; }
    /// <summary>True when Drop 2 is a manual cue or a high-confidence auto-detected drop (not a low-confidence arithmetic guess). Defaults to true for hand-constructed structures.</summary>
    public bool IsDrop2Trusted { get; init; } = true;
    /// <summary>Last "Outro"-type cue.</summary>
    public double? OutroCue { get; init; }
    /// <summary>Last moment the track is audible (Mixxx's "last sound", -60 dB-ish); the duration when unknown.</summary>
    public double? LastSound { get; init; }
    public double? VocalStart { get; init; }
    public double? VocalEnd { get; init; }
    /// <summary>Where the vocals are (#672); null when the track hasn't been measured with the section rule.</summary>
    public IReadOnlyList<SLSKDONET.Engine.Analysis.VocalSection>? VocalSections { get; init; }
    /// <summary>Sung lines from timed lyrics (<see cref="SLSKDONET.Engine.Analysis.LyricTiming"/>); null without them.
    /// Only used when <see cref="VocalSections"/> hasn't been measured.</summary>
    public IReadOnlyList<SLSKDONET.Engine.Analysis.VocalSection>? LyricLines { get; init; }
    /// <summary>The stored lyrics have plenty of words but no timing: somebody sings, and nobody knows where.</summary>
    public bool SingsSomewhere { get; init; }
    /// <summary>0..1.</summary>
    public double Energy { get; init; } = 0.5;
    /// <summary>The track's "Intro end" section marker (set in Cue Forge / Flow Builder); trusted over
    /// the drop-based estimate.</summary>
    public double? IntroEndMarker { get; init; }
    /// <summary>The track's "Outro" section marker; trusted over the analysed Outro cue and the
    /// 32-bars-after-the-last-drop estimate.</summary>
    public double? OutroStartMarker { get; init; }
    /// <summary>Explicit track-level Mix-In cue shared with Flow Builder and DJ preparation.</summary>
    public double? MixInMarker { get; init; }
    /// <summary>Explicit track-level Mix-Out cue shared with Flow Builder and DJ preparation.</summary>
    public double? MixOutMarker { get; init; }
    /// <summary>Beat ticks (the grid), for local-BPM lookups on variable-tempo tracks (#226).</summary>
    public IReadOnlyList<double>? BeatGrid { get; init; }
    /// <summary>The drums were heard to hit on <see cref="BeatGrid"/>, or the user set it; else it is only as good as the analysis.</summary>
    public bool HitsHeard { get; init; }
    /// <summary>Bars of the countdown cues that really sit before Drop 1 ([IN -32] [IN -16] → 32, 16).</summary>
    public IReadOnlyCollection<int> Drop1Countdowns { get; init; } = Array.Empty<int>();
    /// <summary>Bars of the countdown cues that really sit before Drop 2 ([IN2 -32] → 32).</summary>
    public IReadOnlyCollection<int> Drop2Countdowns { get; init; } = Array.Empty<int>();

    /// <summary>The grid is one of those Grid review asks to check: its beats may be in the wrong place.</summary>
    public bool GridDoubtful { get; init; }

    /// <summary>False when the grid's beats aren't spaced at <see cref="Bpm"/>, so syncing to that BPM
    /// would slide off them (see <see cref="SLSKDONET.Services.AudioAnalysis.BeatGridFitter.HoldsBpm"/>).</summary>
    public bool GridHoldsBpm => BeatGrid is not { Count: > 0 } beats
        || SLSKDONET.Services.AudioAnalysis.BeatGridFitter.HoldsBpm(beats, Bpm);

    /// <summary>The BPM of the tempo section containing <paramref name="seconds"/> (issue #226).</summary>
    public double LocalBpmAt(double seconds) =>
        BeatGrid is { Count: > 0 } beats
            ? SLSKDONET.Services.AudioAnalysis.BeatGridFitter.LocalBpmAt(beats, seconds, Bpm)
            : Bpm;
}

/// <summary>Mixxx-style regions, derived from a <see cref="TrackStructure"/>.</summary>
public sealed record TrackSections(double IntroStart, double IntroEnd, double OutroStart, double OutroEnd, double BarSeconds)
{
    public double IntroBars => (IntroEnd - IntroStart) / BarSeconds;
    public double OutroBars => (OutroEnd - OutroStart) / BarSeconds;
}

public enum PlannedTransitionKind
{
    /// <summary>Outgoing outro into incoming intro, long and smooth (Vande Veire's "relaxed").</summary>
    Relaxed,
    /// <summary>Incoming Drop 1 lands on outgoing Drop 2; outgoing track exits cleanly ON the drop (zero post-drop overlap).</summary>
    DropHandover,
    /// <summary>Incoming Drop 1 lands on outgoing OutroStart; outgoing track exits cleanly ON the drop (zero post-drop overlap).</summary>
    OutroHandover,
    /// <summary>Incoming drop lands as the outgoing main section ends; hard bass swap on the drop.</summary>
    Rolling,
    /// <summary>Incoming Drop 1 lands on outgoing Drop 2 — the DJ "double drop"; hard bass swap on the drop.</summary>
    DropSync,
    /// <summary>One bar of overlap only: outgoing runs to Drop 2, incoming starts one bar before
    /// Drop 1, and the bass swaps exactly on the shared impact.</summary>
    OneBarDropSwap,
}

/// <summary>A complete, executable transition: where to leave, where to enter, how long, which effect.</summary>
public sealed record TransitionPlan(
    PlannedTransitionKind Kind,
    double SourceTriggerSeconds,
    double TargetTriggerSeconds,
    int DurationBars,
    double DurationSeconds,
    bool VocalClash,
    string Reason)
{
    /// <summary>Bars from the window start to the incoming drop (Drop Handover, Drop Sync, Rolling);
    /// 32 when both tracks are phrased in 32s (<see cref="TransitionPlanner.LongRunUp"/>).</summary>
    public int? RunUpBars { get; init; }

    /// <summary>Set when the outgoing track is singing after a double drop: the share (0–1) of the window up to
    /// which it stays at full level, so the vocal finishes (<see cref="TransitionPlanner.HoldForVocal"/>).
    /// Null uses the preset's own fade, which starts on the drop.</summary>
    public double? OutgoingHoldShare { get; init; }

    /// <summary>Name shown in the UI and passed to TransitionPresetLibrary.</summary>
    public string PresetName => Kind switch
    {
        PlannedTransitionKind.DropHandover or PlannedTransitionKind.OutroHandover => "Drop Handover",
        PlannedTransitionKind.Rolling => "Rolling",
        PlannedTransitionKind.DropSync => "Drop Sync",
        PlannedTransitionKind.OneBarDropSwap => "1-Bar Drop Swap",
        _ => "Relaxed",
    };
}

/// <summary>
/// Plans a mix between two tracks from their structure, combining three ideas:
/// <list type="bullet">
/// <item><b>Mixxx Auto DJ</b>: intros and outros are regions, not points, and a transition must
/// fit inside them — its length is the shorter of the outgoing outro and the incoming intro.
/// This replaces mixing out at a single "Outro" cue, which auto-analysis places 0–10 s before
/// the end (verified 2026-09-29), leaving no room for an 8–16-bar transition.</item>
/// <item><b>Phrase quantisation</b>: lengths are whole 8/16/32-bar phrases, and every trigger sits
/// on the bar grid — DnB (and most dance music) moves in 16/32-bar phrases.</item>
/// <item><b>Vande Veire's DnB auto-DJ</b>: three transition types — relaxed (outro→intro),
/// rolling (incoming drop right as the outgoing main section ends) and double drop (both drops
/// together) — and avoiding vocals from both tracks in the same window.</item>
/// </list>
/// Pure and deterministic; <see cref="Services.Transitions.TransitionPlanService"/> feeds it from the DB.
/// </summary>
public static class TransitionPlanner
{
    private static readonly int[] PhraseLengths = { 32, 16, 8 };

    /// <summary>Beats per bar — the whole library is 4/4 dance music.</summary>
    private const int BeatsPerBar = 4;

    public static TrackSections ComputeSections(TrackStructure t)
    {
        double bar = BarSeconds(t.Bpm);
        double duration = Math.Max(t.DurationSeconds, bar);
        double outroEnd = Math.Clamp(t.LastSound ?? duration, bar, duration);

        double introStart = Math.Clamp(t.IntroCue ?? t.FirstDownbeat, 0, outroEnd);
        // The intro runs until the first drop (the main part starts there), at least 8 bars.
        double introEnd = t.Drop1 is { } d1 && d1 > introStart + 4 * bar
            ? d1
            : introStart + 32 * bar;
        // A marked intro end is the DJ's own call.
        if (t.IntroEndMarker is { } ie && ie > introStart + bar / 2) introEnd = ie;
        introEnd = Math.Min(introEnd, outroEnd);

        // The outro starts where the last main section ends. A DnB main section after the last
        // drop runs ~32 bars; the analysed Outro cue is only trusted when it leaves real room.
        double lastDrop = t.Drop2 ?? t.Drop1 ?? introEnd;
        double mainEnd = SnapToGrid(lastDrop + 32 * bar, t.FirstDownbeat, bar);
        double outroStart = t.OutroCue is { } oc && outroEnd - oc >= 16 * bar ? oc : mainEnd;
        // Always leave at least 16 bars for a transition, but never before the last drop.
        if (outroEnd - outroStart < 16 * bar)
            outroStart = SnapToGrid(outroEnd - 16 * bar, t.FirstDownbeat, bar);
        outroStart = Math.Max(outroStart, Math.Min(lastDrop, outroEnd - 8 * bar));
        outroStart = Math.Clamp(outroStart, 0, outroEnd - bar);
        // A marked outro is the DJ's own call: it replaces the estimate (kept inside the track).
        if (t.OutroStartMarker is { } om && om < outroEnd - bar / 2)
            outroStart = Math.Clamp(om, 0, outroEnd - bar);

        return new TrackSections(introStart, introEnd, outroStart, outroEnd, bar);
    }

    /// <summary>
    /// Plans the transition out of <paramref name="outgoing"/> into <paramref name="incoming"/>.
    /// <paramref name="compatibility"/> is the pair's 0–100 key/energy score (TrackPairCompatibilityScorer).
    /// By default (<paramref name="allowDoubleDrop"/> = false), energetic tempo-locked pairs exit cleanly
    /// ON the incoming track's first drop (zero post-drop overlap so tracks never clash). When opted in,
    /// classic DJ double-drop (<see cref="PlannedTransitionKind.DropSync"/> / <see cref="PlannedTransitionKind.Rolling"/>)
    /// continues overlapping 8–16 bars past the drop.
    /// </summary>
    public static TransitionPlan Plan(TrackStructure outgoing, TrackStructure incoming, double compatibility, bool allowDoubleDrop = false)
    {
        var o = ComputeSections(outgoing);
        var i = ComputeSections(incoming);
        bool tempoLocked = TempoLocked(outgoing, incoming);
        bool bothEnergetic = outgoing.Energy >= 0.55 && incoming.Energy >= 0.55;

        var candidates = new List<TransitionPlan>();
        // Both tracks phrased in 32s (they carry 32-bar countdowns): try the long run-up first; when
        // it starts too early in the outgoing track or puts vocals on vocals, the 16-bar one follows.
        bool longOnDrop2 = LongRunUp(outgoing, incoming, outAnchoredOnDrop2: true);
        bool longOnOutro = LongRunUp(outgoing, incoming, outAnchoredOnDrop2: false);
        if (allowDoubleDrop)
        {
            if (tempoLocked && outgoing.OutroStartMarker is null && outgoing.IsDrop2Trusted && (bothEnergetic || compatibility >= 60))
            {
                if (longOnDrop2) candidates.AddIfNotNull(LongOnly(DropSync(outgoing, incoming, o, i, LongRunUpBars)));
                candidates.AddIfNotNull(DropSync(outgoing, incoming, o, i));
            }
            if (tempoLocked && (bothEnergetic || compatibility >= 60))
            {
                if (longOnOutro) candidates.AddIfNotNull(LongOnly(Rolling(outgoing, incoming, o, i, LongRunUpBars)));
                candidates.AddIfNotNull(Rolling(outgoing, incoming, o, i));
            }
        }
        else
        {
            if (tempoLocked && (bothEnergetic || compatibility >= 60))
            {
                if (outgoing.OutroStartMarker is null && outgoing.IsDrop2Trusted)
                {
                    if (longOnDrop2) candidates.AddIfNotNull(LongOnly(DropHandover(outgoing, incoming, o, i, LongRunUpBars)));
                    candidates.AddIfNotNull(DropHandover(outgoing, incoming, o, i));
                }
                if (longOnOutro) candidates.AddIfNotNull(LongOnly(OutroHandover(outgoing, incoming, o, i, LongRunUpBars)));
                candidates.AddIfNotNull(OutroHandover(outgoing, incoming, o, i));
            }
        }
        candidates.Add(Relaxed(outgoing, incoming, o, i, shortOnly: !tempoLocked));

        // Every track gets a fair run: no automatic mix-out before half of it has played.
        double minSource = MinPlayFraction * outgoing.DurationSeconds;
        // ...unless the DJ marked the outro earlier than that (a Rolling mix starts up to 16 bars before it).
        if (outgoing.OutroStartMarker is { } marked)
            minSource = Math.Min(minSource, Math.Max(0, Math.Min(marked, o.OutroStart) - 16 * o.BarSeconds));
        if (outgoing.MixOutMarker is { } mixOut)
            minSource = Math.Min(minSource, Math.Max(0, mixOut));
        // A second-drop hand-over is anchored on the track's own drop 2, which can sit just under
        // the half-way mark — give it a lower floor rather than forcing it past the very drop.
        var played = candidates
            .Where(c => c.SourceTriggerSeconds >= FloorFor(c.Kind, outgoing.DurationSeconds, minSource) - 0.01)
            .ToList();
        if (played.Count == 0)
            played.Add(LateRelaxed(outgoing, incoming, o, i, minSource, shortOnly: !tempoLocked));

        // First candidate without a vocal clash wins; if everything clashes, the shortest option
        // keeps the overlap brief.
        var clean = played.FirstOrDefault(c => !c.VocalClash);
        if (clean != null) return clean;

        var fallback = played.OrderBy(c => c.DurationBars).First();
        return fallback with { Reason = fallback.Reason + " · vocals overlap — kept short" };
    }

    /// <summary>
    /// The plan for one specific transition type (the Mix editor's Rolling / Relaxed / Drop Sync
    /// buttons), or null when the tracks can't do it (no drop, not enough intro, …).
    /// </summary>
    public static TransitionPlan? PlanKind(TrackStructure outgoing, TrackStructure incoming, PlannedTransitionKind kind)
    {
        var o = ComputeSections(outgoing);
        var i = ComputeSections(incoming);
        bool longOnDrop2 = LongRunUp(outgoing, incoming, outAnchoredOnDrop2: true);
        bool longOnOutro = LongRunUp(outgoing, incoming, outAnchoredOnDrop2: false);
        return kind switch
        {
            PlannedTransitionKind.DropHandover =>
                (longOnDrop2 ? LongOnly(DropHandover(outgoing, incoming, o, i, LongRunUpBars)) : null) ?? DropHandover(outgoing, incoming, o, i),
            PlannedTransitionKind.OutroHandover =>
                (longOnOutro ? LongOnly(OutroHandover(outgoing, incoming, o, i, LongRunUpBars)) : null) ?? OutroHandover(outgoing, incoming, o, i),
            PlannedTransitionKind.DropSync =>
                (longOnDrop2 ? LongOnly(DropSync(outgoing, incoming, o, i, LongRunUpBars)) : null) ?? DropSync(outgoing, incoming, o, i),
            PlannedTransitionKind.OneBarDropSwap => OneBarDropSwap(outgoing, incoming, o, i),
            PlannedTransitionKind.Rolling =>
                (longOnOutro ? LongOnly(Rolling(outgoing, incoming, o, i, LongRunUpBars)) : null) ?? Rolling(outgoing, incoming, o, i),
            _ => Relaxed(outgoing, incoming, o, i, shortOnly: !TempoLocked(outgoing, incoming)),
        };
    }

    /// <summary>
    /// Playback tempo-matches up to 6 %, but beyond ~4 % the pitch shift is audible. Compared at the
    /// mix point (#226): the outgoing track's tempo where it is mixed out and the incoming track's where
    /// it is mixed in — a variable-tempo track's overall BPM says nothing about its outro.
    /// </summary>
    /// <summary>Bars of run-up before the incoming drop when both tracks are phrased in 32s.</summary>
    public const int LongRunUpBars = 32;

    /// <summary>
    /// The incoming track's Drop 1 has a 32-bar countdown, and the outgoing track is phrased in 32s
    /// where it hands over: a 32-bar countdown before its Drop 2 for a drop-anchored mix, or any
    /// 32-bar countdown for one anchored on its outro. Then the incoming track can start 32 bars
    /// before its drop instead of 16, and take over gradually.
    /// </summary>
    public static bool LongRunUp(TrackStructure outgoing, TrackStructure incoming, bool outAnchoredOnDrop2) =>
        incoming.Drop1Countdowns.Contains(LongRunUpBars)
        && (outAnchoredOnDrop2
            ? outgoing.Drop2Countdowns.Contains(LongRunUpBars)
            : outgoing.Drop1Countdowns.Contains(LongRunUpBars) || outgoing.Drop2Countdowns.Contains(LongRunUpBars));

    /// <summary>The plan only when it really got the 32-bar run-up (otherwise it duplicates the 16-bar one).</summary>
    private static TransitionPlan? LongOnly(TransitionPlan? plan) =>
        plan is { RunUpBars: LongRunUpBars } ? plan : null;

    private static bool TempoLocked(TrackStructure a, TrackStructure b)
    {
        double outBpm = MixOutBpm(a), inBpm = MixInBpm(b);
        // Half/double time folded, as the player's tempo sync does (#610).
        return outBpm > 0 && inBpm > 0 && TempoFold.RelativeDifference(outBpm, inBpm) <= 0.04;
    }

    /// <summary>The outgoing track's tempo where it is mixed out (Mix-Out marker, Outro, or its last 15 %).</summary>
    internal static double MixOutBpm(TrackStructure t) =>
        t.LocalBpmAt(t.MixOutMarker ?? t.OutroStartMarker ?? t.OutroCue ?? t.DurationSeconds * 0.85);

    /// <summary>The incoming track's tempo where it is mixed in (Mix-In marker, Intro cue, or Bar 1).</summary>
    internal static double MixInBpm(TrackStructure t) =>
        t.LocalBpmAt(t.MixInMarker ?? t.IntroCue ?? t.FirstDownbeat);

    public static PlannedTransitionKind? KindFromPresetName(string? presetName) => presetName switch
    {
        "Drop Handover" => PlannedTransitionKind.DropHandover,
        "Rolling" => PlannedTransitionKind.Rolling,
        "Drop Sync" => PlannedTransitionKind.DropSync,
        "1-Bar Drop Swap" => PlannedTransitionKind.OneBarDropSwap,
        "Relaxed" => PlannedTransitionKind.Relaxed,
        _ => null,
    };

    /// <summary>Automatic plans never mix out before this share of the outgoing track has played.</summary>
    public const double MinPlayFraction = 0.5;

    /// <summary>A second-drop hand-over may mix out earlier, but never inside the first quarter.</summary>
    public const double MinDropPlayFraction = 0.25;

    /// <summary>The earliest mix-out a plan of <paramref name="kind"/> may use.</summary>
    private static double FloorFor(PlannedTransitionKind kind, double durationSeconds, double generalFloor) =>
        kind is PlannedTransitionKind.DropHandover or PlannedTransitionKind.DropSync
            ? Math.Min(generalFloor, MinDropPlayFraction * durationSeconds)
            : generalFloor;

    /// <summary>Relaxed, moved later so the outgoing track plays at least <paramref name="notBefore"/>.</summary>
    private static TransitionPlan LateRelaxed(TrackStructure out_, TrackStructure in_, TrackSections o, TrackSections i, double notBefore, bool shortOnly)
    {
        var plan = Relaxed(out_, in_, o, i, shortOnly);
        double bar = o.BarSeconds;
        double source = SnapToBarGrid(Math.Max(plan.SourceTriggerSeconds, notBefore), out_, bar);
        if (source < notBefore) source = SnapToBarGrid(source + bar, out_, bar);
        int bars = plan.DurationBars;
        while (bars > 4 && source + bars * bar > o.OutroEnd) bars /= 2;
        return plan with
        {
            SourceTriggerSeconds = source,
            DurationBars = bars,
            DurationSeconds = bars * bar,
            Reason = $"Relaxed · {bars} bars, after the track has played half way",
        };
    }

    private static TransitionPlan Relaxed(TrackStructure out_, TrackStructure in_, TrackSections o, TrackSections i, bool shortOnly)
    {
        double bar = o.BarSeconds;
        // The overlap plays in the outgoing track's bars, so the incoming intro is measured in them too:
        // next to an 87 BPM track, a 174 BPM intro has half as many of them (#610).
        int bars = shortOnly ? 8 : QuantiseDown(Math.Min(o.OutroBars, (i.IntroEnd - i.IntroStart) / bar));
        double source = o.OutroStart;
        // Finish the mix by the end of the outgoing track.
        if (source + bars * bar > o.OutroEnd) source = Math.Max(0, o.OutroEnd - bars * bar);
        double target = i.IntroStart;
        return Build(PlannedTransitionKind.Relaxed, out_, in_, source, target, bars, bar,
            shortOnly ? $"Relaxed · {bars} bars (tempos {PctText(out_, in_)} apart)" : $"Relaxed · {bars} bars, outro into intro");
    }

    /// <summary>
    /// Incoming Drop 1 lands on Outgoing Drop 2, and the outgoing track exits completely ON that
    /// drop (zero post-drop overlap). Safer default than <see cref="DropSync"/> when grids aren't
    /// micro-aligned or tracks have dense leads/vocals after the drop.
    /// </summary>
    private static TransitionPlan? DropHandover(TrackStructure out_, TrackStructure in_, TrackSections o, TrackSections i, int maxBars = 16)
    {
        if (out_.Drop2 is not { } outDrop || in_.Drop1 is not { } inDrop) return null;
        double bar = o.BarSeconds;
        int bars = QuantiseDown(Math.Min((inDrop - i.IntroStart) / bar, maxBars));
        if (bars < 8) return null;
        double source = BeatLinesBefore(outDrop, out_, bars);
        double target = EntryForDrop(inDrop, out_, in_, bars);
        FitStart(ref source, ref target, out_, in_);
        if (source < 0 || target < 0 || outDrop > o.OutroEnd + 1e-6) return null;
        return Build(PlannedTransitionKind.DropHandover, out_, in_, source, target, bars, bar,
            $"Drop Handover · exits cleanly on Drop 2 ({bars} bars in)") with { RunUpBars = bars };
    }

    /// <summary>
    /// Incoming Drop 1 lands on the outgoing track's <see cref="TrackSections.OutroStart"/>, and
    /// the outgoing track exits completely ON that drop (zero post-drop overlap). Used when Drop 2
    /// is missing, untrusted, or clashes with vocals.
    /// </summary>
    private static TransitionPlan? OutroHandover(TrackStructure out_, TrackStructure in_, TrackSections o, TrackSections i, int maxBars = 16)
    {
        if (in_.Drop1 is not { } inDrop) return null;
        double bar = o.BarSeconds;
        int bars = QuantiseDown(Math.Min((inDrop - i.IntroStart) / bar, maxBars));
        if (bars < 8) return null;
        double source = SnapToBarGrid(o.OutroStart - bars * bar, out_, bar);
        double target = EntryForDrop(inDrop, out_, in_, bars);
        FitStart(ref source, ref target, out_, in_);
        if (source < 0 || target < 0 || o.OutroStart > o.OutroEnd + 1e-6) return null;
        return Build(PlannedTransitionKind.OutroHandover, out_, in_, source, target, bars, bar,
            $"Drop Handover · exits cleanly as main section ends ({bars} bars in)") with { RunUpBars = bars };
    }

    private static TransitionPlan? Rolling(TrackStructure out_, TrackStructure in_, TrackSections o, TrackSections i, int maxRunUp = 16)
    {
        if (in_.Drop1 is not { } inDrop) return null;
        double bar = o.BarSeconds;
        // The run-up before the drop (incoming build under the outgoing main section), then up to
        // 16 bars after (outgoing outro under the incoming drop).
        int after = QuantiseDown(Math.Min(Math.Min((inDrop - i.IntroStart) / bar, o.OutroBars), 16));
        if (after < 8) return null;
        int before = maxRunUp > 16 ? Math.Max(after, QuantiseDown(Math.Min((inDrop - i.IntroStart) / bar, maxRunUp))) : after;
        double source = SnapToBarGrid(o.OutroStart - before * bar, out_, bar);
        double target = EntryForDrop(inDrop, out_, in_, before);
        FitStart(ref source, ref target, out_, in_);
        if (source < 0 || target < 0) return null;
        return HoldForVocal(Build(PlannedTransitionKind.Rolling, out_, in_, source, target, before + after, bar,
            $"Rolling · drop lands as the outgoing main section ends ({before}+{after} bars)") with { RunUpBars = before }, out_, in_, o);
    }

    private static TransitionPlan? DropSync(TrackStructure out_, TrackStructure in_, TrackSections o, TrackSections i, int maxRunUp = 16)
    {
        if (out_.Drop2 is not { } outDrop || in_.Drop1 is not { } inDrop) return null;
        double bar = o.BarSeconds;
        int after = QuantiseDown(Math.Min((inDrop - i.IntroStart) / bar, 16));
        if (after < 8) return null;
        int before = maxRunUp > 16 ? Math.Max(after, QuantiseDown(Math.Min((inDrop - i.IntroStart) / bar, maxRunUp))) : after;
        double source = BeatLinesBefore(outDrop, out_, before);
        double target = EntryForDrop(inDrop, out_, in_, before);
        FitStart(ref source, ref target, out_, in_);
        // The outgoing track must still be playing through the part after the drops.
        if (source < 0 || target < 0 || outDrop + after * bar > o.OutroEnd) return null;
        return HoldForVocal(Build(PlannedTransitionKind.DropSync, out_, in_, source, target, before + after, bar,
            $"Drop Sync · both drops land together ({before}+{after} bars)") with { RunUpBars = before }, out_, in_, o);
    }

    /// <summary>A double drop never holds the outgoing track longer than this after the drop.</summary>
    public const int MaxHoldBars = 32;

    /// <summary>Bars over which the outgoing track leaves once its vocal is done.</summary>
    private const int HoldFadeBars = 2;

    /// <summary>A voice this close to the phrase line counts as finished (breath, reverb, timing error).</summary>
    private const double VoiceToleranceSeconds = 0.3;

    /// <summary>
    /// Lets the outgoing vocal finish after a double drop. The plain shape starts fading the outgoing track on the
    /// drop, which cut "Believe Again" in the middle of its last line. When the outgoing track sings after the drop,
    /// it stays at full level (its bass still swaps on the drop) until the first 8-bar line where the voice rests,
    /// at most <see cref="MaxHoldBars"/> after the drop, and leaves there, on the incoming track's phrase.
    /// The plan is unchanged when nothing is known about the vocal, when the incoming track sings at the same
    /// time, or when no such line fits before the outgoing track ends or the incoming one is mixed out itself.
    /// </summary>
    internal static TransitionPlan HoldForVocal(TransitionPlan plan, TrackStructure out_, TrackStructure in_, TrackSections o)
    {
        if (plan.RunUpBars is not { } runUp) return plan;
        if (Voice(out_) is not { } voice) return HoldForUntimedVocal(plan, out_, in_, runUp);
        if (voice.Count == 0) return plan;
        double bar = o.BarSeconds;
        double drop = plan.SourceTriggerSeconds + runUp * bar;
        int after = plan.DurationBars - runUp;
        if (!voice.Any(v => v.Overlaps(drop + VoiceToleranceSeconds, after * bar - VoiceToleranceSeconds))) return plan;

        // The incoming track plays tempo-matched, so its own seconds pass at this rate during the mix.
        double rate = TempoFold.Ratio(out_.Bpm, in_.Bpm);
        double inDrop = plan.TargetTriggerSeconds + runUp * bar * rate;
        double inLimit = in_.Drop2 is { } nextDrop && nextDrop > inDrop
            ? nextDrop - (in_.Drop2Countdowns.Contains(LongRunUpBars) ? LongRunUpBars : 16) * BarSeconds(in_.Bpm)
            : in_.DurationSeconds;

        for (int hold = after; hold <= MaxHoldBars; hold += 8)
        {
            double end = drop + hold * bar;
            // Longer than the plain plan only where both tracks have the room for it.
            if (hold > after && (end > o.OutroEnd + 1e-6 || inDrop + hold * bar * rate > inLimit + 0.05)) break;
            if (Voice(in_)?.Any(v => v.Overlaps(inDrop, hold * bar * rate)) == true) break; // two singers at once
            if (voice.Any(v => v.Start < end - VoiceToleranceSeconds && v.End > end + VoiceToleranceSeconds)) continue;

            double voiceEnd = voice.Where(v => v.Start < end - VoiceToleranceSeconds).Max(v => v.End);
            double fadeStart = Math.Clamp(voiceEnd, end - HoldFadeBars * bar, end - bar / BeatsPerBar);
            double seconds = (runUp + hold) * bar;
            return plan with
            {
                DurationBars = runUp + hold,
                DurationSeconds = seconds,
                OutgoingHoldShare = (fadeStart - plan.SourceTriggerSeconds) / seconds,
                Reason = plan.Reason.Replace($"({runUp}+{after} bars)", $"({runUp}+{hold} bars)", StringComparison.Ordinal)
                    + " · holds until the vocal ends",
            };
        }
        return plan;
    }

    /// <summary>
    /// The outgoing track sings, but only the words are known, not when. Fading it from the drop would then very
    /// likely fade a voice (91 of 126 measured singing tracks sing within 16 bars of their second drop), so it stays
    /// at full level through the window it already had and leaves on the phrase line at its end. The window isn't
    /// made longer on a guess, and nothing is held when the incoming track sings too, or may.
    /// </summary>
    private static TransitionPlan HoldForUntimedVocal(TransitionPlan plan, TrackStructure out_, TrackStructure in_, int runUp)
    {
        if (!out_.SingsSomewhere || plan.DurationBars - runUp <= HoldFadeBars) return plan;
        double rate = TempoFold.Ratio(out_.Bpm, in_.Bpm);
        double barSeconds = plan.DurationSeconds / plan.DurationBars * rate;
        bool incomingSings = Voice(in_) is { } voice
            ? voice.Any(v => v.Overlaps(plan.TargetTriggerSeconds + runUp * barSeconds, (plan.DurationBars - runUp) * barSeconds))
            : in_.SingsSomewhere;
        if (incomingSings) return plan;
        return plan with
        {
            OutgoingHoldShare = (plan.DurationBars - HoldFadeBars) / (double)plan.DurationBars,
            Reason = plan.Reason + " · it sings, so it stays until the phrase ends",
        };
    }

    /// <summary>Where a track sings: measured sections first, else its timed lyrics; null when neither is known.</summary>
    private static IReadOnlyList<SLSKDONET.Engine.Analysis.VocalSection>? Voice(TrackStructure t) => t.VocalSections ?? t.LyricLines;

    /// <summary>
    /// One bar of overlap only: the outgoing track runs to its Drop 2, the incoming track starts
    /// one bar before its Drop 1, and both drops land together at the end of the one-bar window.
    /// This is deliberately stricter than <see cref="DropSync"/> (which needs 8/16 bars): it is an
    /// explicit preset for tempo-locked pairs with trustworthy drop cues, not an automatic default.
    /// </summary>
    private static TransitionPlan? OneBarDropSwap(TrackStructure out_, TrackStructure in_, TrackSections o, TrackSections i)
    {
        if (out_.Drop2 is not { } outDrop || in_.Drop1 is not { } inDrop) return null;
        double bar = o.BarSeconds;
        double source = outDrop - bar;
        double target = inDrop - bar;
        if (source < 0 || target < 0) return null;
        if (outDrop > o.OutroEnd + 1e-6) return null;

        var plan = Build(PlannedTransitionKind.OneBarDropSwap, out_, in_, source, target, 1, bar,
            $"1-Bar Drop Swap · one bar out from both drops ({outDrop:0.00}s / {inDrop:0.00}s)");
        // Build() snaps to the bar grid and honours shared mix markers; this preset's whole point
        // is the exact one-bar pre-drop offset, so keep the computed triggers bit-for-bit — unless
        // the DJ set an explicit Mix-Out/Mix-In marker, which wins (Build already applied it).
        if (out_.MixOutMarker is not null || in_.MixInMarker is not null) return plan;
        return plan with { SourceTriggerSeconds = source, TargetTriggerSeconds = target };
    }

    /// <summary>The moment <paramref name="bars"/> bars before a drop, on the track's own beats. Counted from
    /// the drop cue, not from the nearest bar line: a drop cue that isn't on the first beat of a grid bar was
    /// moved by up to two beats that way, so the bass swapped beside the drop.</summary>
    private static double BeatLinesBefore(double drop, TrackStructure t, double bars) =>
        SnapToBeatGrid(SnapToBeatGrid(drop, t) - bars * BarSeconds(t.Bpm), t);

    /// <summary>Where the incoming track enters so its drop is heard exactly on the swap, <paramref name="runUp"/>
    /// of the outgoing track's bars later. The incoming track plays tempo-matched, so more or less of its own
    /// time passes: at 4 % apart, 32 bars are more than a bar off without this.</summary>
    private static double EntryForDrop(double inDrop, TrackStructure out_, TrackStructure in_, int runUp) =>
        SnapToBeatGrid(SnapToBeatGrid(inDrop, in_) - runUp * BarSeconds(out_.Bpm) * SLSKDONET.Services.AudioPlayerService.TempoSyncRatio(out_.Bpm, in_.Bpm), in_);

    /// <summary>An entry this little before the start of the file is a matter of milliseconds in the grid, not a missing beat.</summary>
    private const double StartToleranceSeconds = 0.05;

    /// <summary>A drop exactly 16 bars in can put the entry a hair before 0:00. Both tracks then start that much later,
    /// so the drops still meet; without this the whole double drop was refused over 0.6 ms.</summary>
    private static void FitStart(ref double source, ref double target, TrackStructure out_, TrackStructure in_)
    {
        if (target >= 0 || target < -StartToleranceSeconds) return;
        source -= target / SLSKDONET.Services.AudioPlayerService.TempoSyncRatio(out_.Bpm, in_.Bpm);
        target = 0;
    }

    /// <summary>Nearest beat of the track: a stored tick, or the constant grid where there is none.</summary>
    private static double SnapToBeatGrid(double seconds, TrackStructure t)
    {
        double beat = BarSeconds(t.Bpm) / BeatsPerBar;
        return t.BeatGrid is { Count: >= 4 } ticks && seconds >= ticks[0] - beat / 2 && seconds <= ticks[^1] + beat / 2
            ? ticks[NearestTickIndex(ticks, seconds)]
            : SnapToGrid(seconds, t.FirstDownbeat, beat);
    }

    private static TransitionPlan Build(PlannedTransitionKind kind, TrackStructure out_, TrackStructure in_,
        double source, double target, int bars, double bar, string reason)
    {
        // A mix that is timed on drops arrives here on both tracks' beats already, counted from the drops.
        bool onDrops = kind is not PlannedTransitionKind.Relaxed and not PlannedTransitionKind.OneBarDropSwap;
        if (!onDrops) source = SnapToBarGrid(source, out_, bar);
        // The first bar line at or after 0, never a clamp to 0: an Intro cue at 0:00 on a track whose
        // first downbeat is at 2.41 s snaps to the bar line at -0.35 s, and clamping that to 0 entered
        // the incoming track half a beat off its grid (MixBenchmark #599: 340–390 ms flams).
        double inBar = BarSeconds(in_.Bpm);
        if (!onDrops) target = SnapToBarGrid(target, in_, inBar);
        if (target < 0) target += Math.Ceiling(-target / inBar - 1e-9) * inBar;
        // A shared mix cue is an explicit DJ decision, not another structural hint. It wins over
        // the planner's estimate while the pair-specific saved transition can still override it.
        if (out_.MixOutMarker is { } mixOut)
        {
            source = Math.Clamp(mixOut, 0, Math.Max(0, out_.DurationSeconds));
            reason += " · shared Mix-Out";
        }
        if (in_.MixInMarker is { } mixIn)
        {
            target = Math.Clamp(mixIn, 0, Math.Max(0, in_.DurationSeconds));
            reason += " · shared Mix-In";
        }
        double seconds = bars * bar;
        bool clash = VocalsClash(out_, source, in_, target, seconds);
        return new TransitionPlan(kind, source, target, bars, seconds, clash, reason);
    }

    /// <summary>Two voices for less than this are a breath or an ad-lib running into the next line, not a clash.</summary>
    private const double MinClashSeconds = 1.0;

    /// <summary>
    /// Both tracks sing at the same time while both are clearly audible (three quarters of the window). When it is
    /// known where each of them sings, only real simultaneous singing counts: a line that ends before the other
    /// voice starts is a hand-over. Otherwise any singing by both in the window counts, as nothing better is known.
    /// </summary>
    private static bool VocalsClash(TrackStructure out_, double source, TrackStructure in_, double target, double seconds)
    {
        if (Voice(out_) is not { } a || Voice(in_) is not { } b)
            return VocalsOverlap(out_, source, seconds) && VocalsOverlap(in_, target, seconds * 0.5);

        double rate = TempoFold.Ratio(out_.Bpm, in_.Bpm), end = source + seconds * 0.75, both = 0;
        foreach (var v in b)
        {
            double from = Math.Max(source, source + (v.Start - target) / rate);
            double to = Math.Min(end, source + (v.End - target) / rate);
            foreach (var u in a) both += Math.Max(0, Math.Min(to, u.End) - Math.Max(from, u.Start));
        }
        return both > MinClashSeconds;
    }

    /// <summary>
    /// Vocals of a track are active somewhere in [start, start+length). With measured sections (#672) or timed lyrics that is
    /// exact: a breakdown between two choruses is free. Without them only the first-to-last span is known, so a
    /// track whose "vocals" span nearly all of it (a detector reading everything as voice) isn't treated as a
    /// clash source — that would block every mix.
    /// </summary>
    public static bool VocalsOverlap(TrackStructure t, double start, double length)
    {
        if (Voice(t) is { } sections)
            return sections.Any(s => s.Overlaps(start, length));
        if (t.VocalStart is not { } vs || t.VocalEnd is not { } ve || ve <= vs) return false;
        if (t.DurationSeconds > 0 && (ve - vs) / t.DurationSeconds > 0.85) return false;
        return vs < start + length && ve > start;
    }

    /// <summary>Largest of 32/16/8 bars that fits in <paramref name="availableBars"/>; 8 when less.</summary>
    public static int QuantiseDown(double availableBars) =>
        PhraseLengths.FirstOrDefault(p => p <= availableBars + 0.01, 8);

    public static double BarSeconds(double bpm) => BeatsPerBar * 60.0 / (bpm > 0 ? bpm : 174.0);

    /// <summary>
    /// Nearest bar line on the track's grid. When real <see cref="TrackStructure.BeatGrid"/> ticks
    /// exist and cover <paramref name="seconds"/>, snaps to the nearest bar tick (every 4th tick
    /// from the downbeat tick) so tracks whose ticks drift from a constant-BPM grid still land
    /// on-beat (#601 MX2). Falls back to <see cref="SnapToGrid"/> outside the tick span or when
    /// no beat grid is available.
    /// </summary>
    public static double SnapToBarGrid(double seconds, TrackStructure t, double bar)
    {
        var ticks = t.BeatGrid;
        if (ticks is not { Count: >= 4 } || seconds < ticks[0] - bar * 0.5 || seconds > ticks[^1] + bar * 0.5)
            return SnapToGrid(seconds, t.FirstDownbeat, bar);

        int downbeatIdx = NearestTickIndex(ticks, t.FirstDownbeat);
        int targetIdx = NearestTickIndex(ticks, seconds);
        int offsetFromDownbeat = targetIdx - downbeatIdx;
        int barIndex = (int)Math.Round(offsetFromDownbeat / (double)BeatsPerBar);
        int snappedIdx = downbeatIdx + barIndex * BeatsPerBar;

        // If the nearest bar tick falls outside the stored tick list, keep the constant-grid fallback.
        if (snappedIdx < 0 || snappedIdx >= ticks.Count)
            return SnapToGrid(seconds, t.FirstDownbeat, bar);

        return ticks[snappedIdx];
    }

    private static int NearestTickIndex(IReadOnlyList<double> ticks, double seconds)
    {
        int lo = 0, hi = ticks.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (ticks[mid] < seconds) lo = mid + 1; else hi = mid;
        }
        if (lo > 0 && Math.Abs(ticks[lo - 1] - seconds) <= Math.Abs(ticks[lo] - seconds))
            return lo - 1;
        return lo;
    }

    /// <summary>Nearest bar line on the track's grid.</summary>
    public static double SnapToGrid(double seconds, double firstDownbeat, double bar)
    {
        if (bar <= 0) return seconds;
        double n = Math.Round((seconds - firstDownbeat) / bar);
        return firstDownbeat + n * bar;
    }

    private static string PctText(TrackStructure a, TrackStructure b) =>
        MixOutBpm(a) is var o && o > 0 ? SLSKDONET.Utils.NumFormat.F(TempoFold.RelativeDifference(o, MixInBpm(b)) * 100, 0) + "%" : "?";

    private static void AddIfNotNull<T>(this List<T> list, T? item) where T : class
    {
        if (item != null) list.Add(item);
    }
}

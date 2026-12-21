using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Engine.Analysis;

namespace SLSKDONET.Engine.Transitions;

public enum EnhancedMixDeck
{
    Current,
    Incoming,
    Following,
}

public enum MixAutomationBand
{
    Gain,
    LowEq,
    MidEq,
    HighEq,
    VocalDuck,
}

/// <summary>One automation instruction on the mix timeline, in seconds from the window start.</summary>
public sealed record MixAutomationEvent(
    double TimeSeconds,
    EnhancedMixDeck Deck,
    MixAutomationBand Band,
    double Value,
    double RampSeconds = 0);

public sealed record BassOwnershipSpan(
    double StartSeconds,
    double EndSeconds,
    EnhancedMixDeck? Owner,
    double CrossfadeSeconds);

public sealed record VocalDuckWindow(
    double StartSeconds,
    double EndSeconds,
    EnhancedMixDeck DuckedDeck,
    double DepthDb);

public sealed record EnhancedMixOptions
{
    public bool AutomaticBassOwnership { get; init; } = true;
    public int BassSwitchBars { get; init; } = 8;
    public bool VocalDucking { get; init; } = true;
    public double VocalDuckDb { get; init; } = -12.0;
}

public sealed record EnhancedMixCandidate(
    TransitionPlan Plan,
    double Score,
    bool LeavesRunwayForFollowing,
    IReadOnlyList<string> Conflicts);

/// <summary>
/// A deterministic look-ahead decision for A -> B with C considered before committing the A -> B
/// handover. All times in events are relative to the start of the primary transition window.
/// </summary>
public sealed record EnhancedMixPlan(
    TransitionPlan Primary,
    TransitionPlan? Following,
    IReadOnlyList<MixAutomationEvent> Automation,
    IReadOnlyList<BassOwnershipSpan> BassSpans,
    IReadOnlyList<VocalDuckWindow> VocalDucks,
    IReadOnlyList<EnhancedMixCandidate> Candidates,
    IReadOnlyList<string> Conflicts,
    string Summary);

/// <summary>
/// First pure planning slice of the enhanced DJ engine. It evaluates the existing pair plans for
/// A -> B, looks at B -> C to reject choices that consume B's runway, and emits explicit bass and
/// vocal automation on a common timeline. Standard transition planning is unchanged; callers opt in.
/// </summary>
public static class EnhancedMixPlanner
{
    private static readonly PlannedTransitionKind[] Kinds =
    [
        PlannedTransitionKind.DropSync,
        PlannedTransitionKind.Rolling,
        PlannedTransitionKind.DropHandover,
        PlannedTransitionKind.OutroHandover,
        PlannedTransitionKind.Relaxed,
    ];

    public static EnhancedMixPlan? Plan(
        TrackStructure current,
        TrackStructure incoming,
        TrackStructure? following = null,
        EnhancedMixOptions? options = null)
    {
        options ??= new EnhancedMixOptions();
        var incomingNext = following is null
            ? null
            : TransitionPlanner.Plan(incoming, following, compatibility: 75, allowDoubleDrop: true);

        var candidates = new List<EnhancedMixCandidate>();
        foreach (var kind in Kinds)
        {
            var plan = TransitionPlanner.PlanKind(current, incoming, kind);
            if (plan is null) continue;

            var (ducks, conflicts) = PlanVocalDucks(current, incoming, plan, options);
            bool safe = incomingNext is null
                || plan.TargetTriggerSeconds + plan.DurationSeconds <= incomingNext.SourceTriggerSeconds + 1e-6;
            if (!safe) conflicts = conflicts.Append("leaves no runway for the following track").ToList();

            double score = kind switch
            {
                PlannedTransitionKind.DropSync => 30,
                PlannedTransitionKind.Rolling => 28,
                PlannedTransitionKind.DropHandover => 22,
                PlannedTransitionKind.OutroHandover => 19,
                _ => 12,
            };
            score += (1 - Math.Abs(current.Energy - incoming.Energy)) * 4;
            if (incomingNext is not null) score += safe ? 12 : -30;
            if (ducks.Count > 0) score += 4;
            score -= conflicts.Count * 18;
            candidates.Add(new(plan, score, safe, conflicts));
        }

        var chosen = candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Plan.DurationBars).FirstOrDefault();
        if (chosen == null) return null;

        var planChosen = chosen.Plan;
        var (chosenDucks, chosenConflicts) = PlanVocalDucks(current, incoming, planChosen, options);
        var bass = BuildBassSpans(planChosen, incoming, options);
        var events = BuildEvents(bass, chosenDucks);
        int switches = Math.Max(0, bass.Count - 1);
        static string Length(TransitionPlan p) => p.RunUpBars is > 0
            ? $"{p.RunUpBars}-bar run-up"
            : $"{p.DurationBars} bars";
        string next = following is null ? "no following track" : incomingNext is null
            ? "no safe handover from the incoming track"
            : $"{incomingNext.PresetName} · {Length(incomingNext)}";
        string summary = $"{planChosen.PresetName} · {Length(planChosen)} · {switches} bass handoff(s) · next: {next}";
        return new(planChosen, incomingNext, events, bass, chosenDucks, candidates, chosenConflicts, summary);
    }

    private static (List<VocalDuckWindow> Ducks, List<string> Conflicts) PlanVocalDucks(
        TrackStructure outgoing, TrackStructure incoming, TransitionPlan plan, EnhancedMixOptions options)
    {
        var ducks = new List<VocalDuckWindow>();
        var conflicts = new List<string>();
        if (!options.VocalDucking)
            return (ducks, plan.VocalClash ? ["vocal clash while ducking is disabled"] : conflicts);

        var outVocals = VocalWindows(outgoing, plan.SourceTriggerSeconds, plan.DurationSeconds);
        var inVocals = VocalWindows(incoming, plan.TargetTriggerSeconds, plan.DurationSeconds);
        bool measured = outgoing.VocalSections is not null || incoming.VocalSections is not null;
        foreach (var v in outVocals)
        {
            if (inVocals.Any(x => x.Start < v.End - 1e-6 && x.End > v.Start + 1e-6))
                conflicts.Add("both tracks sing at the same time");
            else if (inVocals.Count > 0 || plan.VocalClash || measured)
                ducks.Add(new(v.Start, v.End, EnhancedMixDeck.Incoming, options.VocalDuckDb));
        }
        foreach (var v in inVocals)
        {
            if (outVocals.Any(x => x.Start < v.End - 1e-6 && x.End > v.Start + 1e-6))
                continue; // already recorded as a simultaneous-vocal conflict
            ducks.Add(new(v.Start, v.End, EnhancedMixDeck.Current, options.VocalDuckDb));
        }
        if (plan.VocalClash && !measured) conflicts.Add("vocal clash is flagged but sections are not measured");
        return (ducks.OrderBy(d => d.StartSeconds).ToList(), conflicts);
    }

    private static List<(double Start, double End)> VocalWindows(
        TrackStructure track, double startSeconds, double durationSeconds)
    {
        var result = new List<(double Start, double End)>();
        if (track.VocalSections is { } sections)
        {
            foreach (var s in sections)
            {
                double start = Math.Max(0, s.Start - startSeconds);
                double end = Math.Min(durationSeconds, s.End - startSeconds);
                if (end > start) result.Add((start, end));
            }
        }
        else if (track.VocalStart is { } vs && track.VocalEnd is { } ve && ve > vs)
        {
            double start = Math.Max(0, vs - startSeconds);
            double end = Math.Min(durationSeconds, ve - startSeconds);
            if (end > start) result.Add((start, end));
        }
        return result;
    }

    private static List<BassOwnershipSpan> BuildBassSpans(
        TransitionPlan plan, TrackStructure incoming, EnhancedMixOptions options)
    {
        double end = plan.DurationSeconds;
        if (!options.AutomaticBassOwnership || end <= 0)
            return [new(0, end, null, 0)];

        double bar = 240.0 / Math.Max(1, incoming.Bpm);
        double beat = 60.0 / Math.Max(1, incoming.Bpm);
        int switchBars = Math.Max(1, options.BassSwitchBars);
        double step = switchBars * bar;
        double quarterBeat = beat / 4;
        double drop = Math.Clamp((plan.RunUpBars ?? Math.Max(1, plan.DurationBars / 2)) * bar, 0, end);
        var spans = new List<BassOwnershipSpan>();
        if (drop > 0) spans.Add(new(0, drop, EnhancedMixDeck.Current, 0));
        double at = drop;
        var owner = EnhancedMixDeck.Incoming;
        while (at < end - 1e-6)
        {
            double next = Math.Min(end, at + step);
            spans.Add(new(at, next, owner, quarterBeat));
            owner = owner == EnhancedMixDeck.Incoming ? EnhancedMixDeck.Current : EnhancedMixDeck.Incoming;
            at = next;
        }
        return spans;
    }

    private static List<MixAutomationEvent> BuildEvents(
        IReadOnlyList<BassOwnershipSpan> spans, IReadOnlyList<VocalDuckWindow> ducks)
    {
        var events = new List<MixAutomationEvent>();
        foreach (var span in spans)
        {
            if (span.Owner is not { } owner) continue;
            var other = owner == EnhancedMixDeck.Incoming ? EnhancedMixDeck.Current : EnhancedMixDeck.Incoming;
            events.Add(new(span.StartSeconds, owner, MixAutomationBand.LowEq, 1, span.CrossfadeSeconds));
            events.Add(new(span.StartSeconds, other, MixAutomationBand.LowEq, 0, span.CrossfadeSeconds));
        }
        foreach (var duck in ducks)
        {
            double gain = Math.Pow(10, duck.DepthDb / 20.0);
            events.Add(new(duck.StartSeconds, duck.DuckedDeck, MixAutomationBand.MidEq, gain));
            events.Add(new(duck.StartSeconds, duck.DuckedDeck, MixAutomationBand.HighEq, gain));
            events.Add(new(duck.EndSeconds, duck.DuckedDeck, MixAutomationBand.MidEq, 1));
            events.Add(new(duck.EndSeconds, duck.DuckedDeck, MixAutomationBand.HighEq, 1));
        }
        return events.OrderBy(e => e.TimeSeconds).ToList();
    }
}

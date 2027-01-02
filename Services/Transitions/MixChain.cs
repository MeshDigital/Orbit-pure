using SLSKDONET.Engine.Transitions;

namespace SLSKDONET.Services.Transitions;

/// <summary>
/// What a mix leaves of a track for the mix after it. The mix into a track ends at some point of that track
/// (later when a loop makes it longer); the mix out of it has to start after that.
/// </summary>
public static class MixChain
{
    /// <summary>Where the mix is over, in the incoming track's seconds; null when it has no planned points.</summary>
    public static double? EndInIncoming(PlaybackTransitionDecision mix)
    {
        if (mix.TargetTriggerSeconds is not { } start) return null;
        double bpm = mix.OutgoingBpm is > 0 and var known ? known : mix.IncomingBpm;
        if (bpm <= 0) return null;
        double window = mix.Model.DurationBeats * 60.0 / bpm;
        if (Loop(mix, window, bpm) is { } loop && loop.Start >= mix.SourceTriggerSeconds!.Value - HoldLoopSpan.Tolerance) window += loop.Extra;
        return start + window * AudioPlayerService.TempoSyncRatio(mix.OutgoingBpm, mix.IncomingBpm);
    }

    /// <summary>The first moment of the outgoing track the mix needs: its mix-out, or the loop before it.</summary>
    public static double? StartInOutgoing(PlaybackTransitionDecision mix)
    {
        if (mix.SourceTriggerSeconds is not { } start) return null;
        double bpm = mix.OutgoingBpm is > 0 and var known ? known : mix.IncomingBpm;
        return bpm > 0 && Loop(mix, mix.Model.DurationBeats * 60.0 / bpm, bpm) is { } loop && loop.Start < start ? loop.Start : start;
    }

    private static HoldLoopSpan? Loop(PlaybackTransitionDecision mix, double window, double bpm) =>
        mix.SourceTriggerSeconds is { } at ? mix.Model.HoldLoop?.Resolve(at, window, bpm, mix.OutgoingStructure?.DurationSeconds ?? 0) : null;
}

/// <summary>The mixes on both sides of the one being edited, as far as they limit it.</summary>
/// <param name="PreviousEnd">Where the mix into the outgoing track ends, in that track's seconds.</param>
/// <param name="NextStart">Where the mix out of the incoming track starts, in that track's seconds.</param>
public sealed record MixNeighbours(double? PreviousEnd, double? NextStart);

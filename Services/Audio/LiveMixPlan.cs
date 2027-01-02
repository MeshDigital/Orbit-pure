using System;
using System.Collections.Generic;

namespace SLSKDONET.Services.Audio;

/// <summary>A moment in a mix where something audible changes hands, as a share (0–1) of its window.</summary>
public readonly record struct MixHandover(double Share, string Label);

/// <summary>
/// What a mix does to both tracks across its window, read from the mix bus's own automation
/// (<see cref="AutoMixBusSampleProvider.SampleShape"/>) so a drawing can't differ from the sound.
/// </summary>
public sealed record MixShape(
    IReadOnlyList<float> OutgoingGain,
    IReadOnlyList<float> IncomingGain,
    IReadOnlyList<MixHandover> Handovers);

/// <summary>
/// The mix the player has armed, or is playing (<see cref="IsRunning"/>): exactly what the mix bus was
/// given, with the start clamped to fit the track, the length at the playing tempo and the real tempo
/// match. The planner's decision is only the request; this is the outcome.
/// </summary>
public sealed record LiveMixPlan
{
    /// <summary>The file mixing in, as it was preloaded.</summary>
    public required string IncomingFilePath { get; init; }
    public string? PresetName { get; init; }
    /// <summary>The technique, or null for the plain fade between tracks without a transition.</summary>
    public TransitionType? Technique { get; init; }
    /// <summary>Where the mix starts in the outgoing track, in that track's own seconds.</summary>
    public double OutgoingStartSeconds { get; init; }
    /// <summary>Where the incoming track comes in, in its own seconds.</summary>
    public double IncomingStartSeconds { get; init; }
    /// <summary>The loop the outgoing track is held in, in its own seconds; null without one.</summary>
    public SLSKDONET.Engine.Transitions.HoldLoopSpan? Loop { get; init; }
    /// <summary>Length of the mix in real (clock) seconds, with the loop's extra time when it runs during the mix.</summary>
    public double DurationSeconds { get; init; }
    /// <summary>Track seconds per real second of each track during the mix.</summary>
    public double OutgoingSpeed { get; init; } = 1;
    public double IncomingSpeed { get; init; } = 1;
    public double OutgoingDuration { get; init; }
    public double IncomingDuration { get; init; }
    /// <summary>BPM of the files; 0 when unknown.</summary>
    public double OutgoingBpm { get; init; }
    public double IncomingBpm { get; init; }
    /// <summary>One beat at the tempo the mix plays at, in real seconds.</summary>
    public double BeatSeconds { get; init; }
    public bool IsRunning { get; init; }
    /// <summary>The correction by ear in this mix (<see cref="MixNudge.Milliseconds"/>); 0 without one.</summary>
    public double NudgeMilliseconds { get; init; }
    /// <summary>What the mix lays together without that correction: seconds of the outgoing and of the incoming track.</summary>
    public (double Outgoing, double Incoming) Planned { get; init; }
    /// <summary>How well the two tracks are lined up; null while Sync is off, because then nobody measured it.</summary>
    public SLSKDONET.Engine.Transitions.MixSync? Sync { get; init; }
    public required MixShape Shape { get; init; }
}

using System;

namespace SLSKDONET.Engine.Transitions;

/// <summary>Where the outgoing track loops around a mix.</summary>
public enum HoldLoopPlacement
{
    /// <summary>The bars right before the mix-out repeat; the next track comes in later, at the same point of the music.</summary>
    Before,
    /// <summary>The last bars of the mix repeat; the next track plays on and the outgoing one stops later.</summary>
    During,
}

/// <summary>
/// The loop a transition holds the outgoing track in. <paramref name="Repeats"/> counts the extra passes, so
/// the loop adds <c>Bars × Repeats</c> bars. A saved loop cue gives its own <paramref name="CueStart"/> and
/// <paramref name="CueEnd"/> (track seconds); otherwise the loop follows the mix-out point.
/// </summary>
public sealed record HoldLoopSettings(HoldLoopPlacement Placement, int Bars, int Repeats, double? CueStart = null, double? CueEnd = null)
{
    public const int MaxRepeats = 32;

    /// <summary>The part of the outgoing track that repeats, or null when it doesn't fit there.</summary>
    /// <param name="mixOut">Where the mix starts, in the outgoing track's own seconds.</param>
    /// <param name="windowSeconds">Length of the mix without the loop, in the outgoing track's own seconds.</param>
    public HoldLoopSpan? Resolve(double mixOut, double windowSeconds, double outgoingBpm, double trackSeconds)
    {
        int repeats = Math.Clamp(Repeats, 0, MaxRepeats);
        if (repeats == 0) return null;
        double start, end;
        if (CueStart is { } cueStart && CueEnd is { } cueEnd)
        {
            (start, end) = (cueStart, cueEnd);
        }
        else
        {
            if (outgoingBpm <= 0 || Bars <= 0) return null;
            end = Placement == HoldLoopPlacement.Before ? mixOut : mixOut + windowSeconds;
            start = end - Bars * 240.0 / outgoingBpm;
        }

        if (start < -Slack || end - start < 0.05 || (trackSeconds > 0 && end > trackSeconds + Slack)) return null;
        // A loop across the mix-out would bring the next track in on one of its passes, but nobody can say which.
        bool fits = Placement == HoldLoopPlacement.Before
            ? end <= mixOut + Slack
            : start >= mixOut - Slack && end <= mixOut + windowSeconds + Slack;
        return fits ? new HoldLoopSpan(Math.Max(0, start), end, repeats) : null;
    }

    private const double Slack = HoldLoopSpan.Tolerance;
}

/// <summary>
/// A part of a track that plays <see cref="Repeats"/> more times. <b>Played time</b> runs on during the loop,
/// where track time jumps back; the player, the preview and the drawings all convert with this.
/// </summary>
public readonly record struct HoldLoopSpan(double Start, double End, int Repeats)
{
    /// <summary>How far a mix point may be off the edge of the loop and still count as on it (seconds).</summary>
    public const double Tolerance = 0.02;

    public double Length => End - Start;
    /// <summary>Track seconds the loop adds.</summary>
    public double Extra => Length * Repeats;

    /// <summary>Which moment of the track sounds after <paramref name="played"/> seconds.</summary>
    public double TrackTime(double played)
    {
        if (played < End) return played;
        if (played >= End + Extra) return played - Extra;
        return Start + (played - End) % Length;
    }

    /// <summary>When a moment of the track sounds for the first time.</summary>
    public double PlayedTime(double track) => track < End - Tolerance ? track : track + Extra;

    /// <summary>Where a preview begins so the loop is heard from the bar before it.</summary>
    public double PreviewStart(double leadStart, double bpm) =>
        Math.Max(0, Math.Min(leadStart, Start - 240.0 / Math.Max(1, bpm)));
}

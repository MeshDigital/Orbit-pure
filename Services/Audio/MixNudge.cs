using System;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// A correction made by ear: how far the incoming track is moved against the outgoing one, and the two moments that
/// were laid on each other when it was made. It holds only while the mix still lays those beats together; once a cue,
/// a beat grid or Sync has changed that, the old correction would do harm.
/// </summary>
/// <param name="Milliseconds">Above 0 the incoming track is ahead: its beats come sooner.</param>
/// <param name="OutgoingSeconds">Where the mix would start in the outgoing track without the correction.</param>
/// <param name="IncomingSeconds">Where the incoming track comes in.</param>
public sealed record MixNudge(double Milliseconds, double OutgoingSeconds, double IncomingSeconds)
{
    /// <summary>One press of a nudge button.</summary>
    public const double StepMilliseconds = 10;
    /// <summary>Half a beat or more: that far off, the cue or the grid needs fixing instead.</summary>
    public const double MaxMilliseconds = 250;
    private const double Tolerance = 0.003;

    /// <summary>The mix lines the tracks up as it did when this was made (whole beats later is the same).</summary>
    public bool Fits(double outgoingSeconds, double incomingSeconds, double outgoingBpm)
    {
        if (Math.Abs(incomingSeconds - IncomingSeconds) > Tolerance) return false;
        double moved = outgoingSeconds - OutgoingSeconds;
        if (outgoingBpm > 0) moved = Math.IEEERemainder(moved, 60 / outgoingBpm);
        return Math.Abs(moved) <= Tolerance;
    }
}

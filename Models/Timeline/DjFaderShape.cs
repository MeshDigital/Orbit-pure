using System;

namespace SLSKDONET.Models.Timeline;

/// <summary>
/// How a DJ rides the faders through a cue-timed transition. Every position is a share (0–1) of the
/// transition window.
/// <list type="bullet">
/// <item>The incoming track plays from the start at <see cref="IncomingStartGain"/> with its bass cut.</item>
/// <item>It rises to full level between <see cref="RiseStart"/> and <see cref="RiseEnd"/>.</item>
/// <item>The bass moves to it in one step at <see cref="BassSwap"/>.</item>
/// <item>The outgoing track stays at full level until <see cref="OutgoingFadeStart"/>, then fades out by
/// the end of the window. At 1 it plays at full level to the end and leaves there.</item>
/// </list>
/// Mids and highs stay at full on both tracks.
/// </summary>
public sealed record DjFaderShape(
    float IncomingStartGain,
    double RiseStart,
    double RiseEnd,
    double BassSwap,
    double OutgoingFadeStart)
{
    /// <summary>The incoming level from its first beat: 85 %, so it is clearly audible.</summary>
    public const float DefaultIncomingStartGain = 0.85f;

    /// <summary>
    /// Drop Handover: the incoming track is louder from halfway and takes the bass three quarters in
    /// (bar 12 of 16). The outgoing track stays at full level until the incoming drop, where the
    /// window ends.
    /// </summary>
    public static DjFaderShape DropHandover { get; } = new(DefaultIncomingStartGain, 0.5, 0.75, 0.75, 1.0);

    /// <summary>
    /// Drop Sync and Rolling, with both drops at <paramref name="drop"/> (a share of the window). The
    /// incoming build plays without bass under the outgoing track, which stays at full level. The
    /// build rises to full level over the second half of the run-up, and the bass swaps on the drops.
    /// After the drops the outgoing track, now without bass, fades out over the rest of the window.
    /// Before this shape existed, these presets used a crossfade across the whole window, so the
    /// outgoing track faded from the first bar of the run-up. The mix then went quiet until the
    /// incoming drop.
    /// </summary>
    public static DjFaderShape DoubleDrop(double drop)
    {
        drop = Math.Clamp(drop, 0.05, 1.0);
        return new(DefaultIncomingStartGain, drop / 2, drop, drop, drop);
    }

    /// <summary>The shape a cue-timed preset rides, or null for presets that use the engine's own curves.
    /// <paramref name="bassSwapPoint"/> is where its drop sits in the window (null means the midpoint).</summary>
    public static DjFaderShape? ForPreset(string? presetName, double? bassSwapPoint) => presetName switch
    {
        "Drop Handover" => DropHandover,
        "Drop Sync" or "Rolling" => DoubleDrop(bassSwapPoint ?? 0.5),
        _ => null,
    };

    /// <summary>The same shape with every point kept in order and in range, after a handle is dragged.</summary>
    public DjFaderShape Normalised()
    {
        double swap = Math.Clamp(BassSwap, 0, 1);
        double riseEnd = Math.Clamp(RiseEnd, 0, 1);
        double riseStart = Math.Clamp(RiseStart, 0, riseEnd);
        return new(Math.Clamp(IncomingStartGain, 0f, 1f), riseStart, riseEnd, swap, Math.Clamp(OutgoingFadeStart, 0, 1));
    }

    /// <summary>Gains at <paramref name="timeProgress"/> (linear time through the window, 0–1).</summary>
    public (float OutGain, float InGain, bool BassSwapped) Evaluate(double timeProgress)
    {
        double t = Math.Clamp(timeProgress, 0.0, 1.0);
        double rise = RiseEnd > RiseStart
            ? Math.Clamp((t - RiseStart) / (RiseEnd - RiseStart), 0.0, 1.0)
            : (t >= RiseEnd ? 1.0 : 0.0);
        rise = rise * rise * (3 - 2 * rise); // smoothstep: no audible corner
        float inGain = (float)(IncomingStartGain + (1.0 - IncomingStartGain) * rise);

        float outGain = 1f;
        if (OutgoingFadeStart < 1.0 && t > OutgoingFadeStart)
        {
            double fade = (t - OutgoingFadeStart) / (1.0 - OutgoingFadeStart);
            outGain = (float)Math.Cos(Math.Clamp(fade, 0, 1) * Math.PI / 2); // equal-power fade out
        }
        return (outGain, inGain, t >= BassSwap);
    }
}

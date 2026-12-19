using System;

namespace SLSKDONET.Models;

/// <summary>Derived musical timing for the first detected structural drop.</summary>
public static class IntroTiming
{
    /// <summary>
    /// Converts seconds from track start to the first drop into approximate 4/4 bars.
    /// Returns null when either input is missing or invalid. Zero seconds is valid and yields zero bars.
    /// </summary>
    public static double? CalculateBars(double? timeTillDropSeconds, double? bpm)
    {
        if (timeTillDropSeconds is not { } seconds ||
            !double.IsFinite(seconds) || seconds < 0 ||
            bpm is not { } tempo ||
            !double.IsFinite(tempo) || tempo <= 0)
        {
            return null;
        }

        return seconds / (240.0 / tempo);
    }

    /// <summary>
    /// The first drop's position as Cue Forge shows it under the track length: "Drop at 87 s · ≈63
    /// bars", or "—" when it can't be worked out. It used to read "87 s · ≈63.1 bars" with nothing
    /// saying what the time was to.
    /// </summary>
    public static string DescribeDrop(double? timeTillDropSeconds, double? bpm) =>
        timeTillDropSeconds is { } seconds && CalculateBars(seconds, bpm) is { } bars
            ? SLSKDONET.Utils.NumFormat.Ui($"Drop at {seconds:0} s · ≈{bars:0} bars")
            : "—";
}

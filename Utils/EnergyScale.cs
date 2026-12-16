using System;

namespace SLSKDONET.Utils;

/// <summary>
/// The 1–10 energy a user sees, and how stored rules (0–1) compare with it. A rule that says 7 means
/// "the tracks that show 7", and an energy set by hand (#697) counts before the measured one.
/// </summary>
public static class EnergyScale
{
    /// <summary>The energy shown for a track; null when it has none.</summary>
    public static int? Score(int? manual, double? measured) =>
        manual ?? (measured is > 0 ? Clamp(measured.Value) : null);

    /// <summary>A stored lower limit as a score; null when it lets everything through.</summary>
    public static int? Lowest(double? storedMin) => storedMin is > 0 ? Clamp(storedMin.Value) : null;

    /// <summary>A stored upper limit as a score. Rounds down, so an old rule of 0.85 stays below 9.</summary>
    public static int? Highest(double? storedMax) =>
        storedMax is null ? null : Math.Clamp((int)Math.Floor(storedMax.Value * 10 + 1e-6), 0, 10);

    /// <summary>A track without energy only fails a lower limit, as before.</summary>
    public static bool Matches(int? manual, double? measured, double? storedMin, double? storedMax)
    {
        var score = Score(manual, measured) ?? 0;
        return (Lowest(storedMin) is not { } min || score >= min)
            && (Highest(storedMax) is not { } max || score <= max);
    }

    private static int Clamp(double energy) =>
        Math.Clamp((int)Math.Round(energy * 10, MidpointRounding.AwayFromZero), 1, 10);
}

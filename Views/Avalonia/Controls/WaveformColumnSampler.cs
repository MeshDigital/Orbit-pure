using System;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>A single display column sampled from the shared low/mid/high waveform arrays.</summary>
internal readonly record struct WaveformColumn(byte Low, byte Mid, byte High);

/// <summary>
/// Maps waveform samples to display columns. Downsampling uses per-band peaks so a short kick,
/// bass return or drop cannot disappear through averaging; sub-sample zoom interpolates smoothly.
/// </summary>
internal static class WaveformColumnSampler
{
    public static WaveformColumn Sample(
        byte[] low,
        byte[] mid,
        byte[] high,
        double startIndex,
        double endIndex)
    {
        if (low.Length == 0 || mid.Length != low.Length || high.Length != low.Length)
            return default;

        int last = low.Length - 1;
        int first = (int)Math.Clamp(Math.Floor(startIndex), 0, last);
        int end = (int)Math.Clamp(Math.Ceiling(endIndex), first + 1, low.Length);

        // A column at most one sample wide is interpolated. (Counting the samples it touches instead
        // sent narrow columns that straddle a sample boundary to the peak branch, which showed the
        // louder neighbour up to a column early.)
        if (endIndex - startIndex <= 1.0)
        {
            // Sample k covers [k, k+1) and describes its centre, k + 0.5. Interpolating at the
            // column's own centre in those terms keeps a zoomed-in waveform in time with the grid
            // and audio; reading sample k at index k drew everything half a sample (62.5 ms) early.
            double centre = Math.Clamp((startIndex + endIndex) / 2.0 - 0.5, 0, last);
            int at = (int)Math.Floor(centre);
            int next = Math.Min(at + 1, last);
            double fraction = centre - at;
            return new WaveformColumn(
                Interpolate(low, at, next, fraction),
                Interpolate(mid, at, next, fraction),
                Interpolate(high, at, next, fraction));
        }

        byte lowPeak = 0, midPeak = 0, highPeak = 0;
        for (int i = first; i < end; i++)
        {
            lowPeak = Math.Max(lowPeak, low[i]);
            midPeak = Math.Max(midPeak, mid[i]);
            highPeak = Math.Max(highPeak, high[i]);
        }
        return new WaveformColumn(lowPeak, midPeak, highPeak);
    }

    private static byte Interpolate(byte[] values, int first, int next, double fraction) =>
        (byte)Math.Clamp((int)Math.Round(values[first] + (values[next] - values[first]) * fraction), 0, 255);
}

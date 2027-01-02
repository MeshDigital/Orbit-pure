using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.Dsp;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>
/// Where the drums really hit, next to a beat grid. A grid can have the right tempo and the right beats and still sit
/// 20-40 ms beside the hits: two such tracks in a double drop are heard as two kicks although their grids meet exactly
/// (measured 2026-12-29: 23 % of 150 double drops were more than 20 ms apart). Pure.
/// </summary>
public static class GridHitCheck
{
    /// <summary>The hits lie at <paramref name="Offset"/> + <paramref name="PerBeat"/> × beat number after the grid's beats (seconds).</summary>
    /// <param name="Offset">For the grid's first beat.</param>
    /// <param name="PerBeat">Not 0 when the tempo is slightly off, so that the grid slides along the hits.</param>
    /// <param name="Middle">In the middle of what was measured: how far the grid is off as a whole.</param>
    public sealed record Hits(double Offset, double PerBeat, double Middle);

    /// <summary>Hits further from the beat than this belong to something else (a quarter beat is 86 ms at 174 BPM).</summary>
    private const double Reach = 0.08;
    /// <summary>What two bands, or two parts of the track, may differ and still name the same hit.</summary>
    private const double Agree = 0.008;
    private const int WindowBeats = 32, MinWindows = 5;
    private const double Hop = 0.001;
    private const int Edge = 5; // hops compared on either side of a hit
    /// <summary>How far a window's best moment must stand out from the average one.</summary>
    private const double Clear = 2.5;

    /// <summary>Null when the drums don't say it clearly: too few, or the bands or the parts of the track disagree.</summary>
    public static Hits? Measure(float[] mono, int sampleRate, IReadOnlyList<double> beats)
    {
        if (sampleRate < 8000 || beats.Count < WindowBeats * MinWindows) return null;
        // The snare and the body of the kick, and the attack of both. The lowest octaves are left out: a bass line
        // doesn't start on the beat, and a kick's own low end is too slow to time.
        var body = Rises(mono, sampleRate, 180, 2500);
        var attack = Rises(mono, sampleRate, 3000, null);

        var points = new List<(double Beat, double Offset)>();
        for (int first = 0; first + WindowBeats <= beats.Count; first += WindowBeats)
            if (Nearest(body, beats, first) is { } b && Nearest(attack, beats, first) is { } a && Math.Abs(a - b) <= Agree)
                points.Add((first + (WindowBeats - 1) / 2.0, (a + b) / 2));
        if (points.Count < MinWindows) return null;

        // The line most parts of the track agree on (medians, so a break with other drums doesn't pull it).
        var slopes = new List<double>();
        for (int i = 0; i < points.Count; i++)
            for (int j = i + 1; j < points.Count; j++)
                slopes.Add((points[j].Offset - points[i].Offset) / (points[j].Beat - points[i].Beat));
        double perBeat = Median(slopes);
        if (Math.Abs(perBeat) * beats.Count < Agree / 2) perBeat = 0; // within what can be measured
        double offset = Median(points.Select(p => p.Offset - perBeat * p.Beat));
        int agreeing = points.Count(p => Math.Abs(p.Offset - offset - perBeat * p.Beat) <= Agree);
        if (agreeing < MinWindows || agreeing < points.Count * 0.6) return null;
        return new Hits(offset, perBeat, offset + perBeat * (beats.Count - 1) / 2);
    }

    /// <summary>Seconds from the beats to the hits nearest to them, over one window; null when none stands out.</summary>
    private static double? Nearest(double[] rises, IReadOnlyList<double> beats, int first)
    {
        int reach = (int)Math.Round(Reach / Hop), used = 0;
        var sum = new double[2 * reach + 1];
        for (int k = first; k < first + WindowBeats; k++)
        {
            int centre = (int)Math.Round(beats[k] / Hop);
            if (centre - reach < 0 || centre + reach >= rises.Length) continue;
            used++;
            for (int i = 0; i < sum.Length; i++) sum[i] += rises[centre - reach + i];
        }
        if (used < WindowBeats / 2) return null;
        int best = Array.IndexOf(sum, sum.Max());
        if (best < 5 || best > sum.Length - 6 || sum[best] < Clear * sum.Average()) return null; // at the edge: still rising to a hit further away
        double left = sum[best - 1], right = sum[best + 1], bend = left - 2 * sum[best] + right;
        return (best - reach + (bend < 0 ? 0.5 * (left - right) / bend : 0)) * Hop;
    }

    /// <summary>Per millisecond, how much louder the band is just after than just before.</summary>
    private static double[] Rises(float[] mono, int rate, float from, float? to)
    {
        var high = BiQuadFilter.HighPassFilter(rate, from, 0.707f);
        var low = to is { } edge ? BiQuadFilter.LowPassFilter(rate, edge, 0.707f) : null;
        int frames = (int)(mono.Length / (rate * Hop));
        var sum = new double[frames + 1];
        int sample = 0;
        for (int f = 0; f < frames; f++)
        {
            double energy = 0;
            int start = sample, end = (int)((f + 1) * (rate * Hop)); // from the clock each time: 44.1 samples a hop must not add up to a drift
            for (; sample < end; sample++)
            {
                float y = high.Transform(mono[sample]);
                if (low != null) y = low.Transform(y);
                energy += y * y;
            }
            sum[f + 1] = sum[f] + energy / Math.Max(1, end - start);
        }
        var rises = new double[frames];
        for (int f = Edge; f + Edge < frames; f++)
        {
            double after = sum[f + Edge] - sum[f], before = sum[f] - sum[f - Edge];
            rises[f] = Math.Max(0, Math.Log((after + 5e-5) / (before + 5e-5))) * Math.Sqrt(after);
        }
        return rises;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
    }
}

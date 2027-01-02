using System;
using System.Collections.Generic;
using System.Linq;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>Whose beat grid the music backs.</summary>
public enum GridVerdict { Same, Orbit, Rekordbox, Unclear }

/// <summary>
/// Compares two beat grids of one file, and lets the audio decide when they differ. Pure.
/// Measured on 799 tracks whose grids differ between ORBIT and Rekordbox, with 200 equal ones as a control
/// (2026-12-30): Rekordbox was right on 317, ORBIT on 308, 174 stayed unclear; a deliberately wrong grid won
/// in about 2 % of the control cases (half a beat off: 3-5 %).
/// </summary>
public static class GridReferee
{
    private const int MinBeats = 64;
    private const double SameSeconds = 0.008, ClearlyBetter = 0.1;

    /// <summary>The BPM where a doubled tempo is how the music is counted: drum &amp; bass.</summary>
    private const double FastFrom = 160, FastTo = 190;

    /// <summary>Same tempo and the beats at the same moments (Rekordbox stores whole milliseconds).</summary>
    public static bool IsSame(IReadOnlyList<double> orbit, IReadOnlyList<double> rekordbox)
    {
        if (orbit.Count < 2 || rekordbox.Count < 2) return false;
        if (Math.Abs(Tempo(orbit) / Tempo(rekordbox) - 1) > 0.002) return false;
        var gaps = Gaps(orbit, rekordbox);
        if (gaps.Count == 0) return false;
        double mean = gaps.Average(), spread = Math.Sqrt(gaps.Average(g => (g - mean) * (g - mean)));
        return Math.Abs(gaps[gaps.Count / 2]) < SameSeconds && spread < SameSeconds;
    }

    /// <summary>Which grid the drums are on. Decodes nothing itself: <paramref name="mono"/> is the whole file.</summary>
    public static GridVerdict Decide(IReadOnlyList<double> orbit, IReadOnlyList<double> rekordbox, float[] mono, int sampleRate)
    {
        if (IsSame(orbit, rekordbox)) return GridVerdict.Same;
        if (orbit.Count < MinBeats || rekordbox.Count < MinBeats) return GridVerdict.Unclear;

        double ours = Tempo(orbit), theirs = Tempo(rekordbox), ratio = theirs / ours;
        if (ratio is > 1.98 and < 2.02 or > 0.495 and < 0.505)
        {
            // Every beat of the slow grid is on the fast one too, so the audio can't settle this; the way it's counted does.
            if (Math.Max(ours, theirs) is < FastFrom or > FastTo) return GridVerdict.Unclear;
            return ours > theirs ? GridVerdict.Orbit : GridVerdict.Rekordbox;
        }

        if (Math.Abs(ratio - 1) <= 0.002 && Math.Abs(BeatGridFitter.MedianOffsetBeats(orbit, rekordbox)) > 0.42)
            return HalfBeatCheck.Measure(mono, sampleRate, rekordbox) is { } half
                ? HalfBeatCheck.Score(half) switch
                {
                    >= HalfBeatCheck.SureBetweenTwo => GridVerdict.Rekordbox,
                    <= -HalfBeatCheck.SureBetweenTwo => GridVerdict.Orbit,
                    _ => GridVerdict.Unclear,
                }
                : GridVerdict.Unclear;

        var onsets = Onsets(mono, sampleRate, out double step);
        double better = Fit(onsets, step, rekordbox) - Fit(onsets, step, orbit); // NaN (too little music) stays unclear
        return better > ClearlyBetter ? GridVerdict.Rekordbox : better < -ClearlyBetter ? GridVerdict.Orbit : GridVerdict.Unclear;
    }

    private static double Tempo(IReadOnlyList<double> beats)
    {
        var gaps = Enumerable.Range(1, beats.Count - 1).Select(i => beats[i] - beats[i - 1]).Where(g => g > 0).OrderBy(g => g).ToList();
        // The middle half: the mean is finer than one gap in whole milliseconds, without the odd tempo jump.
        var middle = gaps.Skip(gaps.Count / 4).Take(Math.Max(1, gaps.Count / 2)).ToList();
        return middle.Count == 0 ? 0 : 60 / middle.Average();
    }

    /// <summary>Sorted distances from Rekordbox's beats in the middle half of the track to ORBIT's nearest beat.</summary>
    private static List<double> Gaps(IReadOnlyList<double> orbit, IReadOnlyList<double> rekordbox)
    {
        var gaps = new List<double>();
        int i = 0;
        for (int k = rekordbox.Count / 4; k < Math.Max(rekordbox.Count / 4 + 1, rekordbox.Count * 3 / 4); k++)
        {
            while (i + 1 < orbit.Count && Math.Abs(orbit[i + 1] - rekordbox[k]) <= Math.Abs(orbit[i] - rekordbox[k])) i++;
            gaps.Add(orbit[i] - rekordbox[k]);
        }
        gaps.Sort();
        return gaps;
    }

    /// <summary>Rise of the level below roughly 900 Hz (kick and snare body), in steps of 5 ms.</summary>
    private static float[] Onsets(float[] mono, int sampleRate, out double step)
    {
        int hop = Math.Max(1, sampleRate / 200), frames = mono.Length / hop;
        step = hop / (double)sampleRate;
        var level = new float[frames];
        double a = 1 - Math.Exp(-2 * Math.PI * 780 / sampleRate), y = 0, z = 0;
        for (int f = 0; f < frames; f++)
        {
            double sum = 0;
            for (int i = f * hop, end = i + hop; i < end; i++)
            {
                y += a * (mono[i] - y);
                z += a * (y - z);
                sum += z * z;
            }
            level[f] = (float)(10 * Math.Log10(sum / hop + 1e-6));
        }
        var rise = new float[frames];
        for (int f = 2; f < frames; f++) rise[f] = Math.Max(0, level[f] - level[f - 2]);
        return rise;
    }

    /// <summary>Onsets on the beats against those an eighth of a beat to either side of the eighth notes:
    /// 0 = the grid says nothing about this music, 1 = everything starts on it.</summary>
    private static double Fit(float[] onsets, double step, IReadOnlyList<double> beats)
    {
        double on = 0, off = 0;
        int used = 0;
        for (int i = 0; i + 1 < beats.Count; i++)
        {
            double gap = beats[i + 1] - beats[i];
            if (gap <= 0) continue;
            if (beats[i + 1] / step >= onsets.Length) break;
            on += Peak(beats[i]);
            off += (Peak(beats[i] + gap * 0.125) + Peak(beats[i] + gap * 0.375) + Peak(beats[i] + gap * 0.625) + Peak(beats[i] + gap * 0.875)) / 4;
            used++;
        }
        return used < MinBeats || on + off == 0 ? double.NaN : (on - off) / (on + off);

        double Peak(double time)
        {
            int centre = (int)(time / step);
            float best = 0;
            for (int f = Math.Max(0, centre - 5); f <= Math.Min(onsets.Length - 1, centre + 5); f++) best = Math.Max(best, onsets[f]);
            return best;
        }
    }
}

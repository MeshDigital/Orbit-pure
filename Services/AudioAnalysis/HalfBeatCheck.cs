using System;
using System.Collections.Generic;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>
/// Is a beat grid on the beat, or half a beat off? Measures how strongly the drums start on the grid's
/// beats and halfway between them, in three bands. Pure.
/// </summary>
public static class HalfBeatCheck
{
    public const int Slots = 8; // half beats in a bar

    /// <summary>Mean onset strength per half beat of the bar (slot 0 = the grid's first beat), per band.</summary>
    public sealed record Profile(double[] Low, double[] Mid, double[] High, int Beats, int ReturnsOnBeat, int ReturnsHalfway);

    /// <summary>A shorter grid says too little.</summary>
    public const int MinBeats = 64;

    /// <summary>The <see cref="Score"/> that settles which of two grids is right, and the one that is needed to
    /// move a grid without a second opinion. Measured on 1,393 tracks where ORBIT and Rekordbox agree
    /// (Tests/CueBenchmark --half-beat, 2026-12-28): at 1.2 the check called 14 of 411 good grids at 115-155 BPM wrong.</summary>
    public const double SureBetweenTwo = 0.8, SureAlone = 1.2;

    private const double HopSeconds = 0.005;
    private const double WindowSeconds = 0.03;

    /// <summary>
    /// Above zero the drums are on the grid's beats, below zero halfway between them; further from zero is surer.
    /// The middle band (snare, body of the kick) says most; hi-hats often play the off-beat, so they count least.
    /// </summary>
    public static double Score(Profile p) =>
        3 * OnBeatShare(p.Low) + 6 * OnBeatShare(p.Mid) + 2 * OnBeatShare(p.High)
        + 0.3 * Math.Clamp(p.ReturnsOnBeat - p.ReturnsHalfway, -3, 3);

    private static double OnBeatShare(double[] slots)
    {
        double on = 0, halfway = 0;
        for (int s = 0; s < Slots; s += 2) { on += slots[s]; halfway += slots[s + 1]; }
        return on + halfway > 0 ? (on - halfway) / (on + halfway) : 0;
    }

    /// <summary>Null when there is too little music or grid to say anything.</summary>
    public static Profile? Measure(float[] mono, int sampleRate, IReadOnlyList<double> beats)
    {
        if (sampleRate < 8000 || beats.Count < MinBeats) return null;
        int hop = Math.Max(1, (int)Math.Round(sampleRate * HopSeconds));
        double hopSeconds = hop / (double)sampleRate;
        int frames = mono.Length / hop;
        if (frames < 1000) return null;

        var low = Onsets(mono, hop, frames, Band(sampleRate, 0, 150));
        var mid = Onsets(mono, hop, frames, Band(sampleRate, 180, 900));
        var high = Onsets(mono, hop, frames, Band(sampleRate, 2000, 7000));

        var l = new double[Slots]; var m = new double[Slots]; var h = new double[Slots]; var n = new int[Slots];
        int w = (int)Math.Round(WindowSeconds / hopSeconds);
        int used = 0;
        for (int k = 0; k + 1 < beats.Count; k++)
        {
            double t0 = beats[k], t1 = beats[k + 1];
            if (t1 - t0 is < 0.2 or > 1.5) continue;
            used++;
            for (int half = 0; half < 2; half++)
            {
                int c = (int)Math.Round((t0 + half * (t1 - t0) / 2) / hopSeconds), s = k % 4 * 2 + half;
                if (c - w < 0 || c + w >= frames) continue;
                l[s] += Peak(low, c, w); m[s] += Peak(mid, c, w); h[s] += Peak(high, c, w); n[s]++;
            }
        }
        for (int s = 0; s < Slots; s++)
        {
            if (n[s] == 0) return null;
            l[s] /= n[s]; m[s] /= n[s]; h[s] /= n[s];
        }
        var (on, halfway) = BassReturns(mono, hop, frames, hopSeconds, sampleRate, beats);
        return new Profile(l, m, h, used, on, halfway);
    }

    /// <summary>Where the bass comes back after at least a beat without it: on a beat, or halfway between two.</summary>
    private static (int On, int Halfway) BassReturns(float[] mono, int hop, int frames, double hopSeconds, int rate, IReadOnlyList<double> beats)
    {
        var level = Levels(mono, hop, frames, Band(rate, 0, 120));
        double period = (beats[^1] - beats[0]) / (beats.Count - 1);
        int beat = (int)Math.Round(period / hopSeconds), attack = (int)Math.Round(0.04 / hopSeconds);
        int on = 0, halfway = 0, i = 0;
        var sum = new double[frames + 1];
        for (int f = 0; f < frames; f++) sum[f + 1] = sum[f] + level[f];
        for (int f = beat; f + 4 * beat < frames; f++)
        {
            double after = (sum[f + 4 * beat] - sum[f]) / (4 * beat);
            if (after < -30 || level[f + attack] < after - 3) continue;
            bool quiet = true;
            for (int k = f - beat; k < f && quiet; k++) quiet = level[k] < after - 10;
            if (!quiet) continue;
            // The steepest rise around here is the return.
            int best = f;
            for (int k = f - attack; k <= f + attack; k++) if (level[k + 2] - level[k - 2] > level[best + 2] - level[best - 2]) best = k;
            double t = best * hopSeconds;
            while (i + 2 < beats.Count && beats[i + 1] <= t) i++;
            double phase = (t - beats[i]) / (beats[i + 1] - beats[i]);
            if (phase is >= 0 and <= 1)
            {
                double d = Math.Min(phase, 1 - phase);
                if (d < 0.15) on++; else if (d > 0.35) halfway++;
            }
            f += 4 * beat;
        }
        return (on, halfway);
    }

    private static double Peak(float[] x, int centre, int w)
    {
        float best = 0;
        for (int i = centre - w; i <= centre + w; i++) best = Math.Max(best, x[i]);
        return best;
    }

    /// <summary>A band-pass made of two second-order Butterworth filters (cut below <paramref name="from"/>, above <paramref name="to"/>).</summary>
    private static Func<float, float> Band(int rate, double from, double to)
    {
        var lp = new Biquad(rate, to, highPass: false);
        if (from <= 0) return lp.Next;
        var hp = new Biquad(rate, from, highPass: true);
        return x => lp.Next(hp.Next(x));
    }

    /// <summary>Rise of the band's level (dB above a floor at 1/1000 of full scale) over 10 ms.</summary>
    private static float[] Onsets(float[] mono, int hop, int frames, Func<float, float> filter)
    {
        var level = Levels(mono, hop, frames, filter);
        var rise = new float[frames];
        for (int f = 2; f < frames; f++) rise[f] = Math.Max(0, level[f] - level[f - 2]);
        return rise;
    }

    private static float[] Levels(float[] mono, int hop, int frames, Func<float, float> filter)
    {
        var level = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            double sum = 0;
            for (int i = f * hop, end = i + hop; i < end; i++) { float y = filter(mono[i]); sum += y * y; }
            level[f] = (float)(10 * Math.Log10(sum / hop + 1e-6));
        }
        return level;
    }

    private sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;

        public Biquad(int rate, double hz, bool highPass)
        {
            double w = 2 * Math.PI * Math.Min(hz, rate * 0.45) / rate, cos = Math.Cos(w), alpha = Math.Sin(w) / Math.Sqrt(2);
            double a0 = 1 + alpha, edge = highPass ? 1 + cos : 1 - cos;
            (_b0, _b1, _b2) = (edge / 2 / a0, (highPass ? -edge : edge) / a0, edge / 2 / a0);
            (_a1, _a2) = (-2 * cos / a0, (1 - alpha) / a0);
        }

        public float Next(float x)
        {
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return (float)y;
        }
    }
}

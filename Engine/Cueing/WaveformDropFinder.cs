using System;
using System.Collections.Generic;
using System.Linq;

namespace SLSKDONET.Engine.Cueing;

/// <summary>A drop found in the stored waveform. <paramref name="Strength"/> is the height of the bass step
/// at the drop (0 = none, 1 = from silence to full level).</summary>
public readonly record struct WaveformDrop(double Time, float Strength);

/// <summary>
/// Finds drops in a track's stored tri-band waveform (<c>AudioFeaturesEntity.WaveformBlob</c>): the bar
/// where the bass comes back after a break and then stays.
///
/// Across 1,679 tracks that Rekordbox analysed, the average bass level goes from 0.35 in the bar before the
/// drop to 0.77 in the drop's first bar and holds there, in every genre. Each bar is therefore scored on how
/// much louder the next 8 bars are than the 8 before, how sharp the step is, and how full the section after it
/// is; the first bars that come close to the track's best score are the drops. The constants were chosen on
/// half of those tracks and checked on the other half (Tests/CueBenchmark --without-rekordbox).
/// </summary>
public static class WaveformDropFinder
{
    private const int WindowBars = 8;
    /// <summary>A bar must score best among this many bars on both sides.</summary>
    private const int PeakRadiusBars = 4;
    /// <summary>Minimum distance between two drops.</summary>
    private const int MinGapBars = 24;
    /// <summary>Share of the track's best score that still counts as a drop.</summary>
    private const double Threshold = 0.8;
    private const double MidHighWeight = 0.1;
    private const double SharpnessWeight = 0.3;
    /// <summary>A step this small is not a drop (a track whose bass never leaves).</summary>
    private const double MinStep = 0.05;
    /// <summary>How much steeper the step must be on another beat before the bar line is overruled.</summary>
    private const double OffBarMargin = 0.08;

    /// <param name="waveform">low | mid | high, one byte per sample and band.</param>
    /// <param name="sampleCount">Samples per band.</param>
    /// <param name="downbeat">Seconds of any bar line.</param>
    public static List<WaveformDrop> Find(byte[]? waveform, int sampleCount, double duration, double bpm, double downbeat)
    {
        var result = new List<WaveformDrop>();
        if (waveform is null || sampleCount <= 0 || waveform.Length < sampleCount * 3 || duration <= 0 || bpm <= 0) return result;

        double bar = 240.0 / bpm;
        double first = downbeat - Math.Floor(downbeat / bar) * bar;
        int bars = (int)((duration - first) / bar);
        if (bars < WindowBars * 4) return result;

        var bands = Enumerable.Range(0, 3).Select(b => new Band(waveform, b * sampleCount, sampleCount, duration)).ToArray();

        double TimeOf(int b) => first + b * bar;
        double Score(double t)
        {
            double Step(Band x) => x.Mean(t, t + WindowBars * bar) - x.Mean(t - WindowBars * bar, t);
            double level = bands[0].Mean(t, t + WindowBars * bar)
                           + MidHighWeight * (bands[1].Mean(t, t + WindowBars * bar) + bands[2].Mean(t, t + WindowBars * bar));
            return Step(bands[0]) + MidHighWeight * (Step(bands[1]) + Step(bands[2])) + level + SharpnessWeight * Edge(t);
        }
        double Edge(double t) => bands[0].Mean(t, t + bar) - bands[0].Mean(t - bar, t);

        var scores = new double[bars];
        for (int b = 0; b < bars; b++) scores[b] = Score(TimeOf(b));

        double earliest = Math.Max(duration * 0.05, 10), latest = duration * 0.9;
        var peaks = new List<int>();
        for (int b = 1; b < bars; b++)
        {
            if (TimeOf(b) < earliest || TimeOf(b) > latest) continue;
            bool best = true;
            for (int n = Math.Max(0, b - PeakRadiusBars); n <= Math.Min(bars - 1, b + PeakRadiusBars) && best; n++)
                best = scores[n] <= scores[b];
            if (best) peaks.Add(b);
        }
        if (peaks.Count == 0) return result;

        double top = peaks.Max(b => scores[b]);
        int last = int.MinValue / 2;
        foreach (int b in peaks)
        {
            if (scores[b] < Threshold * top || b - last < MinGapBars) continue;
            double t = TimeOf(b);
            double step = bands[0].Mean(t, t + WindowBars * bar) - bands[0].Mean(t - WindowBars * bar, t);
            if (step < MinStep && Edge(t) < MinStep) continue;

            // The bar line itself can be one to three beats off; then the bass returns between two lines.
            double at = t, edge = Edge(t) + OffBarMargin;
            for (int beat = -3; beat <= 3; beat++)
            {
                double candidate = t + beat * bar / 4;
                if (beat == 0 || candidate < 0 || Edge(candidate) <= edge) continue;
                (at, edge) = (candidate, Edge(candidate));
            }
            result.Add(new WaveformDrop(at, (float)Math.Clamp(Math.Max(step, Edge(at)), 0, 1)));
            last = b;
        }
        return result;
    }

    /// <summary>One band scaled to its own 95th percentile, with constant-time averages over any time span.</summary>
    private sealed class Band
    {
        private readonly double[] _sum;
        private readonly double _samplesPerSecond;

        public Band(byte[] waveform, int offset, int count, double duration)
        {
            var histogram = new int[256];
            for (int i = 0; i < count; i++) histogram[waveform[offset + i]]++;
            int loud = 255;
            for (int above = histogram[255]; loud > 0 && above < count * 0.05; above += histogram[loud]) loud--;

            _sum = new double[count + 1];
            for (int i = 0; i < count; i++) _sum[i + 1] = _sum[i] + waveform[offset + i] / (loud + 1.0);
            _samplesPerSecond = count / duration;
        }

        public double Mean(double from, double to)
        {
            int a = (int)Math.Clamp(Math.Round(from * _samplesPerSecond), 0, _sum.Length - 1);
            int b = (int)Math.Clamp(Math.Round(to * _samplesPerSecond), 0, _sum.Length - 1);
            return b > a ? (_sum[b] - _sum[a]) / (b - a) : 0;
        }
    }
}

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
    /// <summary>Stricter margin when bar phase comes from a Rekordbox or user-verified grid and Beat 1 already carries bass.</summary>
    private const double VerifiedOffBarMargin = 0.25;
    /// <summary>Minimum fraction of sustained drop bass Beat 1 must carry to keep a verified bar line.</summary>
    private const double ArrivalFloorRatio = 0.65;

    /// <param name="waveform">low | mid | high, one byte per sample and band.</param>
    /// <param name="sampleCount">Samples per band.</param>
    /// <param name="downbeat">Seconds of any bar line.</param>
    /// <param name="beatTimes">Optional stored per-beat timestamps (used when aligned with <paramref name="downbeat"/>).</param>
    /// <param name="trustBarPhase">True when bar phase comes from a Rekordbox or user-verified grid.</param>
    public static List<WaveformDrop> Find(
        byte[]? waveform,
        int sampleCount,
        double duration,
        double bpm,
        double downbeat,
        IReadOnlyList<double>? beatTimes = null,
        bool trustBarPhase = false)
    {
        var result = new List<WaveformDrop>();
        if (waveform is null || sampleCount <= 0 || waveform.Length < sampleCount * 3 || duration <= 0 || bpm <= 0) return result;

        var grid = Grid.Create(duration, bpm, downbeat, beatTimes);
        int bars = grid.BarCount;
        if (bars < WindowBars * 4) return result;

        var bands = Enumerable.Range(0, 3).Select(b => new Band(waveform, b * sampleCount, sampleCount, duration)).ToArray();

        double Edge(double t, double bar) => bands[0].Mean(t, t + bar) - bands[0].Mean(t - bar, t);
        double Score(int b)
        {
            double t = grid.TimeOfBar(b);
            double bar = grid.BarDurationAt(b);
            double Step(Band x) => x.Mean(t, t + WindowBars * bar) - x.Mean(t - WindowBars * bar, t);
            double level = bands[0].Mean(t, t + WindowBars * bar)
                           + MidHighWeight * (bands[1].Mean(t, t + WindowBars * bar) + bands[2].Mean(t, t + WindowBars * bar));
            return Step(bands[0]) + MidHighWeight * (Step(bands[1]) + Step(bands[2])) + level + SharpnessWeight * Edge(t, bar);
        }

        var scores = new double[bars];
        for (int b = 0; b < bars; b++) scores[b] = Score(b);

        double earliest = Math.Max(duration * 0.05, 10), latest = duration * 0.9;
        var peaks = new List<int>();
        for (int b = 1; b < bars; b++)
        {
            double t = grid.TimeOfBar(b);
            if (t < earliest || t > latest) continue;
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
            double t = grid.TimeOfBar(b);
            double bar = grid.BarDurationAt(b);
            double step = bands[0].Mean(t, t + WindowBars * bar) - bands[0].Mean(t - WindowBars * bar, t);
            if (step < MinStep && Edge(t, bar) < MinStep) continue;

            double at = RefineAroundBar(bands[0], grid, b, trustBarPhase, out double bestEdge);
            result.Add(new WaveformDrop(at, (float)Math.Clamp(Math.Max(step, bestEdge), 0, 1)));
            last = b;
        }
        return result;
    }

    /// <summary>
    /// Refines a non-waveform drop candidate to the sharpest bass-arrival beat within ±3 beats of
    /// its nearest bar line. Returns <paramref name="candidateTime"/> unchanged if the waveform is
    /// unavailable or shows no meaningful bass step near the candidate.
    /// </summary>
    public static double RefineDropTime(
        byte[]? waveform,
        int sampleCount,
        double duration,
        double bpm,
        double downbeat,
        double candidateTime,
        IReadOnlyList<double>? beatTimes = null,
        bool trustBarPhase = false)
    {
        if (waveform is null || sampleCount <= 0 || waveform.Length < sampleCount * 3 || duration <= 0 || bpm <= 0)
            return candidateTime;

        var grid = Grid.Create(duration, bpm, downbeat, beatTimes);
        if (grid.BarCount == 0) return candidateTime;

        int b = grid.NearestBar(candidateTime);
        var lowBand = new Band(waveform, 0, sampleCount, duration);
        double bar = grid.BarDurationAt(b);
        double Edge(double c) => lowBand.Mean(c, c + bar) - lowBand.Mean(c - bar, c);

        bool hasStep = Edge(grid.TimeOfBar(b)) >= MinStep;
        for (int beat = -3; beat <= 3 && !hasStep; beat++)
        {
            if (beat == 0) continue;
            if (grid.TryGetBeatTime(b, beat, out double c) && c >= 0 && Edge(c) >= MinStep)
                hasStep = true;
        }
        if (!hasStep) return candidateTime;

        return RefineAroundBar(lowBand, grid, b, trustBarPhase, out _);
    }

    private static double RefineAroundBar(Band lowBand, Grid grid, int b, bool trustBarPhase, out double chosenEdge)
    {
        double t = grid.TimeOfBar(b);
        double bar = grid.BarDurationAt(b);
        double beatSec = bar / 4.0;
        double Edge(double c) => lowBand.Mean(c, c + bar) - lowBand.Mean(c - bar, c);

        double dropBass = Math.Max(lowBand.Mean(t, t + 4 * bar), lowBand.Mean(t + bar, t + 5 * bar));
        double RefinementScore(double c)
        {
            double barEdge = Edge(c);
            if (barEdge <= 0) return barEdge;
            double firstBeat = lowBand.Mean(c, c + beatSec);
            double prevBeat = lowBand.Mean(c - beatSec, c);
            double localEdge = Math.Max(0.0, firstBeat - prevBeat);
            double arrival = dropBass > 1e-6 ? Math.Clamp(firstBeat / dropBass, 0.0, 1.0) : 1.0;
            double arrivalWeight = 0.2 + 0.8 * arrival * arrival;
            return (0.5 * barEdge + 0.5 * localEdge) * arrivalWeight;
        }

        // The bar line itself can be one to three beats off; require a stronger win when the bar
        // phase is trusted and Beat 1 already carries the drop bass so a fill can't pull it off bar.
        bool barHasBass = dropBass <= 1e-6 || lowBand.Mean(t, t + beatSec) >= dropBass * ArrivalFloorRatio;
        double margin = trustBarPhase && barHasBass ? VerifiedOffBarMargin : OffBarMargin;
        double at = t, bestScore = RefinementScore(t) + margin;
        for (int beat = -3; beat <= 3; beat++)
        {
            if (beat == 0) continue;
            if (!grid.TryGetBeatTime(b, beat, out double candidate) || candidate < 0) continue;
            double candidateScore = RefinementScore(candidate);
            if (candidateScore <= bestScore) continue;
            (at, bestScore) = (candidate, candidateScore);
        }

        chosenEdge = Edge(at);
        return at;
    }

    private readonly struct Grid
    {
        private readonly IReadOnlyList<double>? _beats;
        private readonly int _firstBarBeatIdx;
        private readonly double _firstBarTime;
        private readonly double _bar;

        public int BarCount { get; }

        private Grid(IReadOnlyList<double>? beats, int firstBarBeatIdx, double firstBarTime, double bar, int barCount)
        {
            _beats = beats;
            _firstBarBeatIdx = firstBarBeatIdx;
            _firstBarTime = firstBarTime;
            _bar = bar;
            BarCount = barCount;
        }

        public static Grid Create(double duration, double bpm, double downbeat, IReadOnlyList<double>? beatTimes)
        {
            double bar = 240.0 / bpm;
            if (beatTimes is { Count: >= 16 } && beatTimes[^1] > beatTimes[0])
            {
                int downbeatIdx = NearestIndex(beatTimes, downbeat);
                if (Math.Abs(beatTimes[downbeatIdx] - downbeat) <= (60.0 / bpm) * 0.5)
                {
                    int firstBarBeatIdx = downbeatIdx % 4;
                    int barCount = beatTimes.Count > firstBarBeatIdx
                        ? (beatTimes.Count - 1 - firstBarBeatIdx) / 4 + 1
                        : 0;
                    return new Grid(beatTimes, firstBarBeatIdx, 0, bar, barCount);
                }
            }

            double first = downbeat - Math.Floor(downbeat / bar) * bar;
            int bars = Math.Max(0, (int)((duration - first) / bar));
            return new Grid(null, 0, first, bar, bars);
        }

        public double TimeOfBar(int b) =>
            _beats is not null ? _beats[_firstBarBeatIdx + b * 4] : _firstBarTime + b * _bar;

        public bool TryGetBeatTime(int b, int beatOffset, out double time)
        {
            if (_beats is not null)
            {
                int idx = _firstBarBeatIdx + b * 4 + beatOffset;
                if (idx < 0 || idx >= _beats.Count) { time = 0; return false; }
                time = _beats[idx];
                return true;
            }
            time = _firstBarTime + b * _bar + beatOffset * (_bar / 4.0);
            return true;
        }

        public double BarDurationAt(int b)
        {
            if (_beats is not null)
            {
                int idx = _firstBarBeatIdx + b * 4;
                if (idx + 4 < _beats.Count && _beats[idx + 4] > _beats[idx])
                    return _beats[idx + 4] - _beats[idx];
                if (idx - 4 >= 0 && _beats[idx] > _beats[idx - 4])
                    return _beats[idx] - _beats[idx - 4];
            }
            return _bar;
        }

        public int NearestBar(double t)
        {
            if (_beats is not null)
            {
                int beatIdx = NearestIndex(_beats, t);
                int rel = beatIdx - _firstBarBeatIdx;
                int b = (int)Math.Round(rel / 4.0);
                return Math.Clamp(b, 0, BarCount - 1);
            }
            return Math.Clamp((int)Math.Round((t - _firstBarTime) / _bar), 0, BarCount - 1);
        }

        private static int NearestIndex(IReadOnlyList<double> beats, double t)
        {
            int lo = 0, hi = beats.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (beats[mid] < t) lo = mid + 1; else hi = mid;
            }
            if (lo > 0 && Math.Abs(beats[lo - 1] - t) <= Math.Abs(beats[lo] - t))
                return lo - 1;
            return lo;
        }
    }

    /// <summary>One band scaled to its own 95th percentile, with constant-time averages over any time span.</summary>
    private sealed class Band
    {
        private readonly double[] _sum;
        private readonly int _count;
        private readonly double _duration;
        private readonly double _samplesPerSecond;

        public Band(byte[] waveform, int offset, int count, double duration)
        {
            var histogram = new int[256];
            for (int i = 0; i < count; i++) histogram[waveform[offset + i]]++;
            int loud = 255;
            for (int above = histogram[255]; loud > 0 && above < count * 0.05; above += histogram[loud]) loud--;

            _sum = new double[count + 1];
            for (int i = 0; i < count; i++) _sum[i + 1] = _sum[i] + waveform[offset + i] / (loud + 1.0);
            _count = count;
            _duration = duration;
            _samplesPerSecond = count / duration;
        }

        private double PrefixAt(double t)
        {
            double pos = Math.Clamp(t * _samplesPerSecond, 0.0, _count);
            int i = (int)Math.Floor(pos);
            if (i >= _count) return _sum[_count];
            return _sum[i] + (pos - i) * (_sum[i + 1] - _sum[i]);
        }

        public double Mean(double from, double to)
        {
            double start = Math.Clamp(from, 0.0, _duration);
            double end = Math.Clamp(to, 0.0, _duration);
            double span = (end - start) * _samplesPerSecond;
            return span > 1e-6 ? (PrefixAt(end) - PrefixAt(start)) / span : 0;
        }
    }
}

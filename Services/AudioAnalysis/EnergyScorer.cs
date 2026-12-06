using System;
using System.Collections.Generic;
using System.Linq;
using NWaves.Transforms;
using NWaves.Windows;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>What <see cref="EnergyScorer"/> measures on the loud body of a track, each on a fixed scale.</summary>
/// <param name="IntegratedLufs">Integrated loudness (EBU R128) of the whole track.</param>
/// <param name="BassShare">Share of the spectrum's energy below 150 Hz, 0–1.</param>
/// <param name="BassHitsPerSecond">Kicks and bass notes per second: sharp rises (≥ 6 dB) of the 40–150 Hz level.</param>
/// <param name="OnsetsPerSecond">Note and drum onsets per second.</param>
/// <param name="BrightnessHz">Median spectral centroid.</param>
/// <param name="SpectralChange">Mean frame-to-frame change of the spectrum's shape, 0–1.</param>
public sealed record EnergyFeatures(
    double IntegratedLufs,
    double BassShare,
    double BassHitsPerSecond,
    double OnsetsPerSecond,
    double BrightnessHz,
    double SpectralChange);

/// <summary>
/// Track energy on the fixed 1–10 scale, and the same value as 0–1 (score = round(energy × 10)).
/// <see cref="LevelCurve"/> is the energy of every second on the same scale (0–1, 0 = silence); a
/// section's energy is read from it with <see cref="EnergyScorer.SectionScore"/>. Empty when the
/// score was built from features alone.
/// </summary>
public sealed record EnergyScore(int Score, float Energy, EnergyFeatures Features)
{
    public IReadOnlyList<float> LevelCurve { get; init; } = Array.Empty<float>();
}

/// <summary>
/// One energy score for every track on a fixed scale (#697), replacing EnergyScoringService
/// (Essentia descriptors) and the per-track min–max score EnergyAnalysisService gave.
///
/// Every feature is measured in absolute units (LUFS, Hz, onsets per second, …) on the loud body of
/// the track: the seconds within 12 dB of its loudest 10 %, so a long ambient intro doesn't pull a
/// club track down. Each feature is mapped to 0–1 between two fixed anchors and the weighted mean
/// becomes the score. Nothing depends on other tracks, so a score never changes because the library
/// grew.
///
/// The same anchors score every second of the track too (<see cref="EnergyScore.LevelCurve"/>), so a
/// section's energy is on the track's scale: a breakdown of a techno track and the drop of an ambient
/// one are comparable, which the old per-track min–max section scores were not.
///
/// The anchors and weights come from Tests/CueBenchmark --energy (the library's spread of each
/// feature, and how well it separates calm from intense genres). They are meant to be re-fitted
/// once tracks have hand-set energy (ManualEnergy): the benchmark reports the fit against those.
/// </summary>
public static class EnergyScorer
{
    private const int FftSize = 2048;
    private const int HopSize = 1024;

    // (low, high) anchor per feature: low maps to 0, high to 1, clamped. Anchors are the 5th and
    // 95th percentile of 357 library tracks (CueBenchmark --energy, 2026-12-05); the AUC is how
    // often an intense-genre track (DnB, techno, dubstep, …) beats a calm one (ambient, jazz, soul, …).
    internal static readonly (double Low, double High, double Weight) Loudness = (-13.4, -3.2, 1.0);   // AUC 0.94
    internal static readonly (double Low, double High, double Weight) BassShare = (0.26, 0.64, 1.0);   // AUC 0.67
    internal static readonly (double Low, double High, double Weight) Brightness = (2350, 5230, 1.0);  // AUC 0.86
    internal static readonly (double Low, double High, double Weight) Change = (0.257, 0.317, 1.0);    // AUC 0.68
    // Measured but not scored: neither separated calm from intense (AUC 0.53 and 0.32: dense,
    // compressed tracks have fewer *salient* onsets). Hand ratings can show whether they help.
    internal static readonly (double Low, double High, double Weight) BassHits = (1.8, 4.8, 0.0);
    internal static readonly (double Low, double High, double Weight) Onsets = (0.1, 2.6, 0.0);

    /// <summary>
    /// Measures and scores a decoded track (interleaved PCM). Null for audio too short or too quiet
    /// to measure.
    /// </summary>
    public static EnergyScore? Score(float[] interleaved, int channels, int sampleRate)
    {
        if (interleaved is null || sampleRate < 8000 || channels < 1) return null;
        var accumulator = new Accumulator(sampleRate, channels);
        accumulator.Add(interleaved);
        return accumulator.Finish();
    }

    /// <summary>Maps measured features to the 1–10 score.</summary>
    public static EnergyScore Score(EnergyFeatures f)
    {
        // ORBIT's convention everywhere (Library rating, exports): score = round(energy × 10), 1–10.
        // Energy 0 means "not measured" to many readers, so the calmest tracks keep 0.05.
        double energy = Math.Max(0.05, Combine(f));
        return new EnergyScore(ToScore(energy), (float)energy, f);
    }

    /// <summary>Measures <see cref="EnergyFeatures"/>; null when there's nothing to measure.</summary>
    public static EnergyFeatures? Measure(float[] interleaved, int channels, int sampleRate) =>
        Score(interleaved, channels, sampleRate)?.Features;

    /// <summary>
    /// The 1–10 energy of the stretch from <paramref name="startSeconds"/> to <paramref name="endSeconds"/>,
    /// read from a track's <see cref="EnergyScore.LevelCurve"/>: the mean of the seconds it covers. Null
    /// when the curve doesn't reach that stretch.
    /// </summary>
    public static int? SectionScore(IReadOnlyList<float> levelCurve, double startSeconds, double endSeconds)
    {
        if (levelCurve is null || levelCurve.Count == 0 || !(endSeconds > startSeconds)) return null;
        int from = Math.Clamp((int)Math.Floor(startSeconds), 0, levelCurve.Count);
        int to = Math.Clamp((int)Math.Ceiling(endSeconds), from, levelCurve.Count);
        if (to <= from) return null;
        double sum = 0;
        for (int i = from; i < to; i++) sum += levelCurve[i];
        return ToScore(sum / (to - from));
    }

    /// <summary>The stored form of a <see cref="EnergyScore.LevelCurve"/> ("[]" when there is none).</summary>
    public static string SerializeLevelCurve(IReadOnlyList<float>? levelCurve) =>
        levelCurve is null || levelCurve.Count == 0
            ? "[]"
            : "[" + string.Join(",", levelCurve.Select(v => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))) + "]";

    /// <summary>Reads a stored level curve; empty for NULL or "[]".</summary>
    /// <exception cref="System.Text.Json.JsonException">The stored value isn't a JSON array of numbers.</exception>
    public static float[] ParseLevelCurve(string? json) =>
        string.IsNullOrWhiteSpace(json) || json == "[]"
            ? Array.Empty<float>()
            : System.Text.Json.JsonSerializer.Deserialize<float[]>(json) ?? Array.Empty<float>();

    /// <summary>
    /// Section energies (1–10, in <paramref name="sections"/>' order) on the fixed scale, as stored in
    /// SegmentedEnergyJson; null when the curve doesn't cover the sections (old-scale rows).
    /// </summary>
    public static List<int>? SectionScores(IReadOnlyList<float> levelCurve, IEnumerable<(double Start, double End)> sections)
    {
        if (levelCurve.Count == 0) return null;
        var scores = new List<int>();
        foreach (var (start, end) in sections)
        {
            if (SectionScore(levelCurve, start, end) is not int score) return null;
            scores.Add(score);
        }
        return scores.Count > 0 ? scores : null;
    }

    private static int ToScore(double energy) =>
        Math.Clamp((int)Math.Round(energy * 10, MidpointRounding.AwayFromZero), 1, 10);

    /// <summary>Weighted mean of the features, each mapped 0–1 between its anchors.</summary>
    private static double Combine(EnergyFeatures f)
    {
        double sum = 0, weights = 0;
        void Add(double value, (double Low, double High, double Weight) anchor)
        {
            if (anchor.Weight <= 0) return;
            double x = (value - anchor.Low) / (anchor.High - anchor.Low);
            sum += anchor.Weight * Math.Clamp(x, 0, 1);
            weights += anchor.Weight;
        }

        Add(f.IntegratedLufs, Loudness);
        Add(f.BassShare, BassShare);
        Add(f.BassHitsPerSecond, BassHits);
        Add(f.OnsetsPerSecond, Onsets);
        Add(f.BrightnessHz, Brightness);
        Add(f.SpectralChange, Change);
        return weights > 0 ? sum / weights : 0;
    }

    /// <summary>
    /// Streaming form of <see cref="Score(float[], int, int)"/>: feed interleaved PCM in chunks of any
    /// size (a chunk may end mid-frame) and call <see cref="Finish"/> at the end. Only per-frame
    /// measurements are kept (a few numbers per 23 ms), never the audio, so a whole library can be
    /// re-scored straight from FFmpeg's output. The one-shot form is built on this, so both give
    /// identical results.
    /// </summary>
    public sealed class Accumulator
    {
        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly IntegratedLoudnessMeter.Accumulator _loudness;
        private readonly RealFft _fft = new(FftSize);
        private readonly float[] _window = Window.OfType(WindowType.Hann, FftSize);
        private readonly float[] _buffer = new float[FftSize];
        private readonly float[] _re = new float[FftSize];
        private readonly float[] _im = new float[FftSize];
        private readonly int _bins = FftSize / 2;
        private readonly double _binHz;
        private readonly int _bassLo, _bassHi;
        private double[] _shape = new double[FftSize / 2 + 1];
        private double[] _prevShape = new double[FftSize / 2 + 1];

        // Mono samples not yet consumed by a frame (a frame needs FftSize, then moves on by HopSize).
        private readonly float[] _pending = new float[FftSize];
        private int _pendingCount;
        private float _frameSum;
        private int _channel;
        private long _monoSamples;

        private readonly List<double> _frameDb = new();
        private readonly List<double> _bassShare = new();
        private readonly List<double> _bassDb = new();
        private readonly List<double> _centroid = new();
        private readonly List<double> _change = new();

        /// <exception cref="ArgumentOutOfRangeException">Sample rate below 8 kHz or no channels.</exception>
        public Accumulator(int sampleRate, int channels)
        {
            if (sampleRate < 8000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
            _sampleRate = sampleRate;
            _channels = channels;
            _loudness = new IntegratedLoudnessMeter.Accumulator(sampleRate, channels);
            _binHz = (double)sampleRate / FftSize;
            _bassLo = Math.Max(1, (int)Math.Round(40 / _binHz));
            _bassHi = Math.Max(_bassLo, (int)Math.Round(150 / _binHz));
        }

        /// <summary>Whole sample frames (one per channel set) added so far.</summary>
        public long Frames => _monoSamples;

        /// <summary>Gated integrated loudness of everything added so far (null for silence or
        /// under 400 ms), from the same meter the score uses.</summary>
        public double? IntegratedLufs => _loudness.GetIntegratedLufs();

        public void Add(ReadOnlySpan<float> interleaved)
        {
            _loudness.Add(interleaved);
            for (int i = 0; i < interleaved.Length; i++)
            {
                // Mono = the mean of the channels, in float, as analysis' ToMono does.
                _frameSum += interleaved[i];
                if (++_channel < _channels) continue;
                _channel = 0;
                float mono = _channels == 1 ? _frameSum : _frameSum / _channels;
                _frameSum = 0f;
                _monoSamples++;

                _pending[_pendingCount++] = mono;
                if (_pendingCount < FftSize) continue;

                ProcessFrame();
                // Keep the overlap: the next frame starts HopSize samples later.
                Array.Copy(_pending, HopSize, _pending, 0, FftSize - HopSize);
                _pendingCount = FftSize - HopSize;
            }
        }

        private void ProcessFrame()
        {
            double sq = 0;
            for (int i = 0; i < FftSize; i++)
            {
                float v = _pending[i];
                sq += v * v;
                _buffer[i] = v * _window[i];
            }
            _frameDb.Add(10 * Math.Log10(sq / FftSize + 1e-12));

            _fft.Direct(_buffer, _re, _im);
            double total = 0, bass = 0, magSum = 0, weighted = 0;
            for (int k = 1; k <= _bins; k++)
            {
                double p = (double)_re[k] * _re[k] + (double)_im[k] * _im[k];
                double m = Math.Sqrt(p);
                total += p;
                if (k >= _bassLo && k <= _bassHi) bass += p;
                magSum += m;
                weighted += m * k * _binHz;
                _shape[k] = m;
            }
            _bassShare.Add(total > 0 ? bass / total : 0);
            _bassDb.Add(10 * Math.Log10(bass + 1e-9));
            _centroid.Add(magSum > 0 ? weighted / magSum : 0);

            // Change of the spectrum's shape (normalised, so loudness doesn't count): 0 = same, 1 = all new.
            double diff = 0;
            if (magSum > 0)
            {
                for (int k = 1; k <= _bins; k++)
                {
                    _shape[k] /= magSum;
                    double d = _shape[k] - _prevShape[k];
                    if (d > 0) diff += d;
                }
            }
            _change.Add(_change.Count > 0 ? diff : 0);
            (_shape, _prevShape) = (_prevShape, _shape);
        }

        /// <summary>The track's score and per-second curve; null when there's nothing to measure.</summary>
        public EnergyScore? Finish()
        {
            var features = MeasureFeatures();
            if (features is null) return null;
            return Score(features) with { LevelCurve = BuildLevelCurve() };
        }

        private EnergyFeatures? MeasureFeatures()
        {
            if (_monoSamples < FftSize * 4)
                return null;

            double? lufs = _loudness.GetIntegratedLufs();
            if (lufs is null || lufs <= IntegratedLoudnessMeter.SilentMarker + 1)
                return null;

            int frames = _frameDb.Count;

            // The loud body: frames within 12 dB of the loudest 10 %.
            double loudRef = Percentile(_frameDb, 0.90);
            var body = Enumerable.Range(1, frames - 1).Where(f => _frameDb[f] >= loudRef - 12).ToArray();
            if (body.Length < 8)
                return null;
            double bodySeconds = body.Length * (double)HopSize / _sampleRate;

            var inBody = new bool[frames];
            foreach (var f in body) inBody[f] = true;

            // Bass hits: the 40–150 Hz level rising ≥ 6 dB within 3 frames (~70 ms), at least 100 ms
            // apart. Kicks and plucked bass do; pads and sustained sub-bass don't.
            int bassGap = Math.Max(1, (int)Math.Round(0.10 * _sampleRate / HopSize));
            int bassHits = 0, lastBass = -bassGap;
            for (int f = 3; f < frames; f++)
            {
                if (!inBody[f] || f - lastBass < bassGap) continue;
                if (_bassDb[f] - Math.Min(_bassDb[f - 1], Math.Min(_bassDb[f - 2], _bassDb[f - 3])) >= 6.0)
                {
                    bassHits++;
                    lastBass = f;
                }
            }

            // Onsets: peaks of spectral change clearly above its own surroundings (±0.5 s), at least
            // 50 ms apart — a fixed floor counted nearly every frame.
            int minGap = Math.Max(1, (int)Math.Round(0.05 * _sampleRate / HopSize));
            int half = Math.Max(1, (int)Math.Round(0.5 * _sampleRate / HopSize));
            var localMean = MovingAverage(_change, half);
            int onsets = 0, last = -minGap;
            for (int f = 1; f < frames - 1; f++)
            {
                if (!inBody[f] || f - last < minGap) continue;
                if (_change[f] > _change[f - 1] && _change[f] >= _change[f + 1] && _change[f] >= localMean[f] * 1.5 + 0.02)
                {
                    onsets++;
                    last = f;
                }
            }

            return new EnergyFeatures(
                IntegratedLufs: lufs.Value,
                BassShare: body.Average(f => _bassShare[f]),
                BassHitsPerSecond: bassHits / Math.Max(1e-6, bodySeconds),
                OnsetsPerSecond: onsets / Math.Max(1e-6, bodySeconds),
                BrightnessHz: Percentile(body.Select(f => _centroid[f]).ToArray(), 0.5),
                SpectralChange: body.Average(f => _change[f]));
        }

        /// <summary>
        /// Energy of every whole second, 0–1, with the track's anchors: that second's loudness
        /// (ungated, 10 × 100 ms), and the bass share, brightness and change of the frames that start
        /// in it. A second under the −70 LUFS gate is 0. Rounded to 0.01 (it is stored as JSON).
        /// </summary>
        private float[] BuildLevelCurve()
        {
            int seconds = (int)(_monoSamples / _sampleRate);
            var curve = new float[seconds];
            int frame = 1; // frame 0 has no change value, as in the body
            for (int s = 0; s < seconds; s++)
            {
                long end = (long)(s + 1) * _sampleRate;
                var bass = new List<double>();
                var bright = new List<double>();
                var change = new List<double>();
                for (; frame < _frameDb.Count && (long)frame * HopSize < end; frame++)
                {
                    bass.Add(_bassShare[frame]);
                    bright.Add(_centroid[frame]);
                    change.Add(_change[frame]);
                }

                double? lufs = _loudness.GetSegmentLufs(s * 10, 10);
                if (lufs is null || bass.Count == 0) continue; // silence (or no frame): 0
                var f = new EnergyFeatures(lufs.Value, bass.Average(), 0, 0, Percentile(bright, 0.5), change.Average());
                curve[s] = (float)Math.Round(Combine(f), 2);
            }
            return curve;
        }
    }

    private static double[] MovingAverage(IReadOnlyList<double> xs, int half)
    {
        var result = new double[xs.Count];
        double run = 0;
        int lo = 0, hi = -1;
        for (int i = 0; i < xs.Count; i++)
        {
            while (hi < Math.Min(xs.Count - 1, i + half)) run += xs[++hi];
            while (lo < i - half) run -= xs[lo++];
            result[i] = run / (hi - lo + 1);
        }
        return result;
    }

    private static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted[Math.Clamp((int)Math.Round((sorted.Length - 1) * p), 0, sorted.Length - 1)];
    }
}

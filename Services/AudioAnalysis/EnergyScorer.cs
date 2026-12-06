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

/// <summary>Track energy on the fixed 1–10 scale, and the same value as 0–1 (score = round(energy × 10)).</summary>
public sealed record EnergyScore(int Score, float Energy, EnergyFeatures Features);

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
    /// Measures and scores a decoded track. <paramref name="interleaved"/> is the PCM the loudness
    /// meter needs; <paramref name="mono"/> the same audio mixed down. Null for audio too short or
    /// too quiet to measure.
    /// </summary>
    public static EnergyScore? Score(float[] interleaved, int channels, float[] mono, int sampleRate)
    {
        var features = Measure(interleaved, channels, mono, sampleRate);
        return features is null ? null : Score(features);
    }

    /// <summary>Maps measured features to the 1–10 score.</summary>
    public static EnergyScore Score(EnergyFeatures f)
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

        // ORBIT's convention everywhere (Library rating, exports): score = round(energy × 10), 1–10.
        // Energy 0 means "not measured" to many readers, so the calmest tracks keep 0.05.
        double energy = Math.Max(0.05, weights > 0 ? sum / weights : 0);
        int score = Math.Clamp((int)Math.Round(energy * 10, MidpointRounding.AwayFromZero), 1, 10);
        return new EnergyScore(score, (float)energy, f);
    }

    /// <summary>Measures <see cref="EnergyFeatures"/>; null when there's nothing to measure.</summary>
    public static EnergyFeatures? Measure(float[] interleaved, int channels, float[] mono, int sampleRate)
    {
        if (mono is null || sampleRate <= 0 || mono.Length < FftSize * 4)
            return null;

        double? lufs = IntegratedLoudnessMeter.MeasureIntegratedLufs(interleaved, sampleRate, Math.Max(1, channels));
        if (lufs is null || lufs <= IntegratedLoudnessMeter.SilentMarker + 1)
            return null;

        int frames = (mono.Length - FftSize) / HopSize + 1;
        var fft = new RealFft(FftSize);
        var window = Window.OfType(WindowType.Hann, FftSize);
        var buffer = new float[FftSize];
        var re = new float[FftSize];
        var im = new float[FftSize];
        int bins = FftSize / 2;
        double binHz = (double)sampleRate / FftSize;
        int bassLo = Math.Max(1, (int)Math.Round(40 / binHz));
        int bassHi = Math.Max(bassLo, (int)Math.Round(150 / binHz));

        var frameDb = new double[frames];
        var bassShare = new double[frames];
        var bassDb = new double[frames];
        var centroid = new double[frames];
        var change = new double[frames];
        var shape = new double[bins + 1];
        var prevShape = new double[bins + 1];

        for (int f = 0; f < frames; f++)
        {
            int offset = f * HopSize;
            double sq = 0;
            for (int i = 0; i < FftSize; i++)
            {
                float v = mono[offset + i];
                sq += v * v;
                buffer[i] = v * window[i];
            }
            frameDb[f] = 10 * Math.Log10(sq / FftSize + 1e-12);

            fft.Direct(buffer, re, im);
            double total = 0, bass = 0, magSum = 0, weighted = 0;
            for (int k = 1; k <= bins; k++)
            {
                double p = (double)re[k] * re[k] + (double)im[k] * im[k];
                double m = Math.Sqrt(p);
                total += p;
                if (k >= bassLo && k <= bassHi) bass += p;
                magSum += m;
                weighted += m * k * binHz;
                shape[k] = m;
            }
            bassShare[f] = total > 0 ? bass / total : 0;
            bassDb[f] = 10 * Math.Log10(bass + 1e-9);
            centroid[f] = magSum > 0 ? weighted / magSum : 0;

            // Change of the spectrum's shape (normalised, so loudness doesn't count): 0 = same, 1 = all new.
            double diff = 0;
            if (magSum > 0)
            {
                for (int k = 1; k <= bins; k++)
                {
                    shape[k] /= magSum;
                    double d = shape[k] - prevShape[k];
                    if (d > 0) diff += d;
                }
            }
            change[f] = f > 0 ? diff : 0;
            (shape, prevShape) = (prevShape, shape);
        }

        // The loud body: frames within 12 dB of the loudest 10 %.
        double loudRef = Percentile(frameDb, 0.90);
        var body = Enumerable.Range(1, frames - 1).Where(f => frameDb[f] >= loudRef - 12).ToArray();
        if (body.Length < 8)
            return null;
        double bodySeconds = body.Length * (double)HopSize / sampleRate;

        var inBody = new bool[frames];
        foreach (var f in body) inBody[f] = true;

        // Bass hits: the 40–150 Hz level rising ≥ 6 dB within 3 frames (~70 ms), at least 100 ms
        // apart. Kicks and plucked bass do; pads and sustained sub-bass don't.
        int bassGap = Math.Max(1, (int)Math.Round(0.10 * sampleRate / HopSize));
        int bassHits = 0, lastBass = -bassGap;
        for (int f = 3; f < frames; f++)
        {
            if (!inBody[f] || f - lastBass < bassGap) continue;
            if (bassDb[f] - Math.Min(bassDb[f - 1], Math.Min(bassDb[f - 2], bassDb[f - 3])) >= 6.0)
            {
                bassHits++;
                lastBass = f;
            }
        }

        // Onsets: peaks of spectral change clearly above its own surroundings (±0.5 s), at least
        // 50 ms apart — a fixed floor counted nearly every frame.
        int minGap = Math.Max(1, (int)Math.Round(0.05 * sampleRate / HopSize));
        int half = Math.Max(1, (int)Math.Round(0.5 * sampleRate / HopSize));
        var localMean = MovingAverage(change, half);
        int onsets = 0, last = -minGap;
        for (int f = 1; f < frames - 1; f++)
        {
            if (!inBody[f] || f - last < minGap) continue;
            if (change[f] > change[f - 1] && change[f] >= change[f + 1] && change[f] >= localMean[f] * 1.5 + 0.02)
            {
                onsets++;
                last = f;
            }
        }

        return new EnergyFeatures(
            IntegratedLufs: lufs.Value,
            BassShare: body.Average(f => bassShare[f]),
            BassHitsPerSecond: bassHits / Math.Max(1e-6, bodySeconds),
            OnsetsPerSecond: onsets / Math.Max(1e-6, bodySeconds),
            BrightnessHz: Percentile(body.Select(f => centroid[f]).ToArray(), 0.5),
            SpectralChange: body.Average(f => change[f]));
    }

    private static double[] MovingAverage(double[] xs, int half)
    {
        var result = new double[xs.Length];
        double run = 0;
        int lo = 0, hi = -1;
        for (int i = 0; i < xs.Length; i++)
        {
            while (hi < Math.Min(xs.Length - 1, i + half)) run += xs[++hi];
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

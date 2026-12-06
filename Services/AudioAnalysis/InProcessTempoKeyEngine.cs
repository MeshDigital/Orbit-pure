using System;
using System.Collections.Generic;
using System.Linq;
using NWaves.Transforms;
using NWaves.Windows;
using SLSKDONET.Data.Analysis;
using SLSKDONET.Engine.Analysis;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>
/// In-process BPM / key / beat-grid / rhythm descriptor extraction using NWaves FFT over NAudio-decoded
/// PCM. This is the "NWaves/NAudio profile" alternative to the Essentia CLI: it produces the same
/// <see cref="TrackAnalysisOutput"/> shape the rest of the pipeline consumes, so
/// <see cref="BpmDetectionService"/>, <see cref="KeyDetectionService"/> and
/// <see cref="BeatgridDetectionService"/> run unchanged on its result.
///
///   BPM   — autocorrelation of a log-compressed spectral-flux onset envelope picks the tempo; the
///           octave is the one with autocorrelation support nearest DJ software's 88–176 BPM range;
///           a Fourier tempogram then refines it to 0.01 BPM and gives the beat phase.
///   Key   — 12-bin chroma (65 Hz – 2.1 kHz, every frame an equal vote) correlated
///           against Krumhansl and EDMA major/minor profiles.
///   Beats — a constant grid at that BPM and phase; <see cref="BeatGridFitter"/> refines it
///           downstream exactly as it does Essentia's ticks.
///
/// Measured against Rekordbox's beat grids with Tests/CueBenchmark --tempo-key (#698).
/// </summary>
public sealed class InProcessTempoKeyEngine
{
    private const int FftSize = 2048;
    private const int HopSize = 512;
    private const int MinBpm = 40;
    private const int MaxBpm = 208;

    private static readonly string[] NoteNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    // Krumhansl–Schmuckler key profiles (tonic-first), the standard MIR reference.
    private static readonly float[] KrumhanslMajor = [6.35f, 2.23f, 3.48f, 2.33f, 4.38f, 4.09f, 2.52f, 5.19f, 2.39f, 3.66f, 2.29f, 2.88f];
    private static readonly float[] KrumhanslMinor = [6.33f, 2.68f, 3.52f, 5.38f, 2.60f, 3.53f, 2.54f, 4.75f, 3.98f, 2.69f, 3.34f, 3.17f];
    // Essentia's EDMA profiles (major; minor is shared with Krumhansl in Essentia's reference).
    private static readonly float[] EdmaMajor = [6.86f, 2.39f, 3.50f, 2.62f, 4.14f, 3.64f, 2.41f, 4.84f, 2.37f, 3.46f, 2.29f, 2.53f];
    private static readonly float[] EdmaMinor = [6.33f, 2.68f, 3.52f, 5.38f, 2.60f, 3.53f, 2.54f, 4.75f, 3.98f, 2.69f, 3.34f, 3.17f];

    private readonly SpectralFluxNoveltyEngine _novelty = new();

    /// <summary>
    /// Analyses a mono PCM buffer and returns an <see cref="TrackAnalysisOutput"/>-shaped result. Returns
    /// an empty output (no rhythm/tonal/lowlevel) when the signal is too short to analyse, so callers
    /// degrade the same way they do when the Essentia binary is absent.
    /// </summary>
    public TrackAnalysisOutput Analyze(float[] mono, int sampleRate, double durationSeconds)
    {
        if (mono is null || mono.Length < FftSize || sampleRate <= 0)
            return new TrackAnalysisOutput();

        // Near-silent input (blank/corrupt file) has no tempo or key to detect.
        double rmsSq = 0;
        for (int i = 0; i < mono.Length; i++)
            rmsSq += (double)mono[i] * mono[i];
        if (Math.Sqrt(rmsSq / mono.Length) < 1e-6)
            return new TrackAnalysisOutput();

        // The structural novelty curve (100 ms Gaussian) still drives onset rate and danceability;
        // tempo and phase use a sharper onset envelope, because that smoothing blurs beats at DnB
        // speed (345 ms apart) enough to push the autocorrelation to half time.
        var novelty = _novelty.ComputeNoveltyFunction(mono, sampleRate, FftSize, HopSize);
        double hopSeconds = (double)HopSize / sampleRate;
        var onsets = OnsetEnvelope(mono, sampleRate);

        (float bpm, float confidence, float[] histogram) = EstimateTempo(onsets, hopSeconds);
        double onsetRate = CountOnsets(novelty, hopSeconds, durationSeconds);

        var (edma, krumhansl) = EstimateKey(mono, sampleRate);
        double phase = 0;
        if (bpm > 0)
            (bpm, phase) = RefineTempoAndPhase(onsets, hopSeconds, bpm);
        var ticks = SynthesiseBeats(durationSeconds, bpm, phase);
        (float centroid, float complexity, float rms, float dynamicComplexity) = ComputeLowLevel(mono, sampleRate);

        return new TrackAnalysisOutput
        {
            Rhythm = new RhythmData
            {
                Bpm = bpm,
                BpmHistogram = histogram,
                BpmHistogramFirstPeakWeight = confidence,
                OnsetRate = (float)onsetRate,
                Danceability = EstimateDanceability(onsetRate, confidence),
                Ticks = ticks,
            },
            Tonal = new TonalData
            {
                KeyEdma = edma,
                KeyKrumhansl = krumhansl,
            },
            LowLevel = new LowLevelData
            {
                SpectralCentroid = new StatsData { Mean = centroid },
                SpectralComplexity = new StatsData { Mean = complexity },
                Rms = new StatsData { Mean = rms },
                DynamicComplexity = dynamicComplexity,
            },
        };
    }

    // ── tempo ─────────────────────────────────────────────────────────────

    private static (float Bpm, float Confidence, float[] Histogram) EstimateTempo(float[] novelty, double hopSeconds)
    {
        int n = novelty.Length;
        if (n < 64)
            return (0f, 0f, Array.Empty<float>());

        int minLag = Math.Max(1, (int)Math.Round(60.0 / (MaxBpm * hopSeconds)));
        int maxLag = Math.Min(n - 1, (int)Math.Round(60.0 / (MinBpm * hopSeconds)));
        if (maxLag <= minLag)
            return (0f, 0f, Array.Empty<float>());

        // Unbiased autocorrelation (normalised by the overlap length at each lag).
        var ac = new double[maxLag + 1];
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double sum = 0;
            for (int i = lag; i < n; i++)
                sum += (double)novelty[i] * novelty[i - lag];
            ac[lag] = sum / (n - lag);
        }

        int bestLag = minLag;
        double bestAc = double.MinValue;
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            if (ac[lag] > bestAc) { bestAc = ac[lag]; bestLag = lag; }
        }

        // Parabolic interpolation around the peak for sub-lag precision — a whole-lag read at a
        // 512-sample hop quantises the tempo by ~1 BPM at DnB speeds; the true peak sits between lags.
        double refinedLag = bestLag;
        if (bestLag > minLag && bestLag < maxLag)
        {
            double denom = ac[bestLag - 1] - 2 * ac[bestLag] + ac[bestLag + 1];
            if (Math.Abs(denom) > 1e-12)
                refinedLag = bestLag + 0.5 * (ac[bestLag - 1] - ac[bestLag + 1]) / denom;
        }

        double rawBpm = 60.0 / (refinedLag * hopSeconds);
        rawBpm = ChooseOctave(rawBpm, ac, minLag, maxLag, hopSeconds);

        // Build a 1-BPM-bin histogram from the autocorrelation so BpmDetectionService's peakedness
        // and stability math (and its half-time correction) work on a real tempo distribution.
        var hist = new float[MaxBpm - MinBpm + 1];
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double bpm = 60.0 / (lag * hopSeconds);
            int bin = (int)Math.Round(bpm) - MinBpm;
            bin = Math.Clamp(bin, 0, hist.Length - 1);
            hist[bin] += (float)Math.Max(0, ac[lag]);
        }

        float maxMass = hist.Length > 0 ? hist.Max() : 0f;
        float totalMass = hist.Sum();
        if (maxMass > 0f)
            for (int i = 0; i < hist.Length; i++) hist[i] /= maxMass;

        float confidence = totalMass > 0f ? maxMass / totalMass : 0f;
        return ((float)Math.Round(rawBpm, 3), confidence, hist);
    }

    /// <summary>DJ software's usual display range: a track is shown at the octave inside it.</summary>
    internal const double PreferredMinBpm = 88.0;
    internal const double PreferredMaxBpm = 176.0;
    /// <summary>How much autocorrelation the other octave needs, relative to the peak, to be taken.</summary>
    internal const double OctaveSupportRatio = 0.5;
    private static readonly double[] OctaveFactors = [2.0, 3.0, 4.0, 0.5, 1.0 / 3.0, 0.25];

    /// <summary>
    /// The autocorrelation peak is often a multiple of the beat: the strongest periodicity of a
    /// DnB track is its half-time groove, and a strictly regular kick has equal peaks at 2, 3 and 4
    /// beats. Of the tempos ×1, ×2, ×3, ×4, ÷2, ÷3, ÷4 that the autocorrelation supports, take the
    /// best-supported one inside the preferred range; keep the peak when none is.
    /// </summary>
    private static double ChooseOctave(double bpm, double[] ac, int minLag, int maxLag, double hopSeconds)
    {
        double Support(double b)
        {
            double lag = 60.0 / (b * hopSeconds);
            int lo = (int)Math.Floor(lag), hi = lo + 1;
            if (lo < minLag || hi > maxLag) return 0;
            return Math.Max(0, Math.Max(ac[lo], ac[hi]));
        }

        double peak = Support(bpm);
        if (peak <= 0) return bpm;
        if (bpm is >= PreferredMinBpm and < PreferredMaxBpm) return bpm;

        double best = bpm, bestSupport = -1;
        foreach (double factor in OctaveFactors)
        {
            double candidate = bpm * factor;
            if (candidate is < PreferredMinBpm or >= PreferredMaxBpm) continue;
            double support = Support(candidate);
            if (support >= OctaveSupportRatio * peak && support > bestSupport)
            {
                best = candidate;
                bestSupport = support;
            }
        }
        return best;
    }

    /// <summary>
    /// Log-compressed spectral flux up to 8 kHz, minus a 0.5 s moving average, half-wave rectified
    /// and scaled to 0–1. One value per <see cref="HopSize"/>.
    /// </summary>
    private static float[] OnsetEnvelope(float[] mono, int sampleRate)
    {
        int frames = (mono.Length - FftSize) / HopSize + 1;
        if (frames < 3) return Array.Empty<float>();

        var fft = new RealFft(FftSize);
        var window = Window.OfType(WindowType.Hann, FftSize);
        var frame = new float[FftSize];
        var re = new float[FftSize];
        var im = new float[FftSize];
        int maxBin = Math.Min(FftSize / 2, (int)(8000.0 * FftSize / sampleRate));
        var prev = new float[maxBin + 1];
        var cur = new float[maxBin + 1];
        var flux = new float[frames];

        for (int f = 0; f < frames; f++)
        {
            int offset = f * HopSize;
            for (int i = 0; i < FftSize; i++) frame[i] = mono[offset + i] * window[i];
            fft.Direct(frame, re, im);
            float sum = 0;
            for (int k = 1; k <= maxBin; k++)
            {
                cur[k] = MathF.Log(1f + MathF.Sqrt(re[k] * re[k] + im[k] * im[k]));
                if (f > 0 && cur[k] > prev[k]) sum += cur[k] - prev[k];
            }
            flux[f] = sum;
            (prev, cur) = (cur, prev);
        }

        // Frame f covers [f*hop, f*hop + FftSize): shift by half a window so index i means time i*hop.
        int shift = FftSize / 2 / HopSize;
        int half = Math.Max(1, (int)Math.Round(0.25 * sampleRate / HopSize));
        var env = new float[frames];
        double run = 0;
        int count = 0;
        // Moving average via a sliding window over [i - half, i + half].
        for (int i = 0; i < Math.Min(frames, half); i++) { run += flux[i]; count++; }
        for (int i = 0; i < frames; i++)
        {
            int add = i + half, drop = i - half - 1;
            if (add < frames) { run += flux[add]; count++; }
            if (drop >= 0) { run -= flux[drop]; count--; }
            float v = flux[i] - (float)(run / count);
            int t = i + shift;
            if (t < frames) env[t] = Math.Max(0f, v);
        }

        float max = 0;
        foreach (var v in env) if (v > max) max = v;
        if (max > 1e-9f)
            for (int i = 0; i < env.Length; i++) env[i] /= max;
        return env;
    }

    /// <summary>
    /// Fourier tempogram around <paramref name="bpm"/> (±1.5 %, 0.01 BPM steps): the tempo whose
    /// sinusoid lines up best with the onsets over the whole track, and the phase of its first beat.
    /// </summary>
    private static (float Bpm, double PhaseSeconds) RefineTempoAndPhase(float[] onsets, double hopSeconds, float bpm)
    {
        if (onsets.Length < 64) return (bpm, 0);

        double bestMag = -1, bestBpm = bpm, bestRe = 0, bestIm = 0;
        for (double b = bpm * 0.985; b <= bpm * 1.015; b += 0.01)
        {
            double w = 2 * Math.PI * (b / 60.0) * hopSeconds; // radians per frame
            double sr = 0, si = 0;
            // Rotate a unit phasor instead of calling Sin/Cos per frame.
            double cr = 1, ci = 0, dr = Math.Cos(w), di = -Math.Sin(w);
            for (int i = 0; i < onsets.Length; i++)
            {
                float v = onsets[i];
                if (v > 0) { sr += v * cr; si += v * ci; }
                double nr = cr * dr - ci * di;
                ci = cr * di + ci * dr;
                cr = nr;
                if ((i & 1023) == 1023) { double m = Math.Sqrt(cr * cr + ci * ci); cr /= m; ci /= m; }
            }
            double mag = sr * sr + si * si;
            if (mag > bestMag) { bestMag = mag; bestBpm = b; bestRe = sr; bestIm = si; }
        }

        double period = 60.0 / bestBpm;
        // Pulses at phase + k*period give a sum with angle -2*pi*phase/period.
        double phase = -Math.Atan2(bestIm, bestRe) / (2 * Math.PI) * period;
        phase = ((phase % period) + period) % period;
        return ((float)Math.Round(bestBpm, 3), phase);
    }

    private static double CountOnsets(float[] novelty, double hopSeconds, double durationSeconds)
    {
        if (durationSeconds <= 0 || novelty.Length < 3)
            return 0;

        int count = 0;
        for (int i = 1; i < novelty.Length - 1; i++)
        {
            if (novelty[i] > novelty[i - 1] && novelty[i] >= novelty[i + 1] && novelty[i] >= 0.25f)
                count++;
        }
        return count / durationSeconds;
    }

    // ── key ───────────────────────────────────────────────────────────────

    private static (KeyData Edma, KeyData Krumhansl) EstimateKey(float[] mono, int sampleRate)
    {
        var chroma = ComputeChroma(mono, sampleRate);
        if (chroma is null)
            return (new KeyData(), new KeyData());

        var edma = BestKey(chroma, EdmaMajor, EdmaMinor);
        var krumhansl = BestKey(chroma, KrumhanslMajor, KrumhanslMinor);

        return (
            new KeyData { Key = edma.Key, Scale = edma.Scale, Strength = edma.Strength },
            new KeyData { Key = krumhansl.Key, Scale = krumhansl.Scale, Strength = krumhansl.Strength });
    }

    private static float[]? ComputeChroma(float[] mono, int sampleRate)
    {
        // 16384 points (2.7 Hz bins) resolve semitones down to the bass register; below 65 Hz the
        // kick and sub-bass carry no reliable pitch and, with 4096 points, outweighed everything:
        // nearly every track came out F major (#698).
        const int fftSize = 16384;
        const int hopSize = 8192;
        const double minFreq = 65.0;
        const double maxFreq = 2100.0;
        if (mono.Length < fftSize)
            return null;

        var fft = new RealFft(fftSize);
        var window = Window.OfType(WindowType.Hann, fftSize);
        var frame = new float[fftSize];
        var re = new float[fftSize];
        var im = new float[fftSize];
        var chroma = new double[12];
        var frameChroma = new double[12];
        var mags = new double[fftSize / 2 + 2];

        int frames = 0;
        for (int offset = 0; offset + fftSize <= mono.Length; offset += hopSize)
        {
            for (int i = 0; i < fftSize; i++)
                frame[i] = mono[offset + i] * window[i];

            fft.Direct(frame, re, im);

            Array.Clear(frameChroma);
            int kMin = Math.Max(1, (int)Math.Ceiling(minFreq * fftSize / sampleRate));
            int kMax = Math.Min(fftSize / 2, (int)(maxFreq * fftSize / sampleRate));
            for (int k = Math.Max(kMin, 1); k <= Math.Min(kMax, fftSize / 2 - 1); k++)
                mags[k] = Math.Sqrt((double)re[k] * re[k] + (double)im[k] * im[k]);
            mags[kMin - 1] = mags[kMax + 1] = 0;
            // Only spectral peaks count, as in Essentia's HPCP: summing every bin let the noise
            // floor vote, and higher semitones span more bins, so it favoured the same few keys.
            for (int k = kMin; k <= kMax; k++)
            {
                if (mags[k] <= mags[k - 1] || mags[k] < mags[k + 1]) continue;
                double freq = (double)k * sampleRate / fftSize;
                int midi = (int)Math.Round(12.0 * Math.Log2(freq / 440.0) + 69.0);
                int semitone = ((midi % 12) + 12) % 12;
                frameChroma[semitone] += mags[k] * mags[k];
            }

            // Every frame gets one vote, so loud passages don't decide the key alone.
            double frameSum = 0;
            for (int i = 0; i < 12; i++) frameSum += frameChroma[i];
            if (frameSum > 1e-6)
            {
                for (int i = 0; i < 12; i++) chroma[i] += frameChroma[i] / frameSum;
                frames++;
            }
        }

        if (frames == 0)
            return null;

        double norm = 0;
        for (int i = 0; i < 12; i++) norm += chroma[i] * chroma[i];
        norm = Math.Sqrt(norm);
        if (norm <= 1e-9)
            return null;

        var result = new float[12];
        for (int i = 0; i < 12; i++) result[i] = (float)(chroma[i] / norm);
        return result;
    }

    private static (string Key, string Scale, float Strength) BestKey(float[] chroma, float[] major, float[] minor)
    {
        float best = float.MinValue;
        string key = "C";
        string scale = "major";
        for (int root = 0; root < 12; root++)
        {
            float majorScore = Correlate(chroma, major, root);
            if (majorScore > best) { best = majorScore; key = NoteNames[root]; scale = "major"; }
            float minorScore = Correlate(chroma, minor, root);
            if (minorScore > best) { best = minorScore; key = NoteNames[root]; scale = "minor"; }
        }
        return (key, scale, best);
    }

    private static float Correlate(float[] chroma, float[] profile, int root)
    {
        // Expected chroma for a tonic at pitch class `root`: profile interval shifted onto it.
        var shifted = new float[12];
        for (int i = 0; i < 12; i++)
            shifted[i] = profile[((i - root) % 12 + 12) % 12];

        double meanX = 0, meanY = 0;
        for (int i = 0; i < 12; i++) { meanX += chroma[i]; meanY += shifted[i]; }
        meanX /= 12; meanY /= 12;

        double cov = 0, varX = 0, varY = 0;
        for (int i = 0; i < 12; i++)
        {
            double dx = chroma[i] - meanX;
            double dy = shifted[i] - meanY;
            cov += dx * dy;
            varX += dx * dx;
            varY += dy * dy;
        }

        if (varX <= 0 || varY <= 0) return 0f;
        return (float)(cov / Math.Sqrt(varX * varY));
    }

    // ── beats ─────────────────────────────────────────────────────────────

    private static float[] SynthesiseBeats(double durationSeconds, float bpm, double phase)
    {
        if (bpm <= 0 || durationSeconds <= 0)
            return Array.Empty<float>();

        double period = 60.0 / bpm;

        int count = (int)Math.Floor((durationSeconds - phase) / period) + 1;
        if (count <= 0)
            return Array.Empty<float>();

        var beats = new float[count];
        for (int k = 0; k < count; k++)
            beats[k] = (float)(phase + k * period);
        return beats;
    }

    // ── low-level descriptors ─────────────────────────────────────────────

    private static (float Centroid, float Complexity, float Rms, float DynamicComplexity) ComputeLowLevel(float[] mono, int sampleRate)
    {
        const int fftSize = 2048;
        const int hopSize = 1024;
        if (mono.Length < fftSize)
            return (0f, 0f, 0f, 0f);

        var fft = new RealFft(fftSize);
        var window = Window.OfType(WindowType.Hann, fftSize);
        var frame = new float[fftSize];
        var re = new float[fftSize];
        var im = new float[fftSize];

        double centroidSum = 0;
        double complexitySum = 0;
        var frameRms = new List<double>();
        int frames = 0;

        for (int offset = 0; offset + fftSize <= mono.Length; offset += hopSize)
        {
            double sumSq = 0;
            for (int i = 0; i < fftSize; i++)
            {
                frame[i] = mono[offset + i] * window[i];
                sumSq += frame[i] * frame[i];
            }
            frameRms.Add(Math.Sqrt(sumSq / fftSize));

            fft.Direct(frame, re, im);
            double totalMag = 0, weightedFreq = 0, sumMagSq = 0;
            for (int k = 1; k <= fftSize / 2; k++)
            {
                double mag = Math.Sqrt((double)re[k] * re[k] + (double)im[k] * im[k]);
                totalMag += mag;
                weightedFreq += mag * ((double)k * sampleRate / fftSize);
                sumMagSq += mag * mag;
            }

            if (totalMag > 0)
            {
                centroidSum += weightedFreq / totalMag;
                // Sparsity-based complexity: high when a few peaks dominate the spectrum.
                double bins = fftSize / 2.0;
                double sparsity = totalMag * totalMag / Math.Max(1e-9, bins * sumMagSq);
                complexitySum += 1.0 - Math.Clamp(sparsity, 0, 1);
            }
            frames++;
        }

        if (frames == 0)
            return (0f, 0f, 0f, 0f);

        float centroid = (float)(centroidSum / frames);
        float complexity = (float)(complexitySum / frames);

        double globalMeanSq = frameRms.Average(v => v * v);
        float rms = (float)Math.Sqrt(globalMeanSq);

        double meanRms = frameRms.Average();
        double varRms = frameRms.Average(v => (v - meanRms) * (v - meanRms));
        float dynamicComplexity = meanRms > 1e-9 ? (float)(Math.Sqrt(varRms) / meanRms * 3.0) : 0f;

        return (centroid, complexity, rms, dynamicComplexity);
    }

    private static float EstimateDanceability(double onsetRate, float tempoConfidence)
    {
        float rhythm = (float)Math.Clamp(onsetRate / 4.0, 0, 1); // ~4 onsets/sec ≈ very danceable
        return Math.Clamp(0.55f * rhythm + 0.45f * tempoConfidence, 0f, 1f);
    }
}

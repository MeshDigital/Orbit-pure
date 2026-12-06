using System;
using System.Collections.Generic;

namespace SLSKDONET.Engine.Analysis;

/// <summary>
/// Pure-C# log-mel spectrogram extractor matching HuggingFace <c>ClapFeatureExtractor</c>
/// (<c>laion/clap-htsat-unfused</c>, Apache-2.0, #699):
///   - Sample rate: 48,000 Hz mono
///   - Segment length: 10 s (480,000 samples); shorter audio uses <c>repeatpad</c>
///   - STFT: n_fft = 1024, hop_length = 480, periodic Hann window, center = True (reflect pad 512)
///   - Output frames: 1001 = (480,000 / 480) + 1
///   - Mel filterbank: 64 bins, Slaney mel scale + Slaney area normalization, f_min = 50 Hz, f_max = 14,000 Hz
///   - Power-to-dB: <c>10 * log10(max(1e-10, melPower))</c> (top_db = None)
/// </summary>
public static class ClapMelSpectrogramExtractor
{
    public const int PreprocessingVersion = 1;
    public const int SampleRate = 48_000;
    public const int MaxSamples = 480_000; // 10 seconds @ 48 kHz
    public const int Nfft = 1024;
    public const int HalfNfft = Nfft / 2;  // 512
    public const int FreqBins = Nfft / 2 + 1; // 513
    public const int HopLength = 480;
    public const int FrameCount = MaxSamples / HopLength + 1; // 1001
    public const int MelBins = 64;
    public const double FMin = 50.0;
    public const double FMax = 14_000.0;

    private static readonly double[] HannWindow = BuildPeriodicHann(Nfft);
    private static readonly int[] BitRev = BuildBitReverse(Nfft);
    private static readonly double[] TwiddleRe = BuildTwiddle(Nfft, isCos: true);
    private static readonly double[] TwiddleIm = BuildTwiddle(Nfft, isCos: false);
    private static readonly double[][] MelFilterBank = BuildSlaneyMelFilterBank(SampleRate, Nfft, MelBins, FMin, FMax);

    /// <summary>
    /// Resamples mono audio from <paramref name="sourceSampleRate"/> to 48,000 Hz for CLAP (#699).
    /// Returns the input array unchanged when already at 48,000 Hz.
    /// </summary>
    public static float[] ResampleTo48k(float[] mono, int sourceSampleRate)
    {
        ArgumentNullException.ThrowIfNull(mono);
        if (mono.Length == 0 || sourceSampleRate <= 0 || sourceSampleRate == SampleRate)
            return mono;

        double ratio = (double)SampleRate / sourceSampleRate;
        int outLen = Math.Max(1, (int)Math.Round(mono.Length * ratio));
        var dst = new float[outLen];
        double invRatio = (double)sourceSampleRate / SampleRate;
        int last = mono.Length - 1;
        for (int i = 0; i < outLen; i++)
        {
            double pos = i * invRatio;
            int idx = (int)pos;
            if (idx >= last) { dst[i] = mono[last]; continue; }
            double frac = pos - idx;
            dst[i] = (float)(mono[idx] + (mono[idx + 1] - mono[idx]) * frac);
        }
        return dst;
    }

    /// <summary>
    /// Extracts up to 3 deterministic 10-second log-mel crops (at 25%, 50%, 75% of track duration)
    /// from mono 48 kHz audio. Tracks shorter than 10 s yield a single <c>repeatpad</c> crop.
    /// Each crop is a flat <c>float[FrameCount * MelBins]</c> in row-major <c>[1001, 64]</c> layout.
    /// </summary>
    public static List<float[]> ExtractCrops(float[] mono48k)
    {
        ArgumentNullException.ThrowIfNull(mono48k);
        var crops = new List<float[]>(3);
        if (mono48k.Length < SampleRate / 10) return crops; // < 0.1 s

        if (mono48k.Length <= MaxSamples)
        {
            var padded = RepeatPad(mono48k, MaxSamples);
            crops.Add(ExtractSingleChunk(padded));
            return crops;
        }

        double[] fractions = { 0.25, 0.50, 0.75 };
        var slice = new float[MaxSamples];
        int lastStart = -1;
        foreach (double frac in fractions)
        {
            int center = (int)(mono48k.Length * frac);
            int start = Math.Clamp(center - MaxSamples / 2, 0, mono48k.Length - MaxSamples);
            if (start == lastStart) continue;
            lastStart = start;
            Array.Copy(mono48k, start, slice, 0, MaxSamples);
            crops.Add(ExtractSingleChunk(slice));
        }
        return crops;
    }

    /// <summary>
    /// Computes the <c>[1001, 64]</c> log-mel spectrogram (dB) for a single 10-second (<see cref="MaxSamples"/>)
    /// mono 48 kHz waveform. Shorter inputs are automatically <c>repeatpad</c>-extended.
    /// </summary>
    public static float[] ExtractSingleChunk(float[] mono48k)
    {
        ArgumentNullException.ThrowIfNull(mono48k);
        float[] wave = mono48k.Length == MaxSamples ? mono48k : RepeatPad(mono48k, MaxSamples);

        int paddedLen = MaxSamples + 2 * HalfNfft;
        var padded = new double[paddedLen];
        for (int i = 0; i < HalfNfft; i++)
            padded[i] = wave[ReflectIndex(i - HalfNfft, MaxSamples)];
        for (int i = 0; i < MaxSamples; i++)
            padded[HalfNfft + i] = wave[i];
        for (int i = 0; i < HalfNfft; i++)
            padded[HalfNfft + MaxSamples + i] = wave[ReflectIndex(MaxSamples + i, MaxSamples)];

        var result = new float[FrameCount * MelBins];
        var re = new double[Nfft];
        var im = new double[Nfft];
        var power = new double[FreqBins];

        for (int frame = 0; frame < FrameCount; frame++)
        {
            int start = frame * HopLength;
            for (int n = 0; n < Nfft; n++)
            {
                re[n] = padded[start + n] * HannWindow[n];
                im[n] = 0.0;
            }

            FftInPlace(re, im);

            for (int k = 0; k < FreqBins; k++)
                power[k] = re[k] * re[k] + im[k] * im[k];

            int rowBase = frame * MelBins;
            for (int m = 0; m < MelBins; m++)
            {
                double[] filter = MelFilterBank[m];
                double sum = 0.0;
                for (int k = 0; k < FreqBins; k++)
                {
                    double w = filter[k];
                    if (w != 0.0) sum += power[k] * w;
                }
                result[rowBase + m] = (float)(10.0 * Math.Log10(Math.Max(1e-10, sum)));
            }
        }

        return result;
    }

    internal static float[] RepeatPad(float[] src, int targetLen)
    {
        var dst = new float[targetLen];
        if (src.Length == 0) return dst;
        if (src.Length >= targetLen)
        {
            Array.Copy(src, 0, dst, 0, targetLen);
            return dst;
        }
        int repeats = targetLen / src.Length;
        int pos = 0;
        for (int r = 0; r < repeats; r++)
        {
            Array.Copy(src, 0, dst, pos, src.Length);
            pos += src.Length;
        }
        // Remaining tail stays zero-padded (matches ClapFeatureExtractor padding="repeatpad").
        return dst;
    }

    private static int ReflectIndex(int idx, int len)
    {
        if (len <= 1) return 0;
        while (idx < 0 || idx >= len)
        {
            if (idx < 0) idx = -idx;
            if (idx >= len) idx = 2 * len - 2 - idx;
        }
        return idx;
    }

    private static void FftInPlace(double[] re, double[] im)
    {
        for (int i = 0; i < Nfft; i++)
        {
            int j = BitRev[i];
            if (j > i)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int size = 2; size <= Nfft; size <<= 1)
        {
            int half = size >> 1;
            int step = Nfft / size;
            for (int start = 0; start < Nfft; start += size)
            {
                for (int k = 0; k < half; k++)
                {
                    int tw = k * step;
                    double wr = TwiddleRe[tw];
                    double wi = -TwiddleIm[tw];
                    int i1 = start + k;
                    int i2 = i1 + half;
                    double tr = wr * re[i2] - wi * im[i2];
                    double ti = wr * im[i2] + wi * re[i2];
                    re[i2] = re[i1] - tr;
                    im[i2] = im[i1] - ti;
                    re[i1] += tr;
                    im[i1] += ti;
                }
            }
        }
    }

    /// <summary>Slaney mel scale + Slaney area normalization (matching librosa/HuggingFace mel_filters_slaney).</summary>
    private static double[][] BuildSlaneyMelFilterBank(int sr, int nfft, int nMels, double fMin, double fMax)
    {
        int nFreqs = nfft / 2 + 1;
        double melMin = HzToMelSlaney(fMin);
        double melMax = HzToMelSlaney(fMax);

        var melPts = new double[nMels + 2];
        var hzPts = new double[nMels + 2];
        for (int i = 0; i < nMels + 2; i++)
        {
            melPts[i] = melMin + (melMax - melMin) * i / (nMels + 1);
            hzPts[i] = MelToHzSlaney(melPts[i]);
        }

        var fftFreqs = new double[nFreqs];
        for (int k = 0; k < nFreqs; k++)
            fftFreqs[k] = (double)k * sr / nfft;

        var bank = new double[nMels][];
        for (int m = 0; m < nMels; m++)
        {
            double fLeft = hzPts[m];
            double fCenter = hzPts[m + 1];
            double fRight = hzPts[m + 2];
            double enorm = 2.0 / Math.Max(1e-12, fRight - fLeft);

            var filter = new double[nFreqs];
            for (int k = 0; k < nFreqs; k++)
            {
                double f = fftFreqs[k];
                if (f >= fLeft && f <= fCenter && fCenter > fLeft)
                    filter[k] = ((f - fLeft) / (fCenter - fLeft)) * enorm;
                else if (f > fCenter && f <= fRight && fRight > fCenter)
                    filter[k] = ((fRight - f) / (fRight - fCenter)) * enorm;
            }
            bank[m] = filter;
        }
        return bank;
    }

    private static double HzToMelSlaney(double hz)
    {
        const double fSp = 200.0 / 3.0;
        const double minLogHz = 1000.0;
        const double minLogMel = minLogHz / fSp; // 15.0
        double logStep = Math.Log(6.4) / 27.0;
        return hz >= minLogHz ? minLogMel + Math.Log(hz / minLogHz) / logStep : hz / fSp;
    }

    private static double MelToHzSlaney(double mel)
    {
        const double fSp = 200.0 / 3.0;
        const double minLogHz = 1000.0;
        const double minLogMel = minLogHz / fSp;
        double logStep = Math.Log(6.4) / 27.0;
        return mel >= minLogMel ? minLogHz * Math.Exp(logStep * (mel - minLogMel)) : mel * fSp;
    }

    private static double[] BuildPeriodicHann(int n)
    {
        var w = new double[n];
        for (int i = 0; i < n; i++) w[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / n));
        return w;
    }

    private static int[] BuildBitReverse(int n)
    {
        int bits = (int)Math.Log2(n);
        var rev = new int[n];
        for (int i = 0; i < n; i++)
        {
            int x = i, r = 0;
            for (int b = 0; b < bits; b++) { r = (r << 1) | (x & 1); x >>= 1; }
            rev[i] = r;
        }
        return rev;
    }

    private static double[] BuildTwiddle(int n, bool isCos)
    {
        var t = new double[n / 2];
        for (int k = 0; k < t.Length; k++)
        {
            double angle = 2.0 * Math.PI * k / n;
            t[k] = isCos ? Math.Cos(angle) : Math.Sin(angle);
        }
        return t;
    }
}

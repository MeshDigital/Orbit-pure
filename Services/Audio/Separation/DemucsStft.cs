using System;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SLSKDONET.Services.Audio.Separation;

/// <summary>
/// External STFT / iSTFT for HTDemucs ONNX exports with STFT moved outside the ONNX graph (#677 V6).
///
/// Moving the 4096-point STFT/iSTFT out of the ONNX graph shrinks each model from ~316 MB to ~166 MB
/// and eliminates the giant fused DFT metacommands that caused DirectML OOMs — enabling fast
/// DirectML GPU stem separation (~0.15 s per 7.8 s chunk on an RTX 5060 with DML graph fusion off)
/// on any Windows GPU without CUDA DLLs or a Python runtime.
///
/// Matches <c>demucs.htdemucs.HTDemucs._spec</c>, <c>_magnitude(cac=True)</c>, <c>_mask(cac=True)</c>,
/// and <c>_ispec</c> (n_fft=4096, hop_length=1024, periodic Hann window, normalized=True, center=True,
/// reflect padding).
/// </summary>
internal static class DemucsStft
{
    public const int Nfft = 4096;
    public const int HopLength = 1024;
    public const int FreqBins = Nfft / 2;          // 2048 (Nyquist bin 2048 dropped in _spec, zero-padded in _ispec)
    private const int HalfNfft = Nfft / 2;         // 2048
    private const int SpecPad = HopLength / 2 * 3; // 1536
    private const double InvSqrtNfft = 1.0 / 64.0; // 1 / sqrt(4096)

    private static readonly double[] HannWindow = BuildPeriodicHann(Nfft);
    private static readonly double[] HannWindowSq = BuildHannSq(HannWindow);
    private static readonly int[] BitRev = BuildBitReverse(Nfft);
    private static readonly double[] TwiddleRe = BuildTwiddle(Nfft, isCos: true);
    private static readonly double[] TwiddleIm = BuildTwiddle(Nfft, isCos: false);

    /// <summary>
    /// Computes the complex-as-channels spectrogram tensor <c>[1, 4, 2048, le]</c> from stereo
    /// waveform tensor <paramref name="mix"/> <c>[1, 2, segmentSamples]</c>.
    /// Channel order: [L_real, L_imag, R_real, R_imag].
    /// </summary>
    public static DenseTensor<float> ComputeSpectrogram(DenseTensor<float> mix, int segmentSamples)
    {
        int le = (segmentSamples + HopLength - 1) / HopLength; // ceil(length / hl)
        int padRight = SpecPad + le * HopLength - segmentSamples;
        int paddedLen = segmentSamples + SpecPad + padRight;
        int totalLen = paddedLen + 2 * HalfNfft;

        var mag = new DenseTensor<float>(new[] { 1, 4, FreqBins, le });
        var mixBuf = mix.Buffer;
        var magBuf = mag.Buffer;
        int chanStride = FreqBins * le;

        Parallel.For(0, 2, ch =>
        {
            var mixSpan = mixBuf.Span;
            var magSpan = magBuf.Span;
            var padded = new double[paddedLen];
            var centered = new double[totalLen];
            var re = new double[Nfft];
            var im = new double[Nfft];

            ReflectPadFromFlat(mixSpan, ch * segmentSamples, segmentSamples, SpecPad, padRight, padded);
            ReflectPad(padded, paddedLen, HalfNfft, HalfNfft, centered);

            int outReBase = (ch * 2) * chanStride;
            int outImBase = (ch * 2 + 1) * chanStride;

            // _spec keeps frames [2 .. 2 + le - 1]
            for (int t = 0; t < le; t++)
            {
                int frameStart = (t + 2) * HopLength;
                for (int n = 0; n < Nfft; n++)
                {
                    re[n] = centered[frameStart + n] * HannWindow[n];
                    im[n] = 0.0;
                }

                FftInPlace(re, im, inverse: false);

                for (int f = 0; f < FreqBins; f++)
                {
                    int idx = f * le + t;
                    magSpan[outReBase + idx] = (float)(re[f] * InvSqrtNfft);
                    magSpan[outImBase + idx] = (float)(im[f] * InvSqrtNfft);
                }
            }
        });

        return mag;
    }

    /// <summary>
    /// Reconstructs one stem's stereo time-domain audio from its frequency-branch output
    /// <paramref name="xSpec"/> <c>[1, S, 4, 2048, le]</c> via <c>HTDemucs._ispec</c> and adds
    /// the time-branch output <paramref name="xtTime"/> <c>[1, S, 2, segmentSamples]</c>.
    /// </summary>
    public static void ReconstructStem(
        Tensor<float> xSpec,
        Tensor<float> xtTime,
        int stemRow,
        int segmentSamples,
        int chunkLen,
        float[] outLeft,
        float[] outRight)
    {
        int le = xSpec.Dimensions[4];
        int totalFrames = le + 4; // F.pad(z, (2, 2))
        int fullLen = (totalFrames - 1) * HopLength + Nfft;

        // Fast flat-memory access when tensors are DenseTensor (always true for ORT CPU/DML outputs).
        var xDense = xSpec as DenseTensor<float>;
        var xtDense = xtTime as DenseTensor<float>;
        var xMem = xDense?.Buffer ?? ReadOnlyMemory<float>.Empty;
        var xtMem = xtDense?.Buffer ?? ReadOnlyMemory<float>.Empty;
        int xChanStride = FreqBins * le;
        int xStemStride = 4 * xChanStride;
        int xtStemStride = 2 * segmentSamples;

        Parallel.For(0, 2, ch =>
        {
            var accum = new double[fullLen];
            var winAccum = new double[fullLen];
            var re = new double[Nfft];
            var im = new double[Nfft];

            int inReCh = ch * 2;
            int inImCh = ch * 2 + 1;
            int xReBase = stemRow * xStemStride + inReCh * xChanStride;
            int xImBase = stemRow * xStemStride + inImCh * xChanStride;
            var xSpan = xMem.Span;
            var xtSpan = xtMem.Span;

            for (int t = 0; t < totalFrames; t++)
            {
                int srcT = t - 2;
                int frameStart = t * HopLength;
                if (srcT >= 0 && srcT < le)
                {
                    if (xDense is not null)
                    {
                        re[0] = xSpan[xReBase + srcT];
                        im[0] = xSpan[xImBase + srcT];
                        for (int f = 1; f < FreqBins; f++)
                        {
                            int off = f * le + srcT;
                            double r = xSpan[xReBase + off];
                            double i = xSpan[xImBase + off];
                            re[f] = r;
                            im[f] = i;
                            re[Nfft - f] = r;
                            im[Nfft - f] = -i;
                        }
                    }
                    else
                    {
                        re[0] = xSpec[0, stemRow, inReCh, 0, srcT];
                        im[0] = xSpec[0, stemRow, inImCh, 0, srcT];
                        for (int f = 1; f < FreqBins; f++)
                        {
                            double r = xSpec[0, stemRow, inReCh, f, srcT];
                            double i = xSpec[0, stemRow, inImCh, f, srcT];
                            re[f] = r;
                            im[f] = i;
                            re[Nfft - f] = r;
                            im[Nfft - f] = -i;
                        }
                    }

                    // Bin 2048 (Nyquist) is zero-padded by _ispec: F.pad(z, (0, 0, 0, 1))
                    re[HalfNfft] = 0.0;
                    im[HalfNfft] = 0.0;

                    FftInPlace(re, im, inverse: true);

                    for (int n = 0; n < Nfft; n++)
                    {
                        accum[frameStart + n] += (re[n] * InvSqrtNfft) * HannWindow[n];
                        winAccum[frameStart + n] += HannWindowSq[n];
                    }
                }
                else
                {
                    for (int n = 0; n < Nfft; n++)
                        winAccum[frameStart + n] += HannWindowSq[n];
                }
            }

            // center=True trims HalfNfft from start; _ispec trims SpecPad from start.
            int trimStart = HalfNfft + SpecPad;
            float[] dst = ch == 0 ? outLeft : outRight;
            int xtBase = stemRow * xtStemStride + ch * segmentSamples;
            for (int i = 0; i < chunkLen; i++)
            {
                int idx = trimStart + i;
                double denom = idx < fullLen ? winAccum[idx] : 1.0;
                double freqSample = denom > 1e-11 && idx < fullLen ? accum[idx] / denom : 0.0;
                float timeSample = xtDense is not null ? xtSpan[xtBase + i] : xtTime[0, stemRow, ch, i];
                dst[i] = (float)(freqSample + timeSample);
            }
        });
    }

    private static void ReflectPadFromFlat(ReadOnlySpan<float> src, int srcOffset, int len, int padLeft, int padRight, double[] dst)
    {
        for (int i = 0; i < padLeft; i++)
            dst[i] = src[srcOffset + ReflectIndex(i - padLeft, len)];
        for (int i = 0; i < len; i++)
            dst[padLeft + i] = src[srcOffset + i];
        for (int i = 0; i < padRight; i++)
            dst[padLeft + len + i] = src[srcOffset + ReflectIndex(len + i, len)];
    }

    private static void ReflectPad(double[] src, int len, int padLeft, int padRight, double[] dst)
    {
        for (int i = 0; i < padLeft; i++)
            dst[i] = src[ReflectIndex(i - padLeft, len)];
        Array.Copy(src, 0, dst, padLeft, len);
        for (int i = 0; i < padRight; i++)
            dst[padLeft + len + i] = src[ReflectIndex(len + i, len)];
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

    /// <summary>Radix-2 Cooley-Tukey FFT (unnormalized: caller scales by 1/sqrt(N) for both fwd & inv).</summary>
    private static void FftInPlace(double[] re, double[] im, bool inverse)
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

        double sign = inverse ? 1.0 : -1.0;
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
                    double wi = sign * TwiddleIm[tw];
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

    private static double[] BuildPeriodicHann(int n)
    {
        var w = new double[n];
        for (int i = 0; i < n; i++)
            w[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / n));
        return w;
    }

    private static double[] BuildHannSq(double[] w)
    {
        var sq = new double[w.Length];
        for (int i = 0; i < w.Length; i++) sq[i] = w[i] * w[i];
        return sq;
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

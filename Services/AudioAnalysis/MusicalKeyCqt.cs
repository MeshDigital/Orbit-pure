using System;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>
/// The input MusicalKeyCNN was trained on (#698), rebuilt in C#: log1p(|CQT|) of mono 44.1 kHz audio
/// with 105 bins at 24 per octave from 65 Hz, one frame every 8,820 samples (5 a second), the last
/// two frames dropped. That is <c>librosa.cqt(y, sr=44100, hop_length=8820, n_bins=105,
/// bins_per_octave=24, fmin=65)</c> as in MusicalKeyCNN's predict_keys.py.
///
/// librosa computes the CQT octave by octave on resampled audio. This computes the same quantity
/// directly: for each bin, the Hann-windowed complex sinusoid librosa builds (length
/// Q·sr/f with Q = 1/α, α = (r²−1)/(r²+1), r = 2^(1/24)), L1-normalised, times √length
/// (librosa's scale=True), correlated with the audio around each frame centre (zero outside the
/// track, as librosa's constant padding). The highest bin is 1.3 kHz, so it runs on the audio
/// low-passed and decimated by 4 (11,025 Hz), which changes nothing measurable and is 4× faster.
///
/// Checked against librosa 0.11 by MusicalKeyCnnTests (Tools/export_musicalkeycnn_onnx.py writes
/// the reference): mean |difference| after log1p ≈ 0.006; on 25 library tracks the model picked
/// the same key from both in every case.
/// </summary>
public static class MusicalKeyCqt
{
    public const int SampleRate = 44_100;
    public const int HopLength = 8_820;
    public const int Bins = 105;
    public const int BinsPerOctave = 24;
    public const double MinFrequency = 65.0;

    private const int Decimation = 4;
    private const int DecimatedRate = SampleRate / Decimation;   // 11,025 Hz
    private const int DecimatedHop = HopLength / Decimation;     // 2,205
    private const int LowPassTaps = 127;

    private static readonly float[] LowPass = BuildLowPass();
    private static readonly Kernel[] Kernels = BuildKernels();

    /// <summary>One bin's filter at the decimated rate: taps from <see cref="Start"/> relative to the frame centre.</summary>
    private sealed record Kernel(int Start, float[] Re, float[] Im);

    /// <summary>
    /// The model input for mono audio at 44.1 kHz, row-major [bin, frame] with
    /// <paramref name="frames"/> columns. Null when the audio gives fewer than
    /// <paramref name="minFrames"/> frames.
    /// </summary>
    public static float[]? Compute(ReadOnlySpan<float> mono, out int frames, int minFrames = 16)
    {
        int allFrames = 1 + mono.Length / HopLength;
        frames = allFrames - 2; // MusicalKeyCNN drops the last two frames
        if (frames < minFrames)
        {
            frames = 0;
            return null;
        }

        var decimated = Decimate(mono);
        int count = frames; // out parameters can't be used inside the lambda
        var spec = new float[Bins * count];
        System.Threading.Tasks.Parallel.For(0, Bins, bin =>
        {
            var kernel = Kernels[bin];
            int taps = kernel.Re.Length;
            for (int t = 0; t < count; t++)
            {
                int first = t * DecimatedHop + kernel.Start;
                int from = Math.Max(0, -first);
                int to = Math.Min(taps, decimated.Length - first);
                double re = 0, im = 0;
                for (int i = from; i < to; i++)
                {
                    float x = decimated[first + i];
                    re += x * kernel.Re[i];
                    im += x * kernel.Im[i];
                }
                spec[bin * count + t] = (float)Math.Log(1 + Math.Sqrt(re * re + im * im));
            }
        });
        return spec;
    }

    /// <summary>Low-pass (Kaiser-windowed sinc, 4.4 kHz) and keep every 4th sample, centred like numpy's convolve "same".</summary>
    private static float[] Decimate(ReadOnlySpan<float> mono)
    {
        int half = LowPassTaps / 2;
        int count = (mono.Length + Decimation - 1) / Decimation;
        var result = new float[count];
        for (int n = 0; n < count; n++)
        {
            int centre = n * Decimation;
            double acc = 0;
            for (int j = 0; j < LowPassTaps; j++)
            {
                int i = centre + half - j;
                if ((uint)i < (uint)mono.Length) acc += mono[i] * LowPass[j];
            }
            result[n] = (float)acc;
        }
        return result;
    }

    private static float[] BuildLowPass()
    {
        const double cutoff = 0.2; // of the input Nyquist: 4,410 Hz, under the decimated Nyquist (5,512 Hz)
        const double beta = 8.0;
        int half = LowPassTaps / 2;
        var h = new double[LowPassTaps];
        double sum = 0;
        for (int j = 0; j < LowPassTaps; j++)
        {
            double n = j - half;
            double x = cutoff * n;
            double sinc = Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
            double r = 2.0 * j / (LowPassTaps - 1) - 1.0;
            double window = BesselI0(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / BesselI0(beta);
            h[j] = cutoff * sinc * window;
            sum += h[j];
        }
        var result = new float[LowPassTaps];
        for (int j = 0; j < LowPassTaps; j++) result[j] = (float)(h[j] / sum);
        return result;
    }

    private static Kernel[] BuildKernels()
    {
        double r = Math.Pow(2.0, 1.0 / BinsPerOctave);
        double alpha = (r * r - 1) / (r * r + 1);   // librosa's relative bandwidth; Q = 1 / alpha
        var kernels = new Kernel[Bins];
        for (int k = 0; k < Bins; k++)
        {
            double freq = MinFrequency * Math.Pow(2.0, (double)k / BinsPerOctave);
            double length44 = SampleRate / (alpha * freq);       // filter length at 44.1 kHz
            double length = length44 / Decimation;
            int start = (int)Math.Floor(-length / 2);
            int end = (int)Math.Floor(length / 2);
            int taps = end - start;

            var re = new float[taps];
            var im = new float[taps];
            double windowSum = 0;
            var window = new double[taps];
            for (int i = 0; i < taps; i++)
            {
                window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / taps); // periodic Hann
                windowSum += window[i];
            }
            // L1-normalised (|e^{iωm}| = 1, so the norm is the window's sum), then × √length.
            double gain = Math.Sqrt(length44) / windowSum;
            for (int i = 0; i < taps; i++)
            {
                double phase = 2 * Math.PI * freq * (start + i) / DecimatedRate;
                re[i] = (float)(window[i] * Math.Cos(phase) * gain);
                im[i] = (float)(window[i] * Math.Sin(phase) * gain);
            }
            kernels[k] = new Kernel(start, re, im);
        }
        return kernels;
    }

    private static double BesselI0(double x)
    {
        double sum = 1.0, term = 1.0, half = x / 2;
        for (int k = 1; k < 50; k++)
        {
            term *= half / k * (half / k);
            sum += term;
            if (term < 1e-16 * sum) break;
        }
        return sum;
    }
}

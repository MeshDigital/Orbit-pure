using System;
using System.Numerics;
using NAudio.Wave;
using SLSKDONET.Models.EditLab;

namespace SLSKDONET.Services.EditLab;

/// <summary>
/// Plays only the bass of a stereo source, or everything but the bass. A linear-phase FIR low-pass
/// makes the bass; the rest is the (equally delayed) input minus that bass, so the two halves
/// always add up to the original. Output runs <see cref="DelayFrames"/> behind the input.
/// </summary>
internal sealed class BandSplitFilter : ISampleProvider
{
    /// <summary>Between the bass line and the body of a kick or a low vocal.</summary>
    public const double CrossoverHz = 180;
    private const int Taps = 1023;
    public const int DelayFrames = (Taps - 1) / 2;

    private readonly ISampleProvider _source;
    private readonly bool _low;
    private readonly float[] _kernel;
    // One contiguous history per channel: the last Taps-1 samples followed by the current block.
    private float[] _left = new float[Taps - 1];
    private float[] _right = new float[Taps - 1];
    private float[] _in = Array.Empty<float>();
    private int _tail = DelayFrames;

    public BandSplitFilter(ISampleProvider source, EditBand band)
    {
        _source = source;
        _low = band == EditBand.Low;
        WaveFormat = source.WaveFormat;
        _kernel = LowPass(CrossoverHz / source.WaveFormat.SampleRate);
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>Blackman-windowed sinc with unity gain at DC (symmetric, so convolution = correlation).</summary>
    private static float[] LowPass(double cutoff)
    {
        var h = new double[Taps];
        double sum = 0;
        for (int i = 0; i < Taps; i++)
        {
            int n = i - DelayFrames;
            double sinc = n == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * n) / (Math.PI * n);
            double w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (Taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (Taps - 1));
            h[i] = sinc * w;
            sum += h[i];
        }
        var kernel = new float[Taps];
        for (int i = 0; i < Taps; i++) kernel[i] = (float)(h[i] / sum);
        return kernel;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / 2;
        if (_in.Length < frames * 2)
        {
            _in = new float[frames * 2];
            Array.Resize(ref _left, Taps - 1 + frames);
            Array.Resize(ref _right, Taps - 1 + frames);
        }
        int got = _source.Read(_in, 0, frames * 2) / 2;
        if (got < frames)
        {
            // The source ended: silence pushes the delayed end of it out.
            int extra = Math.Min(frames - got, _tail);
            Array.Clear(_in, got * 2, extra * 2);
            _tail -= extra;
            got += extra;
        }
        if (got == 0) return 0;

        for (int i = 0; i < got; i++)
        {
            _left[Taps - 1 + i] = _in[i * 2];
            _right[Taps - 1 + i] = _in[i * 2 + 1];
        }
        for (int i = 0; i < got; i++)
        {
            float l = Dot(_left, i), r = Dot(_right, i);
            buffer[offset + i * 2] = _low ? l : _left[i + DelayFrames] - l;
            buffer[offset + i * 2 + 1] = _low ? r : _right[i + DelayFrames] - r;
        }
        Array.Copy(_left, got, _left, 0, Taps - 1);
        Array.Copy(_right, got, _right, 0, Taps - 1);
        return got * 2;
    }

    private float Dot(float[] history, int start)
    {
        var acc = Vector<float>.Zero;
        int i = 0;
        for (; i <= Taps - Vector<float>.Count; i += Vector<float>.Count)
            acc += new Vector<float>(history, start + i) * new Vector<float>(_kernel, i);
        float sum = Vector.Sum(acc);
        for (; i < Taps; i++) sum += history[start + i] * _kernel[i];
        return sum;
    }
}

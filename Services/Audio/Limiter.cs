using System;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// Allocation-free, zero-latency, stereo-linked brickwall peak limiter for master/mix buses.
/// Gain drops instantly to whatever keeps the current sample under <c>thresholdDb</c> (so no
/// sample ever exceeds it), is then <b>held</b> for <c>holdMs</c>, and only then released. The
/// hold is what keeps it clean: without it the gain recovered between the peaks of every bass
/// cycle and was pulled down again at the next one, modulating the music with its own waveform
/// (−46 dB THD+N on a hot master, audible grit). Peaks of a 30 Hz+ bass note arrive within
/// 20 ms, so on sustained material the gain settles and stays put (measured &lt; −60 dB).
/// No look-ahead: the mix bus is sample-exact and must not delay its output.
/// </summary>
public class Limiter
{
    private readonly float _threshold;
    private readonly float _releaseCoeff;
    private readonly int _holdFrames;
    private float _currentGain = 1.0f;
    private int _holdRemaining;

    public float ThresholdLinear => _threshold;

    public Limiter(float thresholdDb, float lookAheadMs = 0f, int sampleRate = 44100, float releaseMs = 150f, float holdMs = 60f)
    {
        _threshold = (float)Math.Pow(10.0, thresholdDb / 20.0);
        int sr = Math.Max(8000, sampleRate);
        float relSec = Math.Max(0.005f, releaseMs / 1000f);
        _releaseCoeff = (float)Math.Exp(-1.0 / (sr * relSec));
        _holdFrames = Math.Max(0, (int)Math.Round(sr * holdMs / 1000f));
        _ = lookAheadMs; // retained for API compatibility; the limiter adds no latency
    }

    public void Reset()
    {
        _currentGain = 1.0f;
        _holdRemaining = 0;
    }

    /// <summary>Processes interleaved stereo samples in-place with zero heap allocations.</summary>
    public void Process(float[] buffer, int offset, int count)
    {
        int end = offset + count;
        int i = offset;
        for (; i + 1 < end; i += 2)
        {
            float l = buffer[i];
            float r = buffer[i + 1];
            float gain = NextGain(Math.Max(Math.Abs(l), Math.Abs(r)));
            if (gain < 1.0f)
            {
                buffer[i] = Math.Clamp(l * gain, -_threshold, _threshold);
                buffer[i + 1] = Math.Clamp(r * gain, -_threshold, _threshold);
            }
        }

        // A trailing odd sample (never produced by the stereo buses, handled for safety).
        if (i < end)
        {
            float s = buffer[i];
            float gain = NextGain(Math.Abs(s));
            if (gain < 1.0f) buffer[i] = Math.Clamp(s * gain, -_threshold, _threshold);
        }
    }

    private float NextGain(float peak)
    {
        float target = peak > _threshold ? _threshold / peak : 1.0f;
        if (target <= _currentGain)
        {
            _currentGain = target;
            _holdRemaining = _holdFrames;
        }
        else if (_holdRemaining > 0)
        {
            _holdRemaining--;
        }
        else
        {
            _currentGain = _releaseCoeff * _currentGain + (1.0f - _releaseCoeff) * target;
            if (_currentGain > 0.99999f) _currentGain = 1.0f;
        }
        return _currentGain;
    }
}

using System;

namespace SLSKDONET.Services.EditLab;

/// <summary>
/// Stereo look-ahead limiter: where two tracks add up past full scale, the level dips smoothly
/// around the peak instead of clipping. It reads a few milliseconds ahead, so the output isn't
/// delayed, and audio that never reaches the ceiling passes through bit-exact.
/// </summary>
internal sealed class PeakLimiter
{
    public const float Ceiling = 0.9995f;
    private const double LookaheadSeconds = 0.005;
    private const double ReleaseSeconds = 0.12;

    private readonly Action<float[], int, int> _mix;
    private readonly int _window;
    private readonly double _release;
    private readonly float[] _delay;     // stereo, _window frames
    private readonly double[] _gains;    // released gain of the last _window frames
    private readonly (long Frame, double Gain)[] _minima; // ring buffer, gains rising
    private int _minHead, _minCount;
    private double _gainSum;
    private double _released = 1;
    private long _frame;
    private int _slot;
    private bool _primed;
    private float[] _in = Array.Empty<float>();

    /// <param name="mix">Fills (buffer, offset, frames) with the next unlimited audio.</param>
    public PeakLimiter(Action<float[], int, int> mix, int sampleRate)
    {
        _mix = mix;
        _window = Math.Max(8, (int)(sampleRate * LookaheadSeconds));
        _release = 1 - Math.Exp(-1 / (ReleaseSeconds * sampleRate));
        _delay = new float[_window * 2];
        _gains = new double[_window];
        Array.Fill(_gains, 1.0);
        _gainSum = _window;
        _minima = new (long, double)[_window + 1];
    }

    public void Read(float[] buffer, int offset, int frames)
    {
        if (!_primed)
        {
            _primed = true;
            var ahead = new float[(_window - 1) * 2];
            _mix(ahead, 0, _window - 1);
            for (int i = 0; i < _window - 1; i++) Push(ahead[i * 2], ahead[i * 2 + 1], out _, out _);
        }
        if (_in.Length < frames * 2) _in = new float[frames * 2];
        _mix(_in, 0, frames);
        for (int i = 0; i < frames; i++)
            Push(_in[i * 2], _in[i * 2 + 1], out buffer[offset + i * 2], out buffer[offset + i * 2 + 1]);
    }

    /// <summary>Takes one frame in and gives the frame from <c>_window − 1</c> frames ago. Every gain in the
    /// average already covers that frame's peak, so the average does too.</summary>
    private void Push(float l, float r, out float outL, out float outR)
    {
        double peak = Math.Max(Math.Abs(l), Math.Abs(r));
        double needed = peak > Ceiling ? Ceiling / peak : 1.0;

        // Sliding minimum over the window.
        if (_minCount > 0 && _minima[_minHead].Frame <= _frame - _window)
        {
            _minHead = (_minHead + 1) % _minima.Length;
            _minCount--;
        }
        while (_minCount > 0 && _minima[(_minHead + _minCount - 1) % _minima.Length].Gain >= needed) _minCount--;
        _minima[(_minHead + _minCount++) % _minima.Length] = (_frame, needed);
        double minimum = _minima[_minHead].Gain;

        _released = minimum < _released ? minimum : _released + (minimum - _released) * _release;
        if (_released > 0.999999) _released = Math.Min(1.0, minimum); // arrive, so untouched audio is exact again

        _gainSum += _released - _gains[_slot];
        _gains[_slot] = _released;
        _delay[_slot * 2] = l;
        _delay[_slot * 2 + 1] = r;
        _slot = (_slot + 1) % _window;
        _frame++;

        double gain = _gainSum / _window;
        if (gain > 0.9999999) gain = 1;
        outL = (float)(_delay[_slot * 2] * gain);
        outR = (float)(_delay[_slot * 2 + 1] * gain);
    }
}

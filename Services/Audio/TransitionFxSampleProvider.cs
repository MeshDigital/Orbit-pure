using System;
using NAudio.Wave;

namespace SLSKDONET.Services.Audio;

internal enum TransitionFxMode
{
    None,
    EchoOut,
    FilterSweepLowPass,
    FilterSweepHighPass,
}

/// <summary>
/// Per-deck real-time FX stage for live Auto-Mix transitions (EchoOut feedback delay and
/// resonant-free one-pole IIR FilterSweep). Zero-overhead pass-through when <see cref="Mode"/>
/// is <see cref="TransitionFxMode.None"/>, and zero allocations inside <see cref="Read"/>.
/// </summary>
internal sealed class TransitionFxSampleProvider : ISampleProvider
{
    private const float MaxDelaySeconds = 2.0f;
    private const float MaxFeedback = 0.92f;
    private const float MinCutoffHz = 80f;
    private const float SampleClamp = 2.0f;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly float[] _lpState;
    private readonly float[] _hpState;
    private readonly float[] _hpPrevIn;

    private float[] _delayBuffer = Array.Empty<float>();
    private int _delayLengthSamples;
    private int _delayWritePos;
    private float _echoDecay = 0.55f;

    private float _filterStartHz = 20_000f;
    private float _filterEndHz = 300f;

    private volatile int _mode;
    private volatile float _progress;

    public WaveFormat WaveFormat => _source.WaveFormat;

    public TransitionFxMode Mode => (TransitionFxMode)_mode;

    /// <summary>Normalized transition progress (0..1), updated per audio sub-block by the mix bus.</summary>
    public float Progress
    {
        get => _progress;
        set => _progress = Math.Clamp(value, 0f, 1f);
    }

    public TransitionFxSampleProvider(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _channels = Math.Max(1, source.WaveFormat.Channels);
        _sampleRate = Math.Max(1, source.WaveFormat.SampleRate);
        _lpState = new float[_channels];
        _hpState = new float[_channels];
        _hpPrevIn = new float[_channels];
    }

    /// <summary>Configures a single-tap feedback echo tail. Allocates/clears buffer outside <see cref="Read"/>.</summary>
    public void ConfigureEchoOut(int delayFrames, float decayFactor)
    {
        int maxFrames = Math.Max(1, (int)(_sampleRate * MaxDelaySeconds));
        int clampedFrames = Math.Clamp(delayFrames, 1, maxFrames);
        int requiredSamples = clampedFrames * _channels;

        if (_delayBuffer.Length < requiredSamples)
            _delayBuffer = new float[requiredSamples];
        else
            Array.Clear(_delayBuffer, 0, requiredSamples);

        _delayLengthSamples = requiredSamples;
        _delayWritePos = 0;
        _echoDecay = Math.Clamp(decayFactor, 0f, MaxFeedback);
        _progress = 0f;
        _mode = (int)TransitionFxMode.EchoOut;
    }

    /// <summary>Configures a falling low-pass or rising high-pass sweep. Call outside <see cref="Read"/>.</summary>
    public void ConfigureFilterSweep(bool highPass, float startHz, float endHz)
    {
        float nyquist = _sampleRate * 0.45f;
        _filterStartHz = Math.Clamp(startHz, MinCutoffHz, nyquist);
        _filterEndHz = Math.Clamp(endHz, MinCutoffHz, nyquist);
        Array.Clear(_lpState, 0, _lpState.Length);
        Array.Clear(_hpState, 0, _hpState.Length);
        Array.Clear(_hpPrevIn, 0, _hpPrevIn.Length);
        _progress = 0f;
        _mode = (int)(highPass ? TransitionFxMode.FilterSweepHighPass : TransitionFxMode.FilterSweepLowPass);
    }

    /// <summary>Disables FX and clears delay/filter state so the next play starts clean.</summary>
    public void Reset()
    {
        _mode = (int)TransitionFxMode.None;
        _progress = 0f;
        _delayWritePos = 0;
        _delayLengthSamples = 0;
        Array.Clear(_lpState, 0, _lpState.Length);
        Array.Clear(_hpState, 0, _hpState.Length);
        Array.Clear(_hpPrevIn, 0, _hpPrevIn.Length);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        var mode = (TransitionFxMode)_mode;
        if (mode == TransitionFxMode.None || read <= 0)
            return read;

        float t = _progress;
        switch (mode)
        {
            case TransitionFxMode.EchoOut:
                ProcessEchoOut(buffer, offset, read);
                break;
            case TransitionFxMode.FilterSweepLowPass:
                ProcessLowPass(buffer, offset, read, t);
                break;
            case TransitionFxMode.FilterSweepHighPass:
                ProcessHighPass(buffer, offset, read, t);
                break;
        }

        return read;
    }

    private void ProcessEchoOut(float[] buffer, int offset, int count)
    {
        int len = _delayLengthSamples;
        if (len <= 0 || _delayBuffer.Length < len) return;

        float decay = _echoDecay;
        int pos = _delayWritePos;

        for (int i = 0; i < count; i++)
        {
            float dry = buffer[offset + i];
            float delayed = _delayBuffer[pos];
            float wet = Math.Clamp(dry + (delayed * decay), -SampleClamp, SampleClamp);
            _delayBuffer[pos] = wet;
            buffer[offset + i] = wet;

            if (++pos >= len) pos = 0;
        }

        _delayWritePos = pos;
    }

    private void ProcessLowPass(float[] buffer, int offset, int count, float t)
    {
        // Exponential sweep feels musically even across octaves (e.g. 18 kHz -> 300 Hz).
        float ratio = _filterEndHz / Math.Max(1f, _filterStartHz);
        float cutoff = _filterStartHz * MathF.Pow(ratio, t);
        float dt = 1f / _sampleRate;
        float rc = 1f / (2f * MathF.PI * Math.Max(MinCutoffHz, cutoff));
        float alpha = dt / (rc + dt);

        int chCount = _channels;
        for (int i = 0; i < count; i++)
        {
            int ch = i % chCount;
            float x = buffer[offset + i];
            float y = _lpState[ch] + alpha * (x - _lpState[ch]);
            _lpState[ch] = y;
            buffer[offset + i] = y;
        }
    }

    private void ProcessHighPass(float[] buffer, int offset, int count, float t)
    {
        // Incoming high-pass opens up from _filterEndHz (low cutoff) -> _filterStartHz (open) or
        // directly from _filterStartHz -> _filterEndHz when start < end.
        float lowHz = Math.Min(_filterStartHz, _filterEndHz);
        float highHz = Math.Max(_filterStartHz, _filterEndHz);
        float ratio = highHz / Math.Max(1f, lowHz);
        float cutoff = highHz / MathF.Pow(ratio, t);
        float dt = 1f / _sampleRate;
        float rc = 1f / (2f * MathF.PI * Math.Max(MinCutoffHz, cutoff));
        float alpha = rc / (rc + dt);

        int chCount = _channels;
        for (int i = 0; i < count; i++)
        {
            int ch = i % chCount;
            float x = buffer[offset + i];
            float y = alpha * (_hpState[ch] + x - _hpPrevIn[ch]);
            _hpPrevIn[ch] = x;
            _hpState[ch] = y;
            buffer[offset + i] = y;
        }
    }
}

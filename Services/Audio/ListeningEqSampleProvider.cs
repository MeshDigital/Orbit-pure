using System;
using NAudio.Dsp;
using NAudio.Wave;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// Master 3-band listening EQ (#694) using NAudio <see cref="BiQuadFilter"/>:
///   Low  — low-shelf  at 100 Hz  (±12 dB)
///   Mid  — peaking EQ at 1000 Hz (±12 dB, Q = 0.8)
///   High — high-shelf at 8000 Hz (±12 dB)
///
/// Zero-overhead passthrough when disabled or flat (all bands within ±0.05 dB).
/// Filter coefficients are rebuilt lazily on the audio thread when dirty so UI slider
/// drags never contend on a lock during <see cref="Read"/>; each change fades in over one buffer.
/// While active, a limiter after the filters keeps boosted peaks under the mix bus ceiling.
/// </summary>
public sealed class ListeningEqSampleProvider : ISampleProvider
{
    public const float MinGainDb = -12f;
    public const float MaxGainDb = 12f;

    private const float LowShelfHz = 100f;
    private const float MidPeakHz = 1000f;
    private const float HighShelfHz = 8000f;
    private const float ShelfSlope = 1.0f;
    private const float MidQ = 0.8f;

    private readonly ISampleProvider _source;
    private readonly int _channels;

    private volatile bool _enabled;
    private volatile float _lowDb;
    private volatile float _midDb;
    private volatile float _highDb;
    private volatile bool _dirty = true;

    // Audio thread only. Bands per channel, or null while the EQ is bypassed.
    private BiQuadFilter[][]? _chain;

    // The EQ sits after the mix bus limiter, so a boost can push peaks over full scale again.
    private readonly Limiter _limiter;

    public ListeningEqSampleProvider(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _channels = source.WaveFormat.Channels;
        _limiter = new Limiter(AutoMixBusSampleProvider.LimiterCeilingDb, sampleRate: source.WaveFormat.SampleRate);
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool IsEnabled => _enabled;
    public float LowDb => _lowDb;
    public float MidDb => _midDb;
    public float HighDb => _highDb;

    /// <summary>True when EQ is enabled and at least one band is non-flat.</summary>
    public bool IsActive =>
        _enabled && (MathF.Abs(_lowDb) >= 0.05f || MathF.Abs(_midDb) >= 0.05f || MathF.Abs(_highDb) >= 0.05f);

    public void Configure(bool enabled, float lowDb, float midDb, float highDb)
    {
        _enabled = enabled;
        _lowDb = Math.Clamp(lowDb, MinGainDb, MaxGainDb);
        _midDb = Math.Clamp(midDb, MinGainDb, MaxGainDb);
        _highDb = Math.Clamp(highDb, MinGainDb, MaxGainDb);
        _dirty = true;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (read <= 0)
            return read;

        if (_dirty)
        {
            _dirty = false; // first, so a change arriving during the rebuild isn't lost
            var next = IsActive ? BuildChain() : null;
            if (next is not null || _chain is not null)
            {
                if (_chain is null) _limiter.Reset();
                CrossfadeTo(next, buffer, offset, read);
                _limiter.Process(buffer, offset, read);
                _chain = next;
                return read;
            }
        }

        if (_chain is not { } chain)
            return read;

        for (int i = 0; i < read; i++)
            buffer[offset + i] = Apply(chain[i % _channels], buffer[offset + i]);
        _limiter.Process(buffer, offset, read);
        return read;
    }

    /// <summary>
    /// New coefficients start with empty filter memory, which clicks. Blend from the old sound to the
    /// new one over this buffer instead; null is the unfiltered signal.
    /// </summary>
    private void CrossfadeTo(BiQuadFilter[][]? next, float[] buffer, int offset, int read)
    {
        for (int i = 0; i < read; i++)
        {
            int channel = i % _channels;
            float dry = buffer[offset + i];
            float from = _chain is null ? dry : Apply(_chain[channel], dry);
            float to = next is null ? dry : Apply(next[channel], dry);
            float mix = (i / _channels + 1) / (float)(read / _channels + 1);
            buffer[offset + i] = from + (to - from) * mix;
        }
    }

    private static float Apply(BiQuadFilter[] bands, float sample)
    {
        foreach (var band in bands) sample = band.Transform(sample);
        return sample;
    }

    private BiQuadFilter[][] BuildChain()
    {
        int sr = Math.Max(8000, WaveFormat.SampleRate);
        var chain = new BiQuadFilter[_channels][];
        for (int c = 0; c < _channels; c++)
        {
            chain[c] = new[]
            {
                BiQuadFilter.LowShelf(sr, LowShelfHz, ShelfSlope, _lowDb),
                BiQuadFilter.PeakingEQ(sr, MidPeakHz, MidQ, _midDb),
                BiQuadFilter.HighShelf(sr, HighShelfHz, ShelfSlope, _highDb),
            };
        }
        return chain;
    }
}

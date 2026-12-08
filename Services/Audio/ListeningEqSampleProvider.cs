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
/// drags never contend on a lock during <see cref="Read"/>.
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

    private BiQuadFilter? _lowL, _lowR;
    private BiQuadFilter? _midL, _midR;
    private BiQuadFilter? _highL, _highR;

    public ListeningEqSampleProvider(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _channels = source.WaveFormat.Channels;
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
        if (read <= 0 || !IsActive)
            return read;

        if (_dirty)
            RebuildFilters();

        if (_channels == 2 && _lowL is not null && _lowR is not null
            && _midL is not null && _midR is not null
            && _highL is not null && _highR is not null)
        {
            for (int i = 0; i + 1 < read; i += 2)
            {
                float l = _highL.Transform(_midL.Transform(_lowL.Transform(buffer[offset + i])));
                float r = _highR.Transform(_midR.Transform(_lowR.Transform(buffer[offset + i + 1])));
                buffer[offset + i] = Math.Clamp(l, -1f, 1f);
                buffer[offset + i + 1] = Math.Clamp(r, -1f, 1f);
            }
        }
        else if (_lowL is not null && _midL is not null && _highL is not null)
        {
            for (int i = 0; i < read; i++)
            {
                float s = _highL.Transform(_midL.Transform(_lowL.Transform(buffer[offset + i])));
                buffer[offset + i] = Math.Clamp(s, -1f, 1f);
            }
        }

        return read;
    }

    private void RebuildFilters()
    {
        int sr = Math.Max(8000, WaveFormat.SampleRate);
        _lowL = BiQuadFilter.LowShelf(sr, LowShelfHz, ShelfSlope, _lowDb);
        _midL = BiQuadFilter.PeakingEQ(sr, MidPeakHz, MidQ, _midDb);
        _highL = BiQuadFilter.HighShelf(sr, HighShelfHz, ShelfSlope, _highDb);

        if (_channels >= 2)
        {
            _lowR = BiQuadFilter.LowShelf(sr, LowShelfHz, ShelfSlope, _lowDb);
            _midR = BiQuadFilter.PeakingEQ(sr, MidPeakHz, MidQ, _midDb);
            _highR = BiQuadFilter.HighShelf(sr, HighShelfHz, ShelfSlope, _highDb);
        }
        _dirty = false;
    }
}

using System;
using NAudio.Wave;
using SLSKDONET.Services.Audio;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

public sealed class ListeningEqSampleProviderTests
{
    private sealed class SineProvider : ISampleProvider
    {
        private readonly float _freqHz;
        private readonly float _amp;
        private long _sampleIndex;

        public WaveFormat WaveFormat { get; }

        public SineProvider(int sampleRate, float freqHz, float amp = 0.25f)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
            _freqHz = freqHz;
            _amp = amp;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i + 1 < count; i += 2)
            {
                float s = (float)(_amp * Math.Sin(2.0 * Math.PI * _freqHz * _sampleIndex / WaveFormat.SampleRate));
                buffer[offset + i] = s;
                buffer[offset + i + 1] = s;
                _sampleIndex++;
            }
            return count;
        }
    }

    private static double MeasureRms(ISampleProvider provider, int frames = 4410)
    {
        var buf = new float[frames * 2];
        // Warm up filter transient
        provider.Read(buf, 0, buf.Length);
        int read = provider.Read(buf, 0, buf.Length);
        double sumSq = 0;
        for (int i = 0; i < read; i++) sumSq += (double)buf[i] * buf[i];
        return Math.Sqrt(sumSq / Math.Max(1, read));
    }

    [Fact]
    public void BypassedOrFlat_PassesAudioUnchanged()
    {
        var raw = new SineProvider(44100, 1000f);
        var eqSrc = new SineProvider(44100, 1000f);
        var eq = new ListeningEqSampleProvider(eqSrc);

        Assert.False(eq.IsActive);

        var a = new float[2048];
        var b = new float[2048];
        raw.Read(a, 0, a.Length);
        eq.Read(b, 0, b.Length);

        for (int i = 0; i < a.Length; i++)
            Assert.Equal(a[i], b[i]);

        // Enabled but flat (0 dB) is still bypassed
        eq.Configure(enabled: true, lowDb: 0f, midDb: 0f, highDb: 0f);
        Assert.False(eq.IsActive);
    }

    [Fact]
    public void LowShelfBoost_IncreasesBassRms_WhileLeavingHighsStable()
    {
        double bassFlat = MeasureRms(new SineProvider(44100, 60f));
        var bassEq = new ListeningEqSampleProvider(new SineProvider(44100, 60f));
        bassEq.Configure(enabled: true, lowDb: 6f, midDb: 0f, highDb: 0f);
        double bassBoosted = MeasureRms(bassEq);

        Assert.True(bassEq.IsActive);
        Assert.True(bassBoosted > bassFlat * 1.4, $"Expected +6 dB low shelf boost on 60 Hz (flat={bassFlat:F4}, boosted={bassBoosted:F4})");

        double highFlat = MeasureRms(new SineProvider(44100, 10_000f));
        var highEq = new ListeningEqSampleProvider(new SineProvider(44100, 10_000f));
        highEq.Configure(enabled: true, lowDb: 6f, midDb: 0f, highDb: 0f);
        double highWithLowBoost = MeasureRms(highEq);

        Assert.InRange(highWithLowBoost / highFlat, 0.95, 1.05);
    }

    [Fact]
    public void HighShelfBoost_IncreasesTrebleRms_AndClampsGains()
    {
        double highFlat = MeasureRms(new SineProvider(44100, 12_000f));
        var highEq = new ListeningEqSampleProvider(new SineProvider(44100, 12_000f));
        highEq.Configure(enabled: true, lowDb: 0f, midDb: 0f, highDb: 25f); // clamped to +12 dB
        Assert.Equal(ListeningEqSampleProvider.MaxGainDb, highEq.HighDb);

        double highBoosted = MeasureRms(highEq);
        Assert.True(highBoosted > highFlat * 2.0, $"Expected strong high shelf boost on 12 kHz (flat={highFlat:F4}, boosted={highBoosted:F4})");
    }
}

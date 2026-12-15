using System;
using System.Linq;
using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SLSKDONET.Services.Audio;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>
/// The output device reads through NAudio's <see cref="SampleToWaveProvider"/>, which hands our
/// providers a reused byte[] typed as float[]. Array.Clear counts that buffer's elements as bytes,
/// so only a quarter was silenced and the last block looped: a robot sound for as long as a
/// FLAC seek kept the bus paused. Tests that read into a real float[] cannot see this.
/// </summary>
public sealed class OutputDeviceBufferTests
{
    private const int BlockFrames = 480;

    [Fact]
    public void PausedBus_IsSilent_WhenTheDeviceReusesItsBuffer()
    {
        var bus = new AutoMixBusSampleProvider(48000);
        bus.SetActiveDeck(Deck(new Tone(int.MaxValue)));
        var device = new SampleToWaveProvider(bus);
        var block = new byte[BlockFrames * 2 * sizeof(float)];

        device.Read(block, 0, block.Length);
        Assert.All(Samples(block), s => Assert.Equal(0.5f, s));

        bus.IsPaused = true; // what a seek does while it decodes to the target
        device.Read(block, 0, block.Length);

        Assert.All(Samples(block), s => Assert.Equal(0f, s));
    }

    [Fact]
    public void EndOfTrack_IsSilentAfterTheLastSample_WhenTheDeviceReusesItsBuffer()
    {
        var bus = new AutoMixBusSampleProvider(48000);
        bus.SetActiveDeck(Deck(new Tone(BlockFrames + 100)));
        var device = new SampleToWaveProvider(bus);
        var block = new byte[BlockFrames * 2 * sizeof(float)];

        device.Read(block, 0, block.Length);
        device.Read(block, 0, block.Length); // 100 frames of music, then nothing left

        Assert.All(Samples(block).Take(200), s => Assert.Equal(0.5f, s));
        Assert.All(Samples(block).Skip(200), s => Assert.Equal(0f, s));

        device.Read(block, 0, block.Length); // no deck at all
        Assert.All(Samples(block), s => Assert.Equal(0f, s));
    }

    private static float[] Samples(byte[] block) => MemoryMarshal.Cast<byte, float>(block).ToArray();

    private static MixBusDeck Deck(ISampleProvider source)
    {
        var gain = new VolumeSampleProvider(source);
        return new MixBusDeck { Source = gain, Gain = gain };
    }

    private sealed class Tone(int frames) : ISampleProvider
    {
        private long _left = (long)frames * 2;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(_left, count);
            for (int i = 0; i < n; i++) buffer[offset + i] = 0.5f;
            _left -= n;
            return n;
        }
    }
}

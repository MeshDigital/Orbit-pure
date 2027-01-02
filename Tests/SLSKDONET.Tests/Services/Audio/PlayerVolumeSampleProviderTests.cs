using NAudio.Wave;
using SLSKDONET.Services.Audio;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

public class PlayerVolumeSampleProviderTests
{
    private sealed class Ones : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) buffer[offset + i] = 1f;
            return count;
        }
    }

    [Fact]
    public void FollowsThePlayersVolume_AndMute_WithoutAJump()
    {
        int volume = 40;
        var p = new PlayerVolumeSampleProvider(new Ones(), () => volume);
        var b = new float[1000];

        p.Read(b, 0, b.Length);
        Assert.All(b, x => Assert.Equal(0.4f, x, 4));

        volume = 0; // muted while playing: glides down, then stays silent
        p.Read(b, 0, b.Length);
        Assert.InRange(b[0], 0.39f, 0.4f);
        Assert.Equal(0f, b[^1], 3);
        p.Read(b, 0, b.Length);
        Assert.All(b, x => Assert.Equal(0f, x));
    }

    [Fact]
    public void AMutedPlayer_StartsSilent()
    {
        var b = new float[64];
        new PlayerVolumeSampleProvider(new Ones(), () => 0).Read(b, 0, b.Length);
        Assert.All(b, x => Assert.Equal(0f, x));
    }
}

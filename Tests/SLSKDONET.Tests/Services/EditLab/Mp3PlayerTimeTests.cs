using System;
using System.IO;
using System.Linq;
using System.Threading;
using NAudio.Wave;
using SLSKDONET.Models.EditLab;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.EditLab;
using Xunit;

namespace SLSKDONET.Tests.Services.EditLab;

/// <summary>
/// On Windows an MP3 plays 14-39 ms later than ffmpeg decodes it, and its beat grid is in the player's time. The Edit
/// Lab must read it in that time too, or a blend puts the MP3 beside the beats. The Windows decoder is played by a fake
/// one, so this is checked on every system.
/// </summary>
[Collection(NonParallelCollection.Name)] // swaps the process-wide decoder
public sealed class Mp3PlayerTimeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "orbit-mp3-time", Guid.NewGuid().ToString("N"));
    private readonly IAudioDecoder _before = AudioDecoder.Current;
    private readonly string _cacheBefore = PlayableAudio.CacheDirectory;

    public Mp3PlayerTimeTests()
    {
        Directory.CreateDirectory(_dir);
        PlayableAudio.CacheDirectory = Path.Combine(_dir, "cache");
    }

    public void Dispose()
    {
        AudioDecoder.SetCurrent(_before);
        PlayableAudio.CacheDirectory = _cacheBefore;
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void AnMp3_IsReadTheWayThePlayerPlaysIt()
    {
        var mp3 = Path.Combine(_dir, "track.mp3");
        File.WriteAllText(mp3, "only the fake decoder can read this");
        var heard = Path.Combine(_dir, "heard.wav");
        var random = new Random(1);
        var samples = Enumerable.Range(0, 44100).Select(i => i < 1105 ? 0f : random.Next(-9000, 9000) / 32768f).ToArray(); // the encoder's silence first
        using (var w = new WaveFileWriter(heard, new WaveFormat(44100, 16, 1))) w.WriteSamples(samples, 0, samples.Length);
        var decoder = new PlayerDecoder(heard);
        AudioDecoder.SetCurrent(decoder);

        var service = new EditLabSourceService(null, null, null);
        var source = new EditSource { TrackHash = "a", FilePath = mp3 };
        var copy = service.ResolvePlayablePath(source, EditStem.FullMix)!;

        Assert.EndsWith(".wav", copy); // not the MP3 itself: clips start anywhere, and a WAV seeks exactly
        float[] played = Read(heard), read = Read(copy);
        Assert.Equal(played.Length, read.Length);
        Assert.InRange(played.Zip(read, (a, b) => Math.Abs(a - b)).Max(), 0, 2 / 32768f); // the same samples, but for 16-bit rounding
        Assert.Equal(copy, service.ResolvePlayablePath(source, EditStem.FullMix));
        using var player = PlayableAudio.Open(mp3, out var playable);
        Assert.Equal(mp3, playable); // the main player still opens the MP3 itself
    }

    private static float[] Read(string path)
    {
        using var reader = new AudioFileReader(path);
        var all = new float[reader.Length / sizeof(float)];
        Assert.Equal(all.Length, reader.Read(all, 0, all.Length));
        return all;
    }

    private sealed class PlayerDecoder(string heard) : IAudioDecoder
    {
        public string BackendName => "test";
        public bool RequiresFfmpegForPlayback(string filePath) => false;
        public AudioFileReader OpenForPlayback(string filePath, out string playablePath)
        {
            playablePath = filePath;
            return new AudioFileReader(heard);
        }
        public void SeekExact(AudioFileReader reader, string playablePath, double seconds) => throw new NotSupportedException();
        public (float[] Samples, int SampleRate) DecodeMonoSamples(string filePath, int maxSeconds, int targetSampleRate = 44100, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}

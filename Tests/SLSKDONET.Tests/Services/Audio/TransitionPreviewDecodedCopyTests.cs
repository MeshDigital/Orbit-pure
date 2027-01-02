using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Timeline;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

public class TransitionPreviewDecodedCopyTests
{
    /// <summary>The preview opened files directly, so a FLAC Windows can't decode failed ("byte stream type
    /// unsupported") although the player plays it from its decoded copy.</summary>
    [Fact]
    public async Task ThePreview_PlaysFilesThatOnlyHaveADecodedCopy()
    {
        var resolved = (ConcurrentDictionary<string, string>)typeof(PlayableAudio)
            .GetField("Resolved", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        string id = Path.Combine(Path.GetTempPath(), $"orbit-{Guid.NewGuid():N}");
        string a = id + "-a.flac", b = id + "-b.flac", copy = id + ".wav";
        string? output = null;
        WaveFileWriter.CreateWaveFile16(copy, new SignalGenerator(44100, 2) { Frequency = 220, Gain = 0.2 }.Take(TimeSpan.FromSeconds(20)));
        resolved[a] = resolved[b] = copy;
        try
        {
            var service = new SurgicalProcessingService(NullLogger<SurgicalProcessingService>.Instance,
                new StemCacheService(NullLogger<StemCacheService>.Instance));
            output = await service.RenderTransitionPreviewAsync(a, 5, b, 2, TransitionPresetLibrary.Build("Drop Handover", null, 2), 128);
            using var reader = new AudioFileReader(output);
            Assert.True(reader.TotalTime.TotalSeconds > 2);
        }
        finally
        {
            resolved.TryRemove(a, out _);
            resolved.TryRemove(b, out _);
            File.Delete(copy);
            if (output != null) File.Delete(output);
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using NAudio.Wave;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.EditLab;
using Xunit;

namespace SLSKDONET.Tests.Services.EditLab;

public sealed class EditLabSourceGridTests
{
    [Theory]
    [InlineData(GridWriteRules.SourceRekordbox, 9.6, 0.5096)] // the drums hit 9.6 ms after Rekordbox's beats
    [InlineData(GridWriteRules.SourceRekordbox, null, 0.5)]
    [InlineData(GridWriteRules.SourceUser, 9.6, 0.5)]         // a grid the user set is taken at its word
    public async Task ATrack_IsLinedUpByItsDrums(string gridSource, double? hitMs, double expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"orbit-grid-{Guid.NewGuid():N}.wav");
        try
        {
            using (var w = new WaveFileWriter(path, new WaveFormat(44100, 16, 2))) w.Write(new byte[4096], 0, 4096);
            var library = new Mock<ILibraryService>();
            library.Setup(l => l.GetAudioFeaturesByHashAsync("h")).ReturnsAsync(new AudioFeaturesEntity
            {
                TrackUniqueHash = "h", Bpm = 120, DownbeatOffsetSeconds = 0.5f, GridSource = gridSource, GridHitMs = hitMs, TrackDuration = 200,
            });
            var source = await new EditLabSourceService(library.Object, null, null).LoadSourceAsync("h", knownFilePath: path);
            Assert.Equal(expected, source.DownbeatSeconds, 5);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

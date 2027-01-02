using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>Library lengths are seconds and playlist lengths milliseconds; they were copied into each other unconverted.</summary>
[Collection(NonParallelCollection.Name)]
public sealed class StoredLengthRepairTests : IAsyncLifetime
{
    private readonly string _tag = $"len-{Guid.NewGuid():N}";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"orbit-len-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(226_206, 226.2, 226)]
    [InlineData(160_478, 368.2, 368)]  // the listed length of another version: the file's own counts
    [InlineData(226_206, 0, 226)]      // never analysed
    [InlineData(21_600, 21_600.4, null)] // a real six-hour recording
    [InlineData(21_600, 0, null)]
    [InlineData(4_000, 4_000, null)]
    public void ALibraryLengthInMilliseconds_IsRecognised(int stored, double measured, int? expected) =>
        Assert.Equal(expected, DurationBackfillService.SecondsFromStored(stored, measured));

    [Theory]
    [InlineData(null, 226_206, 226)]
    [InlineData(368, 160_478, 368)]
    [InlineData(null, null, 0)]
    public void ALibraryRowMadeFromAPlaylistTrack_StoresSeconds(int? actual, int? canonicalMs, int expected) =>
        Assert.Equal(expected, LibraryService.LengthSeconds(actual, canonicalMs));

    [Fact]
    public async Task Repair_CorrectsBothColumns_KeepsTheOldValues_AndThenFindsNothing()
    {
        await SeedAsync("bad", library: 226_206, measured: 226.2, playlist: 226_206_000);
        await SeedAsync("copied", library: 200_228, measured: 200.2, playlist: 200_228);
        await SeedAsync("seconds", library: 255, measured: 255.9, playlist: 255);
        await SeedAsync("clip", library: 2, measured: 2.2, playlist: 2_000);
        await SeedAsync("fine", library: 300, measured: 300, playlist: 300_000);

        var factory = new Mock<IDbContextFactory<AppDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(default)).ReturnsAsync(() => new AppDbContext());
        var sut = new DurationBackfillService(factory.Object, NullLogger<DurationBackfillService>.Instance) { DataDirectory = _dir };

        Assert.Equal((2, 2), await sut.RepairUnitsAsync());

        await using (var db = new AppDbContext())
        {
            async Task Check(string name, int seconds, int milliseconds)
            {
                Assert.Equal(seconds, (await db.LibraryEntries.AsNoTracking().SingleAsync(e => e.UniqueHash == _tag + name)).DurationSeconds);
                Assert.Equal(milliseconds, (await db.PlaylistTracks.AsNoTracking().SingleAsync(t => t.TrackUniqueHash == _tag + name)).CanonicalDuration);
            }
            await Check("bad", 226, 226_206);
            await Check("copied", 200, 200_228);
            await Check("seconds", 255, 255_000);
            await Check("clip", 2, 2_000);
            await Check("fine", 300, 300_000);
        }
        var kept = await File.ReadAllLinesAsync(Assert.Single(Directory.GetFiles(_dir, "stored-lengths-*.csv")));
        Assert.Contains($"LibraryEntries.DurationSeconds,{_tag}bad,226206,226", kept);
        Assert.Equal((0, 0), await sut.RepairUnitsAsync());
    }

    private async Task SeedAsync(string name, int library, double measured, int playlist)
    {
        await using var db = new AppDbContext();
        db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = _tag + name, FilePath = name + ".flac", Artist = "x", Title = name, DurationSeconds = library });
        db.AudioFeatures.Add(new AudioFeaturesEntity { TrackUniqueHash = _tag + name, TrackDuration = measured });
        var job = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = _tag };
        db.Projects.Add(job);
        db.PlaylistTracks.Add(new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = job.Id, TrackUniqueHash = _tag + name, Artist = "x", Title = name, CanonicalDuration = playlist });
        await db.SaveChangesAsync();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await using var db = new AppDbContext();
        db.PlaylistTracks.RemoveRange(db.PlaylistTracks.Where(t => t.TrackUniqueHash.StartsWith(_tag)));
        db.Projects.RemoveRange(db.Projects.Where(p => p.SourceTitle == _tag));
        db.AudioFeatures.RemoveRange(db.AudioFeatures.Where(f => f.TrackUniqueHash.StartsWith(_tag)));
        db.LibraryEntries.RemoveRange(db.LibraryEntries.Where(e => e.UniqueHash.StartsWith(_tag)));
        await db.SaveChangesAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}

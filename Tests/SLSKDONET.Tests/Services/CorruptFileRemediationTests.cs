using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Library.Maintenance;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>Replacing damaged files: nothing is deleted for good, and the replacement is really queued.</summary>
public sealed class CorruptFileRemediationTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:;Foreign Keys=False");
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly string _dir = Directory.CreateTempSubdirectory("orbit-remediation").FullName;
    private readonly FakeRecycler _recycler = new();
    private readonly List<string> _requested = new();

    public CorruptFileRemediationTests()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task DamagedFile_GoesToTheRecycleBin_AndIsQueuedAgain()
    {
        var entry = await AddTrackAsync("bad", CorruptionStatus.Fatal, "FFmpeg: broken");
        await using (var setup = new AppDbContext(_options))
        {
            var row = setup.LibraryEntries.Single();
            (row.Rating, row.IsLiked, row.ColorTag, row.PlayCount, row.Comments, row.ManualEnergy) = (5, true, "#FF0000", 12, "peak time", 8);
            (row.AvailabilityState, row.AnalysisStatus) = (TrackAvailabilityState.Ready, AnalysisStatus.Completed);
            row.AddedAt = new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc);
            setup.PlaylistTracks.Add(new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = Guid.NewGuid(), TrackUniqueHash = "bad", Artist = "Artist", Title = "bad", ResolvedFilePath = entry.FilePath, Status = TrackStatus.Downloaded });
            await setup.SaveChangesAsync();
        }

        var result = await CreateService().RemediateAsync(new[] { entry });

        Assert.False(result.HasErrors, string.Join("; ", result.Errors));
        Assert.Equal(new[] { entry.FilePath }, _recycler.Recycled);
        Assert.Equal(new[] { "bad" }, _requested);
        Assert.Equal(1, result.Queued);
        await using var db = new AppDbContext(_options);
        // The library row stays, with everything set by hand: the finished download updates this same row.
        var kept = Assert.Single(db.LibraryEntries);
        Assert.Equal((5, true, "#FF0000", 12, "peak time", 8), (kept.Rating, kept.IsLiked, kept.ColorTag, kept.PlayCount, kept.Comments, kept.ManualEnergy));
        Assert.Equal(new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.SpecifyKind(kept.AddedAt, DateTimeKind.Utc));
        Assert.Equal((TrackAvailabilityState.Ghost, AnalysisStatus.None), (kept.AvailabilityState, kept.AnalysisStatus));
        // And so does its place in the playlist, waiting for the new file.
        var slot = Assert.Single(db.PlaylistTracks);
        Assert.Equal(("bad", TrackStatus.Missing, ""), (slot.TrackUniqueHash, slot.Status, slot.ResolvedFilePath));
        Assert.Empty(db.AudioAnalysis);
    }

    [Fact]
    public async Task RecyclingFails_KeepsTheFileAndTheTrack_AndQueuesNothing()
    {
        var entry = await AddTrackAsync("bad", CorruptionStatus.Fatal, "FFmpeg: broken");
        _recycler.Fails = true;

        var result = await CreateService().RemediateAsync(new[] { entry });

        Assert.True(result.HasErrors);
        Assert.True(File.Exists(entry.FilePath));
        Assert.Empty(_requested);
        await using var db = new AppDbContext(_options);
        Assert.Single(db.LibraryEntries);
    }

    [Fact]
    public async Task FileThatWasNeverChecked_IsNeverTouched()
    {
        // Without FFmpeg every file scans as Unknown; "Fix corrupt" used to delete all of them.
        var entry = await AddTrackAsync("fine", CorruptionStatus.Unknown, "FFmpeg isn't installed");

        var result = await CreateService().RemediateAsync(new[] { entry });

        Assert.True(result.HasErrors);
        Assert.Empty(_recycler.Recycled);
        Assert.True(File.Exists(entry.FilePath));
    }

    [Fact]
    public async Task KnownIssues_ListDamagedFilesFromEarlierRuns_ThatStillExist()
    {
        await AddTrackAsync("glitch", CorruptionStatus.Warning, "FFmpeg: invalid sync code");
        await AddTrackAsync("corrupt", CorruptionStatus.Fatal, "FFmpeg: broken");
        await AddTrackAsync("clean", CorruptionStatus.Clean, null);
        await AddTrackAsync("unchecked", CorruptionStatus.Unknown, "FFmpeg isn't installed");
        File.Delete((await AddTrackAsync("gone", CorruptionStatus.Fatal, "FFmpeg: broken")).FilePath);

        var scan = new LibraryCorruptionScanService(new Factory(_options), null!, NullLogger<LibraryCorruptionScanService>.Instance);
        var issues = await scan.LoadKnownIssuesAsync();

        Assert.Equal(new[] { ("corrupt", "Corrupt"), ("glitch", "Glitch") }, issues.Select(i => (i.Hash, i.StatusBadge)));
    }

    [Fact]
    public async Task Keep_takes_a_glitch_off_for_good_until_the_file_turns_out_damaged()
    {
        await AddTrackAsync("glitch", CorruptionStatus.Warning, "FFmpeg: invalid sync code");
        await AddTrackAsync("corrupt", CorruptionStatus.Fatal, "FFmpeg: broken");
        var scan = new LibraryCorruptionScanService(new Factory(_options), null!, NullLogger<LibraryCorruptionScanService>.Instance);

        await scan.KeepAsync("glitch");
        await scan.KeepAsync("corrupt"); // only glitches can be kept
        Assert.Equal(new[] { "corrupt" }, (await scan.LoadKnownIssuesAsync()).Select(i => i.Hash));

        // Another scan or analysis run that finds the same glitches leaves it kept.
        await LibraryCorruptionScanService.SaveResultAsync(new Factory(_options), NullLogger.Instance, "glitch", CorruptionStatus.Warning, "FFmpeg: other frame", CancellationToken.None);
        Assert.Equal(new[] { "corrupt" }, (await scan.LoadKnownIssuesAsync()).Select(i => i.Hash));
        await using (var db = new AppDbContext(_options))
            Assert.Equal(CorruptionStatus.Kept, db.AudioAnalysis.Single(a => a.TrackUniqueHash == "glitch").CorruptionStatus);

        // Found damaged later: back on the list.
        await LibraryCorruptionScanService.SaveResultAsync(new Factory(_options), NullLogger.Instance, "glitch", CorruptionStatus.Fatal, "FFmpeg: broken now", CancellationToken.None);
        Assert.Equal(new[] { ("corrupt", "Corrupt"), ("glitch", "Corrupt") }, (await scan.LoadKnownIssuesAsync()).Select(i => (i.Hash, i.StatusBadge)));
    }

    private async Task<CorruptFileScanEntry> AddTrackAsync(string hash, CorruptionStatus status, string? details)
    {
        var path = Path.Combine(_dir, hash + ".flac");
        await File.WriteAllTextAsync(path, "audio");
        await using var db = new AppDbContext(_options);
        db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = hash, Artist = "Artist", Title = hash, FilePath = path });
        await db.SaveChangesAsync();
        await LibraryCorruptionScanService.SaveResultAsync(new Factory(_options), NullLogger.Instance, hash, status, details, CancellationToken.None);
        return new CorruptFileScanEntry(hash, path, "Artist", hash, status, details);
    }

    private CorruptFileRemediationService CreateService() => new(
        new Factory(_options), new EventBusService(), NullLogger<CorruptFileRemediationService>.Instance, _recycler, new AppConfig(),
        entries =>
        {
            _requested.AddRange(entries.Select(e => e.Hash));
            return Task.FromResult(entries.Count);
        });

    private sealed class FakeRecycler : IFileRecycler
    {
        public List<string> Recycled { get; } = new();
        public bool Fails { get; set; }
        public bool IsAvailable => true;

        public void MoveToRecycleBin(string path)
        {
            if (Fails) throw new IOException("in use");
            Recycled.Add(path);
            File.Delete(path);
        }
    }

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}

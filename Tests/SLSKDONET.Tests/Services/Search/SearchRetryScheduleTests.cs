using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AutoDownload;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Models;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Services.Search;

/// <summary>Plan S5: a track that wasn't found is searched again after 30 minutes, 6 hours, then daily.</summary>
public class SearchRetryScheduleTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 6 * 60)]
    [InlineData(3, 24 * 60)]
    [InlineData(9, 24 * 60)]
    public void TheWaitGrows_ThenStaysAtADay(int misses, int minutes)
        => Assert.Equal(TimeSpan.FromMinutes(minutes), SearchRetrySchedule.WaitAfter(misses));

    [Fact]
    public void ATrackIsDue_WhenNeverScheduledOrItsTimeHasCome()
    {
        Assert.True(SearchRetrySchedule.IsDue(null, Now));
        Assert.True(SearchRetrySchedule.IsDue(Now, Now));
        Assert.False(SearchRetrySchedule.IsDue(Now.AddMinutes(1), Now));
    }

    [Fact]
    public async Task AMiss_SchedulesTheNextSearch_AndSaysWhen()
    {
        var manager = CreateDownloadManager(new AppConfig { PreferredFormats = ["flac"], EnableMp3Fallback = false });
        var ctx = new DownloadContext(NewTrack()) { State = PlaylistTrackState.Searching };

        var before = DateTime.UtcNow;
        await InvokeScheduleNextSearchAsync(manager, ctx);

        Assert.Equal(PlaylistTrackState.Failed, ctx.State);
        Assert.Equal(1, ctx.Model.NotFoundRestartCount);
        Assert.InRange(ctx.Model.NextSearchAt!.Value, before.AddMinutes(30), DateTime.UtcNow.AddMinutes(30));
        Assert.Contains("Searching again", ctx.ErrorMessage);
    }

    [Fact]
    public async Task TheThirdMissInARow_WaitsADay_WhenOnlyLosslessIsAllowed()
    {
        var manager = CreateDownloadManager(new AppConfig { PreferredFormats = ["flac"], EnableMp3Fallback = false });
        var track = NewTrack();
        track.NotFoundRestartCount = 2;
        var ctx = new DownloadContext(track) { State = PlaylistTrackState.Searching };

        await InvokeScheduleNextSearchAsync(manager, ctx);

        Assert.Equal(PlaylistTrackState.Failed, ctx.State);
        Assert.True(ctx.Model.NextSearchAt > DateTime.UtcNow.AddHours(23));
    }

    [Fact]
    public async Task TheThirdMissInARow_TriesMp3AtOnce_WhenTheProfileAllowsIt()
    {
        var manager = CreateDownloadManager(new AppConfig { PreferredFormats = ["flac", "mp3"] });
        var track = NewTrack();
        track.NotFoundRestartCount = 2;
        var ctx = new DownloadContext(track) { State = PlaylistTrackState.Searching };

        await InvokeScheduleNextSearchAsync(manager, ctx);

        Assert.Equal(PlaylistTrackState.Pending, ctx.State);
        Assert.Equal(TrackStatus.OnHold, ctx.Model.Status);
        Assert.Null(ctx.Model.NextSearchAt);
    }

    [Fact]
    public async Task ANameThatSeemsBlocked_IsNotAMiss_AndWaitsAWeek_EvenWhenMp3IsAllowed()
    {
        var manager = CreateDownloadManager(new AppConfig { PreferredFormats = ["flac", "mp3"], EnableMp3Fallback = true });
        var ctx = new DownloadContext(NewTrack()) { State = PlaylistTrackState.Searching };
        ctx.Model.NotFoundRestartCount = 2;
        ctx.SearchAttempts.Add(new SearchAttemptLog { SeemsBlocked = true });

        var before = DateTime.UtcNow;
        await InvokeScheduleNextSearchAsync(manager, ctx);

        Assert.Equal(PlaylistTrackState.Failed, ctx.State);
        Assert.Equal(DownloadFailureReason.SeemsBlocked, ctx.FailureReason);
        Assert.Equal(2, ctx.Model.NotFoundRestartCount);
        Assert.NotEqual(TrackStatus.OnHold, ctx.Model.Status);
        Assert.InRange(ctx.Model.NextSearchAt!.Value, before.AddDays(7), DateTime.UtcNow.AddDays(7));
        Assert.Contains("Retry to search anyway", ctx.ErrorMessage);
    }

    [Fact]
    public void TheLastSearch_IsDescribedForTheDetailsPanel()
    {
        var wrongFormat = new SearchAttemptLog { Replies = new SearchReplySummary(2, 12, 31, 0, 0, 0, 31, 0, 0, 0, 0) };
        Assert.Equal("2 searches · 12 peers answered, but only with other formats (31 files).", DownloadManager.DescribeSearch(wrongFormat));

        var heardButNoMatch = new SearchAttemptLog { Replies = new SearchReplySummary(1, 3, 4, 0, 4, 0, 0, 0, 0, 0, 0) };
        Assert.EndsWith("None matched this title and length.", DownloadManager.DescribeSearch(heardButNoMatch));

        Assert.Null(DownloadManager.DescribeSearch(new SearchAttemptLog()));
        Assert.Contains("seems to block", DownloadManager.DescribeSearch(new SearchAttemptLog { SeemsBlocked = true }));
    }

    [Fact]
    public async Task TheQueue_LoadsOnlyTracksWhoseSearchIsDue()
    {
        var database = CreateDatabaseService();
        var library = new LibraryService(NullLogger<LibraryService>.Instance, database, new AppConfig(), new EventBusService(), new LibraryCacheService());
        var playlist = await library.CreateEmptyPlaylistAsync($"Retry schedule {Guid.NewGuid():N}");
        try
        {
            var now = DateTime.UtcNow;
            var rows = new Dictionary<string, (TrackStatus Status, DateTime? Next)>
            {
                ["new"] = (TrackStatus.Missing, null),
                ["missing, later"] = (TrackStatus.Missing, now.AddHours(1)),
                ["not found, due"] = (TrackStatus.Failed, now.AddMinutes(-1)),
                ["not found, later"] = (TrackStatus.Failed, now.AddHours(6)),
                ["failed otherwise"] = (TrackStatus.Failed, null),
            };
            await using (var db = new AppDbContext())
            {
                foreach (var (title, (status, next)) in rows)
                {
                    db.PlaylistTracks.Add(new PlaylistTrackEntity
                    {
                        Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackUniqueHash = Guid.NewGuid().ToString("N"),
                        Artist = "Artist", Title = title, Status = status, NextSearchAt = next, ResolvedFilePath = string.Empty,
                    });
                }
                await db.SaveChangesAsync();
            }

            var due = await database.GetPendingTracksForProjectAsync(playlist.Id, 50, []);

            Assert.Equal(["new", "not found, due"], due.Select(t => t.Title).Order());
        }
        finally
        {
            await library.DeletePlaylistJobAsync(playlist.Id);
        }
    }

    [Fact]
    public async Task TheNextSearchTime_IsSaved_AndOnlyWhenAsked()
    {
        var database = CreateDatabaseService();
        var library = new LibraryService(NullLogger<LibraryService>.Instance, database, new AppConfig(), new EventBusService(), new LibraryCacheService());
        var playlist = await library.CreateEmptyPlaylistAsync($"Retry schedule {Guid.NewGuid():N}");
        var hash = Guid.NewGuid().ToString("N");
        try
        {
            await using (var db = new AppDbContext())
            {
                db.PlaylistTracks.Add(new PlaylistTrackEntity
                {
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackUniqueHash = hash,
                    Artist = "Artist", Title = "Title", Status = TrackStatus.Missing, ResolvedFilePath = string.Empty,
                });
                await db.SaveChangesAsync();
            }
            var next = new DateTime(2030, 1, 1, 9, 0, 0, DateTimeKind.Utc);

            await database.UpdatePlaylistTrackStatusAndRecalculateJobsAsync(hash, TrackStatus.Failed, null, 0, 1, setNextSearchAt: true, nextSearchAt: next);
            await database.UpdatePlaylistTrackStatusAndRecalculateJobsAsync(hash, TrackStatus.Failed, null, 0, 1);
            Assert.Equal(next, await NextSearchAtAsync(hash));

            await database.BulkUpdatePlaylistTrackStatusAsync([hash], TrackStatus.Missing, clearRetryState: true);
            Assert.Null(await NextSearchAtAsync(hash));
        }
        finally
        {
            await library.DeletePlaylistJobAsync(playlist.Id);
        }
    }

    private static async Task<DateTime?> NextSearchAtAsync(string hash)
    {
        await using var db = new AppDbContext();
        var at = db.PlaylistTracks.Where(t => t.TrackUniqueHash == hash).Select(t => t.NextSearchAt).Single();
        return at is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;
    }

    private static PlaylistTrack NewTrack() => new()
    {
        Id = Guid.NewGuid(), Artist = "Artist", Title = "Title", TrackUniqueHash = Guid.NewGuid().ToString("N"), Status = TrackStatus.Missing,
    };

    private static async Task InvokeScheduleNextSearchAsync(DownloadManager manager, DownloadContext ctx)
    {
        var method = typeof(DownloadManager).GetMethod("ScheduleNextSearchAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ScheduleNextSearchAsync not found");
        await (Task)method.Invoke(manager, [ctx])!;
    }

    private static DownloadManager CreateDownloadManager(AppConfig config)
    {
        var databaseService = CreateDatabaseService();
        var formatter = new FileNameFormatter();
        return new DownloadManager(
            NullLogger<DownloadManager>.Instance, config, new ConfigManager(), Mock.Of<ISoulseekAdapter>(), formatter, databaseService,
            Mock.Of<ILibraryService>(), new EventBusService(),
            (DownloadDiscoveryService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadDiscoveryService)),
            (AutoSearchService)RuntimeHelpers.GetUninitializedObject(typeof(AutoSearchService)),
            new PathProviderService(config, formatter, NullLogger<PathProviderService>.Instance), Mock.Of<IFileWriteService>(),
            new PrefetchVerifier(NullLogger<PrefetchVerifier>.Instance, config, databaseService),
            new CrashRecoveryJournal(NullLogger<CrashRecoveryJournal>.Instance), new PeerReliabilityService(databaseService),
            Mock.Of<INetworkHealthService>(), Mock.Of<SLSKDONET.Services.Diagnostics.ITrackAuditLogger>());
    }

    private static DatabaseService CreateDatabaseService()
        => new(NullLogger<DatabaseService>.Instance, new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance),
            new TrackRepository(NullLogger<TrackRepository>.Instance), Mock.Of<IFileWriteService>());
}

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Sharing;
using SLSKDONET.Tests.Architecture;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.Services.Sharing;

public sealed class UploadRowsTests
{
    private static readonly DateTime T = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void People_MergesTheLiveQueueWithHistory_LiveFirst()
    {
        var live = new[]
        {
            new UploadQueueEntry("bob", @"Music\b1.flac", UploadEntryState.Uploading, T.AddHours(1)),
            new UploadQueueEntry("Bob", @"Music\b2.flac", UploadEntryState.Waiting, T.AddHours(1)),
            new UploadQueueEntry("bob", @"Music\b3.flac", UploadEntryState.Waiting, T.AddHours(1)),
            new UploadQueueEntry("carl", @"Music\c1.flac", UploadEntryState.WaitingForWord, T),
        };
        var history = new[]
        {
            new UserUploadSummary("ann", 5, 4, 4_000_000, T.AddDays(1)),
            new UserUploadSummary("BOB", 2, 2, 2_000_000, T),
        };

        var rows = UploadRows.People(live, history);

        Assert.Equal(new[] { "BOB", "carl", "ann" }, rows.Select(r => r.Username).ToArray());
        Assert.Equal("Uploading · 2 waiting", rows[0].LiveText);
        Assert.Equal(2, rows[0].FilesSent);
        Assert.Equal("Waiting for their word", rows[1].LiveText);
        Assert.False(rows[2].IsActive);
        Assert.Equal("", rows[2].LiveText);
        Assert.StartsWith("4 of 5 sent · ", rows[2].SentText);
        Assert.StartsWith("2 files · ", rows[0].SentText);
        Assert.Equal("0 of 1 sent", new UploaderRowViewModel("dan", 0, 0, 0, 0, 0, T, filesAskedFor: 1).SentText);
    }

    [Fact]
    public void ForPerson_ListsLiveFilesFirst_ThenHistoryNewestFirst()
    {
        var live = new[]
        {
            new UploadQueueEntry("ann", @"Music\Live One.flac", UploadEntryState.WaitingForWord, T),
            new UploadQueueEntry("bob", @"Music\Not Ann.flac", UploadEntryState.Uploading, T),
        };
        var history = new[]
        {
            new UploadHistoryEntity { PeerUsername = "ann", Filename = @"Music\Old.flac", Outcome = UploadHistoryEntity.Completed, SizeBytes = 1_000, FinishedAtUtc = T.AddDays(-2) },
            new UploadHistoryEntity { PeerUsername = "ann", Filename = @"Music\Newer.flac", Outcome = UploadHistoryEntity.Dropped, FinishedAtUtc = T.AddDays(-1) },
        };

        var rows = UploadRows.ForPerson("ANN", live, history);

        Assert.Equal(new[] { "Live One.flac", "Newer.flac", "Old.flac" }, rows.Select(r => r.Name).ToArray());
        Assert.Equal(new[] { "Waiting for their word", "Not sent", "Sent" }, rows.Select(r => r.Status).ToArray());
        Assert.True(rows[0].IsLive);
        Assert.StartsWith("Sent · ", rows[2].Detail);
        Assert.Equal("Not sent", rows[1].Detail);
    }

    [Fact]
    public void TheQueueSnapshot_ShowsUploadingWaitingAndWaitingForWord()
    {
        var queue = new UploadQueue(() => new UploadLimits(1, 100), name => name == "carl");
        queue.Request("ann", "a1");
        queue.Request("bob", "b1");
        queue.Request("carl", "c1");

        var snapshot = queue.Snapshot();

        Assert.Equal(UploadEntryState.Uploading, snapshot[0].State);
        Assert.Equal("ann", snapshot[0].Username);
        Assert.Equal(UploadEntryState.Waiting, snapshot.Single(e => e.Username == "bob").State);
        Assert.Equal(UploadEntryState.WaitingForWord, snapshot.Single(e => e.Username == "carl").State);
    }
}

[Collection(NonParallelCollection.Name)]
public sealed class UploadHistoryDatabaseTests
{
    [Fact]
    public async Task SavedUploads_AreListedPerPerson_AndSummed()
    {
        var db = FreshDatabaseSchemaParityTests.CreateDatabaseService();
        var bus = new EventBusService();
        using var service = new UploadHistoryService(db, bus, NullLogger<UploadHistoryService>.Instance);
        var person = "ann-" + Guid.NewGuid().ToString("N");
        var changed = 0;
        using var _ = bus.GetEvent<UploadsChangedEvent>().Subscribe(e => changed++);
        var t = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

        await service.SaveAsync(new UploadFinishedEvent(new UploadHistoryEntity { PeerUsername = person, Filename = "a.flac", SizeBytes = 100, RequestedAtUtc = t, FinishedAtUtc = t.AddMinutes(1), Outcome = UploadHistoryEntity.Completed }));
        await service.SaveAsync(new UploadFinishedEvent(new UploadHistoryEntity { PeerUsername = person, Filename = "b.flac", SizeBytes = 200, RequestedAtUtc = t, FinishedAtUtc = t.AddMinutes(2), Outcome = UploadHistoryEntity.Completed }));
        await service.SaveAsync(new UploadFinishedEvent(new UploadHistoryEntity { PeerUsername = person, Filename = "c.flac", SizeBytes = 300, RequestedAtUtc = t, FinishedAtUtc = t.AddMinutes(3), Outcome = UploadHistoryEntity.Failed }));

        var history = await db.GetUploadHistoryForUserAsync(person);
        Assert.Equal(new[] { "c.flac", "b.flac", "a.flac" }, history.Select(h => h.Filename).ToArray());

        var summary = (await db.GetUploadedUsersSummaryAsync()).Single(s => s.Username == person);
        Assert.Equal(3, summary.TotalFiles);
        Assert.Equal(2, summary.CompletedFiles);
        Assert.Equal(300, summary.CompletedBytes);
        Assert.Equal(t.AddMinutes(3), summary.LastAtUtc);
        Assert.Equal(3, changed);
    }
}

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Library;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>Plays were never counted: "Most played" stayed empty and Library health called every track unplayed.</summary>
[Collection(NonParallelCollection.Name)]
public class PlayCountTests
{
    /// <summary>Ticks of the player's clock, four a second.</summary>
    private static int Listen(ListenTracker t, double fromSeconds, double toSeconds, double lengthSeconds = 240)
    {
        int counted = 0;
        for (long ms = (long)(fromSeconds * 1000); ms <= toSeconds * 1000; ms += 250)
            if (t.Advance(ms, (long)(lengthSeconds * 1000))) counted++;
        return counted;
    }

    [Fact]
    public void CountsOnce_AfterThirtySeconds()
    {
        var t = new ListenTracker();
        t.Start("a");
        Assert.Equal(0, Listen(t, 0, 29.75));
        Assert.Equal(1, Listen(t, 29.75, 240));
    }

    [Fact]
    public void AShortTrack_CountsHalfway()
    {
        var t = new ListenTracker();
        t.Start("a");
        Assert.Equal(0, Listen(t, 0, 9.75, lengthSeconds: 20));
        Assert.Equal(1, Listen(t, 9.75, 20, lengthSeconds: 20));
    }

    [Fact]
    public void JumpingAround_IsNotListening()
    {
        var t = new ListenTracker();
        t.Start("a");
        for (int jump = 0; jump < 20; jump++) Assert.Equal(0, Listen(t, jump * 11, jump * 11 + 1)); // 20 seconds heard
        Assert.Equal(1, Listen(t, 10, 21)); // jumping back keeps what was heard
    }

    [Fact]
    public void ARepeat_CountsAgain()
    {
        var t = new ListenTracker();
        t.Start("a");
        Assert.Equal(1, Listen(t, 0, 60));
        t.Start("a");
        Assert.Equal(1, Listen(t, 0, 60));
    }

    [Fact]
    public async Task APlay_IsStoredForTheTrackAndItsPlaylistRows_AndOrdersMostPlayed()
    {
        var tag = "plays-" + Guid.NewGuid().ToString("N")[..8] + "-";
        await using (var db = new AppDbContext())
        {
            foreach (var name in new[] { "often", "once", "never" })
                db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = tag + name, Artist = "A", Title = name, FilePath = $"/{tag}{name}.flac" });
            var list = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = tag, SourceType = "Manual" };
            db.Projects.Add(list);
            db.PlaylistTracks.Add(new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = list.Id, TrackUniqueHash = tag + "often", Artist = "A", Title = "often" });
            await db.SaveChangesAsync();
        }
        var tracks = new TrackRepository(NullLogger<TrackRepository>.Instance);
        var when = new DateTime(2026, 12, 27, 20, 0, 0, DateTimeKind.Utc);

        Assert.Equal(1, await tracks.RecordPlayAsync(tag + "once", when));
        Assert.Equal(1, await tracks.RecordPlayAsync(tag + "often", when));
        Assert.Equal(2, await tracks.RecordPlayAsync(tag + "often", when.AddMinutes(4)));
        Assert.Null(await tracks.RecordPlayAsync(tag + "unknown", when));

        await using (var db = new AppDbContext())
        {
            var often = await db.LibraryEntries.AsNoTracking().SingleAsync(e => e.UniqueHash == tag + "often");
            Assert.Equal((2, when.AddMinutes(4)), (often.PlayCount, often.LastPlayedAt));
            var row = await db.PlaylistTracks.AsNoTracking().SingleAsync(e => e.TrackUniqueHash == tag + "often");
            Assert.Equal((2, when.AddMinutes(4)), (row.PlayCount, row.LastPlayedAt));
        }
        Assert.Equal(new[] { "often", "once" }, (await MostPlayedQuery.GetHashesAsync()).Where(h => h.StartsWith(tag)).Select(h => h[tag.Length..]));
        var sorted = await tracks.GetOrderedAllTracksAsync(hashFilter: new[] { tag + "never", tag + "once", tag + "often" },
            sortColumn: SLSKDONET.Models.TrackSortColumn.PlayCount, sortDescending: true);
        Assert.Equal(new[] { "often", "once", "never" }, sorted.Select(t => t.Title));
    }
}

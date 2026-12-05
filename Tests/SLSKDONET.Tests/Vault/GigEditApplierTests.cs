using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Vault;
using Xunit;

namespace SLSKDONET.Tests.Vault;

/// <summary>Applying reviewed gig edits through the app's own services (#632).</summary>
[Collection(NonParallelCollection.Name)] // FreshDatabaseScope swaps the process-wide ORBIT_DB_PATH
public sealed class GigEditApplierTests : IDisposable
{
    private static readonly Guid SetId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private readonly FreshDatabaseScope _scope = new();

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new();
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(new AppDbContext());
    }

    public GigEditApplierTests()
    {
        using var db = new AppDbContext();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _scope.Dispose();
    }

    /// <summary>A playlist store behind ILibraryService, enough for the membership and order logic.</summary>
    private sealed class PlaylistStore
    {
        public PlaylistJob? Job;
        public List<PlaylistTrack> Rows = new();
        public List<Guid>? SavedOrder;
        public HashSet<string> Library = new(StringComparer.Ordinal);

        public Mock<ILibraryService> Mock()
        {
            var m = new Mock<ILibraryService>();
            m.Setup(l => l.FindPlaylistJobAsync(It.IsAny<Guid>())).ReturnsAsync(() => Job);
            m.Setup(l => l.LoadAllPlaylistJobsAsync()).ReturnsAsync(() => new List<PlaylistJob> { new() { SourceTitle = "Saturday" } });
            m.Setup(l => l.SavePlaylistJobWithTracksAsync(It.IsAny<PlaylistJob>())).Callback<PlaylistJob>(j => Job = j).Returns(Task.CompletedTask);
            m.Setup(l => l.LoadPlaylistTracksAsync(It.IsAny<Guid>())).ReturnsAsync(() => Rows.ToList());
            m.Setup(l => l.RemoveTracksFromPlaylistAsync(It.IsAny<Guid>(), It.IsAny<List<Guid>>()))
                .Callback<Guid, List<Guid>>((_, ids) => Rows.RemoveAll(r => ids.Contains(r.Id))).Returns(Task.CompletedTask);
            m.Setup(l => l.AddTracksToProjectAsync(It.IsAny<IEnumerable<PlaylistTrack>>(), It.IsAny<Guid>()))
                .Callback<IEnumerable<PlaylistTrack>, Guid>((tracks, _) => Rows.AddRange(tracks.Select(t => new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = t.TrackUniqueHash })))
                .Returns(Task.CompletedTask);
            m.Setup(l => l.SaveTrackOrderAsync(It.IsAny<Guid>(), It.IsAny<IEnumerable<PlaylistTrack>>()))
                .Callback<Guid, IEnumerable<PlaylistTrack>>((_, tracks) => SavedOrder = tracks.Select(t => t.Id).ToList()).Returns(Task.CompletedTask);
            m.Setup(l => l.FindLibraryEntryAsync(It.IsAny<string>()))
                .ReturnsAsync((string h) => Library.Contains(h) ? new LibraryEntry { UniqueHash = h, Title = h, FilePath = $@"D:\Music\{h}.flac" } : null);
            return m;
        }

        public string[] OrderedHashes() => SavedOrder!.Select(id => Rows.Single(r => r.Id == id).TrackUniqueHash).ToArray();
    }

    private static GigEditApplier ApplierWith(ILibraryService library, IBeatGridEditService? grids = null) =>
        new(library, grids ?? new Mock<IBeatGridEditService>().Object, new Factory(), NullLogger<GigEditApplier>.Instance);

    private static GigEdit PlaylistEdit(string? oldTitle, string[]? oldTracks, string? newTitle, string[]? newTracks) => new()
    {
        Kind = GigEditKind.Playlist,
        Key = SetId.ToString().ToUpperInvariant(),
        Label = newTitle ?? oldTitle ?? string.Empty,
        Old = oldTracks is null ? null : GigEdits.Playlist(oldTitle!, oldTracks),
        New = newTracks is null ? null : GigEdits.Playlist(newTitle!, newTracks),
    };

    [Fact]
    public async Task Playlist_TakesTheOtherComputersTracksAndOrder()
    {
        var store = new PlaylistStore
        {
            Job = new PlaylistJob { Id = SetId, SourceTitle = "Saturday" },
            Rows = { new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = "a" }, new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = "b" }, new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = "c" } },
            Library = { "a", "b", "c", "d" },
        };

        // At the gig: dropped b, added d, played c first.
        var error = await ApplierWith(store.Mock().Object).ApplyAsync(
            PlaylistEdit("Saturday", new[] { "a", "b", "c" }, "Saturday", new[] { "c", "a", "d" }), CancellationToken.None);

        Assert.Null(error);
        Assert.Equal(new[] { "c", "a", "d" }, store.OrderedHashes());
    }

    [Fact]
    public async Task Playlist_NewOnTheLaptop_IsCreatedWithItsId_AndATitleThatDoesntClash()
    {
        var store = new PlaylistStore { Library = { "a", "b" } };

        var error = await ApplierWith(store.Mock().Object).ApplyAsync(
            PlaylistEdit(null, null, "Saturday", new[] { "b", "a", "x" }), CancellationToken.None);

        Assert.Null(error);
        Assert.Equal(SetId, store.Job!.Id);
        Assert.Equal("Saturday (2)", store.Job.SourceTitle);
        Assert.Equal(new[] { "b", "a" }, store.OrderedHashes()); // x isn't in this library
    }

    [Fact]
    public async Task Cues_ReplaceOnlyTheUsersOwn_AutoCuesStay()
    {
        await using (var db = new AppDbContext())
        {
            db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = "a", TimestampInSeconds = 10, IsAutoGenerated = true, Label = "Auto" });
            db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = "a", TimestampInSeconds = 20, IsAutoGenerated = false, Label = "Old mine" });
            db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = "b", TimestampInSeconds = 20, IsAutoGenerated = false, Label = "Other track" });
            await db.SaveChangesAsync();
        }
        var cues = GigEdits.Cues(new[] { new GigEdits.CueValue(64.5, 0, "Vocal in", "#FF0000", false, 0, 2), new GigEdits.CueValue(96, 0, "Drop", "#00FF00", true, 104, 3) });

        var error = await ApplierWith(new Mock<ILibraryService>().Object).ApplyAsync(
            new GigEdit { Kind = GigEditKind.Cues, Key = "a", New = cues }, CancellationToken.None);

        Assert.Null(error);
        await using var check = new AppDbContext();
        var a = check.CuePoints.Where(c => c.TrackUniqueHash == "a").OrderBy(c => c.TimestampInSeconds).ToList();
        Assert.Equal(new[] { "Auto", "Vocal in", "Drop" }, a.Select(c => c.Label));
        var loop = a.Single(c => c.Label == "Drop");
        Assert.True(loop.IsLoop);
        Assert.Equal(104, loop.LoopEndSeconds);
        Assert.Equal(3, loop.SlotIndex);
        Assert.False(loop.IsAutoGenerated);
        Assert.Single(check.CuePoints.Where(c => c.TrackUniqueHash == "b"));
    }

    [Fact]
    public async Task Grid_IsRestoredAsTheUsers_KeepingThisComputersPendingSuggestion()
    {
        var grids = new Mock<IBeatGridEditService>();
        grids.Setup(g => g.GetSnapshotAsync("a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GridSnapshot(128, new[] { 0.5 }, 0.5, "Analysis", false, 0.8f, "[0.51]", false));
        GridSnapshot? written = null;
        grids.Setup(g => g.RestoreSnapshotAsync("a", It.IsAny<GridSnapshot>(), It.IsAny<CancellationToken>()))
            .Callback<string, GridSnapshot, CancellationToken>((_, s, _) => written = s)
            .ReturnsAsync(GridEditResult.Ok());
        var grid = GigEdits.Grid(64, 0.25, "[0.25,1.1875]", "User", true, 1f, false);

        var error = await ApplierWith(new Mock<ILibraryService>().Object, grids.Object).ApplyAsync(
            new GigEdit { Kind = GigEditKind.Grid, Key = "a", New = grid }, CancellationToken.None);

        Assert.Null(error);
        Assert.Equal(64, written!.Bpm);
        Assert.Equal(new[] { 0.25, 1.1875 }, written.Beats);
        Assert.Equal("User", written.Source);
        Assert.True(written.Verified);
        Assert.Equal("[0.51]", written.AnalysedGridJson);
    }

    [Fact]
    public async Task Grid_OnATrackNotAnalysedHere_FailsWithAReason()
    {
        var error = await ApplierWith(new Mock<ILibraryService>().Object).ApplyAsync(
            new GigEdit { Kind = GigEditKind.Grid, Key = "a", New = GigEdits.Grid(64, 0.25, "[0.25]", "User", true, 1f, false) }, CancellationToken.None);

        Assert.Equal("The track hasn't been analysed on this computer.", error);
    }
}

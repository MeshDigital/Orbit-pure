using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Intake;
using Xunit;

namespace SLSKDONET.Tests.Intake;

/// <summary>#654: the real writer makes one playlist per folder inside an "Intake · drive" folder, and tops it up on a later Apply.</summary>
public sealed class IntakeFolderPlaylistWriterTests
{
    private readonly DbContextOptions<AppDbContext> _options =
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"intake-folder-pl-{Guid.NewGuid():N}").Options;
    private readonly Mock<ILibraryService> _library = new();
    private readonly Guid _folderId = Guid.NewGuid();
    private readonly List<PlaylistJob> _saved = new();

    private IntakeLibraryWriter Writer()
    {
        _library.Setup(l => l.CreatePlaylistFolderAsync(It.IsAny<string>(), null)).ReturnsAsync(new PlaylistFolder { Id = _folderId, Name = "Intake · SSD" });
        _library.Setup(l => l.SavePlaylistJobWithTracksAsync(It.IsAny<PlaylistJob>())).Callback<PlaylistJob>(j =>
        {
            _saved.Add(j);
            using var db = new AppDbContext(_options);
            db.Projects.Add(new PlaylistJobEntity { Id = j.Id, SourceTitle = j.SourceTitle, SourceType = j.SourceType, FolderId = j.FolderId });
            db.SaveChanges();
        }).Returns(Task.CompletedTask);
        // Only the playlist path is exercised: the other collaborators aren't touched by it.
        return new IntakeLibraryWriter(null!, null!, null!, null!, null!, new Factory(_options), () => null,
            NullLogger<IntakeLibraryWriter>.Instance, _library.Object);
    }

    private void Library(params string[] hashes)
    {
        using var db = new AppDbContext(_options);
        foreach (var h in hashes)
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = h, Artist = "A", Title = h, FilePath = $@"D:\Music\{h}.flac", Format = "flac" });
        db.SaveChanges();
    }

    [Fact]
    public async Task FirstApply_CreatesTheGroupFolderAndOnePlaylistPerFolder_InOrder()
    {
        Library("a", "b", "c");
        var created = await Writer().SyncFolderPlaylistsAsync("Intake · SSD", new[]
        {
            new IntakeFolderPlaylist("Summer / Warmup", new[] { "b", "a" }),
            new IntakeFolderPlaylist("Techno", new[] { "c", "missing" }),
        }, CancellationToken.None);

        Assert.Equal(2, created);
        _library.Verify(l => l.CreatePlaylistFolderAsync("Intake · SSD", null), Times.Once);
        var warmup = _saved.Single(j => j.SourceTitle == "Summer / Warmup");
        Assert.Equal((IntakeLibraryWriter.FolderPlaylistSourceType, (Guid?)_folderId), (warmup.SourceType, warmup.FolderId));
        Assert.Equal(new[] { "b", "a" }, warmup.PlaylistTracks.OrderBy(t => t.SortOrder).Select(t => t.TrackUniqueHash));
        Assert.Equal(new[] { "c" }, _saved.Single(j => j.SourceTitle == "Techno").PlaylistTracks.Select(t => t.TrackUniqueHash)); // unknown hashes skipped
    }

    [Fact]
    public async Task LaterApply_ReusesTheFolderAndTopsUpTheExistingPlaylist()
    {
        Library("a", "b");
        using (var db = new AppDbContext(_options))
        {
            db.PlaylistFolders.Add(new PlaylistFolderEntity { Id = _folderId, Name = "Intake · SSD" });
            db.SaveChanges();
        }
        var writer = Writer();
        await writer.SyncFolderPlaylistsAsync("Intake · SSD", new[] { new IntakeFolderPlaylist("Techno", new[] { "a" }) }, CancellationToken.None);
        var techno = _saved.Single();

        var created = await writer.SyncFolderPlaylistsAsync("Intake · SSD", new[] { new IntakeFolderPlaylist("Techno", new[] { "a", "b" }) }, CancellationToken.None);

        Assert.Equal(0, created);
        _library.Verify(l => l.CreatePlaylistFolderAsync(It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);
        _library.Verify(l => l.AddTracksToProjectAsync(It.Is<IEnumerable<PlaylistTrack>>(t => t.Select(x => x.TrackUniqueHash).SequenceEqual(new[] { "a", "b" })), techno.Id), Times.Once);
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public Factory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
    }
}

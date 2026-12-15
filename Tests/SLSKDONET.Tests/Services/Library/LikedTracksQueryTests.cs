using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.Library;
using Xunit;

namespace SLSKDONET.Tests.Services.Library;

/// <summary>The Library's "Liked songs" entry: every track with a heart, however it got one.</summary>
public sealed class LikedTracksQueryTests : IDisposable
{
    private readonly string _dir;
    private readonly DbContextOptions<AppDbContext> _options;

    public LikedTracksQueryTests()
    {
        var root = Path.GetDirectoryName(OrbitPaths.LibraryDbPath)!;
        Assert.Contains("orbit-tests", root); // never the user's library
        _dir = Path.Combine(root, "liked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_dir, "library.db")};Pooling=False;Foreign Keys=False").Options;
        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException ex) { Console.WriteLine($"LikedTracksQueryTests: could not delete {_dir}: {ex.Message}"); }
    }

    [Fact]
    public async Task FindsHeartsInTheLibraryAndInPlaylists_OnceEach()
    {
        using (var db = new AppDbContext(_options))
        {
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "both", Artist = "A", Title = "1", FilePath = "1.flac", IsLiked = true });
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "library", Artist = "A", Title = "2", FilePath = "2.flac", IsLiked = true });
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "plain", Artist = "A", Title = "3", FilePath = "3.flac" });
            var playlist = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "P", SourceType = "Test" };
            db.Projects.Add(playlist);
            db.PlaylistTracks.Add(Row("both", playlist.Id, true));
            db.PlaylistTracks.Add(Row("wanted", playlist.Id, true)); // liked, not downloaded yet
            db.PlaylistTracks.Add(Row("plain", playlist.Id, false));
            await db.SaveChangesAsync();
        }

        using var read = new AppDbContext(_options);
        var hashes = await LikedTracksQuery.GetHashesAsync(read);

        Assert.Equal(new[] { "both", "library", "wanted" }, hashes.OrderBy(h => h, StringComparer.Ordinal));
    }

    private static PlaylistTrackEntity Row(string hash, Guid playlist, bool liked) => new()
    {
        Id = Guid.NewGuid(), PlaylistId = playlist, TrackUniqueHash = hash, Artist = "A", Title = hash,
        Album = "", ResolvedFilePath = "", IsLiked = liked,
    };
}

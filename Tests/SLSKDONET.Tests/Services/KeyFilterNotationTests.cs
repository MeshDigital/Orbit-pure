using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Services.Export;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// #873: a key filter from the Camelot wheel ("2A") must find tracks whatever notation their key
/// was stored in. Analysis stores "D#m"; tags carry "2A", "Ebm", "7m" or "D# minor".
/// </summary>
public class KeyFilterSpellingsTests
{
    [Theory]
    [InlineData("2A")]
    [InlineData("D#m")]
    [InlineData("ebm")]
    [InlineData("7m")]
    public void EverySpellingOfOneKey_GivesTheSameSet(string filter)
    {
        var spellings = KeyNotation.SpellingsUpper(filter);

        foreach (var expected in new[] { "2A", "02A", "7M", "07M", "D#M", "EBM", "D# MINOR", "EBMIN" })
            Assert.Contains(expected, spellings);
        Assert.DoesNotContain("D#", spellings);   // 5B, the major key with the same tonic
        Assert.DoesNotContain("2B", spellings);
    }

    [Fact]
    public void A_MajorKey_HasItsOwnSpellings()
    {
        var spellings = KeyNotation.SpellingsUpper("5B");

        foreach (var expected in new[] { "5B", "10D", "D#", "EB", "D# MAJOR", "EBMAJ" })
            Assert.Contains(expected, spellings);
        Assert.DoesNotContain("D#M", spellings);
    }

    [Fact]
    public void TextThatIsNotAKey_MatchesOnlyItself()
    {
        Assert.Equal(new[] { "OFF" }, KeyNotation.SpellingsUpper(" off "));
    }
}

[Collection(NonParallelCollection.Name)]
public class KeyFilterNotationSqliteTests
{
    [Fact]
    public async Task CamelotFilter_FindsLibraryTracks_InAnyNotation()
    {
        using var scope = new FreshDatabaseScope();
        using (var ctx = new AppDbContext())
        {
            await ctx.Database.EnsureCreatedAsync();
            ctx.LibraryEntries.AddRange(
                Entry("analysed", "D#m"),
                Entry("tagged-flat", "Ebm"),
                Entry("tagged-camelot", "2A"),
                Entry("tagged-openkey", "7m"),
                Entry("tagged-words", "D# minor"),
                Entry("major-same-tonic", "D#"),
                Entry("other-key", "8A"),
                Entry("no-key", null));
            await ctx.SaveChangesAsync();
        }

        var repo = new TrackRepository(NullLogger<TrackRepository>.Instance);

        var page = await repo.GetPagedAllTracksAsync(0, 50, camelotKeyFilter: "2A");
        var ordered = await repo.GetOrderedAllTracksAsync(camelotKeyFilter: "2A");
        var count = await repo.GetTotalLibraryTrackCountAsync(camelotKeyFilter: "2A");

        var expected = new[] { "analysed", "tagged-camelot", "tagged-flat", "tagged-openkey", "tagged-words" };
        Assert.Equal(expected, page.Select(t => t.TrackUniqueHash).OrderBy(h => h));
        Assert.Equal(expected, ordered.Select(t => t.TrackUniqueHash).OrderBy(h => h));
        Assert.Equal(5, count);
    }

    [Fact]
    public async Task CamelotFilter_FindsPlaylistTracks_InAnyNotation()
    {
        using var scope = new FreshDatabaseScope();
        var playlistId = Guid.NewGuid();
        using (var ctx = new AppDbContext())
        {
            await ctx.Database.EnsureCreatedAsync();
            ctx.PlaylistTracks.AddRange(
                PlaylistTrack(playlistId, "analysed", "D#m", 0),
                PlaylistTrack(playlistId, "tagged-camelot", "2A", 1),
                PlaylistTrack(playlistId, "major-same-tonic", "D#", 2));
            await ctx.SaveChangesAsync();
        }

        var repo = new TrackRepository(NullLogger<TrackRepository>.Instance);

        var page = await repo.GetPagedPlaylistTracksAsync(playlistId, 0, 50, camelotKeyFilter: "2A");
        var count = await repo.GetPlaylistTrackCountAsync(playlistId, camelotKeyFilter: "2A");

        Assert.Equal(new[] { "analysed", "tagged-camelot" }, page.Select(t => t.TrackUniqueHash).OrderBy(h => h));
        Assert.Equal(2, count);
    }

    private static LibraryEntryEntity Entry(string hash, string? key) => new()
    {
        Id = Guid.NewGuid(),
        UniqueHash = hash,
        Artist = "Artist",
        Title = hash,
        FilePath = $@"C:\music\{hash}.flac",
        Format = "flac",
        MusicalKey = key,
        AddedAt = DateTime.UtcNow,
    };

    private static PlaylistTrackEntity PlaylistTrack(Guid playlistId, string hash, string key, int index) => new()
    {
        Id = Guid.NewGuid(),
        PlaylistId = playlistId,
        TrackUniqueHash = hash,
        Artist = "Artist",
        Title = hash,
        MusicalKey = key,
        TrackNumber = index + 1,
        SortOrder = index,
    };
}

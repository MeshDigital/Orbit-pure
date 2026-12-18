using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Export;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Repositories;
using SLSKDONET.Utils;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// #864: analysis keeps the tonic ("D#") and the mode ("minor") in separate fields. Copying the
/// tonic alone to the track rows made every minor track read as major (D# minor 2A → 5B).
/// </summary>
[Collection(NonParallelCollection.Name)]
public class MinorKeyCopyTests
{
    [Theory]
    [InlineData("D#", "minor", "D#m")]
    [InlineData("D#", "major", "D#")]
    [InlineData("E", "minor", "Em")]
    [InlineData("Eb", "minor", "D#m")]   // flats come back in the app's sharp spelling
    [InlineData("A", "Minor", "Am")]
    [InlineData("A", "", "A")]           // unknown mode: leave it alone
    [InlineData("A", null, "A")]
    [InlineData("Am", "major", "Am")]    // already says its mode: trust the key
    [InlineData("8A", "major", "8A")]
    [InlineData("", "minor", "")]
    [InlineData(null, "minor", null)]
    public void FromTonicAndScale_CombinesTonicAndMode(string? tonic, string? scale, string? expected)
    {
        Assert.Equal(expected, KeyNotation.FromTonicAndScale(tonic, scale));
    }

    [Theory]
    [InlineData("D#", "minor", "2A")]
    [InlineData("E", "minor", "9A")]
    [InlineData("D#", "major", "5B")]
    public void TheCombinedKey_ReadsAsTheRightCamelotKey(string tonic, string scale, string camelot)
    {
        var key = KeyNotation.FromTonicAndScale(tonic, scale);
        Assert.Equal(camelot, KeyConverter.ToCamelot(key));
        Assert.Equal(camelot, KeyNotation.ToCamelot(key));
    }

    [Fact]
    public async Task SaveAudioFeaturesAsync_CopiesAMinorKeyAsMinor()
    {
        var hash = Guid.NewGuid().ToString("N");
        await using (var context = new AppDbContext())
        {
            context.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = hash, Artist = "Sub Focus", Title = "Siren" });
            await context.SaveChangesAsync();
        }

        try
        {
            await CreateDatabaseService().SaveAudioFeaturesAsync(new AudioFeaturesEntity
            {
                TrackUniqueHash = hash, Bpm = 174f, Key = "D#", Scale = "minor", CamelotKey = "2A",
            });

            await using var verify = new AppDbContext();
            var entry = await verify.LibraryEntries.FindAsync(hash);
            Assert.Equal("D#m", entry!.MusicalKey);
            Assert.Equal("2A", KeyConverter.ToCamelot(entry.MusicalKey));
        }
        finally
        {
            await CleanupAsync(hash);
        }
    }

    [Fact]
    public void ExportProjection_SendsTheMinorKeyToEveryTarget()
    {
        var track = new PlaylistTrack { Artist = "Wilkinson", Title = "Afterglow", MusicalKey = "E" };
        var features = new AudioFeaturesEntity { Key = "E", Scale = "minor" };

        var projection = ExportTrackProjectionBuilder.Build(track, features: features, effectivePath: "x.flac");

        Assert.Equal("Em", ExportFieldMapping.FormatKey(projection, ExportTargetKind.Rekordbox));
        Assert.Equal("9A", ExportFieldMapping.FormatKey(projection, ExportTargetKind.Serato));
        Assert.Equal("2m", ExportFieldMapping.FormatKey(projection, ExportTargetKind.Traktor));
    }

    [Fact]
    public async Task SchemaPatch_RepairsMinorKeysStoredAsMajor_KeepsOtherKeys_AndIsIdempotent()
    {
        using var scope = new FreshDatabaseScope();
        var migrator = new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance);
        await migrator.InitializeDatabaseAsync();

        await using (var context = new AppDbContext())
        {
            // Stored by the old copy: bare tonic of a minor analysis.
            AddTrack(context, "minor-copied", musicalKey: "D#", key: "D#", scale: "minor");
            // A tag or hand-set key that differs from the analysis: not ours to change.
            AddTrack(context, "minor-tagged", musicalKey: "8A", key: "D#", scale: "minor");
            // A real major key.
            AddTrack(context, "major", musicalKey: "E", key: "E", scale: "major");
            await context.SaveChangesAsync();
        }

        await migrator.InitializeDatabaseAsync();
        await migrator.InitializeDatabaseAsync(); // a second start must not add another "m"

        await using var verify = new AppDbContext();
        Assert.Equal("D#m", (await verify.LibraryEntries.FindAsync("minor-copied"))!.MusicalKey);
        Assert.Equal("8A", (await verify.LibraryEntries.FindAsync("minor-tagged"))!.MusicalKey);
        Assert.Equal("E", (await verify.LibraryEntries.FindAsync("major"))!.MusicalKey);
        Assert.Equal("D#m", (await verify.PlaylistTracks.SingleAsync(p => p.TrackUniqueHash == "minor-copied")).MusicalKey);
    }

    private static void AddTrack(AppDbContext context, string hash, string musicalKey, string key, string scale)
    {
        context.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = hash, Artist = "A", Title = hash, MusicalKey = musicalKey });
        context.AudioFeatures.Add(new AudioFeaturesEntity { TrackUniqueHash = hash, Key = key, Scale = scale });
        var playlistId = Guid.NewGuid();
        context.Projects.Add(new PlaylistJobEntity { Id = playlistId, SourceTitle = hash, SourceType = "Local" });
        context.PlaylistTracks.Add(new PlaylistTrackEntity
        {
            Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "A", Title = hash,
            TrackUniqueHash = hash, ResolvedFilePath = "", MusicalKey = musicalKey,
        });
    }

    private static async Task CleanupAsync(string hash)
    {
        await using var context = new AppDbContext();
        var entry = await context.LibraryEntries.FindAsync(hash);
        if (entry != null) context.LibraryEntries.Remove(entry);
        var features = await context.AudioFeatures.FirstOrDefaultAsync(f => f.TrackUniqueHash == hash);
        if (features != null) context.AudioFeatures.Remove(features);
        await context.SaveChangesAsync();
    }

    private static DatabaseService CreateDatabaseService() => new(
        NullLogger<DatabaseService>.Instance,
        new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance),
        new TrackRepository(NullLogger<TrackRepository>.Instance),
        new Mock<IFileWriteService>().Object);
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Utils;
using Xunit;

namespace SLSKDONET.Tests.Services.Library;

/// <summary>
/// Smart playlists and smart crates compared rules with the raw 0–1 energy: a track that shows 7 (0.66)
/// missed a rule of 7, and an energy set by hand (#697) was ignored.
/// </summary>
[Collection(NonParallelCollection.Name)]
public class EnergyRuleTests
{
    [Theory]
    [InlineData(null, 0.66, 0.7, null, true)]   // shows 7
    [InlineData(null, 0.64, 0.7, null, false)]  // shows 6
    [InlineData(null, 0.74, null, 0.7, true)]   // shows 7
    [InlineData(null, 0.76, null, 0.7, false)]  // shows 8
    [InlineData(9, 0.2, 0.8, null, true)]       // set by hand
    [InlineData(2, 0.9, 0.8, null, false)]
    [InlineData(null, 0.85, 0.85, null, true)]  // limits saved by older versions keep their meaning
    [InlineData(null, 0.84, 0.85, null, false)]
    [InlineData(null, 0.84, null, 0.85, true)]
    [InlineData(null, 0.86, null, 0.85, false)]
    [InlineData(null, null, 0.1, null, false)]  // no energy yet
    [InlineData(null, null, null, 0.5, true)]
    public void SmartPlaylist_UsesTheEnergyYouSee(int? manual, double? measured, double? min, double? max, bool expected)
    {
        var service = new SmartPlaylistService(NullLogger<SmartPlaylistService>.Instance, null!);
        var criteria = new SmartPlaylistCriteria { MinEnergy = min, MaxEnergy = max };

        Assert.Equal(expected, service.EvaluateTrack(new PlaylistTrack { ManualEnergy = manual, Energy = measured }, criteria));
        Assert.Equal(expected, service.EvaluateTrack(new LibraryEntryEntity { ManualEnergy = manual, Energy = measured }, criteria));
    }

    [Fact]
    public async Task SmartCrate_UsesTheEnergyYouSee()
    {
        var tag = "energy-" + Guid.NewGuid().ToString("N")[..8] + "-";
        await using (var db = new AppDbContext())
        {
            Add(db, tag + "shows7", null, 0.66f);
            Add(db, tag + "shows6", null, 0.64f);
            Add(db, tag + "byHand8", 8, 0.2f);
            Add(db, tag + "byHand2", 2, 0.9f);
            Add(db, tag + "byHand7", 7, null);
            await db.SaveChangesAsync();
        }
        var service = new SmartCrateService(new Factory(), NullLogger<SmartCrateService>.Instance);

        var from7 = await Match(new SmartCrateRules { MinEnergy = 0.7 });
        var upTo7 = await Match(new SmartCrateRules { MaxEnergy = 0.7 });

        Assert.Equal(new[] { "byHand7", "byHand8", "shows7" }, from7);
        Assert.Equal(new[] { "byHand2", "byHand7", "shows6", "shows7" }, upTo7);

        async Task<string[]> Match(SmartCrateRules rules)
        {
            var crate = new SmartCrateDefinitionEntity { Name = "test", RulesJson = System.Text.Json.JsonSerializer.Serialize(rules) };
            return (await service.GetMatchingTrackIdsAsync(crate)).Where(h => h.StartsWith(tag))
                .Select(h => h[tag.Length..]).OrderBy(h => h, StringComparer.Ordinal).ToArray();
        }
    }

    private static void Add(AppDbContext db, string hash, int? manual, float? measured)
    {
        db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = hash, Artist = "A", Title = hash, FilePath = $"/{hash}.flac", ManualEnergy = manual, Energy = measured });
        if (measured is { } e) db.AudioFeatures.Add(new AudioFeaturesEntity { TrackUniqueHash = hash, Energy = e });
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new();
    }
}

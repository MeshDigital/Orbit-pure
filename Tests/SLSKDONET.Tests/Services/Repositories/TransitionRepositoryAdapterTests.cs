using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Services.Repositories;

[Collection(NonParallelCollection.Name)]
public sealed class TransitionRepositoryAdapterTests
{
    [Fact]
    public async Task Upsert_HandlesOrphanedItemIds_NullHashes_AndDuplicatePairsInSamePlaylist()
    {
        using var scope = new FreshDatabaseScope();
        var migrator = new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance);
        await migrator.InitializeDatabaseAsync();

        var playlistId = Guid.NewGuid();
        var pt1 = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "A", Title = "One", TrackUniqueHash = "hash-a", ResolvedFilePath = "" };
        var pt2 = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "B", Title = "Two", TrackUniqueHash = "hash-b", ResolvedFilePath = "" };
        var pt3 = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "A", Title = "One", TrackUniqueHash = "hash-a", ResolvedFilePath = "" };
        var pt4 = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "B", Title = "Two", TrackUniqueHash = "hash-b", ResolvedFilePath = "" };
        var ptNoHash = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "C", Title = "Unanalysed", TrackUniqueHash = "", ResolvedFilePath = "" };

        await using (var seed = new AppDbContext())
        {
            seed.Projects.Add(new PlaylistJobEntity { Id = playlistId, SourceTitle = "Club", SourceType = "Local" });
            seed.PlaylistTracks.AddRange(pt1, pt2, pt3, pt4, ptNoHash);
            await seed.SaveChangesAsync();
        }

        var repo = new TransitionRepository(NullLogger<TransitionRepository>.Instance);

        // 1. Same track pair occurring twice in one playlist (intro and reprise) keeps two distinct transitions.
        await repo.UpsertTransitionAsync(new PlaylistTrackTransition
        {
            PlaylistId = playlistId,
            OutgoingPlaylistTrackId = pt1.Id,
            IncomingPlaylistTrackId = pt2.Id,
            PresetName = "Blend",
            DurationBars = 16,
        });
        await repo.UpsertTransitionAsync(new PlaylistTrackTransition
        {
            PlaylistId = playlistId,
            OutgoingPlaylistTrackId = pt3.Id,
            IncomingPlaylistTrackId = pt4.Id,
            PresetName = "Melt",
            Type = TransitionType.EchoOut,
            DurationBars = 8,
        });

        // 2. Null/empty track hash persists container-scoped with UseAsPairDefault = false.
        await repo.UpsertTransitionAsync(new PlaylistTrackTransition
        {
            PlaylistId = playlistId,
            OutgoingPlaylistTrackId = pt2.Id,
            IncomingPlaylistTrackId = ptNoHash.Id,
            PresetName = "Fade",
            DurationBars = 8,
        });

        // 3. Orphaned item ids (no matching PlaylistTracks row) persist container-scoped with UseAsPairDefault = false.
        var orphanOut = Guid.NewGuid();
        var orphanIn = Guid.NewGuid();
        await repo.UpsertTransitionAsync(new PlaylistTrackTransition
        {
            PlaylistId = playlistId,
            OutgoingPlaylistTrackId = orphanOut,
            IncomingPlaylistTrackId = orphanIn,
            PresetName = "Rise",
            Type = TransitionType.FilterSweep,
            DurationBars = 8,
        });

        var allForPlaylist = await repo.GetTransitionsForPlaylistAsync(playlistId);
        Assert.Equal(4, allForPlaylist.Count);
        Assert.Equal("Blend", (await repo.GetTransitionAsync(pt1.Id, pt2.Id))!.PresetName);
        Assert.Equal("Melt", (await repo.GetTransitionAsync(pt3.Id, pt4.Id))!.PresetName);

        await using var verify = new AppDbContext();
        var stored = await verify.Transitions.AsNoTracking().ToListAsync();
        Assert.Equal(4, stored.Count);

        var repriseRows = stored.Where(t => t.OutgoingTrackHash == "hash-a" && t.IncomingTrackHash == "hash-b").ToList();
        Assert.Equal(2, repriseRows.Count);
        Assert.All(repriseRows, r => Assert.True(r.UseAsPairDefault));

        var nullHashRow = Assert.Single(stored, t => t.IncomingItemId == ptNoHash.Id);
        Assert.Null(nullHashRow.IncomingTrackHash);
        Assert.False(nullHashRow.UseAsPairDefault);

        var orphanRow = Assert.Single(stored, t => t.OutgoingItemId == orphanOut);
        Assert.Null(orphanRow.OutgoingTrackHash);
        Assert.False(orphanRow.UseAsPairDefault);
    }

    /// <summary>The points dragged on the transition overlay survive a save/load round trip, and
    /// clearing a point (null) really removes the override from the row.</summary>
    [Fact]
    public async Task Upsert_RoundTripsThePerPairFaderShapeOverrides()
    {
        using var scope = new FreshDatabaseScope();
        var migrator = new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance);
        await migrator.InitializeDatabaseAsync();

        var playlistId = Guid.NewGuid();
        var outgoing = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "A", Title = "One", TrackUniqueHash = "hash-a", ResolvedFilePath = "" };
        var incoming = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "B", Title = "Two", TrackUniqueHash = "hash-b", ResolvedFilePath = "" };
        await using (var seed = new AppDbContext())
        {
            seed.Projects.Add(new PlaylistJobEntity { Id = playlistId, SourceTitle = "Club", SourceType = "Local" });
            seed.PlaylistTracks.AddRange(outgoing, incoming);
            await seed.SaveChangesAsync();
        }

        var repo = new TransitionRepository(NullLogger<TransitionRepository>.Instance);
        await repo.UpsertTransitionAsync(new PlaylistTrackTransition
        {
            PlaylistId = playlistId,
            OutgoingPlaylistTrackId = outgoing.Id,
            IncomingPlaylistTrackId = incoming.Id,
            PresetName = "Drop Handover",
            Type = TransitionType.EqSwap,
            DjFaderIncomingStartGain = 0.6f,
            DjFaderRiseStart = 0.25,
            DjFaderRiseEnd = 0.875,
            DjFaderBassSwap = 0.5,
            DjFaderOutgoingFadeStart = 0.625,
            HoldLoop = new(SLSKDONET.Engine.Transitions.HoldLoopPlacement.During, 4, 3, 61.5, 69),
        });

        var loaded = await repo.GetTransitionAsync(outgoing.Id, incoming.Id);
        Assert.NotNull(loaded);
        Assert.Equal(0.6f, loaded!.DjFaderIncomingStartGain);
        Assert.Equal(0.25, loaded.DjFaderRiseStart);
        Assert.Equal(0.875, loaded.DjFaderRiseEnd);
        Assert.Equal(0.5, loaded.DjFaderBassSwap);
        Assert.Equal(0.625, loaded.DjFaderOutgoingFadeStart);
        Assert.True(loaded.HasDjFaderOverrides);
        Assert.Equal(new(SLSKDONET.Engine.Transitions.HoldLoopPlacement.During, 4, 3, 61.5, 69), loaded.HoldLoop);

        // A second save with cleared points writes the nulls back.
        loaded.DjFaderBassSwap = null;
        loaded.DjFaderRiseEnd = null;
        await repo.UpsertTransitionAsync(loaded);
        var cleared = await repo.GetTransitionAsync(outgoing.Id, incoming.Id);
        Assert.NotNull(cleared);
        Assert.Null(cleared!.DjFaderBassSwap);
        Assert.Null(cleared.DjFaderRiseEnd);
        Assert.Equal(0.625, cleared.DjFaderOutgoingFadeStart);
    }

    [Fact]
    public async Task SavingAPlaylistTransition_ProtectsBothTracks_AndDeletingItDoesNotUnlockThem()
    {
        using var scope = new FreshDatabaseScope();
        await new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance).InitializeDatabaseAsync();

        var playlistId = Guid.NewGuid();
        var outgoing = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "A", Title = "One", TrackUniqueHash = "protected-out", ResolvedFilePath = "" };
        var incoming = new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "B", Title = "Two", TrackUniqueHash = "protected-in", ResolvedFilePath = "" };
        await using (var seed = new AppDbContext())
        {
            seed.Projects.Add(new PlaylistJobEntity { Id = playlistId, SourceTitle = "Friday", SourceType = "Local" });
            seed.PlaylistTracks.AddRange(outgoing, incoming);
            await seed.SaveChangesAsync();
        }

        var repo = new TransitionRepository(NullLogger<TransitionRepository>.Instance);
        var transition = new PlaylistTrackTransition
        {
            PlaylistId = playlistId,
            OutgoingPlaylistTrackId = outgoing.Id,
            IncomingPlaylistTrackId = incoming.Id,
            PresetName = "Blend",
            DurationBars = 16,
        };
        // "Use Auto instead" is stored too, but Auto is planned again every time: nothing to protect.
        transition.PresetName = "Auto";
        await repo.UpsertTransitionAsync(transition);
        await using (var verify = new AppDbContext())
            Assert.Empty(await verify.CueSetProtections.ToListAsync());

        transition.PresetName = "Blend";
        await repo.UpsertTransitionAsync(transition);

        await using (var verify = new AppDbContext())
        {
            var rows = await verify.CueSetProtections.OrderBy(p => p.TrackUniqueHash).ToListAsync();
            Assert.Equal(new[] { "protected-in", "protected-out" }, rows.Select(p => p.TrackUniqueHash));
            Assert.All(rows, row =>
            {
                Assert.True(row.IsLocked);
                Assert.Equal(1, row.Revision);
                Assert.Equal(CueSetProtectionRules.SavedPlaylistTransitionReason, row.Reason);
                Assert.NotNull(row.LockedAtUtc);
            });
        }

        // Editing transition settings is allowed and must not churn the protection revision.
        transition.PresetName = "Wave";
        await repo.UpsertTransitionAsync(transition);
        await using (var verify = new AppDbContext())
            Assert.All(await verify.CueSetProtections.AsNoTracking().ToListAsync(), row => Assert.Equal(1, row.Revision));

        await repo.DeleteTransitionAsync(outgoing.Id, incoming.Id);
        await using (var verify = new AppDbContext())
        {
            Assert.Empty(await verify.Transitions.ToListAsync());
            Assert.All(await verify.CueSetProtections.AsNoTracking().ToListAsync(), row =>
            {
                Assert.True(row.IsLocked);
                Assert.Equal(1, row.Revision);
            });
        }
    }

    [Fact]
    public async Task ExistingSavedTransitions_BackfillOnUpgrade_ButAnExplicitUnlockSurvivesRestart()
    {
        using var scope = new FreshDatabaseScope();
        var migrator = new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance);
        await migrator.InitializeDatabaseAsync();

        await using (var seed = new AppDbContext())
        {
            seed.Transitions.Add(new TransitionEntity
            {
                ScopeKind = TransitionScopeKind.Playlist,
                ScopeId = Guid.NewGuid(),
                OutgoingItemId = Guid.NewGuid(),
                IncomingItemId = Guid.NewGuid(),
                OutgoingTrackHash = "legacy-out",
                IncomingTrackHash = "legacy-in",
                Technique = "Blend",
                UpdatedAtUtc = DateTime.UtcNow,
            });
            seed.Transitions.Add(new TransitionEntity
            {
                ScopeKind = TransitionScopeKind.Playlist, ScopeId = Guid.NewGuid(), OutgoingItemId = Guid.NewGuid(), IncomingItemId = Guid.NewGuid(),
                OutgoingTrackHash = "kept-auto-out", IncomingTrackHash = "kept-auto-in", Technique = "Auto",
                Origin = TransitionOrigin.AutoKept, UpdatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
            // Simulate a library created before CueSetProtections shipped.
            await seed.Database.ExecuteSqlRawAsync("DROP TABLE CueSetProtections;");
        }

        await migrator.InitializeDatabaseAsync();
        await using (var verify = new AppDbContext())
        {
            var rows = await verify.CueSetProtections.OrderBy(p => p.TrackUniqueHash).ToListAsync();
            Assert.Equal(new[] { "legacy-in", "legacy-out" }, rows.Select(p => p.TrackUniqueHash));
            Assert.All(rows, row =>
            {
                Assert.True(row.IsLocked);
                Assert.Equal(CueSetProtectionRules.SavedPlaylistTransitionReason, row.Reason);
            });

            // The user deliberately unlocks them; the still-existing transition must not re-lock
            // them on the next startup.
            foreach (var row in rows)
            {
                row.IsLocked = false;
                row.Revision++;
            }
            await verify.SaveChangesAsync();
        }

        await migrator.InitializeDatabaseAsync();
        await using (var verify = new AppDbContext())
            Assert.All(await verify.CueSetProtections.AsNoTracking().ToListAsync(), row =>
            {
                Assert.False(row.IsLocked);
                Assert.Equal(2, row.Revision);
            });
    }
}

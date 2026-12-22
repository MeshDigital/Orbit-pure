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
using SLSKDONET.Services.Embeddings;
using SLSKDONET.Services.Similarity;
using SLSKDONET.Services.Jobs;
using Xunit;

namespace SLSKDONET.Tests.Services.Similarity;

/// <summary>
/// Analysing one track used to throw the whole similarity index away, so the next caller (often
/// the Library's track list, on the UI thread) rebuilt it from every stored embedding — about a
/// second for a real library — once per analysed track.
/// </summary>
public sealed class SimilarityIndexUpdateTests
{
    private static float[] Unit(int dim, int hot, float second = 0f)
    {
        var v = new float[dim];
        v[hot] = 1f;
        if (second != 0f) v[(hot + 1) % dim] = second;
        var norm = (float)Math.Sqrt(v.Sum(x => x * x));
        return v.Select(x => x / norm).ToArray();
    }

    private static (SimilarityIndex Index, Func<int> Loads) IndexOver(params (string Hash, float[] Vector)[] stored)
    {
        var loads = 0;
        var index = new SimilarityIndex(NullLogger<SimilarityIndex>.Instance)
        {
            LoadEntries = _ =>
            {
                Interlocked.Increment(ref loads);
                return Task.FromResult(stored.Select(s => new IndexEntry(s.Hash, s.Vector)).ToList());
            },
        };
        return (index, () => loads);
    }

    [Fact]
    public async Task Upsert_AddsTheTrackWithoutRebuilding()
    {
        var (index, loads) = IndexOver(("a", Unit(512, 0)), ("b", Unit(512, 5)));
        using var _ = index;
        await index.GetEmbeddingLookupAsync();

        var fresh = Unit(512, 0, 0.1f);
        await index.UpsertAsync("new", fresh);

        var lookup = await index.GetEmbeddingLookupAsync();
        Assert.Same(fresh, lookup["new"]);
        Assert.Equal(3, index.IndexSize);
        var similar = await index.GetSimilarTracksAsync("a", topN: 1);
        Assert.Equal("new", similar.Single().TrackHash);
        Assert.Equal(1, loads());
    }

    [Fact]
    public async Task Upsert_ReplacesATracksVectorAndMovesItToItsNewDimension()
    {
        var (index, loads) = IndexOver(("a", Unit(1280, 0)), ("b", Unit(1280, 1)), ("q", Unit(512, 0)));
        using var _ = index;
        await index.GetEmbeddingLookupAsync();

        // "a" was analysed again with the 512-D model.
        await index.UpsertAsync("a", Unit(512, 0, 0.1f));

        Assert.Equal(512, (await index.GetEmbeddingLookupAsync())["a"].Length);
        Assert.Equal(3, index.IndexSize);
        Assert.Equal("a", (await index.GetSimilarTracksAsync("q", topN: 5)).Single().TrackHash);
        Assert.Empty(await index.GetSimilarTracksAsync("b", topN: 5));
        Assert.Equal(1, loads());
    }

    [Fact]
    public async Task Upsert_BeforeAnyBuild_LeavesItToTheBuild()
    {
        var (index, loads) = IndexOver(("a", Unit(8, 0)));
        using var _ = index;

        await index.UpsertAsync("new", Unit(8, 1));

        Assert.Equal(0, loads());
        var lookup = await index.GetEmbeddingLookupAsync();
        Assert.Equal(new[] { "a" }, lookup.Keys.ToArray());
        Assert.Equal(1, loads());
    }

    [Fact]
    public void Build_ReadsTheEmbeddingsOffTheCallingThread()
    {
        var (index, _) = IndexOver(("a", Unit(8, 0)));
        using var disposeIndex = index;
        var inner = index.LoadEntries;
        var loaderThread = 0;
        index.LoadEntries = ct =>
        {
            loaderThread = Environment.CurrentManagedThreadId;
            return inner(ct);
        };

        // A dedicated thread, standing in for the UI thread: the pool can never run work on it.
        var callerThread = 0;
        Exception? failure = null;
        var caller = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            try { index.GetEmbeddingLookupAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { failure = ex; }
        });
        caller.Start();
        caller.Join();

        Assert.Null(failure);
        Assert.NotEqual(0, loaderThread);
        Assert.NotEqual(callerThread, loaderThread);
    }

    [Fact]
    public async Task SyncEmbedding_UpdatesTheBuiltIndexInsteadOfDroppingIt()
    {
        using var connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=False");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var db = new AppDbContext(options))
        {
            db.Database.EnsureCreated();
            db.AudioFeatures.Add(new AudioFeaturesEntity { TrackUniqueHash = "fresh", Embedding = Unit(512, 3) });
            await db.SaveChangesAsync();
        }

        var (index, loads) = IndexOver(("a", Unit(512, 0)));
        using var _ = index;
        await index.GetEmbeddingLookupAsync();

        var service = new EmbeddingExtractionService(
            new Factory(options), index, Mock.Of<IBackgroundJobQueue>(), NullLogger<EmbeddingExtractionService>.Instance);
        Assert.True(await service.SyncEmbeddingAsync("fresh"));

        var lookup = await index.GetEmbeddingLookupAsync();
        Assert.Equal(Unit(512, 3), lookup["fresh"]);
        Assert.Equal(1, loads());
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public Factory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}

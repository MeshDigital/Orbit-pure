using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hnsw;
using Hnsw.RamStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;

namespace SLSKDONET.Services.Similarity;

/// <summary>
/// A track entry held in the in-memory similarity index.
/// </summary>
internal sealed record IndexEntry(string TrackHash, float[] Vector);

/// <summary>
/// Result item from a similarity query.
/// </summary>
public sealed record SimilarTrack(string TrackHash, double Score);

/// <summary>
/// A dimension-uniform partition inside <see cref="SimilarityIndex"/> so 512-D CLAP embeddings
/// and legacy 1280-D Discogs-EffNet embeddings can coexist cleanly during library migration
/// without silently dropping newly analysed tracks or computing cross-dimension cosine scores.
/// </summary>
internal sealed class DimensionBucket
{
    public required int Dimension { get; init; }
    public required List<IndexEntry> Entries { get; init; }
    public HnswIndex? Hnsw { get; init; }
    public Dictionary<Guid, string>? GuidToHash { get; init; }
}

/// <summary>
/// In-memory embedding index over track embeddings stored in <see cref="AudioAnalysisEntity"/>.
///
/// Architecture:
///   - Partitioned by embedding dimensionality (e.g. 512-D LAION CLAP vs legacy 1280-D
///     Discogs-EffNet vs 8-D synthesised fallback) so queries always search within the
///     query track's own embedding space without dropping tracks from other dimensions.
///   - For buckets up to <see cref="HnswThreshold"/> tracks the index falls back to brute-force
///     cosine similarity (simpler, zero-overhead, and cache-friendly for small collections).
///   - Above the threshold an HNSW (Hierarchical Navigable Small Worlds) approximate nearest-
///     neighbour graph is built using <c>HnswLite</c> + <c>HnswLite.RamStorage</c>.
///   - The index is rebuilt lazily and cached with a configurable TTL.
///   - All public methods are thread-safe via <see cref="SemaphoreSlim"/>.
/// </summary>
public sealed class SimilarityIndex : IDisposable
{
    /// <summary>
    /// Bucket size above which the HNSW graph is used instead of brute-force search.
    /// Chosen so that brute-force stays well under 50 ms for typical embedding dimensions.
    /// </summary>
    public const int HnswThreshold = 5_000;

    private readonly ILogger<SimilarityIndex> _logger;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private Dictionary<int, DimensionBucket>? _buckets;       // dimension → uniform-dim partition
    private Dictionary<string, float[]>? _embeddingLookup;    // built once alongside _buckets, not per call
    private int _totalCount;
    private DateTime _indexBuiltAt = DateTime.MinValue;

    /// <summary>How long the in-memory index is considered fresh before a lazy reload.</summary>
    public TimeSpan IndexTtl { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Reads every stored embedding. Swappable so tests can build the index without a database.
    /// </summary>
    internal Func<CancellationToken, Task<List<IndexEntry>>> LoadEntries { get; set; } = LoadEntriesFromDatabaseAsync;

    public SimilarityIndex(ILogger<SimilarityIndex> logger)
    {
        _logger = logger;
    }

    // ── Public API ─────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the top-N most similar tracks to <paramref name="queryHash"/> within the same
    /// embedding dimension (e.g. 512-D CLAP searches 512-D CLAP tracks).
    /// The query track itself is excluded from results.
    /// Optionally supply <paramref name="excludeHashes"/> to filter out tracks
    /// already present in the target playlist (duplicate exclusion).
    /// </summary>
    public async Task<IReadOnlyList<SimilarTrack>> GetSimilarTracksAsync(
        string queryHash,
        int topN = 10,
        CancellationToken cancellationToken = default,
        IEnumerable<string>? excludeHashes = null)
    {
        var exclude = excludeHashes is null
            ? ImmutableHashSet<string>.Empty
            : ImmutableHashSet.CreateRange(excludeHashes);
        var buckets = await GetOrBuildBucketsAsync(cancellationToken);

        if (_embeddingLookup is null || !_embeddingLookup.TryGetValue(queryHash, out var queryVector) ||
            !buckets.TryGetValue(queryVector.Length, out var bucket))
        {
            _logger.LogWarning("[SimilarityIndex] No embedding found for {Hash}", queryHash);
            return Array.Empty<SimilarTrack>();
        }

        if (bucket.Hnsw is not null && bucket.GuidToHash is not null)
        {
            // HNSW path — approximate nearest neighbours, O(log n)
            return await QueryHnswAsync(bucket, queryHash, queryVector, topN, cancellationToken, exclude);
        }

        // Brute-force path — exact cosine similarity, O(n)
        var results = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            return bucket.Entries
                .Where(e => e.TrackHash != queryHash && !exclude.Contains(e.TrackHash))
                .Select(e => new SimilarTrack(e.TrackHash, CosineSimilarity(queryVector, e.Vector)))
                .OrderByDescending(r => r.Score)
                .Take(topN)
                .ToList();
        }, cancellationToken);

        return results;
    }

    /// <summary>
    /// Forces a full reload of the index from the database on the next query.
    /// Call this after bulk analysis runs add new embeddings.
    /// </summary>
    public void InvalidateIndex()
    {
        _indexBuiltAt = DateTime.MinValue;
        _buckets = null;
        _embeddingLookup = null;
        _totalCount = 0;
    }

    /// <summary>
    /// Puts one track's new embedding into the index in place, so finishing the analysis of one
    /// track does not throw away the whole index. Throwing it away made the next caller rebuild it
    /// from ~6,000 stored embeddings — about a second — after every analysed track, and that caller
    /// is often the Library's track list on the UI thread.
    ///
    /// When no index is built yet there is nothing to update: the next build reads the database,
    /// which already has the new embedding. Buckets that use an HNSW graph, or that would grow
    /// past <see cref="HnswThreshold"/>, are not patched: the index is rebuilt instead.
    /// </summary>
    public async Task UpsertAsync(string trackHash, float[] vector, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(trackHash) || vector is not { Length: > 0 }) return;

        // Waits for a build in progress: that build may have read the database before this
        // track's embedding was saved, so it has to be patched after it finishes.
        await _loadLock.WaitAsync(ct);
        try
        {
            if (_buckets is not { } buckets || _embeddingLookup is not { } lookup) return;

            lookup.TryGetValue(trackHash, out var oldVector);
            var oldDim = oldVector?.Length;
            var newDim = vector.Length;

            buckets.TryGetValue(newDim, out var target);
            DimensionBucket? source = oldDim is { } d && buckets.TryGetValue(d, out var s) ? s : null;
            var targetCount = (target?.Entries.Count ?? 0) + (oldDim == newDim ? 0 : 1);
            if (target?.Hnsw is not null || source?.Hnsw is not null || targetCount > HnswThreshold)
            {
                InvalidateIndex();
                return;
            }

            // Copy on write: a query already holding the old buckets or lookup keeps a consistent view.
            var newBuckets = new Dictionary<int, DimensionBucket>(buckets);
            if (source is not null && oldDim != newDim)
            {
                var kept = source.Entries.Where(e => e.TrackHash != trackHash).ToList();
                if (kept.Count == 0) newBuckets.Remove(source.Dimension);
                else newBuckets[source.Dimension] = new DimensionBucket { Dimension = source.Dimension, Entries = kept };
            }

            var entries = target is null
                ? new List<IndexEntry>()
                : target.Entries.Where(e => e.TrackHash != trackHash).ToList();
            entries.Add(new IndexEntry(trackHash, vector));
            newBuckets[newDim] = new DimensionBucket { Dimension = newDim, Entries = entries };

            var newLookup = new Dictionary<string, float[]>(lookup, StringComparer.Ordinal) { [trackHash] = vector };

            _buckets = newBuckets;
            _embeddingLookup = newLookup;
            _totalCount = newLookup.Count;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>Returns current index size (number of tracks with embeddings across all dimensions).</summary>
    public int IndexSize => _totalCount;

    /// <summary>
    /// Seeds the in-memory index directly from pre-loaded entries (used by unit tests and
    /// offline similarity benchmarks without touching the live SQLite database).
    /// </summary>
    internal async Task SeedIndexAsync(IEnumerable<(string TrackHash, float[] Vector)> entries, CancellationToken ct = default)
    {
        var list = entries
            .Where(e => !string.IsNullOrEmpty(e.TrackHash) && e.Vector is { Length: > 0 })
            .Select(e => new IndexEntry(e.TrackHash, e.Vector))
            .ToList();

        await _loadLock.WaitAsync(ct);
        try
        {
            await PopulateBucketsAsync(list, ct);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>
    /// Returns a hash→embedding lookup for callers that need to compute their own pairwise
    /// comparisons in bulk (e.g. <see cref="Playlist.PlaylistOptimizer"/> and
    /// <see cref="ViewModels.Library.TrackListViewModel"/> scoring many adjacent-pair transitions
    /// at once) rather than one query at a time via <see cref="GetSimilarTracksAsync"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, float[]>> GetEmbeddingLookupAsync(CancellationToken ct = default)
    {
        await GetOrBuildBucketsAsync(ct);
        return _embeddingLookup ?? (IReadOnlyDictionary<string, float[]>)ImmutableDictionary<string, float[]>.Empty;
    }

    // ── HNSW query ─────────────────────────────────────────────────────────

    private static async Task<IReadOnlyList<SimilarTrack>> QueryHnswAsync(
        DimensionBucket bucket,
        string queryHash,
        float[] queryVector,
        int topN,
        CancellationToken ct,
        ImmutableHashSet<string>? exclude = null)
    {
        // Fetch topN+1 so we can drop the self-match
        var queryList = new List<float>(queryVector);
        var hits = await bucket.Hnsw!.GetTopKAsync(queryList, topN + 1, null, ct);

        return hits
            .Where(r => bucket.GuidToHash!.TryGetValue(r.GUID, out var h) && h != queryHash
                        && (exclude is null || !exclude.Contains(h!)))
            .Take(topN)
            .Select(r =>
            {
                bucket.GuidToHash!.TryGetValue(r.GUID, out var hash);
                // CosineDistance = 1 - cosineSimilarity → convert back
                return new SimilarTrack(hash!, 1.0 - r.Distance);
            })
            .ToList();
    }

    // ── Index management ───────────────────────────────────────────────────

    private async Task<Dictionary<int, DimensionBucket>> GetOrBuildBucketsAsync(CancellationToken ct)
    {
        // Fast path: valid cached index.
        if (_buckets is not null && DateTime.UtcNow - _indexBuiltAt < IndexTtl)
            return _buckets;

        await _loadLock.WaitAsync(ct);
        try
        {
            // Double-checked locking.
            if (_buckets is not null && DateTime.UtcNow - _indexBuiltAt < IndexTtl)
                return _buckets;

            _logger.LogInformation("[SimilarityIndex] Building in-memory embedding index…");

            // SQLite's async calls run synchronously, and reading and parsing every stored
            // embedding takes about a second. Run it on the thread pool: callers include the
            // Library's track list on the UI thread.
            var load = LoadEntries;
            var entries = await Task.Run(() => load(ct), ct);

            await PopulateBucketsAsync(entries, ct);
            return _buckets!;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private static async Task<List<IndexEntry>> LoadEntriesFromDatabaseAsync(CancellationToken ct)
    {
        using var db = new AppDbContext();
        var rows = await db.AudioAnalysis
            .Where(a => a.VectorEmbeddingJson != null)
            .Select(a => new { a.TrackUniqueHash, a.VectorEmbeddingJson })
            .ToListAsync(ct);

        return rows
            .Select(r =>
            {
                var vec = TryDeserialize(r.VectorEmbeddingJson!);
                return vec is { Length: > 0 } ? new IndexEntry(r.TrackUniqueHash, vec) : null;
            })
            .Where(e => e is not null)
            .Select(e => e!)
            .ToList();
    }

    private async Task PopulateBucketsAsync(List<IndexEntry> entries, CancellationToken ct)
    {
        var buckets = new Dictionary<int, DimensionBucket>();
        var lookup = new Dictionary<string, float[]>(entries.Count, StringComparer.Ordinal);

        foreach (var group in entries.GroupBy(e => e.Vector.Length))
        {
            var groupEntries = group.ToList();
            HnswIndex? hnsw = null;
            Dictionary<Guid, string>? guidToHash = null;

            if (groupEntries.Count > HnswThreshold)
            {
                _logger.LogInformation(
                    "[SimilarityIndex] {Count} tracks ({Dim}-D) — building HNSW graph…",
                    groupEntries.Count, group.Key);
                (hnsw, guidToHash) = await BuildHnswAsync(groupEntries, ct);
            }

            buckets[group.Key] = new DimensionBucket
            {
                Dimension = group.Key,
                Entries = groupEntries,
                Hnsw = hnsw,
                GuidToHash = guidToHash,
            };

            foreach (var e in groupEntries)
                lookup[e.TrackHash] = e.Vector;
        }

        _buckets = buckets;
        _embeddingLookup = lookup;
        _totalCount = lookup.Count;
        _indexBuiltAt = DateTime.UtcNow;

        var summary = string.Join(", ", buckets.OrderByDescending(kv => kv.Value.Entries.Count)
            .Select(kv => $"{kv.Key}-D:{kv.Value.Entries.Count}({(kv.Value.Hnsw is not null ? "HNSW" : "BruteForce")})"));
        _logger.LogInformation(
            "[SimilarityIndex] Index ready — {Count} tracks across {BucketCount} dimension bucket(s): {Summary}",
            _totalCount, buckets.Count, summary);
    }

    private static async Task<(HnswIndex, Dictionary<Guid, string>)>
        BuildHnswAsync(List<IndexEntry> entries, CancellationToken ct)
    {
        int dim = entries[0].Vector.Length;
        var storage      = new RamHnswStorage();
        var layerStorage = new RamHnswLayerStorage();

        var hnsw = new HnswIndex(dim, storage, layerStorage)
        {
            M = 16,
            EfConstruction = 200,
            DistanceFunction = new CosineDistance()
        };

        var guidToHash = new Dictionary<Guid, string>(entries.Count);

        await Task.Run(async () =>
        {
            for (int i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var guid = Guid.NewGuid();
                var vec  = new List<float>(entries[i].Vector);
                await hnsw.AddAsync(guid, vec, ct);
                guidToHash[guid] = entries[i].TrackHash;
            }
        }, ct);

        return (hnsw, guidToHash);
    }

    private static float[]? TryDeserialize(string json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<float[]>(json);
        }
        catch
        {
            return null;
        }
    }

    // ── Math (brute-force path) ────────────────────────────────────────────

    /// <summary>
    /// Cosine similarity between two equal-length float vectors.
    /// Returns a value in [-1, 1]; 1 = identical direction.
    /// </summary>
    internal static double CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0.0;

        double dot = 0, normA = 0, normB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot   += (double)a[i] * b[i];
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }

        double denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denom < 1e-10 ? 0.0 : dot / denom;
    }

    public void Dispose()
    {
        _loadLock.Dispose();
    }
}

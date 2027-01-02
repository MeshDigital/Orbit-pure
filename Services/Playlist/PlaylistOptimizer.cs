using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models;
using SLSKDONET.Services.Similarity;

namespace SLSKDONET.Services.Playlist;

/// <summary>
/// Result returned by <see cref="PlaylistOptimizer.OptimizeAsync"/>.
/// </summary>
public sealed class PlaylistOptimizationResult
{
    /// <summary>Track hashes in the recommended play order.</summary>
    public IReadOnlyList<string> OrderedHashes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Total edge-cost of the optimized path (lower = better harmonic/energy coherence).
    /// Useful for comparing two orderings of the same track set.
    /// </summary>
    public double TotalCost { get; init; }

    /// <summary>
    /// Number of tracks that had no audio features stored and were appended at the end.
    /// </summary>
    public int UnanalyzedTrackCount { get; init; }

    /// <summary>The analysed BPM of every track that has one, as the ordering used it.</summary>
    public IReadOnlyDictionary<string, double> BpmByHash { get; init; } = new Dictionary<string, double>();
}

/// <summary>
/// Graph-based playlist optimizer that orders tracks for maximum harmonic and energy coherence.
///
/// The order is the cheapest path <see cref="FlowOrder"/> finds through the cost of every pair:
///   cost(a,b) = camelotDist(a,b)*wH + tempoDiff(a,b)*wT + energyDiff(a,b)*wE + jumpPenalties
///
/// An energy curve (Rising / Wave / Peak) is a cost on each track's place in the set, so key and tempo
/// still count while the curve is followed.
/// </summary>
public sealed class PlaylistOptimizer
{
    // The O(n²) cost table is fine up to ~500 tracks (see class doc comment); past that it's an
    // uncapped, synchronous, previously-uncancellable loop that could freeze the UI. Same failure
    // contract as PlaylistIntelligenceService.MaxReorderTracks.
    public const int MaxOptimizeTracks = 500;

    private readonly ILogger<PlaylistOptimizer> _logger;
    private readonly SectionVectorService? _sectionVectors;
    private readonly Similarity.SimilarityIndex? _similarityIndex;

    public PlaylistOptimizer(
        ILogger<PlaylistOptimizer> logger,
        SectionVectorService? sectionVectors = null,
        Similarity.SimilarityIndex? similarityIndex = null)
    {
        _logger = logger;
        _sectionVectors = sectionVectors;
        _similarityIndex = similarityIndex;
    }

    // ── Public API ─────────────────────────────────────────────────────────

    /// <summary>
    /// Optimizes the given set of track hashes into a DJ-friendly play order.
    /// Fetches <see cref="AudioFeaturesEntity"/> from the database for each hash.
    /// </summary>
    public async Task<PlaylistOptimizationResult> OptimizeAsync(
        IEnumerable<string> trackHashes,
        PlaylistOptimizerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PlaylistOptimizerOptions();
        var hashes = trackHashes.Distinct().ToList();

        if (hashes.Count == 0)
            return new PlaylistOptimizationResult();

        if (hashes.Count > MaxOptimizeTracks)
            throw new ArgumentException(
                $"OptimizeAsync input exceeds the {MaxOptimizeTracks}-track safety limit (got {hashes.Count}). " +
                "Split the set into smaller chunks before optimizing.",
                nameof(trackHashes));

        // Load features for all tracks in one query.
        Dictionary<string, AudioFeaturesEntity> features;
        using (var db = new AppDbContext())
        {
            var loaded = await db.AudioFeatures
                .Where(f => hashes.Contains(f.TrackUniqueHash))
                .ToListAsync(cancellationToken);
            features = loaded.ToDictionary(f => f.TrackUniqueHash);
        }

        // Split tracks into analyzed and unanalyzed buckets.
        var analyzed = hashes.Where(h => features.ContainsKey(h)).ToList();
        var unanalyzed = hashes.Where(h => !features.ContainsKey(h)).ToList();

        if (unanalyzed.Count > 0)
            _logger.LogWarning("[PlaylistOptimizer] {Count} track(s) have no audio features and will be appended.", unanalyzed.Count);

        // Pre-warm section vector cache so building the cost table can call
        // TransitionCostCached synchronously without async overhead.
        if (_sectionVectors != null && options.SectionTransitionWeight > 0)
            await _sectionVectors.PreloadAsync(analyzed, cancellationToken);

        // Same pre-warm strategy for genre embeddings — fetch the whole lookup once so the
        // synchronous cost table can do plain dictionary reads.
        IReadOnlyDictionary<string, float[]>? embeddings = null;
        if (_similarityIndex != null && options.GenreWeight > 0)
            embeddings = await _similarityIndex.GetEmbeddingLookupAsync(cancellationToken);

        // Off the caller's thread: the button that starts this is on the UI thread.
        var ordered = await Task.Run(
            () => FindOrder(analyzed, features, options, _sectionVectors, embeddings, cancellationToken), cancellationToken);

        double totalCost = ComputePathCost(ordered, features, options, _sectionVectors, embeddings);

        var result = ordered.Concat(unanalyzed).ToList();
        return new PlaylistOptimizationResult
        {
            OrderedHashes = result,
            TotalCost = totalCost,
            UnanalyzedTrackCount = unanalyzed.Count,
            BpmByHash = features.ToDictionary(f => f.Key, f => (double)f.Value.Bpm),
        };
    }

    // ── Ordering ───────────────────────────────────────────────────────────

    private static List<string> FindOrder(
        List<string> hashes,
        Dictionary<string, AudioFeaturesEntity> features,
        PlaylistOptimizerOptions options,
        SectionVectorService? sectionVectors,
        IReadOnlyDictionary<string, float[]>? embeddings,
        CancellationToken cancellationToken)
    {
        int n = hashes.Count;
        if (n < 2) return hashes;

        var cost = new double[n, n];
        for (int i = 0; i < n; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int j = 0; j < n; j++)
                if (i != j) cost[i, j] = PairCost(hashes[i], hashes[j], features, options, sectionVectors, embeddings);
        }

        int start = options.StartTrackHash is { } first ? hashes.IndexOf(first) : -1;
        var energy = hashes.Select(h => EnergyOf(features[h])).ToArray();
        return FlowOrder.Order(cost, start, EnergyCurveCost(energy, options), cancellationToken).Select(i => hashes[i]).ToList();
    }

    /// <summary>
    /// What it costs to play each track at each place in the set, given the wanted energy curve. The curve is part
    /// of the search: sorting on energy afterwards threw the key and tempo order away (AC5).
    /// </summary>
    internal static double[,]? EnergyCurveCost(double[] energy, PlaylistOptimizerOptions options)
    {
        int n = energy.Length;
        if (options.EnergyCurve == EnergyCurvePattern.None || n < 3) return null;

        var ascending = energy.OrderBy(e => e).ToArray();
        int split = options.EnergyCurve switch
        {
            EnergyCurvePattern.Wave => n / 2 + n % 2,
            EnergyCurvePattern.Peak => n * 2 / 3,
            _ => n, // Rising
        };
        var target = options.EnergyCurve == EnergyCurvePattern.Wave
            // Up over every other track and down over the ones in between, so both halves span low to high.
            ? ascending.Where((_, i) => i % 2 == 0).Concat(ascending.Where((_, i) => i % 2 == 1).Reverse()).ToArray()
            : ascending.Take(split).Concat(ascending.Skip(split).Reverse()).ToArray();

        var cost = new double[n, n];
        for (int track = 0; track < n; track++)
            for (int place = 0; place < n; place++)
                cost[track, place] = Math.Abs(energy[track] - target[place]) * options.EnergyCurveWeight;
        return cost;
    }

    private static double EnergyOf(AudioFeaturesEntity f) => f.EnergyScore == 0 ? 5 : f.EnergyScore; // mid when unset

    // ── Cost functions ─────────────────────────────────────────────────────

    /// <summary>
    /// Directed edge cost from track A to track B.
    /// Lower = better transition.
    /// </summary>
    internal static double EdgeCost(
        AudioFeaturesEntity a,
        AudioFeaturesEntity b,
        PlaylistOptimizerOptions opts,
        IReadOnlyDictionary<string, float[]>? embeddings = null)
    {
        double harmonic = CamelotDistance(a.CamelotKey, b.CamelotKey) * opts.HarmonicWeight;

        // 87 and 174 are one tempo. The difference is relative, counted as BPM at 128, so the same mix costs the same
        // at 87 and at 174. An unknown tempo costs half a jump: never a free bridge between two far tempos.
        bool tempoKnown = a.Bpm > 0 && b.Bpm > 0;
        double bpmDiff = TempoFold.RelativeDifference(a.Bpm, b.Bpm) * 128.0;
        double tempo = (bpmDiff / opts.TempoBpmDivisor) * opts.TempoWeight;
        double jumpPenalty = !tempoKnown ? opts.BpmJumpPenalty / 2 : bpmDiff > opts.MaxBpmJump ? opts.BpmJumpPenalty : 0;

        double energyDiff = Math.Abs(EnergyOf(a) - EnergyOf(b));
        double energy = energyDiff * opts.EnergyWeight;
        if (energyDiff > opts.MaxEnergyJump) energy += opts.EnergyJumpPenalty;

        // Genre/style dissimilarity — only contributes when both tracks have an embedding;
        // unanalyzed tracks stay neutral (0 extra cost) rather than being penalized.
        double genre = 0;
        if (opts.GenreWeight > 0 && embeddings != null
            && embeddings.TryGetValue(a.TrackUniqueHash, out var vecA)
            && embeddings.TryGetValue(b.TrackUniqueHash, out var vecB))
        {
            genre = (1.0 - Similarity.SimilarityIndex.CosineSimilarity(vecA, vecB)) * opts.GenreWeight;
        }

        return harmonic + tempo + jumpPenalty + energy + genre;
    }

    private static double ComputePathCost(
        List<string> path,
        Dictionary<string, AudioFeaturesEntity> features,
        PlaylistOptimizerOptions opts,
        SectionVectorService? sectionVectors,
        IReadOnlyDictionary<string, float[]>? embeddings = null)
    {
        double cost = 0;
        for (int i = 0; i < path.Count - 1; i++)
            cost += PairCost(path[i], path[i + 1], features, opts, sectionVectors, embeddings);

        return cost;
    }

    /// <summary><see cref="EdgeCost"/> plus how well A's outro and drops fit B's.</summary>
    private static double PairCost(string a, string b, Dictionary<string, AudioFeaturesEntity> features,
        PlaylistOptimizerOptions opts, SectionVectorService? sectionVectors, IReadOnlyDictionary<string, float[]>? embeddings)
    {
        double cost = EdgeCost(features[a], features[b], opts, embeddings);
        if (sectionVectors == null) return cost;
        if (opts.SectionTransitionWeight > 0)
            cost += (1.0 - sectionVectors.TransitionScoreCached(a, b)) * opts.SectionTransitionWeight;
        if (opts.PreferDoubleDropFriendlySequences)
            cost -= sectionVectors.DropSimilarityCached(a, b) * opts.DoubleDropPreferenceWeight;
        return cost;
    }

    // ── Camelot wheel distance ─────────────────────────────────────────────

    /// <summary>
    /// Public wrapper so external callers (e.g. <see cref="Similarity.TrackMatchScorer"/>)
    /// can access the Camelot distance without a full optimizer instance.
    /// </summary>
    public static double CamelotDistancePublic(string? keyA, string? keyB)
        => CamelotDistance(keyA, keyB);

    /// <summary>
    /// Measures compatibility distance on the Camelot wheel.
    ///
    /// Camelot notation: "[1-12][A|B]" where A = minor, B = major.
    ///   0 = same key (perfect match)
    ///   1 = ±1 step same type, or same number different type (compatible)
    ///   2 = ±2 steps (energy shift)
    ///   …up to 6 (worst harmonic clash)
    ///
    /// Unknown or empty keys return a neutral penalty of 3 so they don't
    /// dominate the ordering but are mildly discouraged.
    /// </summary>
    internal static double CamelotDistance(string? keyA, string? keyB)
    {
        if (string.IsNullOrEmpty(keyA) || string.IsNullOrEmpty(keyB))
            return 3.0; // neutral penalty

        if (!TryParseCamelot(keyA, out int numA, out bool isMinorA) ||
            !TryParseCamelot(keyB, out int numB, out bool isMinorB))
            return 3.0;

        // Clock-wise distance on 12-point wheel.
        int rawDiff = Math.Abs(numA - numB);
        int circleDist = Math.Min(rawDiff, 12 - rawDiff);

        // Crossing the A↔B boundary (minor↔major) costs +1.
        int typePenalty = isMinorA == isMinorB ? 0 : 1;

        return circleDist + typePenalty;
    }

    private static bool TryParseCamelot(string key, out int number, out bool isMinor)
    {
        number = 0;
        isMinor = true;

        key = key.Trim().ToUpperInvariant();
        if (key.Length < 2) return false;

        char letter = key[^1]; // last char: 'A' or 'B'
        if (letter != 'A' && letter != 'B') return false;

        isMinor = letter == 'A';
        return int.TryParse(key[..^1], out number) && number >= 1 && number <= 12;
    }
}

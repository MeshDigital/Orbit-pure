using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SLSKDONET.Engine.Analysis.GenreFusion;

namespace SLSKDONET.Engine.Analysis;

/// <summary>
/// Scores mood probabilities and genre bucket distributions directly from a 512-dim L2-normalized
/// LAION CLAP audio embedding (#699, Epic #701) using precomputed text prototypes (zero text encoder
/// shipped) and an optional clean tag-trained linear genre head (<c>W * [emb, bpmFeats]</c>).
/// </summary>
public sealed class ClapMoodGenreScorer
{
    public const int EmbeddingDimension = 512;

    /// <summary>What every CLAP embedding tag starts with, whichever model file wrote it.</summary>
    public const string ModelTagPrefix = "clap-htsat-unfused|";

    /// <summary>What a CLAP embedding tag ends with when it was made with today's audio preprocessing.</summary>
    public static readonly string ModelTagSuffix = $"|mel{ClapMelSpectrogramExtractor.PreprocessingVersion}";

    /// <summary>True when an embedding came from CLAP, so its genre is scored here.</summary>
    public static bool IsClapTag(string? embeddingTag) =>
        embeddingTag?.StartsWith(ModelTagPrefix, StringComparison.Ordinal) == true;

    /// <summary>True when the installed labels can turn an embedding into a genre.</summary>
    public bool CanScoreGenres => HasLinearGenreHead || HasGenrePrototypes;

    private sealed record Labels(
        Dictionary<string, float[]> Moods,
        Dictionary<string, float[]> Genres,
        ClapLinearGenreHead? Head);

    private readonly Func<(string? Prototypes, string? LinearHead)>? _findFiles;
    private readonly Action<Exception>? _onLoadError;
    private readonly object _loadGate = new();
    private volatile Labels _labels;
    private volatile bool _loaded = true;

    public bool HasMoodPrototypes => Current.Moods.Count > 0;
    public bool HasLinearGenreHead => Current.Head is not null;
    public bool HasGenrePrototypes => Current.Genres.Count > 0;

    public ClapMoodGenreScorer(
        Dictionary<string, float[]>? moodPrototypes = null,
        Dictionary<string, float[]>? genrePrototypes = null,
        ClapLinearGenreHead? linearHead = null)
    {
        _labels = new Labels(
            moodPrototypes ?? new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase),
            genrePrototypes ?? new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase),
            linearHead);
    }

    private ClapMoodGenreScorer(Func<(string?, string?)> findFiles, Action<Exception>? onLoadError) : this()
    {
        _findFiles = findFiles;
        _onLoadError = onLoadError;
        _loaded = false;
    }

    /// <summary>
    /// A scorer that reads its label files on first use, and keeps looking while they are not
    /// installed. CLAP can be installed while ORBIT runs: with the model but without its labels,
    /// a track gets an embedding but no mood or genre, and still counts as analysed.
    /// </summary>
    /// <param name="findFiles">Finds the files again on every attempt; a download lands in another folder than a bundled file.</param>
    /// <param name="onLoadError">Called once when an installed file can't be read.</param>
    public static ClapMoodGenreScorer LoadWhenInstalled(
        Func<(string? Prototypes, string? LinearHead)> findFiles, Action<Exception>? onLoadError = null) =>
        new(findFiles, onLoadError);

    private Labels Current
    {
        get
        {
            if (_loaded || _findFiles is null) return _labels;
            lock (_loadGate)
            {
                if (_loaded) return _labels;
                var (prototypes, linearHead) = _findFiles();
                if (!File.Exists(prototypes) && !File.Exists(linearHead)) return _labels;
                try
                {
                    _labels = ReadFiles(prototypes, linearHead);
                }
                catch (Exception ex)
                {
                    _onLoadError?.Invoke(ex);
                }
                _loaded = true;
                return _labels;
            }
        }
    }

    private static Labels ReadFiles(string? prototypesJsonPath, string? linearHeadJsonPath)
    {
        var moods = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var genres = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(prototypesJsonPath) && File.Exists(prototypesJsonPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(prototypesJsonPath));
            if (doc.RootElement.TryGetProperty("moods", out var mEl))
                ReadVectorMap(mEl, moods);
            if (doc.RootElement.TryGetProperty("genres", out var gEl))
                ReadVectorMap(gEl, genres);
        }

        ClapLinearGenreHead? head = null;
        if (!string.IsNullOrWhiteSpace(linearHeadJsonPath) && File.Exists(linearHeadJsonPath))
        {
            head = JsonSerializer.Deserialize<ClapLinearGenreHead>(File.ReadAllText(linearHeadJsonPath));
        }

        return new Labels(moods, genres, head);
    }

    /// <summary>
    /// Computes softmax-normalized mood scores (0..1) from precomputed CLAP mood text prototypes.
    /// Uses temperature scaling (logitScale = 14.0, matching CLAP's trained cosine temperature).
    /// </summary>
    public Dictionary<string, float> ScoreMoods(ReadOnlySpan<float> clapEmbedding512, double logitScale = 14.0)
    {
        var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var labels = Current;
        if (labels.Moods.Count == 0 || clapEmbedding512.Length != EmbeddingDimension)
            return result;

        var logits = new List<(string Key, double Logit)>(labels.Moods.Count);
        foreach (var (key, proto) in labels.Moods)
        {
            if (proto.Length != EmbeddingDimension) continue;
            logits.Add((key, Dot(clapEmbedding512, proto) * logitScale));
        }
        if (logits.Count == 0) return result;

        double maxLogit = logits.Max(x => x.Logit);
        double sumExp = 0.0;
        var exps = new double[logits.Count];
        for (int i = 0; i < logits.Count; i++)
        {
            exps[i] = Math.Exp(logits[i].Logit - maxLogit);
            sumExp += exps[i];
        }
        for (int i = 0; i < logits.Count; i++)
            result[logits[i].Key] = (float)(exps[i] / Math.Max(1e-12, sumExp));

        return result;
    }

    /// <summary>
    /// Computes genre bucket probabilities using the clean tag-trained linear head when available,
    /// falling back to precomputed CLAP zero-shot genre prototypes.
    /// </summary>
    public Dictionary<string, float> ScoreGenres(ReadOnlySpan<float> clapEmbedding512, float bpm = 0f)
    {
        var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var labels = Current;
        if (clapEmbedding512.Length != EmbeddingDimension) return result;

        if (labels.Head is { Buckets.Length: > 0, Weights.Length: > 0 } head)
        {
            bool useBpm = head.IncludeBpmFeatures;
            int expectedDim = useBpm ? EmbeddingDimension + 4 : EmbeddingDimension;
            var features = new float[expectedDim];
            clapEmbedding512.CopyTo(features);
            if (useBpm)
            {
                features[EmbeddingDimension + 0] = ((bpm - 130f) / 40f) * 0.25f;
                features[EmbeddingDimension + 1] = (bpm >= 160f ? 1f : 0f) * 0.25f;
                features[EmbeddingDimension + 2] = (bpm is >= 135f and < 155f ? 1f : 0f) * 0.25f;
                features[EmbeddingDimension + 3] = (bpm is >= 115f and < 135f ? 1f : 0f) * 0.25f;
            }

            var scores = new double[head.Buckets.Length];
            for (int b = 0; b < head.Buckets.Length; b++)
            {
                float[] w = head.Weights[b];
                if (w.Length != expectedDim) continue;
                double s = head.Bias is not null && b < head.Bias.Length ? head.Bias[b] : 0.0;
                for (int d = 0; d < expectedDim; d++) s += features[d] * w[d];
                scores[b] = s;
            }

            double maxS = scores.Max();
            double sumExp = 0.0;
            for (int b = 0; b < scores.Length; b++) { scores[b] = Math.Exp((scores[b] - maxS) * 4.0); sumExp += scores[b]; }
            for (int b = 0; b < head.Buckets.Length; b++)
                result[head.Buckets[b]] = (float)(scores[b] / Math.Max(1e-12, sumExp));
            return result;
        }

        // Zero-shot prototype fallback
        if (labels.Genres.Count == 0) return result;
        var zsLogits = new List<(string Key, double Logit)>(labels.Genres.Count);
        foreach (var (key, proto) in labels.Genres)
        {
            if (proto.Length != EmbeddingDimension) continue;
            zsLogits.Add((key, Dot(clapEmbedding512, proto) * 14.0));
        }
        double maxZ = zsLogits.Max(x => x.Logit);
        double sumZ = 0.0;
        var expZ = new double[zsLogits.Count];
        for (int i = 0; i < zsLogits.Count; i++) { expZ[i] = Math.Exp(zsLogits[i].Logit - maxZ); sumZ += expZ[i]; }
        for (int i = 0; i < zsLogits.Count; i++)
            result[zsLogits[i].Key] = (float)(expZ[i] / Math.Max(1e-12, sumZ));
        return result;
    }

    /// <summary><see cref="ScoreGenres"/> per <see cref="GenreBucket"/>, or null when there is no answer.</summary>
    public IReadOnlyDictionary<GenreBucket, float>? ScoreGenreBuckets(ReadOnlySpan<float> clapEmbedding512, float bpm)
    {
        var buckets = new Dictionary<GenreBucket, float>();
        foreach (var (key, score) in ScoreGenres(clapEmbedding512, bpm))
            if (Enum.TryParse<GenreBucket>(key, ignoreCase: true, out var bucket))
                buckets[bucket] = buckets.GetValueOrDefault(bucket) + score;
        return buckets.Count > 0 ? buckets : null;
    }

    private static double Dot(ReadOnlySpan<float> a, float[] b)
    {
        double sum = 0.0;
        for (int i = 0; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }

    private static void ReadVectorMap(JsonElement obj, Dictionary<string, float[]> dest)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array) continue;
            var vec = prop.Value.EnumerateArray().Select(v => v.GetSingle()).ToArray();
            if (vec.Length == EmbeddingDimension) dest[prop.Name] = vec;
        }
    }
}

public sealed record ClapLinearGenreHead(
    string[] Buckets,
    float[][] Weights,
    float[]? Bias = null,
    bool IncludeBpmFeatures = true);

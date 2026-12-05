using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SLSKDONET.Engine.Analysis;

/// <summary>
/// Scores mood probabilities and genre bucket distributions directly from a 512-dim L2-normalized
/// LAION CLAP audio embedding (#699, Epic #701) using precomputed text prototypes (zero text encoder
/// shipped) and an optional clean tag-trained linear genre head (<c>W * [emb, bpmFeats]</c>).
/// </summary>
public sealed class ClapMoodGenreScorer
{
    public const int EmbeddingDimension = 512;

    private readonly Dictionary<string, float[]> _moodPrototypes;
    private readonly Dictionary<string, float[]> _genrePrototypes;
    private readonly ClapLinearGenreHead? _linearHead;

    public bool HasMoodPrototypes => _moodPrototypes.Count > 0;
    public bool HasLinearGenreHead => _linearHead is not null;
    public bool HasGenrePrototypes => _genrePrototypes.Count > 0;

    public ClapMoodGenreScorer(
        Dictionary<string, float[]>? moodPrototypes = null,
        Dictionary<string, float[]>? genrePrototypes = null,
        ClapLinearGenreHead? linearHead = null)
    {
        _moodPrototypes = moodPrototypes ?? new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        _genrePrototypes = genrePrototypes ?? new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        _linearHead = linearHead;
    }

    public static ClapMoodGenreScorer LoadFromFiles(string? prototypesJsonPath, string? linearHeadJsonPath = null)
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

        return new ClapMoodGenreScorer(moods, genres, head);
    }

    /// <summary>
    /// Computes softmax-normalized mood scores (0..1) from precomputed CLAP mood text prototypes.
    /// Uses temperature scaling (logitScale = 14.0, matching CLAP's trained cosine temperature).
    /// </summary>
    public Dictionary<string, float> ScoreMoods(ReadOnlySpan<float> clapEmbedding512, double logitScale = 14.0)
    {
        var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (_moodPrototypes.Count == 0 || clapEmbedding512.Length != EmbeddingDimension)
            return result;

        var logits = new List<(string Key, double Logit)>(_moodPrototypes.Count);
        foreach (var (key, proto) in _moodPrototypes)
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
        if (clapEmbedding512.Length != EmbeddingDimension) return result;

        if (_linearHead is { Buckets.Length: > 0, Weights.Length: > 0 })
        {
            bool useBpm = _linearHead.IncludeBpmFeatures;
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

            var scores = new double[_linearHead.Buckets.Length];
            for (int b = 0; b < _linearHead.Buckets.Length; b++)
            {
                float[] w = _linearHead.Weights[b];
                if (w.Length != expectedDim) continue;
                double s = _linearHead.Bias is not null && b < _linearHead.Bias.Length ? _linearHead.Bias[b] : 0.0;
                for (int d = 0; d < expectedDim; d++) s += features[d] * w[d];
                scores[b] = s;
            }

            double maxS = scores.Max();
            double sumExp = 0.0;
            for (int b = 0; b < scores.Length; b++) { scores[b] = Math.Exp((scores[b] - maxS) * 4.0); sumExp += scores[b]; }
            for (int b = 0; b < _linearHead.Buckets.Length; b++)
                result[_linearHead.Buckets[b]] = (float)(scores[b] / Math.Max(1e-12, sumExp));
            return result;
        }

        // Zero-shot prototype fallback
        if (_genrePrototypes.Count == 0) return result;
        var zsLogits = new List<(string Key, double Logit)>(_genrePrototypes.Count);
        foreach (var (key, proto) in _genrePrototypes)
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

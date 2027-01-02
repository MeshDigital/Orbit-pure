using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Utils;
using Soulseek;

namespace SLSKDONET.Services;

/// <summary>
/// Orchestrates the ranking of search results.
/// Refactored to use the deterministic 'TieredTrackComparer' instead of legacy weights.
/// </summary>
public static class ResultSorter
{
    private static IReadOnlySet<string> LosslessFormats => SLSKDONET.Services.Audio.AudioFormats.LosslessTokenSet;

    private static AppConfig? _config;
    
    /// <summary>
    /// Sets the current configuration for ranking logic.
    /// </summary>
    public static void SetConfig(AppConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// Gets the current configuration.
    /// </summary>
    public static AppConfig? GetCurrentConfig() => _config;

    // The base score's parts. The Search page's Ranking weights scale them (#884); at 1 / 1 / 1
    // they keep exactly these shares.
    private const double QualityShare = 0.45;
    private const double AvailabilityShare = 0.35;
    private const double MetadataShare = 0.20;

    /// <summary>
    /// Calculates the rank/score for a single track against the search criteria.
    /// Useful for streaming scenarios where we want to score on-the-fly.
    /// </summary>
    /// <param name="weights">The Search page's Ranking weights; null scores with the default shares.</param>
    public static void CalculateRank(Track result, Track searchTrack, FileConditionEvaluator evaluator, ScoringWeights? weights = null)
    {
        if (!evaluator.PassesRequired(result))
        {
            result.CurrentRank = 0;
            result.ScoreBreakdown = "Rejected: required conditions";
            return;
        }

        var qualityScore = CalculateQualityScore(result);
        var availabilityScore = CalculateAvailabilityScore(result);
        var metadataScore = CalculateMetadataScore(result, searchTrack);
        var preferredScore = evaluator.ScorePreferred(result);
        result.MetadataMatchScore = metadataScore;

        var weightedScore = WeightedBase(qualityScore, availabilityScore, metadataScore, weights);

        var blendedScore = (weightedScore * 0.90) + (preferredScore * 0.10);
        if (result.IsFlagged)
        {
            blendedScore *= 0.70;
        }

        result.CurrentRank = Math.Clamp(blendedScore, 0.0, 1.0);
        result.ScoreBreakdown =
            NumFormat.Ui($"Q:{qualityScore:F2} A:{availabilityScore:F2} M:{metadataScore:F2} Pref:{preferredScore:F2}");
    }

    /// Orders search results based on bitrate.
    /// </summary>
    public static List<Track> OrderResults(
        IEnumerable<Track> results,
        Track searchTrack,
        FileConditionEvaluator? fileConditionEvaluator = null,
        ScoringWeights? weights = null)
    {
        var evaluator = fileConditionEvaluator ?? new FileConditionEvaluator();

        var ranked = results
            .Where(evaluator.PassesRequired)
            .ToList();

        foreach (var track in ranked)
        {
            CalculateRank(track, searchTrack, evaluator, weights);
        }

        return ranked
            .OrderByDescending(t => t.CurrentRank)
            .ThenBy(PeerAvailability.FilesAhead)
            .ThenByDescending(t => t.HasFreeUploadSlot)
            .ThenByDescending(t => t.Bitrate)
            .ToList();
    }

    /// <summary>
    /// Quality, availability and match blended by their shares, each scaled by its Ranking weight
    /// and renormalised, so the base score stays 0–1. All weights at 0 falls back to the defaults.
    /// </summary>
    internal static double WeightedBase(double quality, double availability, double metadata, ScoringWeights? weights)
    {
        var wq = QualityShare * Math.Max(0, weights?.QualityWeight ?? 1);
        var wa = AvailabilityShare * Math.Max(0, weights?.AvailabilityWeight ?? 1);
        var wm = MetadataShare * Math.Max(0, weights?.MetadataWeight ?? 1);
        var total = wq + wa + wm;
        if (total <= 0)
        {
            (wq, wa, wm, total) = (QualityShare, AvailabilityShare, MetadataShare, QualityShare + AvailabilityShare + MetadataShare);
        }

        return ((quality * wq) + (availability * wa) + (metadata * wm)) / total;
    }

    private static double CalculateQualityScore(Track result)
    {
        var format = (result.Format ?? result.GetExtension()).ToLowerInvariant();
        var formatScore = LosslessFormats.Contains(format) ? 1.0 : 0.55;

        var bitrateScore = Math.Clamp(result.Bitrate / 1000.0, 0.0, 1.0);
        var sampleRateScore = result.SampleRate.HasValue
            ? Math.Clamp(result.SampleRate.Value / 96000.0, 0.0, 1.0)
            : 0.5;
        var bitDepthScore = result.BitDepth.HasValue
            ? Math.Clamp((result.BitDepth.Value - 16) / 16.0, 0.0, 1.0)
            : 0.5;

        return (formatScore * 0.35) +
               (bitrateScore * 0.40) +
               (sampleRateScore * 0.15) +
               (bitDepthScore * 0.10);
    }

    private static double CalculateAvailabilityScore(Track result)
    {
        var freeSlotScore = result.HasFreeUploadSlot ? 1.0 : 0.35;
        var queueScore = 1.0 - Math.Clamp(PeerAvailability.FilesAhead(result) / 50.0, 0.0, 1.0);
        var speedScore = Math.Clamp(result.UploadSpeed / 1_000_000.0, 0.0, 1.0);

        return (freeSlotScore * 0.40) +
               (queueScore * 0.45) +
               (speedScore * 0.15);
    }

    private static double CalculateMetadataScore(Track result, Track searchTrack)
    {
        var query = searchTrack.Title ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query))
            return 0.5;

        var candidateTitle = $"{result.Artist} {result.Title}".Trim();
        if (string.IsNullOrWhiteSpace(candidateTitle))
        {
            candidateTitle = Path.GetFileNameWithoutExtension(result.Filename ?? string.Empty);
        }

        var similarityScore = StringDistanceUtils.GetNormalizedMatchScore(query, candidateTitle);
        var tokenCoverage = CalculateTokenCoverage(query, candidateTitle);

        return (similarityScore * 0.70) + (tokenCoverage * 0.30);
    }

    private static double CalculateTokenCoverage(string query, string candidate)
    {
        var queryTokens = query
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant())
            .Where(t => t.Length > 1)
            .Distinct()
            .ToArray();

        if (queryTokens.Length == 0)
            return 0.5;

        var loweredCandidate = candidate.ToLowerInvariant();
        var matched = queryTokens.Count(token => loweredCandidate.Contains(token));
        return (double)matched / queryTokens.Length;
    }
}


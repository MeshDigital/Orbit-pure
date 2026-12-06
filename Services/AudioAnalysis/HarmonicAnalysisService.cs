using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Data.Analysis;
using SLSKDONET.Models;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>
/// Pure harmonic analysis layer for A10.2.
/// The secondary keys are the primary key's Camelot neighbours (one step either way, and the
/// relative major/minor), weighted by the key confidence: the keys a track mixes into.
///
/// They used to come from Essentia's tonal.chords_key when it was present. That is the root of
/// the most common chord only, read without its scale (so always major), and the in-process
/// engine has no such data, so every track it analysed already got the neighbours (#698).
/// Measured keys per section were tried in its place: they flagged a second key on 17–69 % of
/// 150 tracks depending on the threshold, and nothing showed which of those were real
/// modulations. Every track now gets the same treatment, whichever engine analysed it.
/// </summary>
public class HarmonicAnalysisService
{
    public virtual HarmonicVector BuildHarmonicVector(TrackAnalysisOutput? output, AudioFeaturesEntity features)
    {
        ArgumentNullException.ThrowIfNull(features);

        var chosenKey = ChooseBestKey(output?.Tonal?.KeyEdma, output?.Tonal?.KeyKrumhansl);
        var primaryKey = !string.IsNullOrWhiteSpace(features.CamelotKey)
            ? features.CamelotKey
            : KeyDetectionService.ToCamelotKey(chosenKey?.Key ?? features.Key, chosenKey?.Scale ?? features.Scale);
        var primaryConfidence = Math.Clamp(chosenKey?.Strength ?? features.KeyConfidence, 0f, 1f);
        var primaryPosition = ResolvePrimaryKeyPosition(primaryKey);

        var secondaries = ResolveSecondaryKeyCandidates(primaryKey, primaryConfidence);
        var modulationScore = ComputeModulationScore(primaryKey, secondaries.Select(s => s.Key).ToArray(), secondaries.Select(s => s.Confidence).ToArray());
        var stabilityScore = Math.Clamp((1f - modulationScore) * 0.7f + primaryConfidence * 0.3f, 0f, 1f);

        return new HarmonicVector
        {
            PrimaryKey = string.IsNullOrWhiteSpace(primaryKey) ? null : primaryKey,
            PrimaryConfidence = primaryConfidence,
            SecondaryKeys = secondaries.Select(s => s.Key).ToArray(),
            SecondaryConfidences = secondaries.Select(s => s.Confidence).ToArray(),
            PrimaryKeyPositionNormalized = primaryPosition,
            ModulationScore = modulationScore,
            StabilityScore = stabilityScore,
        };
    }

    public float ComputeCompatibility(HarmonicVector? a, HarmonicVector? b)
    {
        if (a is null || b is null || string.IsNullOrWhiteSpace(a.PrimaryKey) || string.IsNullOrWhiteSpace(b.PrimaryKey))
            return 0f;

        if (!TryParseCamelot(a.PrimaryKey, out var aNumber, out var aMode) ||
            !TryParseCamelot(b.PrimaryKey, out var bNumber, out var bMode))
            return 0f;

        var primaryDistance = CamelotDistance(aNumber, bNumber);
        var primaryPrimaryScore = 1f - (primaryDistance / 6f);

        var nearestSecondaryDistances = ResolveNearestDistance(a.PrimaryKey, b.SecondaryKeys)
            .Concat(ResolveNearestDistance(b.PrimaryKey, a.SecondaryKeys))
            .ToArray();
        var primarySecondaryScore = nearestSecondaryDistances.Length > 0
            ? 1f - (nearestSecondaryDistances.Min() / 6f)
            : (primaryDistance == 0 ? 1f : 0f);

        var modeCompatibility = aMode == bMode ? 1f : 0.7f;
        var stabilityPenalty = Math.Max(0f, ((a.ModulationScore + b.ModulationScore) * 0.5f) - ((a.StabilityScore + b.StabilityScore) * 0.25f));
        var creativeTransitionBonus = aMode != bMode && primaryDistance <= 1 ? 0.08f : 0f;

        var score =
            primaryPrimaryScore * 0.45f +
            primarySecondaryScore * 0.25f +
            modeCompatibility * 0.15f +
            ((a.PrimaryConfidence + b.PrimaryConfidence) * 0.5f) * 0.15f -
            stabilityPenalty * 0.15f +
            creativeTransitionBonus;

        return Math.Clamp(score, 0f, 1f);
    }

    private static IEnumerable<float> ResolveNearestDistance(string primaryKey, IReadOnlyList<string> secondaryKeys)
    {
        if (!TryParseCamelot(primaryKey, out var primaryNumber, out _))
            return Array.Empty<float>();

        return secondaryKeys
            .Where(k => TryParseCamelot(k, out _, out _))
            .Select(k =>
            {
                TryParseCamelot(k, out var number, out _);
                return CamelotDistance(primaryNumber, number);
            });
    }

    private static KeyData? ChooseBestKey(KeyData? edma, KeyData? krumhansl)
    {
        if (edma is null) return krumhansl;
        if (krumhansl is null) return edma;
        return edma.Strength >= krumhansl.Strength ? edma : krumhansl;
    }

    private static float ResolvePrimaryKeyPosition(string? camelot)
    {
        if (TryParseCamelot(camelot, out var number, out var mode))
        {
            var ordinal = ((number - 1) * 2) + (mode == 'B' ? 1 : 0);
            return Math.Clamp(ordinal / 23f, 0f, 1f);
        }

        return 0f;
    }

    private static List<(string Key, float Confidence)> ResolveSecondaryKeyCandidates(string? primaryKey, float primaryConfidence)
    {
        if (!TryParseCamelot(primaryKey, out var number, out var mode))
            return new List<(string Key, float Confidence)>();

        return
        [
            (FormatCamelot(RotateCamelot(number, -1), mode), Math.Clamp(primaryConfidence * 0.65f, 0f, 1f)),
            (FormatCamelot(RotateCamelot(number, 1), mode), Math.Clamp(primaryConfidence * 0.6f, 0f, 1f)),
            (FormatCamelot(number, mode == 'A' ? 'B' : 'A'), Math.Clamp(primaryConfidence * 0.55f, 0f, 1f)),
        ];
    }

    private static float ComputeModulationScore(string? primaryKey, IReadOnlyList<string> secondaryKeys, IReadOnlyList<float> secondaryConfidences)
    {
        if (string.IsNullOrWhiteSpace(primaryKey) || secondaryKeys.Count == 0)
            return 0f;

        if (!TryParseCamelot(primaryKey, out var primaryNumber, out var primaryMode))
            return 0f;

        var weightedDistance = 0f;
        var weightTotal = 0f;
        var modeSwitchWeight = 0f;

        for (var index = 0; index < secondaryKeys.Count; index++)
        {
            var candidate = secondaryKeys[index];
            var confidence = index < secondaryConfidences.Count ? Math.Clamp(secondaryConfidences[index], 0f, 1f) : 0.35f;
            if (!TryParseCamelot(candidate, out var number, out var mode))
                continue;

            weightedDistance += CamelotDistance(primaryNumber, number) * confidence;
            if (mode != primaryMode)
                modeSwitchWeight += confidence;
            weightTotal += confidence;
        }

        if (weightTotal <= 0f)
            return 0f;

        var normalizedDistance = Math.Clamp((weightedDistance / weightTotal) / 6f, 0f, 1f);
        var normalizedModeSwitch = Math.Clamp(modeSwitchWeight / weightTotal, 0f, 1f);
        return Math.Clamp(normalizedDistance * 0.7f + normalizedModeSwitch * 0.3f, 0f, 1f);
    }

    private static float CamelotDistance(int a, int b)
    {
        var diff = Math.Abs(a - b);
        return Math.Min(diff, 12 - diff);
    }

    private static int RotateCamelot(int number, int delta)
    {
        var rotated = ((number - 1 + delta) % 12 + 12) % 12;
        return rotated + 1;
    }

    private static string FormatCamelot(int number, char mode) => string.Create(CultureInfo.InvariantCulture, $"{number}{mode}");

    private static bool TryParseCamelot(string? camelot, out int number, out char mode)
    {
        number = 0;
        mode = 'A';

        if (string.IsNullOrWhiteSpace(camelot))
            return false;

        var trimmed = camelot.Trim().ToUpperInvariant();
        if (trimmed.Length < 2)
            return false;

        var modeCandidate = trimmed[^1];
        if (modeCandidate is not ('A' or 'B'))
            return false;

        if (!int.TryParse(trimmed[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return false;

        if (number is < 1 or > 12)
            return false;

        mode = modeCandidate;
        return true;
    }
}

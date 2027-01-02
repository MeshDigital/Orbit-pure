using System;
using SLSKDONET.Configuration;
using SLSKDONET.Models;

namespace SLSKDONET.Services;

public enum SearchPressureLevel
{
    Normal,
    Elevated,
    Critical
}

public sealed record SearchExecutionProfile(
    SearchPressureLevel PressureLevel,
    int EffectiveResponseLimit,
    int EffectiveFileLimit,
    int EffectiveVariationCap,
    int AdditionalThrottleDelayMs)
{
    /// <summary>Called when this search's turn comes and it is sent, so time limits can exclude the wait.</summary>
    public Action? Dispatched { get; init; }

    /// <summary>Called once when a sent search ends, with what peers answered before any filtering.</summary>
    public Action<SearchReplySummary>? Replied { get; init; }

    /// <summary>The user is watching this search, so it goes ahead of queued automatic ones.</summary>
    public bool Interactive { get; init; }

    /// <summary>ORBIT's own test whether Soulseek answers at all; SearchSilenceWatch gets the result separately.</summary>
    public bool IsSilenceCheck { get; init; }
}

public static class SearchLoadSheddingPolicy
{
    /// <summary>
    /// The least time between two searches sent to Soulseek. It depends on how Soulseek treats us, not on
    /// how many tracks want to search: searches go out one at a time, so the ones waiting their turn put
    /// no load on the network. Counting them stretched every pause from 9 to 12 s as soon as five tracks
    /// were active, which made a long queue a third slower (2026-12-30).
    /// </summary>
    public static int PaceMs(AppConfig config, ThrottleStatus throttle) => Math.Max(500, throttle == ThrottleStatus.None
        ? config.SearchTokenBucketRefillMs
        : Math.Max(config.SearchTokenBucketRefillMs, config.ThrottledSearchTokenBucketRefillMs));

    public static SearchExecutionProfile Compute(AppConfig config, int activeSearchCount)
    {
        var baseResponseLimit = Math.Max(20, config.SearchResponseLimit);
        var baseFileLimit = Math.Max(20, config.SearchFileLimit);
        var baseVariationCap = Math.Max(1, config.MaxSearchVariations);

        if (!config.EnableSearchLoadShedding)
        {
            return new SearchExecutionProfile(
                SearchPressureLevel.Normal,
                baseResponseLimit,
                baseFileLimit,
                baseVariationCap,
                0);
        }

        var elevatedThreshold = Math.Max(1, config.ElevatedSearchPressureActiveSearches);
        var criticalThreshold = Math.Max(elevatedThreshold, config.CriticalSearchPressureActiveSearches);

        var pressure = activeSearchCount >= criticalThreshold
            ? SearchPressureLevel.Critical
            : activeSearchCount >= elevatedThreshold
                ? SearchPressureLevel.Elevated
                : SearchPressureLevel.Normal;

        return pressure switch
        {
            SearchPressureLevel.Critical => new SearchExecutionProfile(
                pressure,
                ApplyPercent(baseResponseLimit, config.CriticalSearchResponseLimitPercent),
                ApplyPercent(baseFileLimit, config.CriticalSearchFileLimitPercent),
                1,
                Math.Max(0, config.CriticalSearchExtraDelayMs)),

            SearchPressureLevel.Elevated => new SearchExecutionProfile(
                pressure,
                ApplyPercent(baseResponseLimit, config.ElevatedSearchResponseLimitPercent),
                ApplyPercent(baseFileLimit, config.ElevatedSearchFileLimitPercent),
                Math.Min(baseVariationCap, 2),
                Math.Max(0, config.ElevatedSearchExtraDelayMs)),

            _ => new SearchExecutionProfile(
                pressure,
                baseResponseLimit,
                baseFileLimit,
                baseVariationCap,
                0)
        };
    }

    private static int ApplyPercent(int value, int percent)
    {
        var clampedPercent = Math.Clamp(percent, 10, 100);
        return Math.Max(20, (int)Math.Round(value * (clampedPercent / 100d), MidpointRounding.AwayFromZero));
    }
}
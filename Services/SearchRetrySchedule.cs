using System;

namespace SLSKDONET.Services;

/// <summary>
/// When a track that wasn't found is searched for again: after 30 minutes, then 6 hours, then once a day.
/// Repeating a search within minutes rarely helps: in December 2026, 71% of 3,760 searches repeated a
/// query sent less than 10 minutes earlier, and of 636 queries that first came back empty, repeating
/// rescued 19. A manual retry always searches at once.
/// </summary>
public static class SearchRetrySchedule
{
    /// <summary>The wait after <paramref name="missesInARow"/> searches without a match (1 or more).</summary>
    public static TimeSpan WaitAfter(int missesInARow) => missesInARow switch
    {
        <= 1 => TimeSpan.FromMinutes(30),
        2 => TimeSpan.FromHours(6),
        _ => TimeSpan.FromDays(1),
    };

    /// <summary>The next automatic search, in UTC.</summary>
    public static DateTime NextSearchAt(int missesInARow, DateTime utcNow) => utcNow + WaitAfter(missesInARow);

    /// <summary>True when an automatic search may run now: never scheduled, or the time has come.</summary>
    public static bool IsDue(DateTime? nextSearchAt, DateTime utcNow) => nextSearchAt is not { } at || at <= utcNow;

    /// <summary>"at 14:30" today, else "Tue 14:30", in local time.</summary>
    public static string Describe(DateTime nextSearchAtUtc, DateTime utcNow)
    {
        var local = nextSearchAtUtc.ToLocalTime();
        return local.Date == utcNow.ToLocalTime().Date ? $"at {local:HH:mm}" : $"{local:ddd HH:mm}";
    }
}

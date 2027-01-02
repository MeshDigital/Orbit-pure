using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;

namespace SLSKDONET.Services.Library;

/// <summary>
/// How many cues each track has in the CuePoints table. The cue pipeline writes that table, not
/// the legacy CuePointsJson columns, so a track's cues have to be counted here; reading only the
/// legacy JSON called every cued track "cues missing". Both methods run the query on a pool thread,
/// because SQLite's async calls run synchronously on their caller.
/// </summary>
public static class StoredCueCounts
{
    /// <summary>Cue counts for every track that has cues, keyed by track hash (case-insensitive).</summary>
    public static Task<Dictionary<string, int>> ForAllTracksAsync(CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            await using var db = new AppDbContext();
            var counts = await db.CuePoints
                .AsNoTracking()
                .GroupBy(c => c.TrackUniqueHash)
                .Select(g => new { Hash = g.Key, Count = g.Count() })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var result = new Dictionary<string, int>(counts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var row in counts)
                if (!string.IsNullOrEmpty(row.Hash))
                    result[row.Hash] = result.TryGetValue(row.Hash, out var n) ? n + row.Count : row.Count;
            return result;
        }, cancellationToken);

    /// <summary>The cue count of one track.</summary>
    public static Task<int> ForTrackAsync(string trackHash, CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            await using var db = new AppDbContext();
            return await db.CuePoints
                .AsNoTracking()
                .CountAsync(c => c.TrackUniqueHash == trackHash, cancellationToken)
                .ConfigureAwait(false);
        }, cancellationToken);
}

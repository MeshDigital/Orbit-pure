using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;

namespace SLSKDONET.Services.Library;

/// <summary>
/// Every track with a heart, as a hash set, so the Library's DB-backed lists can apply "Liked songs"
/// through their existing hash filter.
/// </summary>
public static class LikedTracksQuery
{
    public static async Task<HashSet<string>> GetHashesAsync(CancellationToken ct = default)
    {
        await using var db = new AppDbContext();
        return await GetHashesAsync(db, ct).ConfigureAwait(false);
    }

    public static async Task<HashSet<string>> GetHashesAsync(AppDbContext db, CancellationToken ct = default)
    {
        var hashes = await db.LibraryEntries.AsNoTracking().Where(e => e.IsLiked).Select(e => e.UniqueHash)
            .Union(db.PlaylistTracks.AsNoTracking().Where(t => t.IsLiked).Select(t => t.TrackUniqueHash))
            .ToListAsync(ct).ConfigureAwait(false);
        return hashes.ToHashSet(StringComparer.Ordinal);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;

namespace SLSKDONET.Services.Library;

/// <summary>Which tracks Home's Discover shelf shows. Hashes only; the library service turns them into tracks.</summary>
public static class DiscoverPicks
{
    /// <summary>Liked tracks that are on disk, newest in the library first.</summary>
    public static async Task<List<string>> LikedAsync(int count)
    {
        var liked = (await LikedTracksQuery.GetHashesAsync().ConfigureAwait(false)).ToList();
        if (liked.Count == 0) return new List<string>();
        using var db = new AppDbContext();
        return await OnDisk(db).Where(e => liked.Contains(e.UniqueHash))
            .OrderByDescending(e => e.AddedAt).Select(e => e.UniqueHash).Take(count).ToListAsync().ConfigureAwait(false);
    }

    /// <summary>A random handful of tracks that are on disk: other ones every time.</summary>
    public static async Task<List<string>> SurpriseAsync(int count)
    {
        using var db = new AppDbContext();
        return await OnDisk(db).OrderBy(_ => EF.Functions.Random()).Select(e => e.UniqueHash).Take(count).ToListAsync().ConfigureAwait(false);
    }

    private static IQueryable<LibraryEntryEntity> OnDisk(AppDbContext db)
        => db.LibraryEntries.AsNoTracking().Where(e => e.FilePath != null && e.FilePath != "");
}

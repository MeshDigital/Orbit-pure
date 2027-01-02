using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;

namespace SLSKDONET.Services.Library;

/// <summary>The tracks played most often, for the Library's built-in "Most played" list.</summary>
public static class MostPlayedQuery
{
    public const int Limit = 100;

    public static async Task<List<string>> GetHashesAsync(CancellationToken ct = default)
    {
        await using var db = new AppDbContext();
        return await db.LibraryEntries.AsNoTracking().Where(e => e.PlayCount > 0)
            .OrderByDescending(e => e.PlayCount).ThenByDescending(e => e.LastPlayedAt)
            .Take(Limit).Select(e => e.UniqueHash).ToListAsync(ct).ConfigureAwait(false);
    }
}

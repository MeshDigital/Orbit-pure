using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using SLSKDONET.Models;

namespace SLSKDONET.Services.Library;

/// <summary>A track a playlist still misses.</summary>
public sealed record WantedTrack(string Artist, string Title, string Playlist);

/// <summary>Tracks your playlists still miss, newest first, each once: something to search for.</summary>
public static class WantedTracksQuery
{
    public static async Task<IReadOnlyList<WantedTrack>> GetAsync(int limit, CancellationToken ct = default)
    {
        await using var db = new AppDbContext();
        var rows = await (from t in db.PlaylistTracks.AsNoTracking()
                          join p in db.Projects.AsNoTracking() on t.PlaylistId equals p.Id
                          where t.Status == TrackStatus.Missing && !p.IsDeleted && t.Artist != "" && t.Title != ""
                          orderby t.AddedAt descending, t.SortOrder
                          select new WantedTrack(t.Artist, t.Title, p.SourceTitle))
            .Take(limit * 5).ToListAsync(ct).ConfigureAwait(false);
        return rows.DistinctBy(t => (t.Artist.ToUpperInvariant(), t.Title.ToUpperInvariant())).Take(limit).ToList();
    }
}

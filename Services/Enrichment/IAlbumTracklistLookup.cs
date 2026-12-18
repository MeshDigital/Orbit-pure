using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SLSKDONET.Services.Enrichment;

public enum AlbumLookupStatus { Found, NotFound, Unavailable }

public sealed record AlbumTrackEntry(string Title, string Artist, string Album, int? LengthSeconds, string? Isrc);

public sealed record AlbumTracklistResult(
    AlbumLookupStatus Status,
    string? ResolvedAlbum = null,
    string? ResolvedArtist = null,
    IReadOnlyList<AlbumTrackEntry>? Tracks = null,
    string? Error = null);

/// <summary>
/// Looks up an album's track list by artist and release title so album-only CSVs can expand into individual tracks.
/// </summary>
public interface IAlbumTracklistLookup
{
    Task<AlbumTracklistResult> LookupAlbumTracksAsync(string? artist, string album, CancellationToken ct = default);
}

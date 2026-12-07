using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;

namespace SLSKDONET.Services.ImportProviders;

/// <summary>
/// Public SoundCloud playlist/set and single-track URL importer (#425).
/// Supports <c>soundcloud.com/&lt;user&gt;/sets/&lt;slug&gt;</c>, single tracks
/// (<c>soundcloud.com/&lt;user&gt;/&lt;track&gt;</c>), mobile (<c>m.soundcloud.com</c>),
/// and short share links (<c>on.soundcloud.com/&lt;code&gt;</c>).
///
/// SoundCloud's embedded <c>window.__sc_hydration</c> JSON only includes full metadata for the
/// first ~5 tracks of a playlist; the remaining tracks are stub IDs. This importer streams the
/// initial hydrated tracks immediately, discovers the public web <c>client_id</c> from the page's
/// <c>sndcdn.com</c> asset bundles (cached in memory), and resolves all remaining stub IDs in
/// ordered 50-track batches via <c>api-v2.soundcloud.com/tracks</c>.
/// </summary>
public sealed class SoundCloudImportProvider : IStreamingImportProvider
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const int ApiBatchSize = 50;
    private static readonly TimeSpan ClientIdCacheTtl = TimeSpan.FromHours(1);

    private static readonly HashSet<string> NonTrackFirstSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "discover", "stream", "feed", "you", "search", "charts", "upload",
        "settings", "people", "stations", "messages", "notifications", "pages",
        "terms-of-use", "imprint", "jobs", "mobile", "pro", "go", "signin", "signup",
    };

    private static readonly Regex ScriptAssetRegex = new(
        @"https://a-v2\.sndcdn\.com/assets/[^""'\s]+\.js",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ClientIdRegex = new(
        @"client_id\s*[:=]\s*""([a-zA-Z0-9]{20,40})""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingTrackNumberRegex = new(
        @"^\s*\d{1,3}\s*[\.\)]\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PromoTagRegex = new(
        @"\s*[\[\(\*]\s*(?:free\s*(?:dl|download)|out\s*now|premiere|clip|preview|teaser|buy\s*=\s*free\s*dl)\s*[\]\)\*]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SoundCloudImportProvider> _logger;
    private readonly SemaphoreSlim _clientIdLock = new(1, 1);

    private string? _cachedClientId;
    private DateTime _clientIdCachedAt = DateTime.MinValue;

    public string Name => "SoundCloud";
    public string IconGlyph => "music";

    public SoundCloudImportProvider(IHttpClientFactory httpClientFactory, ILogger<SoundCloudImportProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public bool CanHandle(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;

        var host = uri.Host;
        if (host.Equals("on.soundcloud.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.Trim('/').Length > 0;

        var isSc = host.Equals("soundcloud.com", StringComparison.OrdinalIgnoreCase) ||
                   host.Equals("www.soundcloud.com", StringComparison.OrdinalIgnoreCase) ||
                   host.Equals("m.soundcloud.com", StringComparison.OrdinalIgnoreCase);

        if (!isSc) return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return false;
        if (NonTrackFirstSegments.Contains(segments[0])) return false;

        // Playlists: /<user>/sets/<slug>
        if (segments.Length >= 3 && segments[1].Equals("sets", StringComparison.OrdinalIgnoreCase))
            return true;

        // Single track: /<user>/<track-slug> (exclude profile tabs like /likes, /tracks, /reposts, /albums, /followers, /following)
        if (segments.Length == 2 && !segments[1].Equals("sets", StringComparison.OrdinalIgnoreCase)
            && !segments[1].Equals("likes", StringComparison.OrdinalIgnoreCase)
            && !segments[1].Equals("tracks", StringComparison.OrdinalIgnoreCase)
            && !segments[1].Equals("reposts", StringComparison.OrdinalIgnoreCase)
            && !segments[1].Equals("albums", StringComparison.OrdinalIgnoreCase)
            && !segments[1].Equals("followers", StringComparison.OrdinalIgnoreCase)
            && !segments[1].Equals("following", StringComparison.OrdinalIgnoreCase)
            && !segments[1].Equals("popular-tracks", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    public async Task<ImportResult> ImportAsync(string input)
    {
        var tracks = new List<SearchQuery>();
        var title = string.Empty;
        try
        {
            await foreach (var batch in ImportStreamAsync(input))
            {
                if (string.IsNullOrEmpty(title)) title = batch.SourceTitle;
                tracks.AddRange(batch.Tracks);
            }

            if (tracks.Count == 0)
                return new ImportResult { Success = false, ErrorMessage = "No tracks found in this SoundCloud URL." };

            return new ImportResult
            {
                Success = true,
                SourceTitle = title,
                SourceType = Name,
                SourceUrl = input.Trim(),
                Tracks = tracks,
            };
        }
        catch (ImportSourceException ex)
        {
            return new ImportResult { Success = false, ErrorMessage = ex.Message };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SoundCloud import failed for {Url}", input);
            return new ImportResult { Success = false, ErrorMessage = $"SoundCloud import failed: {ex.Message}" };
        }
    }

    public async IAsyncEnumerable<ImportBatchResult> ImportStreamAsync(string input)
    {
        var url = input.Trim();
        if (!CanHandle(url))
            throw new ImportSourceException("Expected a public SoundCloud playlist or track URL (soundcloud.com/<user>/sets/<playlist> or soundcloud.com/<user>/<track>).");

        var client = _httpClientFactory.CreateClient("SoundCloudImport");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);

        using var resp = await client.SendAsync(req).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new ImportSourceException(
                $"SoundCloud returned HTTP {(int)resp.StatusCode}. Make sure the playlist or track is public, or export it via TuneMyMusic and drop the CSV/JSON file into ORBIT.");

        var resolvedUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
        var html = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        var json = ExtractHydrationJson(html);
        if (string.IsNullOrWhiteSpace(json))
            throw new ImportSourceException(
                "Could not read metadata from SoundCloud (it may be private or rate-limited). You can export it via TuneMyMusic and drop the file here instead.");

        var parsed = ParseHydration(json);
        if (parsed.HydratedTracks.Count == 0 && parsed.StubTrackIds.Count == 0)
            throw new ImportSourceException("No tracks found at this SoundCloud URL (it may be private or empty).");

        var totalEstimated = Math.Max(parsed.DeclaredTrackCount, parsed.HydratedTracks.Count + parsed.StubTrackIds.Count);

        if (parsed.HydratedTracks.Count > 0)
        {
            yield return new ImportBatchResult
            {
                Tracks = parsed.HydratedTracks,
                SourceTitle = parsed.SourceTitle,
                SourceType = Name,
                SourceUrl = resolvedUrl,
                TotalEstimated = totalEstimated,
            };
        }

        if (parsed.StubTrackIds.Count == 0)
            yield break;

        var clientId = await ResolveClientIdAsync(client, html).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(clientId))
        {
            _logger.LogWarning(
                "[SoundCloud] Could not discover web client_id for {Url}; returning {Count}/{Total} hydrated tracks.",
                resolvedUrl, parsed.HydratedTracks.Count, totalEstimated);
            yield break;
        }

        for (int offset = 0; offset < parsed.StubTrackIds.Count; offset += ApiBatchSize)
        {
            var chunkIds = parsed.StubTrackIds.Skip(offset).Take(ApiBatchSize).ToList();
            var resolved = await FetchTracksBatchAsync(client, chunkIds, clientId, parsed.SourceTitle, parsed.SourceOwner)
                .ConfigureAwait(false);

            if (resolved.Count > 0)
            {
                yield return new ImportBatchResult
                {
                    Tracks = resolved,
                    SourceTitle = parsed.SourceTitle,
                    SourceType = Name,
                    SourceUrl = resolvedUrl,
                    TotalEstimated = totalEstimated,
                };
            }
        }
    }

    internal async Task<string?> ResolveClientIdAsync(HttpClient client, string html, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(_cachedClientId) && DateTime.UtcNow - _clientIdCachedAt < ClientIdCacheTtl)
            return _cachedClientId;

        await _clientIdLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrEmpty(_cachedClientId) && DateTime.UtcNow - _clientIdCachedAt < ClientIdCacheTtl)
                return _cachedClientId;

            var scriptUrls = ScriptAssetRegex.Matches(html)
                .Select(m => m.Value)
                .Distinct(StringComparer.Ordinal)
                .Reverse() // SoundCloud places the main app bundle containing client_id near the end.
                .ToList();

            foreach (var scriptUrl in scriptUrls)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, scriptUrl);
                    req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                    using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;

                    var js = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var match = ClientIdRegex.Match(js);
                    if (match.Success)
                    {
                        _cachedClientId = match.Groups[1].Value;
                        _clientIdCachedAt = DateTime.UtcNow;
                        _logger.LogDebug("[SoundCloud] Discovered web client_id from {Script}", scriptUrl);
                        return _cachedClientId;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    _logger.LogDebug(ex, "[SoundCloud] Failed fetching script bundle {Script}", scriptUrl);
                }
            }

            return null;
        }
        finally
        {
            _clientIdLock.Release();
        }
    }

    private async Task<List<SearchQuery>> FetchTracksBatchAsync(
        HttpClient client,
        List<long> ids,
        string clientId,
        string sourceTitle,
        string? sourceOwner)
    {
        var apiUrl = $"https://api-v2.soundcloud.com/tracks?ids={string.Join(",", ids)}&client_id={Uri.EscapeDataString(clientId)}";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                using var resp = await client.SendAsync(req).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("[SoundCloud] api-v2 tracks batch returned HTTP {Status} for {Count} IDs.", (int)resp.StatusCode, ids.Count);
                    if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        _cachedClientId = null;
                    return new List<SearchQuery>();
                }

                var payload = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                return ParseApiTracksBatch(payload, ids, sourceTitle, sourceOwner);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                _logger.LogWarning(ex, "[SoundCloud] Failed resolving batch of {Count} track IDs (attempt {Attempt}).", ids.Count, attempt + 1);
                if (attempt == 0)
                    await Task.Delay(500).ConfigureAwait(false);
            }
        }

        return new List<SearchQuery>();
    }

    internal static List<SearchQuery> ParseApiTracksBatch(
        string json,
        IReadOnlyList<long> requestedOrder,
        string sourceTitle,
        string? sourceOwner)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return new List<SearchQuery>();

        var byId = new Dictionary<long, SearchQuery>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (!el.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) continue;
            var query = ParseTrackElement(el, sourceTitle, sourceOwner);
            if (query is not null)
                byId[id] = query;
        }

        // Preserve exact playlist order rather than api-v2's arbitrary return order.
        var ordered = new List<SearchQuery>(byId.Count);
        foreach (var id in requestedOrder)
        {
            if (byId.TryGetValue(id, out var q))
                ordered.Add(q);
        }
        return ordered;
    }

    internal static string? ExtractHydrationJson(string html)
    {
        const string marker = "window.__sc_hydration = ";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += marker.Length;

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < html.Length; i++)
        {
            var c = html[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '[') depth++;
            else if (c == ']')
            {
                depth--;
                if (depth == 0)
                    return html[start..(i + 1)];
            }
        }
        return null;
    }

    internal sealed record ParsedHydration(
        string SourceTitle,
        string? SourceOwner,
        int DeclaredTrackCount,
        List<SearchQuery> HydratedTracks,
        List<long> StubTrackIds);

    internal static ParsedHydration ParseHydration(string hydrationJson)
    {
        using var doc = JsonDocument.Parse(hydrationJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new ImportSourceException("Unexpected SoundCloud hydration payload.");

        string sourceTitle = "SoundCloud Playlist";
        string? sourceOwner = null;
        int declaredTrackCount = 0;
        var hydratedTracks = new List<SearchQuery>();
        var stubIds = new List<long>();

        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (!entry.TryGetProperty("hydratable", out var h)) continue;
            var kind = h.GetString();

            if (!entry.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                continue;

            if (string.Equals(kind, "playlist", StringComparison.OrdinalIgnoreCase))
            {
                if (data.TryGetProperty("title", out var tEl) && !string.IsNullOrWhiteSpace(tEl.GetString()))
                    sourceTitle = tEl.GetString()!;

                if (data.TryGetProperty("user", out var uEl) && uEl.TryGetProperty("username", out var unEl))
                    sourceOwner = unEl.GetString();

                if (data.TryGetProperty("track_count", out var tcEl) && tcEl.TryGetInt32(out var tc))
                    declaredTrackCount = tc;

                if (data.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tr in tracksEl.EnumerateArray())
                    {
                        if (tr.ValueKind != JsonValueKind.Object) continue;
                        var parsed = ParseTrackElement(tr, sourceTitle, sourceOwner);
                        if (parsed is not null)
                            hydratedTracks.Add(parsed);
                        else if (tr.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var stubId))
                            stubIds.Add(stubId);
                    }
                }
                break;
            }

            if (string.Equals(kind, "sound", StringComparison.OrdinalIgnoreCase))
            {
                if (data.TryGetProperty("title", out var tEl) && !string.IsNullOrWhiteSpace(tEl.GetString()))
                    sourceTitle = tEl.GetString()!;

                if (data.TryGetProperty("user", out var uEl) && uEl.TryGetProperty("username", out var unEl))
                    sourceOwner = unEl.GetString();

                var single = ParseTrackElement(data, sourceTitle, sourceOwner);
                if (single is not null)
                {
                    hydratedTracks.Add(single);
                    declaredTrackCount = 1;
                }
                break;
            }
        }

        return new ParsedHydration(sourceTitle, sourceOwner, declaredTrackCount, hydratedTracks, stubIds);
    }

    internal static SearchQuery? ParseTrackElement(JsonElement tr, string sourceTitle, string? sourceOwner)
    {
        var rawTitle = tr.TryGetProperty("title", out var tt) ? tt.GetString() : null;
        if (string.IsNullOrWhiteSpace(rawTitle)) return null;

        string? uploader = null;
        if (tr.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object
            && u.TryGetProperty("username", out var un))
            uploader = un.GetString();

        string? publisherArtist = null;
        string? isrc = null;
        string? albumTitle = null;
        if (tr.TryGetProperty("publisher_metadata", out var pm) && pm.ValueKind == JsonValueKind.Object)
        {
            if (pm.TryGetProperty("artist", out var pa)) publisherArtist = pa.GetString();
            if (pm.TryGetProperty("isrc", out var isrcEl)) isrc = isrcEl.GetString();
            if (pm.TryGetProperty("album_title", out var albEl)) albumTitle = albEl.GetString();
        }

        int? durationSec = null;
        if (tr.TryGetProperty("duration", out var d) && d.TryGetInt64(out var ms) && ms > 0)
            durationSec = (int)(ms / 1000);

        string? genre = tr.TryGetProperty("genre", out var gEl) && !string.IsNullOrWhiteSpace(gEl.GetString())
            ? gEl.GetString()!.Trim()
            : null;

        string? artworkUrl = tr.TryGetProperty("artwork_url", out var artEl) ? artEl.GetString() : null;
        if (!string.IsNullOrWhiteSpace(artworkUrl))
            artworkUrl = artworkUrl.Replace("-large.", "-t500x500.", StringComparison.OrdinalIgnoreCase);

        var (artist, title) = NormalizeSoundCloudTrack(rawTitle, uploader, publisherArtist);

        return new SearchQuery
        {
            Artist = artist,
            Title = title,
            OriginalArtist = !string.Equals(artist, uploader, StringComparison.Ordinal) ? uploader : null,
            OriginalTitle = !string.Equals(title, rawTitle, StringComparison.Ordinal) ? rawTitle : null,
            Album = !string.IsNullOrWhiteSpace(albumTitle) ? albumTitle : sourceTitle,
            SourceTitle = sourceTitle,
            SourceOwner = sourceOwner,
            Length = durationSec,
            Genres = genre,
            ISRC = !string.IsNullOrWhiteSpace(isrc) ? isrc.Trim() : null,
            AlbumArtUrl = artworkUrl,
        };
    }

    /// <summary>
    /// Cleans SoundCloud track titles and resolves artist/title cleanly:
    /// strips leading tracklist numbering ("1. Old On") and promo/free-DL tags ("[FREE DL]"),
    /// prefers "Artist - Title" split when present, and falls back to publisher_metadata.artist
    /// before the SoundCloud uploader username.
    /// </summary>
    internal static (string Artist, string Title) NormalizeSoundCloudTrack(
        string rawTitle,
        string? uploader,
        string? publisherArtist = null)
    {
        var cleaned = PromoTagRegex.Replace(rawTitle, string.Empty).Trim();
        cleaned = LeadingTrackNumberRegex.Replace(cleaned, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = rawTitle.Trim();

        var preferredFallbackArtist = !string.IsNullOrWhiteSpace(publisherArtist)
            ? publisherArtist.Trim()
            : uploader?.Trim();

        return YouTubeImportProvider.NormalizeVideoTitle(cleaned, preferredFallbackArtist);
    }

    // Back-compat shim for any direct caller of the original parser helper.
    internal static ImportBatchResult ParseHydrationPlaylist(string hydrationJson, string sourceUrl)
    {
        var parsed = ParseHydration(hydrationJson);
        if (parsed.HydratedTracks.Count == 0)
            throw new ImportSourceException("No tracks found in this SoundCloud playlist (it may be private or empty).");

        return new ImportBatchResult
        {
            Tracks = parsed.HydratedTracks,
            SourceTitle = parsed.SourceTitle,
            SourceType = "SoundCloud",
            SourceUrl = sourceUrl,
            TotalEstimated = Math.Max(parsed.DeclaredTrackCount, parsed.HydratedTracks.Count + parsed.StubTrackIds.Count),
        };
    }
}

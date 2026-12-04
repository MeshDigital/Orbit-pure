using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.Audio;

namespace SLSKDONET.Services.Lyrics;

/// <summary>One line of lyrics; <see cref="Seconds"/> is 0 when the lyrics aren't timed.</summary>
public readonly record struct LyricLine(double Seconds, string Text);

/// <summary>
/// A track's lyrics. <see cref="IsTimed"/> is false when only the words are known, for example because the
/// database's timing belongs to another edit of the song.
/// </summary>
public sealed record TrackLyrics(IReadOnlyList<LyricLine> Lines, bool IsTimed, bool IsInstrumental = false);

public interface ILyricsService
{
    /// <summary>The track's lyrics, or null when none are known. Throws when the lyrics site can't be reached.</summary>
    Task<TrackLyrics?> GetAsync(string trackHash, string artist, string title, string? filePath, CancellationToken ct = default);
}

/// <summary>
/// Lyrics from lrclib.net (#676), a free database without an account. A lookup sends the artist and title and
/// nothing else; the track's length is compared here, to tell whether the timing fits this recording. Every answer
/// is kept in the library, so a track is looked up once; "none found" is tried again after a month.
/// </summary>
public sealed class LrclibLyricsService : ILyricsService
{
    public const double DurationToleranceSeconds = 2.0;
    private static readonly TimeSpan RetryNotFoundAfter = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowReadingFromString };

    private readonly HttpClient _http;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<LrclibLyricsService> _logger;

    public LrclibLyricsService(HttpClient http, IDbContextFactory<AppDbContext> dbFactory, ILogger<LrclibLyricsService> logger)
    {
        _http = http;
        _dbFactory = dbFactory;
        _logger = logger;
        _http.BaseAddress ??= new Uri("https://lrclib.net/");
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("ORBIT"); // LRCLIB asks apps to name themselves
    }

    internal sealed record Record(
        string? TrackName, string? ArtistName, double? Duration, bool Instrumental, string? PlainLyrics, string? SyncedLyrics);

    public async Task<TrackLyrics?> GetAsync(string trackHash, string artist, string title, string? filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) return null; // nothing to search for
        double duration;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var stored = await db.TrackLyrics.AsNoTracking().FirstOrDefaultAsync(l => l.TrackUniqueHash == trackHash, ct).ConfigureAwait(false);
            if (stored != null && (Parse(stored) is { } known || DateTime.UtcNow - stored.FetchedAt < RetryNotFoundAfter))
                return Parse(stored);
            duration = await db.AudioFeatures.AsNoTracking().Where(f => f.TrackUniqueHash == trackHash)
                    .Select(f => f.TrackDuration).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }
        if (duration <= 0) duration = FileDuration(filePath);

        var entity = await LookUpAsync(trackHash, artist, title, duration, ct).ConfigureAwait(false);
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            if (await db.TrackLyrics.FindAsync(new object[] { trackHash }, ct).ConfigureAwait(false) is { } old)
                db.Entry(old).CurrentValues.SetValues(entity);
            else
                db.TrackLyrics.Add(entity);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return Parse(entity);
    }

    private async Task<TrackLyricsEntity> LookUpAsync(string trackHash, string artist, string title, double duration, CancellationToken ct)
    {
        var entity = new TrackLyricsEntity { TrackUniqueHash = trackHash, FetchedAt = DateTime.UtcNow };
        if (Regex.IsMatch(title, @"\binstrumental\b", RegexOptions.IgnoreCase))
        {
            entity.IsInstrumental = true; // the original's words would be wrong here
            return entity;
        }

        string song = SongTitle(title), mainArtist = MainArtist(artist);
        var candidates = new List<Record>();
        foreach (var (a, t) in new[] { (artist, song), (mainArtist, song) }.Distinct())
        {
            candidates.AddRange((await SearchAsync(a, t, ct).ConfigureAwait(false)).Where(r => IsSameSong(r, mainArtist, song)));
            if (candidates.Count > 0) break;
        }

        bool remix = IsRemix(title);
        bool Fits(Record r) => duration > 0 && r.Duration is { } d && Math.Abs(d - duration) <= DurationToleranceSeconds
            && IsRemix(r.TrackName ?? string.Empty) == remix;

        var timed = candidates.Where(r => !string.IsNullOrWhiteSpace(r.SyncedLyrics) && Fits(r)).MinBy(r => Math.Abs(r.Duration!.Value - duration));
        var words = timed ?? candidates.Where(r => !string.IsNullOrWhiteSpace(r.PlainLyrics) || !string.IsNullOrWhiteSpace(r.SyncedLyrics))
            .MinBy(r => Math.Abs((r.Duration ?? 0) - duration));
        entity.SyncedLyrics = timed?.SyncedLyrics;
        entity.PlainLyrics = words is null ? null
            : !string.IsNullOrWhiteSpace(words.PlainLyrics) ? words.PlainLyrics
            : string.Join("\n", ParseLrc(words.SyncedLyrics!).Select(l => l.Text));
        entity.IsInstrumental = words is null && candidates.Any(r => r.Instrumental);
        _logger.LogInformation("[Lyrics] {Outcome} for {Hash}", timed != null ? "Timed lyrics" : words != null ? "Words only" : entity.IsInstrumental ? "Instrumental" : "None found", trackHash);
        return entity;
    }

    /// <summary>
    /// The length of the file itself, for tracks that aren't analysed yet. The catalogue's length won't do: it can
    /// belong to another edit than the file. 0 when unreadable, and the lyrics are then shown without timing.
    /// </summary>
    private double FileDuration(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return 0;
        try { return AudioTagReader.Read(path).Duration.TotalSeconds; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Lyrics] Couldn't read the length of {Path}", path);
            return 0;
        }
    }

    /// <summary>Wait before the first retry when the site is busy; doubles after that.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    private async Task<IReadOnlyList<Record>> SearchAsync(string artist, string title, CancellationToken ct)
    {
        var url = $"api/search?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}";
        for (int attempt = 0; ; attempt++)
        {
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return Array.Empty<Record>();
            if (attempt < 2 && (int)response.StatusCode is 429 or 502 or 503 or 504)
            {
                await Task.Delay(RetryDelay * (1 << attempt), ct).ConfigureAwait(false);
                continue;
            }
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<List<Record>>(Json, ct).ConfigureAwait(false) ?? new List<Record>();
        }
    }

    private static TrackLyrics? Parse(TrackLyricsEntity e)
    {
        if (e.IsInstrumental) return new TrackLyrics(Array.Empty<LyricLine>(), false, IsInstrumental: true);
        if (ParseLrc(e.SyncedLyrics ?? string.Empty) is { Count: > 0 } timed) return new TrackLyrics(timed, true);
        if (string.IsNullOrWhiteSpace(e.PlainLyrics)) return null;
        return new TrackLyrics(e.PlainLyrics.Trim().Split('\n').Select(l => new LyricLine(0, l.Trim())).ToList(), false);
    }

    /// <summary>LRC text → lines in time order. A line may carry several timestamps (a repeated chorus).</summary>
    internal static List<LyricLine> ParseLrc(string lrc)
    {
        var lines = new List<LyricLine>();
        foreach (var raw in lrc.Split('\n'))
        {
            var stamps = Regex.Matches(raw, @"\G\s*\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]");
            if (stamps.Count == 0) continue;
            string text = raw[(stamps[^1].Index + stamps[^1].Length)..].Trim();
            foreach (Match m in stamps)
                lines.Add(new LyricLine(
                    int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60
                    + double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture), text));
        }
        return lines.OrderBy(l => l.Seconds).ToList();
    }

    /// <summary>"Latch (feat. Sam Smith) [Extended Mix]" → "Latch": what the song is called in a lyrics database.</summary>
    internal static string SongTitle(string title)
    {
        const string extra = @"feat|ft|featuring|mix|remix|edit|version|remaster|remastered|vip|bootleg|flip|live|original|explicit|clean";
        var s = Regex.Replace(title, $@"\s*[\(\[][^\)\]]*\b(?:{extra})\b[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, $@"\s+-\s+[^-]*\b(?:{extra})\b.*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+(?:feat\.?|ft\.?|featuring)\s+.*$", "", RegexOptions.IgnoreCase).Trim();
        return s.Length > 0 ? s : title.Trim();
    }

    internal static string MainArtist(string artist)
    {
        var first = Regex.Split(artist, @"\s*(?:,|;|\s&\s|\s[xX]\s|\bfeat\.?\s|\bft\.?\s|\bfeaturing\s|\svs\.?\s)\s*", RegexOptions.IgnoreCase)[0].Trim();
        return first.Length > 0 ? first : artist.Trim();
    }

    private static bool IsRemix(string title) => Regex.IsMatch(title, @"\b(remix|vip|bootleg|flip|rework|mashup)\b", RegexOptions.IgnoreCase);

    private static bool IsSameSong(Record r, string mainArtist, string song)
    {
        string title = Normal(SongTitle(r.TrackName ?? string.Empty)), artist = Normal(r.ArtistName ?? string.Empty), ours = Normal(mainArtist);
        return title.Length > 0 && title == Normal(song) && artist.Length > 0 && ours.Length > 0 && (artist.Contains(ours) || ours.Contains(artist));
    }

    /// <summary>Letters and digits only, lower case, without accents; keeps non-Latin scripts.</summary>
    private static string Normal(string s) =>
        string.Concat(s.Normalize(NormalizationForm.FormD).Where(char.IsLetterOrDigit)).ToLowerInvariant();
}

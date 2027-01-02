using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Library;
using SLSKDONET.Utils;

namespace SLSKDONET.Services.Statistics;

/// <summary>One bar: what it counts, how many, and for a readiness bar out of how many.</summary>
public sealed record StatCount(string Label, int Count);

/// <summary>Everything the Statistics page shows about the tracks in the library.</summary>
public sealed record TrackStatistics(
    int Tracks, int Artists, int Playlists, double PlayingSeconds, long EstimatedBytes,
    IReadOnlyList<StatCount> Formats, IReadOnlyList<StatCount> Tempo, IReadOnlyList<StatCount> Keys,
    IReadOnlyList<StatCount> Energy, IReadOnlyList<StatCount> Genres, IReadOnlyList<StatCount> TopArtists,
    IReadOnlyList<StatCount> AddedPerMonth, IReadOnlyList<StatCount> Decades, IReadOnlyList<StatCount> Readiness);

/// <summary>The library database itself: file sizes, upkeep and how many rows each table holds.</summary>
public sealed record DatabaseStatistics(
    string Path, long FileBytes, long PendingBytes, long ReusableBytes, long BackupBytes, int BackupCount,
    DateTime? LastBackupUtc, DateTime? LastCleanUpUtc, IReadOnlyList<(string Table, long Rows)> Tables);

/// <summary>Reads the numbers for the Statistics page. Read-only: it never changes the library. Failures are thrown,
/// so the page can say so instead of showing zeros.</summary>
public class LibraryStatisticsService
{
    private readonly LibraryGenreIndex? _genres;

    public LibraryStatisticsService(LibraryGenreIndex? genres = null) => _genres = genres;

    public virtual Task<TrackStatistics> LoadTracksAsync() => Task.Run(async () =>
    {
        using var db = new AppDbContext();
        var rows = await db.LibraryEntries.AsNoTracking().Select(e => new
        {
            e.UniqueHash, e.Artist, e.Format, e.Bitrate, e.DurationSeconds, e.CanonicalDuration, e.BPM, e.MusicalKey,
            e.Energy, e.ManualEnergy, e.ReleaseDate, e.AddedAt, e.Rating, e.IsLiked, HasCover = e.AlbumArtUrl != null && e.AlbumArtUrl != "",
        }).ToListAsync().ConfigureAwait(false);
        var measured = (await db.AudioFeatures.AsNoTracking()
                .Select(f => new { f.TrackUniqueHash, f.Bpm, f.CamelotKey, f.Energy }).ToListAsync().ConfigureAwait(false))
            .GroupBy(f => f.TrackUniqueHash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var withCues = (await db.CuePoints.AsNoTracking().Select(c => c.TrackUniqueHash).Distinct().ToListAsync().ConfigureAwait(false))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var playlists = await db.Projects.AsNoTracking().CountAsync(p => p.SourceType != PlaylistJob.DividerSourceType).ConfigureAwait(false);

        double seconds = 0, bytes = 0;
        var bpms = new List<double>();
        var keys = new Dictionary<string, int>();
        var energy = new int[10];
        int bpmCount = 0, keyCount = 0, cueCount = 0;
        foreach (var r in rows)
        {
            measured.TryGetValue(r.UniqueHash, out var m);
            double length = r.DurationSeconds is > 0 ? r.DurationSeconds.Value : (r.CanonicalDuration ?? 0) / 1000.0;
            seconds += length;
            bytes += length * r.Bitrate * 125;

            double bpm = r.BPM is > 0 ? r.BPM.Value : m?.Bpm ?? 0;
            if (bpm > 0) { bpmCount++; bpms.Add(bpm); }
            var key = KeyConverter.ToCamelot(string.IsNullOrWhiteSpace(r.MusicalKey) ? m?.CamelotKey : r.MusicalKey);
            if (CamelotKeys.Contains(key)) { keyCount++; keys[key] = keys.GetValueOrDefault(key) + 1; }
            // A track without analysis has no energy yet; the features table starts at a made-up 0.5.
            double? e = r.ManualEnergy is > 0 ? r.ManualEnergy.Value / 10.0 : r.Energy ?? (m is { Bpm: > 0 } ? m.Energy : null);
            if (e is > 0) energy[Math.Clamp((int)Math.Round(e.Value * 10) - 1, 0, 9)]++;
            if (withCues.Contains(r.UniqueHash)) cueCount++;
        }

        var genres = await LoadGenresAsync().ConfigureAwait(false);
        return new TrackStatistics(
            rows.Count,
            rows.Select(r => r.Artist.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            playlists, seconds, (long)bytes,
            Top(rows.Select(r => FormatName(r.Format, r.Bitrate)), 6),
            TempoBars(bpms),
            CamelotKeys.Select(k => new StatCount(k, keys.GetValueOrDefault(k))).ToList(),
            energy.Select((n, i) => new StatCount(CountFormat.N(i + 1), n)).ToList(),
            genres,
            Top(rows.Select(r => r.Artist.Trim()).Where(a => a.Length > 0), 10),
            Months(rows.Select(r => r.AddedAt), DateTime.UtcNow),
            Decades(rows.Select(r => r.ReleaseDate)),
            new StatCount[]
            {
                new("Tempo", bpmCount), new("Key", keyCount), new("Cue points", cueCount), new("Cover", rows.Count(r => r.HasCover)),
                new("Rating", rows.Count(r => r.Rating > 0)), new("Liked", rows.Count(r => r.IsLiked)),
            });
    });

    /// <summary>The same counts as the Library's genre list and Home's galaxy.</summary>
    private async Task<IReadOnlyList<StatCount>> LoadGenresAsync()
    {
        if (_genres == null) return Array.Empty<StatCount>();
        if (!_genres.IsReady) await _genres.BuildAsync().ConfigureAwait(false);
        return DashboardService.BuildTopGenresFromIndex(_genres, 10).Select(g => new StatCount(g.Genre, g.Count)).ToList();
    }

    public virtual Task<DatabaseStatistics> LoadDatabaseAsync() => Task.Run(() => ReadDatabase(OrbitPaths.LibraryDbPath));

    internal static DatabaseStatistics ReadDatabase(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 10 }.ToString());
        connection.Open();
        long Scalar(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        var names = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '\\_\\_%' ESCAPE '\\'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (!reader.GetString(0).Contains("fts", StringComparison.OrdinalIgnoreCase)) names.Add(reader.GetString(0)); // the search index repeats the tracks
        }
        var tables = names.Select(n => (n, Scalar($"SELECT COUNT(*) FROM \"{n.Replace("\"", "\"\"")}\"")))
            .OrderByDescending(t => t.Item2).ThenBy(t => t.n, StringComparer.Ordinal).ToList();

        var folder = LibraryDatabaseMaintenance.GetBackupDirectory(path);
        var backups = Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles("*" + LibraryDatabaseMaintenance.BackupExtension)
            : Array.Empty<FileInfo>();
        var pending = new FileInfo(path + "-wal");
        return new DatabaseStatistics(path, new FileInfo(path).Length, pending.Exists ? pending.Length : 0,
            Scalar("PRAGMA freelist_count") * Scalar("PRAGMA page_size"),
            backups.Sum(b => b.Length), backups.Length,
            backups.Length > 0 ? backups.Max(b => b.LastWriteTimeUtc) : null,
            LibraryDatabaseMaintenance.ReadLastVacuum(path), tables);
    }

    /// <summary>1A, 1B, 2A … 12B: neighbours on the page are neighbours when mixing.</summary>
    public static readonly IReadOnlyList<string> CamelotKeys =
        Enumerable.Range(1, 12).SelectMany(n => new[] { $"{n}A", $"{n}B" }).ToArray();

    internal static string FormatName(string? format, int bitrate)
    {
        if (string.IsNullOrWhiteSpace(format)) return "Unknown";
        var name = format.Trim().TrimStart('.').ToUpperInvariant();
        if (AudioFormats.LosslessTokens.Contains(name, StringComparer.OrdinalIgnoreCase) || bitrate <= 0) return name;
        return bitrate >= 320 ? $"{name} 320" : $"{name} below 320";
    }

    /// <summary>Steps of 5 BPM from the slowest to the fastest, without gaps. A stray outlier joins the first or last bar.</summary>
    internal static IReadOnlyList<StatCount> TempoBars(IReadOnlyList<double> bpms)
    {
        if (bpms.Count == 0) return Array.Empty<StatCount>();
        static int Step(double bpm) => (int)Math.Floor(Math.Clamp(bpm, 60, 199.9) / 5);
        var counts = bpms.GroupBy(Step).ToDictionary(g => g.Key, g => g.Count());
        int first = counts.Keys.Min(), last = counts.Keys.Max();
        return Enumerable.Range(first, last - first + 1).Select(s => new StatCount(CountFormat.N(s * 5), counts.GetValueOrDefault(s))).ToList();
    }

    internal static IReadOnlyList<StatCount> Months(IEnumerable<DateTime> added, DateTime now)
    {
        var counts = added.GroupBy(d => d.Year * 12 + d.Month - 1).ToDictionary(g => g.Key, g => g.Count());
        int last = now.Year * 12 + now.Month - 1;
        return Enumerable.Range(last - 11, 12)
            .Select(m => new StatCount(new DateTime(m / 12, m % 12 + 1, 1).ToString("MMM", NumFormat.Culture), counts.GetValueOrDefault(m))).ToList();
    }

    internal static IReadOnlyList<StatCount> Decades(IEnumerable<DateTime?> released) => released
        .Where(d => d is { Year: > 1900 }).GroupBy(d => d!.Value.Year / 10 * 10).OrderBy(g => g.Key)
        .Select(g => new StatCount($"{g.Key}s", g.Count())).ToList();

    private static IReadOnlyList<StatCount> Top(IEnumerable<string> values, int count) => values
        .GroupBy(v => v, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        .Take(count).Select(g => new StatCount(g.First(), g.Count())).ToList();
}

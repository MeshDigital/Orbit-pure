using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SLSKDONET.Services.Vault;

/// <summary>What a gig edit changes (epic #632, Vault phase 2: "gig edits come home").</summary>
public enum GigEditKind { Rating, Colour, Energy, Grid, Cues, Playlist }

/// <summary>
/// One edit made on another computer: a field of a track, or a playlist, as it was when that
/// computer's library came from the Vault (<see cref="Old"/>) and as it is now (<see cref="New"/>).
/// Values are canonical JSON, so the computer importing them compares like with like.
/// </summary>
public sealed class GigEdit
{
    public GigEditKind Kind { get; set; }

    /// <summary>The track's hash, or the playlist's id (upper-case GUID text).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>"Artist – Title", or the playlist's title.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>The value the sending computer started from; null = the playlist didn't exist.</summary>
    public string? Old { get; set; }

    /// <summary>The value now; null = the playlist was deleted.</summary>
    public string? New { get; set; }
}

/// <summary><c>changes/&lt;device&gt;/&lt;time&gt;.json</c> in a Vault: one "Send edits to Vault".</summary>
public sealed class GigEditFile
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string VaultId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public List<GigEdit> Edits { get; set; } = new();
}

/// <summary>How an incoming edit relates to this computer's library.</summary>
public enum GigEditStatus
{
    /// <summary>This computer hasn't changed it since: applying it is safe.</summary>
    Clean,

    /// <summary>This computer changed it too: the user picks.</summary>
    Conflict,

    /// <summary>This computer already has the new value.</summary>
    AlreadyHere,

    /// <summary>The track isn't in this library (or, for a grid, hasn't been analysed here).</summary>
    NotHere,
}

/// <summary>One track's gig-editable state, each value canonical JSON.</summary>
internal sealed record GigTrackState(string Label, string Rating, string Colour, string Energy, string? Grid, bool GridIsUsers, string Cues);

/// <summary>One playlist's canonical value: its title and its tracks in order.</summary>
internal sealed record GigPlaylistState(string Title, string Value);

/// <summary>The parts of a library gig edits cover, read the same way from every database.</summary>
internal sealed class GigLibraryState
{
    public Dictionary<string, GigTrackState> Tracks { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, GigPlaylistState> Playlists { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Canonical forms, reading, diffing, merging and classifying gig edits. Pure; no app services.</summary>
internal static class GigEdits
{
    private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };

    // ── canonical values ────────────────────────────────────────────────

    public static string Int(long? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "null";

    public static string Text(string? value) => JsonSerializer.Serialize(string.IsNullOrEmpty(value) ? null : value, Compact);

    /// <summary>A beat grid as GridSnapshot needs it, rounded so float noise doesn't count as an edit.</summary>
    public sealed record GridValue(double Bpm, double Downbeat, double[] Beats, string? Source, bool Verified, float? Confidence, bool Variable);

    public static string Grid(double bpm, double downbeat, string? beatGridJson, string? source, bool verified, float? confidence, bool variable)
    {
        double[] beats;
        try
        {
            beats = string.IsNullOrWhiteSpace(beatGridJson)
                ? Array.Empty<double>()
                : (JsonSerializer.Deserialize<double[]>(beatGridJson) ?? Array.Empty<double>());
        }
        catch (JsonException)
        {
            beats = Array.Empty<double>();
        }
        var value = new GridValue(Math.Round(bpm, 2), Math.Round(downbeat, 4), beats.Select(b => Math.Round(b, 4)).ToArray(),
            source, verified, confidence is { } c ? (float)Math.Round(c, 3) : null, variable);
        return JsonSerializer.Serialize(value, Compact);
    }

    public sealed record CueValue(double T, int Type, string Label, string Color, bool Loop, double End, int Slot);

    public static string Cues(IEnumerable<CueValue> cues) =>
        JsonSerializer.Serialize(cues.OrderBy(c => c.T).ThenBy(c => c.Slot).ThenBy(c => c.Type).ThenBy(c => c.Label, StringComparer.Ordinal).ToArray(), Compact);

    public sealed record PlaylistValue(string Title, string[] Tracks);

    public static string Playlist(string title, IEnumerable<string> trackHashes) =>
        JsonSerializer.Serialize(new PlaylistValue(title, trackHashes.ToArray()), Compact);

    public static GridValue? ParseGrid(string? json) => json is null ? null : JsonSerializer.Deserialize<GridValue>(json);
    public static CueValue[] ParseCues(string? json) => json is null ? Array.Empty<CueValue>() : JsonSerializer.Deserialize<CueValue[]>(json) ?? Array.Empty<CueValue>();
    public static PlaylistValue? ParsePlaylist(string? json) => json is null ? null : JsonSerializer.Deserialize<PlaylistValue>(json);
    public static long? ParseInt(string? json) => json is null or "null" ? null : long.Parse(json, CultureInfo.InvariantCulture);
    public static string? ParseText(string? json) => json is null ? null : JsonSerializer.Deserialize<string?>(json);

    // ── reading a library ───────────────────────────────────────────────

    /// <summary>Reads a library database read-only. Works on the live database (WAL readers don't block the app).</summary>
    public static GigLibraryState Read(string dbPath)
    {
        var state = new GigLibraryState();
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        // One read transaction: every query sees the same moment, even while the app writes.
        using var tx = c.BeginTransaction(deferred: true);

        SqliteCommand Cmd(string sql)
        {
            var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            return cmd;
        }

        var grids = new Dictionary<string, (string Value, bool Users)>(StringComparer.Ordinal);
        using (var cmd = Cmd("SELECT TrackUniqueHash, Bpm, DownbeatOffsetSeconds, BeatGridJson, GridSource, GridVerified, GridConfidence, IsVariableTempo FROM audio_features"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                string? source = r.IsDBNull(4) ? null : r.GetString(4);
                bool verified = !r.IsDBNull(5) && r.GetInt64(5) != 0;
                float? confidence = r.IsDBNull(6) ? null : (float)r.GetDouble(6);
                var value = Grid(r.IsDBNull(1) ? 0 : r.GetDouble(1), r.IsDBNull(2) ? 0 : r.GetDouble(2), r.IsDBNull(3) ? null : r.GetString(3),
                    source, verified, confidence, !r.IsDBNull(7) && r.GetInt64(7) != 0);
                grids.TryAdd(r.GetString(0), (value, verified || source == "User"));
            }
        }

        var cues = new Dictionary<string, List<CueValue>>(StringComparer.Ordinal);
        using (var cmd = Cmd("SELECT TrackUniqueHash, TimestampInSeconds, Type, Label, Color, IsLoop, LoopEndSeconds, SlotIndex FROM CuePoints WHERE IsAutoGenerated = 0"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                var hash = r.GetString(0);
                if (!cues.TryGetValue(hash, out var list)) cues[hash] = list = new List<CueValue>();
                list.Add(new CueValue(Math.Round(r.GetDouble(1), 3), r.GetInt32(2), r.IsDBNull(3) ? string.Empty : r.GetString(3),
                    r.IsDBNull(4) ? string.Empty : r.GetString(4), !r.IsDBNull(5) && r.GetInt64(5) != 0,
                    r.IsDBNull(6) ? 0 : Math.Round(r.GetDouble(6), 3), r.IsDBNull(7) ? -1 : r.GetInt32(7)));
            }
        }
        string noCues = Cues(Array.Empty<CueValue>());

        using (var cmd = Cmd("SELECT UniqueHash, Artist, Title, Rating, ColorTag, ManualEnergy FROM LibraryEntries"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var hash = r.GetString(0);
                string artist = r.IsDBNull(1) ? string.Empty : r.GetString(1);
                string title = r.IsDBNull(2) ? string.Empty : r.GetString(2);
                var label = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} – {title}";
                grids.TryGetValue(hash, out var grid);
                state.Tracks[hash] = new GigTrackState(
                    label,
                    Int(r.IsDBNull(3) ? 0 : r.GetInt64(3)),
                    Text(r.IsDBNull(4) ? null : r.GetString(4)),
                    Int(r.IsDBNull(5) ? null : r.GetInt64(5)),
                    grid.Value,
                    grid.Users,
                    cues.TryGetValue(hash, out var list) ? Cues(list) : noCues);
            }
        }

        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = Cmd("SELECT Id, SourceTitle FROM Projects WHERE IsDeleted = 0 AND IsSmartPlaylist = 0"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                titles[r.GetString(0).ToUpperInvariant()] = r.IsDBNull(1) ? string.Empty : r.GetString(1);

        var members = titles.Keys.ToDictionary(k => k, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        using (var cmd = Cmd("SELECT PlaylistId, TrackUniqueHash FROM PlaylistTracks ORDER BY PlaylistId, SortOrder, Id"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (r.IsDBNull(0) || r.IsDBNull(1)) continue;
                if (members.TryGetValue(r.GetString(0), out var list)) list.Add(r.GetString(1));
            }
        }
        foreach (var (id, title) in titles)
            state.Playlists[id] = new GigPlaylistState(title, Playlist(title, members[id]));

        tx.Commit();
        return state;
    }

    // ── diff, merge, classify ───────────────────────────────────────────

    /// <summary>
    /// Edits from <paramref name="baseline"/> (the library as it came from the Vault) to
    /// <paramref name="now"/>. Tracks that weren't in the baseline are left out (their files aren't on
    /// the other computer); a grid counts only once it is the user's (edited or marked correct),
    /// so re-analysis on the laptop isn't sent as an edit.
    /// </summary>
    public static List<GigEdit> Diff(GigLibraryState baseline, GigLibraryState now)
    {
        var edits = new List<GigEdit>();
        foreach (var (hash, cur) in now.Tracks.OrderBy(t => t.Value.Label, StringComparer.OrdinalIgnoreCase))
        {
            if (!baseline.Tracks.TryGetValue(hash, out var was)) continue;
            void Add(GigEditKind kind, string? old, string? @new)
            {
                if (!string.Equals(old, @new, StringComparison.Ordinal))
                    edits.Add(new GigEdit { Kind = kind, Key = hash, Label = cur.Label, Old = old, New = @new });
            }
            Add(GigEditKind.Rating, was.Rating, cur.Rating);
            Add(GigEditKind.Colour, was.Colour, cur.Colour);
            Add(GigEditKind.Energy, was.Energy, cur.Energy);
            if (cur.Grid != null && cur.GridIsUsers) Add(GigEditKind.Grid, was.Grid, cur.Grid);
            Add(GigEditKind.Cues, was.Cues, cur.Cues);
        }

        foreach (var id in baseline.Playlists.Keys.Union(now.Playlists.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            baseline.Playlists.TryGetValue(id, out var was);
            now.Playlists.TryGetValue(id, out var cur);
            if (string.Equals(was?.Value, cur?.Value, StringComparison.Ordinal)) continue;
            edits.Add(new GigEdit { Kind = GigEditKind.Playlist, Key = id.ToUpperInvariant(), Label = cur?.Title ?? was?.Title ?? id, Old = was?.Value, New = cur?.Value });
        }
        return edits;
    }

    /// <summary>
    /// Several sends of the same thing (files oldest first) become one edit: from the first file's
    /// old value to the last file's new value. An edit undone again before it was imported drops out.
    /// </summary>
    public static List<(GigEdit Edit, GigEditFile Source)> Merge(IEnumerable<GigEditFile> filesOldestFirst)
    {
        var merged = new Dictionary<(GigEditKind, string), (GigEdit Edit, GigEditFile Source)>();
        var order = new List<(GigEditKind, string)>();
        foreach (var file in filesOldestFirst)
        {
            foreach (var e in file.Edits)
            {
                var key = (e.Kind, e.Key);
                if (merged.TryGetValue(key, out var earlier))
                {
                    merged[key] = (new GigEdit { Kind = e.Kind, Key = e.Key, Label = e.Label, Old = earlier.Edit.Old, New = e.New }, file);
                }
                else
                {
                    merged[key] = (e, file);
                    order.Add(key);
                }
            }
        }
        return order.Select(k => merged[k]).Where(m => !string.Equals(m.Edit.Old, m.Edit.New, StringComparison.Ordinal)).ToList();
    }

    /// <summary>The value this library has for what <paramref name="edit"/> changes; found = false when it can't take it.</summary>
    public static (bool Found, string? Current) CurrentValue(GigEdit edit, GigLibraryState here)
    {
        if (edit.Kind == GigEditKind.Playlist)
            return (true, here.Playlists.TryGetValue(edit.Key, out var p) ? p.Value : null);
        if (!here.Tracks.TryGetValue(edit.Key, out var t))
            return (false, null);
        return edit.Kind switch
        {
            GigEditKind.Rating => (true, t.Rating),
            GigEditKind.Colour => (true, t.Colour),
            GigEditKind.Energy => (true, t.Energy),
            GigEditKind.Grid => (t.Grid != null, t.Grid),
            GigEditKind.Cues => (true, t.Cues),
            _ => (false, null),
        };
    }

    public static GigEditStatus Classify(GigEdit edit, GigLibraryState here)
    {
        var (found, current) = CurrentValue(edit, here);
        if (!found) return GigEditStatus.NotHere;
        if (string.Equals(current, edit.New, StringComparison.Ordinal)) return GigEditStatus.AlreadyHere;
        if (string.Equals(current, edit.Old, StringComparison.Ordinal)) return GigEditStatus.Clean;
        return GigEditStatus.Conflict;
    }

    // ── how a value reads in the review list ────────────────────────────

    public static string Describe(GigEditKind kind, string? value)
    {
        switch (kind)
        {
            case GigEditKind.Rating:
                return ParseInt(value) is { } stars and > 0 ? (stars == 1 ? "1 star" : $"{stars} stars") : "no rating";
            case GigEditKind.Colour:
                return ParseText(value) ?? "no colour";
            case GigEditKind.Energy:
                return ParseInt(value) is { } energy ? $"energy {energy}" : "no energy set";
            case GigEditKind.Grid:
                return ParseGrid(value) is { } g
                    ? string.Create(CultureInfo.InvariantCulture, $"{g.Bpm:0.00} BPM, bar 1 at {g.Downbeat:0.000} s") + (g.Variable ? ", tempo changes" : string.Empty)
                    : "no grid";
            case GigEditKind.Cues:
                var cues = ParseCues(value);
                return cues.Length == 0 ? "no cues of your own" : cues.Length == 1 ? "1 cue" : $"{cues.Length} cues";
            case GigEditKind.Playlist:
                return ParsePlaylist(value) is { } p ? (p.Tracks.Length == 1 ? "1 track" : $"{p.Tracks.Length} tracks") : "no playlist";
            default:
                return value ?? "—";
        }
    }

    /// <summary>"12 tracks → 14 tracks", "deleted", "new playlist, 9 tracks", or an order-only change.</summary>
    public static string DescribeChange(GigEdit edit, string? from)
    {
        if (edit.Kind == GigEditKind.Playlist)
        {
            if (edit.New is null) return "deleted";
            var to = ParsePlaylist(edit.New)!;
            if (from is null) return $"new playlist, {Describe(GigEditKind.Playlist, edit.New)}";
            var was = ParsePlaylist(from)!;
            var parts = new List<string>();
            if (!string.Equals(was.Title, to.Title, StringComparison.Ordinal)) parts.Add($"renamed from \"{was.Title}\"");
            if (was.Tracks.Length != to.Tracks.Length || !was.Tracks.OrderBy(h => h, StringComparer.Ordinal).SequenceEqual(to.Tracks.OrderBy(h => h, StringComparer.Ordinal)))
                parts.Add($"{Describe(GigEditKind.Playlist, from)} → {Describe(GigEditKind.Playlist, edit.New)}");
            else if (!was.Tracks.SequenceEqual(to.Tracks))
                parts.Add("new order");
            return parts.Count == 0 ? "changed" : string.Join(", ", parts);
        }
        return $"{Describe(edit.Kind, from)} → {Describe(edit.Kind, edit.New)}";
    }

    public static string KindName(GigEditKind kind) => kind switch
    {
        GigEditKind.Rating => "Rating",
        GigEditKind.Colour => "Colour",
        GigEditKind.Energy => "Energy",
        GigEditKind.Grid => "Beat grid",
        GigEditKind.Cues => "Cues",
        GigEditKind.Playlist => "Playlist",
        _ => kind.ToString(),
    };
}

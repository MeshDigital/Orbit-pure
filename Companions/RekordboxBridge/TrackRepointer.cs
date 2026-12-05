using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RekordboxBridge;

/// <summary>
/// Re-points existing Rekordbox tracks (<c>djmdContent.FolderPath</c>, plus optional <c>FileNameL</c>,
/// <c>FileSize</c>, and <c>BitRate</c> columns when present) after ORBIT replaces or upgrades a file
/// (#678), and optionally shifts the track's <c>djmdCue</c> rows by the measured decoder offset.
///
/// Uses the same safety guards as <see cref="CueWriter"/>: known DBVersion only, BEGIN IMMEDIATE
/// (fails fast with exit 6 when Rekordbox holds the database), single all-or-nothing transaction,
/// localUpdateCount bump, and PRAGMA quick_check. A dry run never opens the database writable.
/// </summary>
internal static class TrackRepointer
{
    private static readonly HashSet<string> KnownDbVersions = new(StringComparer.Ordinal) { "6000" };

    internal sealed record RepointEntry(
        string OldPath,
        string NewPath,
        long? FileSize,
        int? BitrateKbps,
        long CueOffsetMs);

    internal sealed record RepointPlan(List<RepointEntry> Tracks);

    private sealed record ContentRow(
        string Id,
        string? CueUpdated,
        int ExistingCues,
        bool Ambiguous = false);

    public static RepointPlan ReadPlan(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var tracks = new List<RepointEntry>();
        foreach (var t in root.GetProperty("tracks").EnumerateArray())
        {
            string oldPath = t.GetProperty("oldPath").GetString() ?? "";
            string newPath = t.GetProperty("newPath").GetString() ?? "";
            long? fileSize = t.TryGetProperty("fileSize", out var fs) && fs.ValueKind == JsonValueKind.Number ? fs.GetInt64() : null;
            int? bitrate = t.TryGetProperty("bitrateKbps", out var br) && br.ValueKind == JsonValueKind.Number ? br.GetInt32() : null;
            long offsetMs = t.TryGetProperty("cueOffsetMs", out var off) && off.ValueKind == JsonValueKind.Number ? off.GetInt64() : 0;
            tracks.Add(new RepointEntry(oldPath, newPath, fileSize, bitrate, offsetMs));
        }
        return new RepointPlan(tracks);
    }

    public static int Run(SqliteConnection c, RepointPlan plan, bool dryRun, Utf8JsonWriter json, TextWriter errors)
    {
        string? dbVersion = ScalarString(c, null, "SELECT DBVersion FROM djmdProperty LIMIT 1");
        if (dbVersion == null || !KnownDbVersions.Contains(dbVersion))
        {
            errors.WriteLine($"Unsupported Rekordbox database version '{dbVersion ?? "none"}'. ORBIT only writes to layouts it has been checked against ({string.Join(", ", KnownDbVersions)}).");
            return 5;
        }

        SqliteTransaction? tx = null;
        if (!dryRun)
        {
            try
            {
                tx = c.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
                errors.WriteLine("Rekordbox's library is in use. Quit Rekordbox (and its agent in the system tray) and try again.");
                return 6;
            }
        }

        try
        {
            var columns = LoadColumns(c, tx, "djmdContent");
            bool hasFileNameL = columns.Contains("FileNameL");
            bool hasFileSize = columns.Contains("FileSize");
            bool hasBitRate = columns.Contains("BitRate");

            var content = LoadContent(c, tx);
            long usnBefore = ScalarLong(c, tx, "SELECT int_1 FROM agentRegistry WHERE registry_id = 'localUpdateCount'") ?? 0;
            long usn = usnBefore;
            string now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " +00:00";

            var repointed = new List<(string OldPath, string NewPath, string ContentId, int CuesShifted, long CueOffsetMs)>();
            var notInRekordbox = new List<string>();
            var ambiguous = new List<string>();
            var invalid = new List<string>();

            foreach (var entry in plan.Tracks)
            {
                if (string.IsNullOrWhiteSpace(entry.OldPath) || string.IsNullOrWhiteSpace(entry.NewPath))
                {
                    invalid.Add(entry.OldPath);
                    continue;
                }
                if (!content.TryGetValue(Normalize(entry.OldPath), out var row))
                {
                    notInRekordbox.Add(entry.OldPath);
                    continue;
                }
                if (row.Ambiguous)
                {
                    ambiguous.Add(entry.OldPath);
                    continue;
                }

                string rbNewPath = ToRekordboxPath(entry.NewPath);
                int cuesShifted = entry.CueOffsetMs != 0 ? row.ExistingCues : 0;

                if (!dryRun)
                {
                    usn++;
                    UpdateContentRow(c, tx!, row, rbNewPath, entry.FileSize, entry.BitrateKbps,
                        hasFileNameL, hasFileSize, hasBitRate, shiftCues: cuesShifted > 0, usn, now);

                    if (cuesShifted > 0)
                        cuesShifted = ShiftCues(c, tx!, row.Id, entry.CueOffsetMs, now);
                }

                repointed.Add((entry.OldPath, rbNewPath, row.Id, cuesShifted, entry.CueOffsetMs));
            }

            string quickCheck = "skipped";
            if (!dryRun)
            {
                if (usn != usnBefore)
                    Exec(c, tx!, "UPDATE agentRegistry SET int_1 = $usn, updated_at = $now WHERE registry_id = 'localUpdateCount'",
                        ("$usn", usn), ("$now", now));
                tx!.Commit();
                quickCheck = ScalarString(c, null, "PRAGMA quick_check") ?? "unknown";
            }

            json.WriteStartObject();
            json.WriteBoolean("dryRun", dryRun);
            json.WriteString("dbVersion", dbVersion);
            json.WriteStartArray("repointed");
            foreach (var r in repointed)
            {
                json.WriteStartObject();
                json.WriteString("oldPath", r.OldPath);
                json.WriteString("newPath", r.NewPath);
                json.WriteString("contentId", r.ContentId);
                json.WriteNumber("cuesShifted", r.CuesShifted);
                json.WriteNumber("cueOffsetMs", r.CueOffsetMs);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            WriteStrings(json, "notInRekordbox", notInRekordbox);
            WriteStrings(json, "skippedAmbiguous", ambiguous);
            WriteStrings(json, "invalid", invalid);
            json.WriteNumber("localUpdateCountBefore", usnBefore);
            json.WriteNumber("localUpdateCountAfter", usn);
            json.WriteString("quickCheck", quickCheck);
            json.WriteEndObject();
            return 0;
        }
        catch
        {
            tx?.Rollback();
            throw;
        }
        finally
        {
            tx?.Dispose();
        }
    }

    private static void UpdateContentRow(
        SqliteConnection c, SqliteTransaction tx, ContentRow row, string rbNewPath,
        long? fileSize, int? bitrateKbps, bool hasFileNameL, bool hasFileSize, bool hasBitRate,
        bool shiftCues, long usn, string now)
    {
        var sets = new List<string> { "FolderPath = $path", "rb_local_usn = $usn", "updated_at = $now" };
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$path", rbNewPath);
        cmd.Parameters.AddWithValue("$usn", usn);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$id", row.Id);

        if (hasFileNameL)
        {
            sets.Add("FileNameL = $fileName");
            cmd.Parameters.AddWithValue("$fileName", Path.GetFileName(rbNewPath));
        }
        if (hasFileSize && fileSize is > 0)
        {
            sets.Add("FileSize = $fileSize");
            cmd.Parameters.AddWithValue("$fileSize", fileSize.Value);
        }
        if (hasBitRate && bitrateKbps is > 0)
        {
            sets.Add("BitRate = $bitRate");
            cmd.Parameters.AddWithValue("$bitRate", bitrateKbps.Value);
        }
        if (shiftCues)
        {
            long nextCueUpdated = long.TryParse(row.CueUpdated, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n + 1 : 1;
            sets.Add("CueUpdated = $cueUpdated");
            cmd.Parameters.AddWithValue("$cueUpdated", nextCueUpdated.ToString(CultureInfo.InvariantCulture));
        }

        cmd.CommandText = $"UPDATE djmdContent SET {string.Join(", ", sets)} WHERE ID = $id";
        cmd.ExecuteNonQuery();
    }

    private static int ShiftCues(SqliteConnection c, SqliteTransaction tx, string contentId, long offsetMs, string now)
    {
        var rows = new List<(string Id, long InMsec, long OutMsec)>();
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT ID, InMsec, OutMsec FROM djmdCue WHERE ContentID = $id AND COALESCE(rb_local_deleted, 0) = 0";
            read.Parameters.AddWithValue("$id", contentId);
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(1)) continue;
                long inMs = r.GetInt64(1);
                long outMs = r.IsDBNull(2) ? -1 : r.GetInt64(2);
                rows.Add((r.GetString(0), inMs, outMs));
            }
        }

        foreach (var (id, inMs, outMs) in rows)
        {
            long newIn = Math.Max(0, inMs + offsetMs);
            long newInFrame = CueWriter.Frames(newIn);
            bool isLoop = outMs > inMs;
            long newOut = isLoop ? Math.Max(newIn + 1, outMs + offsetMs) : -1;
            long newOutFrame = isLoop ? CueWriter.Frames(newOut) : 0;

            using var upd = c.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE djmdCue
                SET InMsec = $in, InFrame = $inFrame, OutMsec = $out, OutFrame = $outFrame, updated_at = $now
                WHERE ID = $id
                """;
            upd.Parameters.AddWithValue("$in", newIn);
            upd.Parameters.AddWithValue("$inFrame", newInFrame);
            upd.Parameters.AddWithValue("$out", newOut);
            upd.Parameters.AddWithValue("$outFrame", newOutFrame);
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$id", id);
            upd.ExecuteNonQuery();
        }
        return rows.Count;
    }

    private static HashSet<string> LoadColumns(SqliteConnection c, SqliteTransaction? tx, string table)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            set.Add(r.GetString(1));
        return set;
    }

    private static Dictionary<string, ContentRow> LoadContent(SqliteConnection c, SqliteTransaction? tx)
    {
        var cueCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT ContentID, count(*) FROM djmdCue WHERE COALESCE(rb_local_deleted, 0) = 0 GROUP BY ContentID";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (!r.IsDBNull(0)) cueCounts[r.GetString(0)] = r.GetInt32(1);
        }

        var map = new Dictionary<string, ContentRow>(StringComparer.Ordinal);
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT ID, FolderPath, CueUpdated FROM djmdContent WHERE COALESCE(rb_local_deleted, 0) = 0 AND FolderPath IS NOT NULL";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string id = r.GetString(0);
                string key = Normalize(r.GetString(1));
                string? cueUpdated = r.IsDBNull(2) ? null : r.GetString(2);
                int cues = cueCounts.GetValueOrDefault(id);
                if (map.TryGetValue(key, out var prev))
                    map[key] = prev with { Ambiguous = true };
                else
                    map[key] = new ContentRow(id, cueUpdated, cues);
            }
        }
        return map;
    }

    private static string ToRekordboxPath(string path) => path.Trim().Replace('\\', '/');
    private static string Normalize(string path) => path.Trim().Replace('\\', '/').ToLowerInvariant();

    private static string? ScalarString(SqliteConnection c, SqliteTransaction? tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString();
    }

    private static long? ScalarLong(SqliteConnection c, SqliteTransaction? tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        var val = cmd.ExecuteScalar();
        return val == null || val == DBNull.Value ? null : Convert.ToInt64(val, CultureInfo.InvariantCulture);
    }

    private static void Exec(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private static void WriteStrings(Utf8JsonWriter json, string name, IEnumerable<string> values)
    {
        json.WriteStartArray(name);
        foreach (var v in values) json.WriteStringValue(v);
        json.WriteEndArray();
    }
}

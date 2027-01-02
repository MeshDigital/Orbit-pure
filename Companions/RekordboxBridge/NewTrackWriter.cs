using System.Globalization;
using Microsoft.Data.Sqlite;

namespace RekordboxBridge;

/// <summary>What ORBIT knows about a file that isn't in Rekordbox's collection yet.</summary>
internal sealed record NewTrack(
    string? Title, string? Artist, string? Album, string? Genre, string? Label, string? Key, string? Comment,
    int Rating, int Year, int TrackNo, int LengthSeconds, long FileSize, int FileType, string FileId, string DateCreated);

/// <summary>
/// Adds a file to Rekordbox's collection the way Rekordbox itself stores a track it hasn't analysed yet
/// (learnt from 3,096 such rows in a real library, 2026-12-30): BPM, bit rate and sample rate 0, no analysis
/// path, ContentLink 14, MasterSongID = the row's own ID, rb_file_id = the file system's file ID. Rekordbox
/// makes the waveform and beat grid when it analyses the track. Runs inside <see cref="CueWriter"/>'s transaction.
/// </summary>
internal sealed class NewTrackWriter
{
    private readonly SqliteConnection _c;
    private readonly SqliteTransaction _tx;
    private readonly string _now, _masterDbId, _deviceId;
    private readonly HashSet<string> _contentIds;
    private readonly Dictionary<string, (Dictionary<string, string> ByName, HashSet<string> Ids)> _names = new();

    public NewTrackWriter(SqliteConnection c, SqliteTransaction tx, string now)
    {
        (_c, _tx, _now) = (c, tx, now);
        using var cmd = Command("SELECT MasterDBID, DeviceID FROM djmdContent WHERE rb_local_deleted = 0 AND MasterDBID IS NOT NULL AND DeviceID IS NOT NULL GROUP BY 1, 2 ORDER BY count(*) DESC LIMIT 1");
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Rekordbox's collection is empty, so its library ID is unknown. Add one track in Rekordbox first.");
        (_masterDbId, _deviceId) = (Text(r, 0)!, Text(r, 1)!);
        _contentIds = Load("SELECT ID, ID FROM djmdContent").Ids;
    }

    public (string Id, string Uuid) Insert(string path, NewTrack t, ref long usn)
    {
        string? artist = IdFor("djmdArtist", t.Artist, ref usn), album = IdFor("djmdAlbum", t.Album, ref usn);
        string? genre = IdFor("djmdGenre", t.Genre, ref usn), label = IdFor("djmdLabel", t.Label, ref usn);
        // Keys keep to the names the library already uses; Rekordbox fills the key in when it analyses.
        string key = !string.IsNullOrWhiteSpace(t.Key) && Names("djmdKey").ByName.TryGetValue(t.Key.Trim(), out var k) ? k : "0";
        string id;
        do id = Random.Shared.Next(1, 1 << 28).ToString(CultureInfo.InvariantCulture); while (!_contentIds.Add(id));
        string uuid = Guid.NewGuid().ToString("D"), folderPath = path.Replace('\\', '/');
        usn++;
        using var cmd = Command("""
            INSERT INTO djmdContent (ID, FolderPath, FileNameL, FileNameS, Title, ArtistID, AlbumID, GenreID, LabelID, KeyID,
                BPM, Length, TrackNo, BitRate, BitDepth, Commnt, FileType, Rating, ReleaseYear, StockDate, ColorID, DJPlayCount,
                ImagePath, MasterDBID, MasterSongID, AnalysisDataPath, FileSize, DiscNo, Subtitle, SampleRate, Analysed,
                ReleaseDate, DateCreated, ContentLink, ModifiedByRBM, HotCueAutoLoad, DeliveryControl, DeliveryComment,
                Lyricist, ISRC, SamplerTrackInfo, SamplerPlayOffset, SamplerGain, VideoAssociate, LyricStatus, ServiceID,
                OrgFolderPath, Reserved1, ExtInfo, rb_file_id, DeviceID, UUID,
                rb_data_status, rb_local_data_status, rb_local_deleted, rb_local_synced, usn, rb_local_usn, created_at, updated_at)
            VALUES ($id, $path, $file, '', $title, $artist, $album, $genre, $label, $key,
                0, $length, $trackNo, 0, 0, $comment, $type, $rating, $year, $today, '0', 0,
                '', $db, $id, '', $size, 0, '', 0, 0,
                '', $created, 14, '', 'on', 'on', '',
                '', '', 0, 0, 0, '0', 0, 0,
                '', '', 'null', $fileId, $device, $uuid,
                0, 0, 0, 0, NULL, $usn, $now, $now)
            """,
            ("$id", id), ("$path", folderPath), ("$file", folderPath[(folderPath.LastIndexOf('/') + 1)..]),
            ("$title", t.Title), ("$artist", artist), ("$album", album), ("$genre", genre), ("$label", label), ("$key", key),
            ("$length", t.LengthSeconds), ("$trackNo", t.TrackNo), ("$comment", t.Comment ?? ""), ("$type", t.FileType),
            ("$rating", t.Rating), ("$year", t.Year), ("$today", DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("$db", _masterDbId), ("$size", t.FileSize), ("$created", t.DateCreated), ("$fileId", t.FileId), ("$device", _deviceId),
            ("$uuid", uuid), ("$usn", usn), ("$now", _now));
        cmd.ExecuteNonQuery();
        return (id, uuid);
    }

    private string? IdFor(string table, string? name, ref long usn)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        var (byName, ids) = Names(table);
        if (byName.TryGetValue(name, out var id)) return id;
        do id = ((uint)Random.Shared.NextInt64(1, uint.MaxValue)).ToString(CultureInfo.InvariantCulture); while (!ids.Add(id));
        usn++;
        using var cmd = Command($"""
            INSERT INTO {table} (ID, Name, UUID, rb_data_status, rb_local_data_status, rb_local_deleted, rb_local_synced, usn, rb_local_usn, created_at, updated_at)
            VALUES ($id, $name, $uuid, 0, 0, 0, 0, NULL, $usn, $now, $now)
            """, ("$id", id), ("$name", name), ("$uuid", Guid.NewGuid().ToString("D")), ("$usn", usn), ("$now", _now));
        cmd.ExecuteNonQuery();
        return byName[name] = id;
    }

    private (Dictionary<string, string> ByName, HashSet<string> Ids) Names(string table)
    {
        string nameColumn = table == "djmdKey" ? "ScaleName" : "Name";
        if (!_names.TryGetValue(table, out var known))
            _names[table] = known = Load($"SELECT ID, {nameColumn} FROM {table} WHERE rb_local_deleted = 0 ORDER BY created_at");
        return known;
    }

    private (Dictionary<string, string> ByName, HashSet<string> Ids) Load(string sql)
    {
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = Command(sql);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            ids.Add(Text(r, 0)!);
            if (Text(r, 1) is { Length: > 0 } name) byName.TryAdd(name, Text(r, 0)!);
        }
        return (byName, ids);
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = _c.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
}

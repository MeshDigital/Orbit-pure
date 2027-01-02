using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace RekordboxBridge;

/// <summary>
/// Brings one folder of Rekordbox's playlist tree in line with a folder in ORBIT: its subfolders, playlists and
/// dividers (empty playlists named with a line), all in ORBIT's order. Part of <see cref="CueWriter"/>'s one transaction.
///
/// What is already there is used: by name inside the folder first, otherwise the only one at the top level moves in
/// (it was sent by itself before). A playlist in another folder is left alone and a new one is made. Playlists that are
/// only in Rekordbox stay, after ORBIT's. Rekordbox numbers the entries of a folder from 1 without gaps (Seq).
/// </summary>
internal sealed partial class FolderWriter
{
    /// <param name="Kind">folder, playlist or divider.</param>
    /// <param name="Paths">The playlist's files, in order.</param>
    /// <param name="Nodes">What is in the folder, in order.</param>
    internal sealed record PlanNode(string Kind, string Name, List<string>? Paths = null, List<PlanNode>? Nodes = null);

    private const string Root = "root";

    /// <summary>A djmdPlaylist row. Attribute 0 = playlist, 1 = folder; others (smart lists) only count for the order.</summary>
    private sealed class Row
    {
        public required string Id;
        public required string Name;
        public required string Parent;
        public long Attribute, Seq;
        public int Tracks;
        // What this run did to it.
        public string Kind = "";
        public bool Created, Moved, Renamed, Deleted, Touched;
        public int Added, Reordered, Removed;
        public List<string> Others = new();
    }

    private readonly SqliteConnection _c;
    private readonly SqliteTransaction? _tx;
    private readonly Dictionary<string, CueWriter.ContentRow> _content;
    private readonly bool _keepOthers, _dryRun;
    private readonly string _now;
    private readonly List<Row> _rows = new();
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);
    private readonly HashSet<string> _listIds, _songIds;

    public FolderWriter(SqliteConnection c, SqliteTransaction? tx, Dictionary<string, CueWriter.ContentRow> content, bool keepOthers, bool dryRun, string now)
    {
        (_c, _tx, _content, _keepOthers, _dryRun, _now) = (c, tx, content, keepOthers, dryRun, now);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT p.ID, coalesce(p.Name, ''), coalesce(p.ParentID, 'root'), coalesce(p.Attribute, 0), coalesce(p.Seq, 0),
                   (SELECT count(*) FROM djmdSongPlaylist s WHERE s.PlaylistID = p.ID AND s.rb_local_deleted = 0)
            FROM djmdPlaylist p WHERE p.rb_local_deleted = 0 ORDER BY p.Seq
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            _rows.Add(new Row
            {
                Id = Text(r, 0), Name = Text(r, 1), Parent = Text(r, 2),
                Attribute = Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture), Seq = Convert.ToInt64(r.GetValue(4), CultureInfo.InvariantCulture),
                Tracks = Convert.ToInt32(r.GetValue(5), CultureInfo.InvariantCulture),
            });
        _listIds = dryRun ? new HashSet<string>() : CueWriter.LoadTableIds(c, tx, "djmdPlaylist");
        _songIds = dryRun ? new HashSet<string>() : CueWriter.LoadTableIds(c, tx, "djmdSongPlaylist");

        static string Text(SqliteDataReader r, int i) => Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)!;
    }

    public void Sync(PlanNode folder, ref long usn)
    {
        var named = Named(folder.Name, attribute: 1).ToList();
        var top = named.Where(r => r.Parent == Root).ToList();
        var found = top.Count > 0 ? top : named;
        if (found.Count > 1)
            throw new SameNameException($"Rekordbox has more than one folder called '{folder.Name}', so ORBIT can't tell which to change. Rename one of them.");
        var row = found.Count == 1 ? found[0] : Create(folder.Name, Root, folder: true, ref usn);
        row.Kind = "folder";
        _used.Add(row.Id);
        Fill(row, folder.Nodes ?? new List<PlanNode>(), ref usn);
        Renumber(Root, Array.Empty<Row>(), ref usn); // something may have moved away from the top level
        Check();
    }

    private void Fill(Row folder, List<PlanNode> nodes, ref long usn)
    {
        var order = new List<Row>();
        foreach (var node in nodes)
        {
            var row = node.Kind == "divider" ? Divider(node, folder, nodes, ref usn) : Find(node, folder, nodes, ref usn);
            row.Kind = node.Kind;
            _used.Add(row.Id);
            order.Add(row);
        }

        // Lines ORBIT no longer has. Only an empty playlist that is nothing but such a line ever goes.
        foreach (var old in Inside(folder).Where(IsSpareLine).ToList())
        {
            (old.Kind, old.Deleted) = ("divider", true);
            usn++;
            if (!_dryRun) CueWriter.Exec(_c, _tx, "DELETE FROM djmdPlaylist WHERE ID = $id", ("$id", old.Id));
        }

        Renumber(folder.Id, order, ref usn);
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Kind == "folder") Fill(order[i], nodes[i].Nodes ?? new List<PlanNode>(), ref usn);
            else if (nodes[i].Kind == "playlist")
                (order[i].Added, order[i].Reordered, order[i].Removed, order[i].Others) = CueWriter.SyncTracks(_c, _tx, order[i].Id, order[i].Created,
                    new CueWriter.PlanPlaylist(nodes[i].Name, nodes[i].Paths ?? new List<string>(), Exact: true, _keepOthers), _content, _dryRun, _now, _songIds, ref usn);
        }
    }

    private IEnumerable<Row> Inside(Row folder) => _rows.Where(r => !r.Deleted && r.Parent == folder.Id);
    private IEnumerable<Row> Named(string name, long attribute) =>
        _rows.Where(r => !r.Deleted && r.Attribute == attribute && !_used.Contains(r.Id) && Same(r.Name, name));
    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private Row Find(PlanNode node, Row folder, List<PlanNode> siblings, ref long usn)
    {
        bool isFolder = node.Kind == "folder";
        string what = isFolder ? "folder" : "playlist";
        var named = Named(node.Name, isFolder ? 1 : 0).ToList();
        var here = named.Where(r => r.Parent == folder.Id).ToList();
        int wanted = siblings.Skip(siblings.IndexOf(node)).Count(s => s.Kind == node.Kind && Same(s.Name, node.Name));
        if (here.Count > wanted)
            throw new SameNameException($"Rekordbox's folder '{folder.Name}' has more than one {what} called '{node.Name}', so ORBIT can't tell which to change. Rename one of them.");
        if (here.Count > 0) return here[0];
        // Never a folder this one is in: that would put it inside itself.
        if (named.Where(r => r.Parent == Root && !IsAround(r, folder)).ToList() is not [var alone]) return Create(node.Name, folder.Id, isFolder, ref usn);
        alone.Moved = true;
        Move(alone, folder.Id, ref usn);
        return alone;
    }

    private bool IsAround(Row outer, Row? inner)
    {
        for (int depth = 0; inner != null && depth < 100; depth++, inner = _rows.FirstOrDefault(r => r.Id == inner.Parent))
            if (inner == outer) return true;
        return false;
    }

    private Row Divider(PlanNode node, Row folder, List<PlanNode> siblings, ref long usn)
    {
        if (Inside(folder).FirstOrDefault(r => r.Attribute == 0 && !_used.Contains(r.Id) && r.Name == node.Name) is { } same) return same;
        // The name on the line changed: the same line gets the new one, unless another line here still has the old name.
        if (Inside(folder).FirstOrDefault(r => IsSpareLine(r) && !siblings.Any(s => s.Name == r.Name)) is not { } old)
            return Create(node.Name, folder.Id, folder: false, ref usn);
        (old.Name, old.Renamed, old.Touched) = (node.Name, true, true);
        usn++;
        if (!_dryRun)
            CueWriter.Exec(_c, _tx, "UPDATE djmdPlaylist SET Name = $name, rb_local_usn = $usn, updated_at = $now WHERE ID = $id",
                ("$name", node.Name), ("$usn", usn), ("$now", _now), ("$id", old.Id));
        return old;
    }

    private bool IsSpareLine(Row r) => r.Attribute == 0 && r.Tracks == 0 && !r.Created && !_used.Contains(r.Id) && LineName().IsMatch(r.Name);

    /// <summary>A line as ORBIT writes it: "────────────", or "──── House ────".</summary>
    [GeneratedRegex("^\u2500{4,}( .+ \u2500{4,})?$")]
    private static partial Regex LineName();

    private Row Create(string name, string parent, bool folder, ref long usn)
    {
        var row = new Row
        {
            Id = _dryRun ? $"new:{_rows.Count}" : CueWriter.NewCueId(_listIds), Name = name.Trim(), Parent = parent, Attribute = folder ? 1 : 0,
            Seq = _rows.Where(r => !r.Deleted && r.Parent == parent).Select(r => r.Seq).DefaultIfEmpty(0).Max() + 1, Created = true, Touched = true,
        };
        _rows.Add(row);
        if (_dryRun) usn++;
        else CueWriter.InsertPlaylist(_c, _tx, row.Id, row.Name, parent, row.Seq, folder, _now, ref usn);
        return row;
    }

    private void Move(Row row, string parent, ref long usn)
    {
        (row.Parent, row.Touched) = (parent, true);
        row.Seq = 0; // gets its number with the rest of the folder
        usn++;
        if (!_dryRun)
            CueWriter.Exec(_c, _tx, "UPDATE djmdPlaylist SET ParentID = $parent, rb_local_usn = $usn, updated_at = $now WHERE ID = $id",
                ("$parent", parent), ("$usn", usn), ("$now", _now), ("$id", row.Id));
    }

    /// <summary>ORBIT's entries first, in its order; the rest of what is there keeps its order after them.</summary>
    private void Renumber(string parent, IReadOnlyList<Row> first, ref long usn)
    {
        long seq = 0;
        foreach (var row in first.Concat(_rows.Where(r => !r.Deleted && r.Parent == parent && !first.Contains(r)).OrderBy(r => r.Seq).ToList()))
        {
            seq++;
            if (row.Seq == seq) continue;
            (row.Seq, row.Touched) = (seq, true);
            usn++;
            if (!_dryRun)
                CueWriter.Exec(_c, _tx, "UPDATE djmdPlaylist SET Seq = $seq, rb_local_usn = $usn, updated_at = $now WHERE ID = $id",
                    ("$seq", seq), ("$usn", usn), ("$now", _now), ("$id", row.Id));
        }
    }

    /// <summary>Reads the tree back before anything is committed.</summary>
    private void Check()
    {
        if (_dryRun) return;
        foreach (var row in _rows.Where(r => r.Touched && !r.Deleted))
        {
            long ok = CueWriter.ScalarLong(_c, _tx, "SELECT count(*) FROM djmdPlaylist WHERE ID = $id AND ParentID = $parent AND Seq = $seq AND Name = $name AND rb_local_deleted = 0",
                ("$id", row.Id), ("$parent", row.Parent), ("$seq", row.Seq), ("$name", row.Name)) ?? 0;
            if (ok != 1) throw new InvalidOperationException($"Read-back mismatch for '{row.Name}'. Nothing was written.");
        }
    }

    /// <summary>Everything that was matched, made, or changed on the way: { folderNodes: [ … ] }.</summary>
    public void Report(Utf8JsonWriter json)
    {
        json.WriteStartArray("folderNodes");
        foreach (var r in _rows.Where(r => r.Kind.Length > 0 || r.Touched))
        {
            json.WriteStartObject();
            json.WriteString("kind", r.Kind);
            json.WriteString("name", r.Name);
            json.WriteString("id", r.Id);
            json.WriteString("parentId", r.Parent);
            json.WriteBoolean("isFolder", r.Attribute == 1);
            json.WriteBoolean("created", r.Created);
            json.WriteBoolean("moved", r.Moved);
            json.WriteBoolean("renamed", r.Renamed);
            json.WriteBoolean("deleted", r.Deleted);
            json.WriteBoolean("touched", r.Touched);
            json.WriteNumber("tracksAdded", r.Added);
            json.WriteNumber("tracksMoved", r.Reordered);
            json.WriteNumber("tracksRemoved", r.Removed);
            json.WriteStartArray("others");
            foreach (var id in r.Others) json.WriteStringValue(id);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }
}

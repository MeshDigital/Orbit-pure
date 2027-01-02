using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Models;

namespace SLSKDONET.Services.Rekordbox;

public enum RekordboxListKind { Folder, Playlist, Divider }

/// <summary>A folder of ORBIT's Library as it goes to Rekordbox: playlists, subfolders and the lines between them, in order.</summary>
public sealed record RekordboxListNode(RekordboxListKind Kind, string Name, IReadOnlyList<PlaylistTrack> Tracks, IReadOnlyList<RekordboxListNode> Nodes)
{
    private const char Line = '\u2500';

    public static RekordboxListNode Playlist(string? name, IReadOnlyList<PlaylistTrack> tracks) =>
        new(RekordboxListKind.Playlist, NameOr(name, "Untitled playlist"), tracks, Array.Empty<RekordboxListNode>());

    /// <param name="text">What is written on the line; empty for a plain line.</param>
    public static RekordboxListNode Divider(string? text) =>
        new(RekordboxListKind.Divider, text?.Trim() ?? "", Array.Empty<PlaylistTrack>(), Array.Empty<RekordboxListNode>());

    /// <summary>
    /// Rekordbox has no dividers, so each becomes an empty playlist that looks like a line: "──── House ────".
    /// A second line with the same text in one folder is drawn a little longer, so no two have the same name.
    /// </summary>
    public static RekordboxListNode Folder(string? name, IEnumerable<RekordboxListNode> nodes)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        return new(RekordboxListKind.Folder, NameOr(name, "Untitled folder"), Array.Empty<PlaylistTrack>(), nodes.Select(node =>
        {
            if (node.Kind != RekordboxListKind.Divider) return node;
            for (int length = 4; ; length++)
            {
                string line = node.Name.Length > 0 ? $"{new string(Line, length)} {node.Name} {new string(Line, length)}" : new string(Line, length + 12);
                if (taken.Add(line)) return node with { Name = line };
            }
        }).ToList());
    }

    /// <summary>Every playlist and divider in it, subfolders included.</summary>
    public IEnumerable<RekordboxListNode> All => Nodes.SelectMany(n => n.All.Prepend(n));

    /// <summary>The same tree with only the tracks that can be sent.</summary>
    internal RekordboxListNode Only(IReadOnlySet<PlaylistTrack> tracks) =>
        this with { Tracks = Tracks.Where(tracks.Contains).ToList(), Nodes = Nodes.Select(n => n.Only(tracks)).ToList() };

    private static string NameOr(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
}

/// <summary>What a send did, or would do, to one entry of Rekordbox's playlist tree.</summary>
/// <param name="Touched">Its place, folder or name changed.</param>
/// <param name="Others">Content IDs of the tracks that are only in Rekordbox's playlist.</param>
/// <param name="Kind">Null for an entry that isn't in the folder but moved up or down because of it.</param>
public sealed record RekordboxListChange(RekordboxListKind? Kind, string Name, string Id, string ParentId, bool IsFolder,
    bool Created, bool Moved, bool Renamed, bool Deleted, bool Touched, int TracksAdded, int TracksMoved, int TracksRemoved, IReadOnlyList<string> Others)
{
    public bool TracksChanged => TracksAdded + TracksMoved + TracksRemoved > 0;
    public bool Any => Created || Deleted || Touched || TracksChanged;
}

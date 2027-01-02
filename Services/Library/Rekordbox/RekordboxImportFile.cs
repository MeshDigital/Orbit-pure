using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using SLSKDONET.Services.Rekordbox;

namespace SLSKDONET.Services.Library.Rekordbox;

/// <summary>What one track in the import file keeps from Rekordbox.</summary>
/// <param name="Known">The track as Rekordbox has it; null for a track it doesn't have.</param>
/// <param name="Grid">Rekordbox's own grid to send back; null sends ORBIT's.</param>
/// <param name="Cues">Rekordbox's own cues to send back; null sends ORBIT's.</param>
/// <param name="Update">Something changes, so the track belongs in the list to import again.</param>
public sealed record RekordboxImportTrack(
    RekordboxCollectionTrack? Known, IReadOnlyList<RekordboxBeat>? Grid, IReadOnlyList<RekordboxDbCue>? Cues, bool Update);

/// <summary>
/// The file "Send to Rekordbox" makes. Importing a track in Rekordbox replaces its cues, grid and details
/// (checked in Rekordbox, 2026-12-30), so everything that shouldn't change is sent back as it was.
/// </summary>
public sealed class RekordboxImportFile
{
    public const string UpdateSuffix = " (update these tracks)";

    // Rekordbox's eight track colours, by ColorID, as its XML names them.
    private static readonly string[] Colours =
        { "0xFF007F", "0xFF0000", "0xFFA500", "0xFFFF00", "0x00FF00", "0x25FDE9", "0x0000FF", "0x660099" };

    private readonly Dictionary<string, RekordboxImportTrack> _tracks;

    public RekordboxImportFile(IReadOnlyDictionary<string, RekordboxImportTrack> byPath) =>
        _tracks = byPath.ToDictionary(p => RekordboxLibraryService.NormalizePath(p.Key), p => p.Value, StringComparer.Ordinal);

    /// <summary>The user's setting for sends: hot cues also as memory cues.</summary>
    public bool CopyPadsToMemory { get; init; }

    /// <summary>Set to send a whole folder: its playlists and dividers go in instead of one playlist.</summary>
    public RekordboxListNode? Folder { get; init; }

    /// <summary>The PLAYLISTS element of a folder send.</summary>
    internal static XElement FolderPlaylists(RekordboxListNode folder, Func<SLSKDONET.Models.PlaylistTrack, int> trackId)
    {
        return new XElement("PLAYLISTS", new XElement("NODE", new XAttribute("Type", "0"), new XAttribute("Name", "ROOT"), Node(folder)));

        XElement Node(RekordboxListNode n) => n.Kind == RekordboxListKind.Folder
            ? new XElement("NODE", new XAttribute("Type", "0"), new XAttribute("Name", n.Name), new XAttribute("Count", n.Nodes.Count), n.Nodes.Select(Node))
            : new XElement("NODE", new XAttribute("Name", n.Name), new XAttribute("Type", "1"), new XAttribute("KeyType", "0"),
                new XAttribute("Entries", n.Tracks.Count), n.Tracks.Select(t => new XElement("TRACK", new XAttribute("Key", trackId(t)))));
    }

    /// <summary>Turns ORBIT's TRACK element into what Rekordbox should end up with.</summary>
    public void Adjust(XElement track, string? path)
    {
        RoundWholeTempo(track);
        if (path == null || !_tracks.TryGetValue(RekordboxLibraryService.NormalizePath(path), out var plan) || plan.Known is not { } known) return;

        void Text(string name, string? value) => track.SetAttributeValue(name, value ?? "");
        void Number(string name, long value) => track.SetAttributeValue(name, value);
        Text("Name", known.Title); Text("Artist", known.Artist); Text("Album", known.Album); Text("Genre", known.Genre);
        Text("Tonality", known.Key); Text("Label", known.Label); Text("Remixer", known.Remixer); Text("Composer", known.Composer);
        Text("Comments", known.Comment);
        Number("Rating", Math.Clamp(known.Rating, 0, 5) * 51); Number("Year", known.Year); Number("TrackNumber", known.TrackNo);
        Number("DiscNumber", known.DiscNo); Number("PlayCount", known.PlayCount);
        if (!string.IsNullOrWhiteSpace(known.Added)) Text("DateAdded", known.Added);
        track.SetAttributeValue("BitRate", known.BitRate > 0 ? known.BitRate : null);
        track.SetAttributeValue("SampleRate", known.SampleRate > 0 ? known.SampleRate : null);
        track.SetAttributeValue("Colour", known.Color is >= 1 and <= 8 ? Colours[known.Color - 1] : null);

        if (plan.Grid is { Count: > 0 } grid)
        {
            track.Elements("TEMPO").Remove();
            track.AddFirst(Tempos(grid));
            track.SetAttributeValue("AverageBpm", (known.Bpm / 100.0).ToString("F2", CultureInfo.InvariantCulture));
        }
        if (plan.Cues is { } cues)
        {
            track.Elements("POSITION_MARK").Remove();
            track.Add(cues.OrderBy(c => c.InMsec).Select(Mark));
        }
    }

    /// <summary>Adds the list of tracks to import again, next to the playlist. Nothing to update: no list.</summary>
    internal void AddUpdateList(XElement playlists, string playlistName, IEnumerable<(string? Path, int TrackId)> tracks)
    {
        var ids = tracks.Where(t => t.Path != null && _tracks.TryGetValue(RekordboxLibraryService.NormalizePath(t.Path), out var p) && p.Update)
            .Select(t => t.TrackId).ToList();
        if (ids.Count == 0 || (Folder == null && ids.Count == _tracks.Count)) return; // every track: the playlist itself is the list
        playlists.Element("NODE")!.Add(new XElement("NODE",
            new XAttribute("Name", playlistName + UpdateSuffix), new XAttribute("Type", "1"), new XAttribute("KeyType", "0"),
            new XAttribute("Entries", ids.Count), ids.Select(id => new XElement("TRACK", new XAttribute("Key", id)))));
    }

    /// <summary>One TEMPO wherever Rekordbox's own tempo changes.</summary>
    private static IEnumerable<XElement> Tempos(IReadOnlyList<RekordboxBeat> grid)
    {
        double bpm = -1;
        foreach (var beat in grid)
        {
            if (Math.Abs(beat.Bpm - bpm) < 0.005) continue;
            bpm = beat.Bpm;
            yield return new XElement("TEMPO", new XAttribute("Inizio", F3(beat.TimeSeconds)), new XAttribute("Bpm", bpm.ToString("F2", CultureInfo.InvariantCulture)),
                new XAttribute("Metro", "4/4"), new XAttribute("Battito", beat.BeatInBar));
        }
    }

    private static XElement Mark(RekordboxDbCue cue)
    {
        var hex = (RekordboxCueColors.HexForIndex(cue.ColorTableIndex) ?? (cue.Slot >= 0 ? RekordboxCueColors.DefaultHotCueHex : "#FF0000")).TrimStart('#');
        var mark = new XElement("POSITION_MARK", new XAttribute("Name", cue.Comment ?? ""), new XAttribute("Type", cue.IsLoop ? 4 : 0),
            new XAttribute("Start", F3(cue.InMsec / 1000.0)));
        if (cue.IsLoop) mark.Add(new XAttribute("End", F3(cue.OutMsec / 1000.0)));
        mark.Add(new XAttribute("Num", cue.Slot));
        for (int i = 0; i < 3; i++) mark.Add(new XAttribute(new[] { "Red", "Green", "Blue" }[i], Convert.ToInt32(hex.Substring(i * 2, 2), 16)));
        return mark;
    }

    /// <summary>173.99 is 174: the fit lands a hundredth beside a whole tempo, and Rekordbox would show it.</summary>
    private static void RoundWholeTempo(XElement track)
    {
        var tempos = track.Elements("TEMPO").ToList();
        if (tempos.Count != 1 || (double?)tempos[0].Attribute("Bpm") is not { } bpm) return;
        double whole = Math.Round(bpm);
        if (bpm == whole || Math.Abs(bpm - whole) > 0.0101) return;
        tempos[0].SetAttributeValue("Bpm", whole.ToString("F2", CultureInfo.InvariantCulture));
        track.SetAttributeValue("AverageBpm", whole.ToString("F2", CultureInfo.InvariantCulture));
    }

    private static string F3(double seconds) => seconds.ToString("F3", CultureInfo.InvariantCulture);
}

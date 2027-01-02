using System;
using System.Linq;

namespace SLSKDONET.Services.Export;

/// <summary>How a Rekordbox XML gets into Rekordbox. One text, so every export says the same.</summary>
public static class RekordboxImportHelp
{
    /// <summary>For a notification.</summary>
    public const string Short =
        "In Rekordbox: pick this file under Preferences → Advanced → Database → Imported Library, then right-click the playlist in the rekordbox xml tree → Import Playlist.";

    /// <summary>
    /// The full steps, as followed in Rekordbox on 2026-12-30: importing a track it already had replaced its
    /// cues and beat grid. Importing only the playlist is reported not to do that.
    /// </summary>
    public static string Steps(string xmlPath) => string.Join(Environment.NewLine,
        "1. Preferences → View: turn on \"rekordbox xml\" in the tree.",
        "2. Preferences → Advanced → Database → Imported Library: press Browse and choose this file:",
        $"    {xmlPath}",
        "3. In the tree on the left, press the reload arrow next to rekordbox xml and open Playlists.",
        "4. Right-click the playlist → Import Playlist.",
        "5. For tracks Rekordbox already had: open the playlist there, select all tracks, right-click → Import To Collection. This replaces their cues, beat grid and other details. Without it they keep their old ones.");

    /// <summary>For a file with a whole folder in it.</summary>
    public static string FolderSteps(string xmlPath, string folder, string? updateList) => string.Join(Environment.NewLine, new[]
    {
        "1. Preferences → View: turn on \"rekordbox xml\" in the tree.",
        "2. Preferences → Advanced → Database → Imported Library: press Browse and choose this file:",
        $"    {xmlPath}",
        "3. In the tree on the left, press the reload arrow next to rekordbox xml and open Playlists.",
        $"4. Right-click the folder \"{folder}\" and import it.",
        updateList == null ? null : $"5. For tracks Rekordbox already had: open \"{updateList}\", select all tracks, right-click → Import To Collection. This replaces their cues, beat grid and other details.",
    }.Where(s => s != null));

    /// <summary>For a file whose list only updates tracks Rekordbox already has.</summary>
    public static string TrackSteps(string xmlPath, string listName) => string.Join(Environment.NewLine,
        "1. Preferences → View: turn on \"rekordbox xml\" in the tree.",
        "2. Preferences → Advanced → Database → Imported Library: press Browse and choose this file:",
        $"    {xmlPath}",
        "3. In the tree on the left, press the reload arrow next to rekordbox xml and open Playlists.",
        $"4. Open \"{listName}\", select all tracks, right-click → Import To Collection. This replaces their cues and beat grid.");
}

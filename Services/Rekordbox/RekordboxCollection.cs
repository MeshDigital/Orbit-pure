using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SLSKDONET.Services.Rekordbox;

/// <summary>One track as Rekordbox's collection has it, with the details an import would otherwise overwrite.</summary>
public sealed record RekordboxCollectionTrack(
    string Id, string Path, string? Title, string? Artist, string? Album, string? Genre, string? Key, string? Label,
    string? Remixer, string? Composer, string? Comment, string? Added, string? Analysis,
    int Bpm, int Rating, int Color, int Year, int TrackNo, int DiscNo, int PlayCount, int BitRate, int SampleRate, int Length, long Size);

/// <param name="Folder">The name of the folder it is in; null at the top level.</param>
public sealed record RekordboxPlaylist(string Id, string? Name, IReadOnlyList<string> Tracks, string? Folder = null);

public sealed record RekordboxCollectionResult(bool Success, string Message, RekordboxCollection Collection)
{
    public static RekordboxCollectionResult Fail(string message) => new(false, message, RekordboxCollection.Empty);
}

/// <summary>Rekordbox's collection and playlists, as read once for a send.</summary>
public sealed class RekordboxCollection
{
    public static readonly RekordboxCollection Empty = new(Array.Empty<RekordboxCollectionTrack>(), Array.Empty<RekordboxPlaylist>(), null);

    private readonly Dictionary<string, RekordboxCollectionTrack?> _byPath = new(StringComparer.Ordinal);
    private readonly string? _shareFolder;

    public RekordboxCollection(IReadOnlyList<RekordboxCollectionTrack> tracks, IReadOnlyList<RekordboxPlaylist> playlists, string? databasePath)
    {
        (Tracks, Playlists) = (tracks, playlists);
        _shareFolder = databasePath == null ? null : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(databasePath) ?? "", "share");
        foreach (var t in tracks)
        {
            var key = RekordboxLibraryService.NormalizePath(t.Path);
            _byPath[key] = _byPath.ContainsKey(key) ? null : t; // one file twice in the collection: null = ambiguous
        }
    }

    public IReadOnlyList<RekordboxCollectionTrack> Tracks { get; }
    public IReadOnlyList<RekordboxPlaylist> Playlists { get; }

    public RekordboxCollectionTrack? Find(string path) => _byPath.GetValueOrDefault(RekordboxLibraryService.NormalizePath(path));

    /// <summary>The file is in the collection more than once, so nothing says which entry to change.</summary>
    public bool IsAmbiguous(string path) => _byPath.TryGetValue(RekordboxLibraryService.NormalizePath(path), out var t) && t is null;

    /// <summary>The beat grid of Rekordbox's own analysis of this track; empty when it hasn't been analysed.</summary>
    public IReadOnlyList<RekordboxBeat> ReadGrid(RekordboxCollectionTrack track)
    {
        if (_shareFolder == null || string.IsNullOrWhiteSpace(track.Analysis)) return Array.Empty<RekordboxBeat>();
        var file = System.IO.Path.Combine(_shareFolder, track.Analysis.TrimStart('/').Replace('/', System.IO.Path.DirectorySeparatorChar));
        if (!File.Exists(file)) return Array.Empty<RekordboxBeat>();
        return RekordboxAnlzParser.TryParse(File.ReadAllBytes(file))?.BeatGrid ?? Array.Empty<RekordboxBeat>();
    }

    internal static RekordboxCollection Parse(string json, string? databasePath)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        using var doc = JsonDocument.Parse(json);
        return new RekordboxCollection(
            doc.RootElement.GetProperty("tracks").Deserialize<List<RekordboxCollectionTrack>>(options)!,
            doc.RootElement.GetProperty("playlists").Deserialize<List<RekordboxPlaylist>>(options)!, databasePath);
    }
}

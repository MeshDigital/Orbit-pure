using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;
using SLSKDONET.Services.Export;
using SLSKDONET.Services.Library;
using SLSKDONET.Utils;

namespace SLSKDONET.Services.Vault;

/// <summary>A playlist to copy, with its tracks in playlist order.</summary>
public sealed record DriveCopyPlaylist(Guid Id, string Title, IReadOnlyList<PlaylistTrack> Tracks, Guid? FolderId = null);

/// <summary>What copying the chosen playlists to a drive would do, before anything is written.</summary>
public sealed record DriveCopyPlan(int Playlists, int Tracks, int NotDownloaded, int ToCopy, long BytesToCopy, long BytesOnDrive, long? FreeBytes)
{
    public bool Fits => FreeBytes is not long free || BytesToCopy <= free;
}

/// <summary>What a copy did.</summary>
public sealed record DriveCopyResult(int Playlists, int Copied, int AlreadyThere, int NotDownloaded, IReadOnlyList<string> Failed, string? RekordboxProblem,
    IReadOnlyList<string>? PlaylistFilesFailed = null)
{
    public bool IsHealthy => Failed.Count == 0 && RekordboxProblem == null && PlaylistFilesFailed is not { Count: > 0 };

    public string Summary =>
        $"Copied {Songs(Copied)} in {CountFormat.N(Playlists)} playlist" + (Playlists == 1 ? "" : "s")
        + (AlreadyThere > 0 ? $", {CountFormat.N(AlreadyThere)} already on the drive" : "")
        + (NotDownloaded > 0 ? $". {Songs(NotDownloaded)} not downloaded yet, so not copied" : "")
        + (Failed.Count > 0 ? $". Couldn't copy {Songs(Failed.Count)} (see the log): {string.Join(", ", Failed.Take(3))}{(Failed.Count > 3 ? ", …" : "")}" : "")
        + (PlaylistFilesFailed is { Count: > 0 } pf ? $". Couldn't write the playlist file of {string.Join(", ", pf)} (see the log)" : "")
        + (RekordboxProblem != null ? $". The Rekordbox file wasn't written: {RekordboxProblem}" : "")
        + ".";

    private static string Songs(int n) => n == 1 ? "1 song" : $"{CountFormat.N(n)} songs";
}

/// <summary>
/// "Selected playlists" on the Backup page (#727): copies chosen playlists to a USB stick, SSD, phone
/// or MP3 player, for playing as a DJ, taking music to friends or listening on the go. The other
/// choice, "Everything", is the Vault backup.
/// <para>
/// On the drive: <c>OrbitAudio/&lt;Playlist&gt;/Artist - Title [id].ext</c> (the same names the
/// playlist USB export uses, so a drive exported before is reused, not filled twice) and a
/// <c>&lt;Playlist&gt;.m3u8</c> in each playlist folder that names its songs by file name only, so it
/// plays on a phone, an MP3 player or another computer. Optionally <c>PIONEER/rekordbox.xml</c> for
/// DJ use. <c>orbit-copy.json</c> at the top remembers which playlists went on the drive, so the next
/// copy to it starts with them ticked. Running it again copies only what is new or changed; nothing
/// already on the drive is deleted.
/// </para>
/// </summary>
public sealed class DriveCopyService
{
    public const string MusicFolder = "OrbitAudio";
    public const string RememberFile = "orbit-copy.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    // What this OS forbids plus what FAT/exFAT forbid: a USB stick or phone card is FAT on every OS.
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars().Concat(@"<>:""/\|?*").Distinct().ToArray();

    private readonly ILibraryService _library;
    private readonly PlaylistExportService? _export;
    private readonly ILogger<DriveCopyService> _logger;

    public DriveCopyService(ILibraryService library, ILogger<DriveCopyService> logger, PlaylistExportService? export = null)
    {
        _library = library;
        _logger = logger;
        _export = export;
    }

    /// <summary>The playlists that can be copied: the user's, not deleted, not smart (those have no fixed tracks).</summary>
    public async Task<IReadOnlyList<PlaylistJob>> ListPlaylistsAsync()
    {
        var all = await _library.LoadAllPlaylistJobsAsync().ConfigureAwait(false);
        return all.Where(p => !p.IsDeleted && !p.IsSmartPlaylist)
            .OrderBy(p => p.SourceTitle, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>A playlist's tracks in playlist order.</summary>
    public async Task<DriveCopyPlaylist> LoadAsync(PlaylistJob playlist)
    {
        var tracks = await _library.LoadPlaylistTracksAsync(playlist.Id).ConfigureAwait(false);
        return new DriveCopyPlaylist(playlist.Id, playlist.SourceTitle, tracks.OrderBy(t => t.SortOrder).ToList(), playlist.FolderId);
    }

    /// <summary>Why a folder can't take a copy, or null when it can.</summary>
    public static string? CheckDestination(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathFullyQualified(destination))
            return "Choose a drive or folder.";
        for (var dir = new DirectoryInfo(Path.GetFullPath(destination)); dir != null; dir = dir.Parent)
            if (VaultService.IsVault(dir.FullName))
                return "That folder is inside your backup (the ORBIT Vault). Choose another drive or folder, so the copy can't be mistaken for the backup.";
        return null;
    }

    /// <summary>
    /// Which folder each playlist gets on this drive. Two playlists may have one name; they must not share a
    /// folder, because the second would overwrite the first one's song list. The first keeps the plain name
    /// (so a drive made before is reused), the next gets "Name (2)". The drive remembers who has which, so
    /// copying only one of them later doesn't take over the other's folder.
    /// </summary>
    internal static IReadOnlyDictionary<Guid, string> AssignFolders(string destination, IReadOnlyList<DriveCopyPlaylist> playlists)
    {
        var remembered = ReadRemembered(destination).Folders
            .Where(kv => Directory.Exists(PlaylistFolder(destination, kv.Value))) // a folder the user deleted frees its name
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var folders = new Dictionary<Guid, string>();
        foreach (var p in playlists)
            if (remembered.TryGetValue(p.Id, out var mine) && IsNamed(mine, SafeName(p.Title))) folders[p.Id] = mine;
        var taken = remembered.Where(kv => playlists.All(p => p.Id != kv.Key)).Select(kv => kv.Value).Concat(folders.Values)
            .Select(NameOnDrive).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in playlists)
        {
            if (folders.ContainsKey(p.Id)) continue;
            var plain = SafeName(p.Title);
            var name = plain;
            for (int n = 2; !taken.Add(NameOnDrive(name)); n++) name = $"{plain} ({n})";
            folders[p.Id] = name;
        }
        return folders;

        // The playlist may have been renamed since: then it gets a folder with its new name.
        static bool IsNamed(string folder, string plain) => folder.Equals(plain, StringComparison.OrdinalIgnoreCase)
            || (folder.StartsWith(plain + " (", StringComparison.OrdinalIgnoreCase) && folder.EndsWith(')')
                && int.TryParse(folder.AsSpan(plain.Length + 2, folder.Length - plain.Length - 3), NumberStyles.None, CultureInfo.InvariantCulture, out _));

        // Windows and FAT drop dots and spaces at the end of a folder name.
        static string NameOnDrive(string name) => name.TrimEnd('.', ' ');
    }

    /// <summary>The folder a playlist's songs go in. Named like the playlist USB export's folders.</summary>
    internal static string PlaylistFolder(string destination, string title) =>
        Path.Combine(destination, MusicFolder, SafeName(title));

    internal static string PlaylistFile(string destination, string title) =>
        Path.Combine(PlaylistFolder(destination, title), SafeName(title) + ".m3u8");

    internal static string TrackPath(string destination, string title, PlaylistTrack track) =>
        UsbExportOrchestrator.BuildDeterministicDestPath(PlaylistFolder(destination, title), track);

    /// <summary>The cleaning <see cref="UsbExportOrchestrator"/> gives folder names on Windows (so a drive it
    /// exported to is reused), and the same on macOS/Linux because the drive is FAT/exFAT there too.</summary>
    private static string SafeName(string name)
    {
        var s = string.Concat(name.Select(c => InvalidChars.Contains(c) ? '_' : c)).Trim();
        return s.Length == 0 ? "Playlist" : s;
    }

    private static bool HasFile(PlaylistTrack t) => !string.IsNullOrEmpty(t.ResolvedFilePath) && File.Exists(t.ResolvedFilePath);

    /// <summary>A copy is current when it has the same size and was copied from this version of the file
    /// (copies keep the file's date; FAT rounds dates to 2 s).</summary>
    private static bool IsCurrent(FileInfo source, string target)
    {
        var existing = new FileInfo(target);
        return existing.Exists && existing.Length == source.Length && existing.LastWriteTimeUtc.AddSeconds(2) >= source.LastWriteTimeUtc;
    }

    /// <summary>Reads only: what would be copied, how big it is and whether it fits.</summary>
    public static DriveCopyPlan Plan(string destination, IReadOnlyList<DriveCopyPlaylist> playlists)
    {
        int tracks = 0, notDownloaded = 0, toCopy = 0;
        long bytesToCopy = 0, bytesOnDrive = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = AssignFolders(destination, playlists);
        foreach (var playlist in playlists)
        {
            foreach (var track in playlist.Tracks)
            {
                tracks++;
                if (!HasFile(track)) { notDownloaded++; continue; }
                var target = TrackPath(destination, folders[playlist.Id], track);
                if (!seen.Add(target)) continue; // the same song twice in one playlist goes on the drive once
                var source = new FileInfo(track.ResolvedFilePath);
                bytesOnDrive += source.Length;
                if (IsCurrent(source, target)) continue;
                toCopy++;
                bytesToCopy += source.Length;
            }
        }
        return new DriveCopyPlan(playlists.Count, tracks, notDownloaded, toCopy, bytesToCopy, bytesOnDrive,
            Directory.Exists(destination) || Directory.Exists(Path.GetPathRoot(Path.GetFullPath(destination))) ? VaultService.FreeBytes(destination) : null);
    }

    /// <summary>
    /// Copies the playlists' songs that are missing or changed on the drive, writes each playlist's
    /// .m3u8 (and, when asked, the Rekordbox file), and remembers the playlists on the drive. One song
    /// that fails doesn't stop the rest. Cancelling keeps what was copied.
    /// </summary>
    public async Task<DriveCopyResult> CopyAsync(string destination, IReadOnlyList<DriveCopyPlaylist> playlists, bool rekordboxFile,
        IProgress<VaultProgress>? progress = null, CancellationToken ct = default)
    {
        if (CheckDestination(destination) is { } problem) throw new InvalidOperationException(problem);
        var plan = Plan(destination, playlists);
        if (!plan.Fits)
            throw new IOException($"Not enough space on the drive: {NumFormat.Size(plan.BytesToCopy)} needed, {NumFormat.Size(plan.FreeBytes ?? 0)} free. Nothing was copied.");

        var folders = AssignFolders(destination, playlists);
        int copied = 0, alreadyThere = 0, notDownloaded = 0, done = 0;
        var failed = new List<string>();
        var playlistFilesFailed = new List<string>();
        var pathMap = new Dictionary<Guid, Dictionary<string, string>>();

        // Saved before copying, so a copy stopped halfway still knows whose folder is whose.
        Remember(destination, LoadRemembered(destination), folders);
        await Task.Run(() =>
        {
            foreach (var playlist in playlists)
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                pathMap[playlist.Id] = map;
                foreach (var track in playlist.Tracks)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!HasFile(track)) { notDownloaded++; continue; }
                    var target = TrackPath(destination, folders[playlist.Id], track);
                    if (map.ContainsKey(track.ResolvedFilePath)) continue;
                    var source = new FileInfo(track.ResolvedFilePath);
                    if (IsCurrent(source, target))
                    {
                        alreadyThere++;
                        map[track.ResolvedFilePath] = target;
                        continue;
                    }

                    progress?.Report(new VaultProgress("Copying to the drive", done++, plan.ToCopy, target));
                    var part = target + ".part";
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(source.FullName, part, overwrite: true); // keeps the file's date, which IsCurrent relies on
                        File.Move(part, target, overwrite: true);
                        copied++;
                        map[track.ResolvedFilePath] = target;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogError(ex, "Copy to drive: {Source} → {Target} failed", source.FullName, target);
                        failed.Add($"{track.Artist} - {track.Title}");
                        TryDelete(part);
                    }
                }

                try
                {
                    WritePlaylistFile(destination, playlist, map, folders[playlist.Id]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "Copy to drive: writing the playlist file of {Playlist} failed", playlist.Title);
                    playlistFilesFailed.Add(playlist.Title);
                }
            }
        }, ct).ConfigureAwait(false);

        string? rekordboxProblem = null;
        if (rekordboxFile)
            rekordboxProblem = await WriteRekordboxAsync(destination, playlists, pathMap, folders).ConfigureAwait(false);

        Remember(destination, playlists.Select(p => p.Id), folders);
        var result = new DriveCopyResult(playlists.Count, copied, alreadyThere, notDownloaded, failed, rekordboxProblem, playlistFilesFailed);
        _logger.LogInformation("Copy to drive {Destination}: {Summary}", destination, result.Summary);
        return result;
    }

    /// <summary>
    /// The playlist's .m3u8, songs in playlist order, each by file name only (it sits next to them), so
    /// it works wherever the drive is plugged in. Written to a temp file first, then swapped in.
    /// </summary>
    internal static void WritePlaylistFile(string destination, DriveCopyPlaylist playlist, IReadOnlyDictionary<string, string> copies, string? folder = null)
    {
        var lines = new StringBuilder();
        lines.Append("#EXTM3U\n");
        lines.Append("#PLAYLIST:").Append(playlist.Title).Append('\n');
        foreach (var track in playlist.Tracks)
        {
            if (string.IsNullOrEmpty(track.ResolvedFilePath) || !copies.TryGetValue(track.ResolvedFilePath, out var copy)) continue;
            int seconds = Math.Max(0, (track.CanonicalDuration ?? 0) / 1000);
            lines.Append("#EXTINF:").Append(seconds.ToString(CultureInfo.InvariantCulture)).Append(',')
                 .Append(track.Artist).Append(" - ").Append(track.Title).Append('\n');
            lines.Append(Path.GetFileName(copy)).Append('\n');
        }

        var path = PlaylistFile(destination, folder ?? playlist.Title);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".part";
        File.WriteAllText(temp, lines.ToString(), Utf8NoBom);
        File.Move(temp, path, overwrite: true);
    }

    private async Task<string?> WriteRekordboxAsync(string destination, IReadOnlyList<DriveCopyPlaylist> playlists, Dictionary<Guid, Dictionary<string, string>> pathMap,
        IReadOnlyDictionary<Guid, string> folders)
    {
        if (_export == null) return "the Rekordbox export isn't available.";
        var xml = Path.Combine(destination, "PIONEER", "rekordbox.xml");
        var problems = new List<string>();
        foreach (var playlist in playlists)
        {
            var map = pathMap[playlist.Id];
            var onDrive = playlist.Tracks.Where(t => !string.IsNullOrEmpty(t.ResolvedFilePath) && map.ContainsKey(t.ResolvedFilePath)).ToList();
            if (onDrive.Count == 0) continue;
            // Playlists merge into the file by name, so a second "House" is "House (2)" there as well.
            var name = folders[playlist.Id].Length > SafeName(playlist.Title).Length
                ? playlist.Title + folders[playlist.Id][SafeName(playlist.Title).Length..]
                : playlist.Title;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(xml)!);
                await _export.ExportToRekordboxXmlAsync(name, onDrive, xml, map, playlist.FolderId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Copy to drive: writing {Playlist} to {Xml} failed", playlist.Title, xml);
                problems.Add($"{playlist.Title} ({ex.Message})");
            }
        }
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    private sealed class Remembered
    {
        public int FormatVersion { get; set; } = 1;
        public List<Guid> Playlists { get; set; } = new();
        /// <summary>The folder every playlist ever copied to this drive has there.</summary>
        public Dictionary<Guid, string> Folders { get; set; } = new();
        public DateTime UpdatedUtc { get; set; }
    }

    /// <summary>The playlists the last copy to this drive took, so the next copy starts with them ticked.</summary>
    public static IReadOnlyList<Guid> LoadRemembered(string destination) => ReadRemembered(destination).Playlists;

    private static Remembered ReadRemembered(string destination)
    {
        var path = Path.Combine(destination, RememberFile);
        try
        {
            if (!File.Exists(path)) return new Remembered();
            var r = JsonSerializer.Deserialize<Remembered>(File.ReadAllText(path)) ?? new Remembered();
            r.Playlists ??= new();
            r.Folders ??= new();
            return r;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Serilog.Log.Warning(ex, "Copy to drive: couldn't read {Path}", path);
            return new Remembered();
        }
    }

    private void Remember(string destination, IEnumerable<Guid> playlists, IReadOnlyDictionary<Guid, string> folders)
    {
        var all = ReadRemembered(destination).Folders;
        foreach (var (id, folder) in folders) all[id] = folder;
        var path = Path.Combine(destination, RememberFile);
        try
        {
            var json = JsonSerializer.Serialize(new Remembered { Playlists = playlists.ToList(), Folders = all, UpdatedUtc = DateTime.UtcNow },
                new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(destination);
            File.WriteAllText(path + ".part", json, Utf8NoBom);
            File.Move(path + ".part", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The copy itself worked; only next time's pre-ticked playlists are lost.
            _logger.LogWarning(ex, "Copy to drive: couldn't save which playlists went to {Path}", path);
        }
    }

    private void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Copy to drive: couldn't remove the unfinished copy {Path}", path);
        }
    }
}

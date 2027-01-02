using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Library;
using SLSKDONET.Services.Library.Rekordbox;

namespace SLSKDONET.Services.Export;

public enum ExportMode { XmlOnly, FilesAndXml }

/// <summary>
/// What copying a selection to a drive did. <see cref="Problem"/> is set when nothing was copied at all, and says why.
/// </summary>
public sealed record MusicCopyResult(int Copied, int AlreadyThere, int Missing, IReadOnlyList<string> Failed, string? Problem = null);

public record ExportProgress(int Total, int Copied, int Skipped, string CurrentFile, bool IsComplete);

/// <summary>
/// Orchestrates playlist export to USB/folder:
///   Phase A — copy audio files to destination
///   Phase B — write Rekordbox XML with destination paths
///
/// The XML is written to {dest}/PIONEER/rekordbox.xml — matching where Rekordbox itself places
/// device-exported metadata, so it's easy to find, but this is NOT a CDJ-native database. CDJ
/// hardware reads Pioneer's own binary PDB+ANLZ device library (written only by Rekordbox
/// desktop's own "Export to Device" feature) — it does not parse XML directly, and writing that
/// binary format is a deliberate non-goal here (see DOCS/REKORDBOX_EXPORT_ARCHITECTURE.md — an
/// encrypted, reverse-engineered format with no .NET precedent). The real, required workflow is:
/// this export → open Rekordbox desktop → Preferences → Advanced → rekordbox xml → import this
/// file → then use Rekordbox's own device-export feature to actually prepare a CDJ-ready USB. A
/// drive containing only what this class writes will not play on a CDJ if plugged in directly.
/// </summary>
public sealed class UsbExportOrchestrator
{
    private readonly PlaylistExportService _exportService;
    private readonly IFileWriteService _fileWriteService;
    private readonly ILogger<UsbExportOrchestrator> _logger;

    public UsbExportOrchestrator(
        PlaylistExportService exportService,
        IFileWriteService fileWriteService,
        ILogger<UsbExportOrchestrator> logger)
    {
        _exportService = exportService;
        _fileWriteService = fileWriteService;
        _logger = logger;
    }

    /// <param name="playlistName">Human-readable playlist name used in the XML and folder.</param>
    /// <param name="tracks">Tracks to export (resolved paths may be empty for undownloaded tracks).</param>
    /// <param name="destinationRoot">
    ///   FilesAndXml mode → root of USB/folder (e.g. D:\ or /Volumes/USB1).
    ///   XmlOnly mode → full target XML file path.
    /// </param>
    /// <returns>
    /// The tracks that were left out (not downloaded, file gone or unreadable), one line each, for the caller to show.
    /// The rest of the playlist is exported in order. Throws when not one track is usable.
    /// </returns>
    public async Task<IReadOnlyList<string>> ExportAsync(
        string playlistName,
        IReadOnlyList<PlaylistTrack> tracks,
        string destinationRoot,
        ExportMode mode,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default,
        Guid? folderId = null,
        Func<RekordboxExportConflictReport, Task<bool>>? confirmOverwrite = null,
        UsbLayoutMode? layoutMode = null)
    {
        _logger.LogInformation(
            "Starting {Mode} export of '{Playlist}' ({Count} tracks) → {Dest}",
            mode, playlistName, tracks.Count, destinationRoot);

        // Check sources before creating directories or copying anything. The XML writer will
        // validate the effective export paths again (USB destination paths in FilesAndXml mode).
        var scan = await TrackExportPreflight.ScanAsync(tracks, ct);
        if (scan.ValidTracks.Count == 0 && scan.Problems.Count > 0)
            throw new TrackExportValidationException(scan.Problems);
        foreach (var problem in scan.Problems)
            _logger.LogWarning("Left out of the export of '{Playlist}': {Problem}", playlistName, problem);
        tracks = scan.ValidTracks;

        if (mode == ExportMode.FilesAndXml)
            await ExportFilesAndXmlAsync(playlistName, tracks, destinationRoot, progress, ct, folderId, confirmOverwrite, layoutMode);
        else
            await ExportXmlOnlyAsync(playlistName, tracks, destinationRoot, progress, ct, folderId, confirmOverwrite);
        return scan.Problems;
    }

    // ─── Copy a selection ────────────────────────────────────────────────────

    /// <summary>
    /// Copies the music files of <paramref name="tracks"/> (with the tags and album art inside them) into
    /// <paramref name="folder"/> (#692). Copies that are up to date are skipped, so running it again only adds what's
    /// new or changed. A track's file name carries its id, so it never replaces anything but its own older copy.
    /// </summary>
    public Task<MusicCopyResult> CopyTracksAsync(
        IReadOnlyList<PlaylistTrack> tracks, string folder, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            for (var dir = new DirectoryInfo(Path.GetFullPath(folder)); dir != null; dir = dir.Parent)
                if (Vault.VaultService.IsVault(dir.FullName))
                    return new MusicCopyResult(0, 0, 0, Array.Empty<string>(),
                        "That folder belongs to an ORBIT Backup. Choose another one, so this copy can't be mistaken for your backup.");

            int missing = 0, alreadyThere = 0, copied = 0;
            var toCopy = new Dictionary<string, (PlaylistTrack Track, FileInfo Source)>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var track in tracks)
            {
                if (string.IsNullOrEmpty(track.ResolvedFilePath) || !File.Exists(track.ResolvedFilePath)) { missing++; continue; }
                var source = new FileInfo(track.ResolvedFilePath);
                var target = CopyDestPath(folder, track);
                if (!seen.Add(target)) continue; // the same track, selected from two playlists
                var existing = new FileInfo(target);
                if (existing.Exists && existing.Length == source.Length && existing.LastWriteTimeUtc.AddSeconds(2) >= source.LastWriteTimeUtc) // FAT rounds to 2 s
                    alreadyThere++;
                else
                    toCopy[target] = (track, source);
            }

            long needed = toCopy.Values.Sum(t => t.Source.Length);
            if (Vault.VaultService.FreeBytes(folder) is { } free && free < needed)
                return new MusicCopyResult(0, alreadyThere, missing, Array.Empty<string>(),
                    $"Not enough space: {UsbExportPlanner.FormatBytes(needed)} needed, {UsbExportPlanner.FormatBytes(free)} free. Nothing was copied.");

            var failed = new List<string>();
            foreach (var (target, (track, source)) in toCopy)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((copied + failed.Count, toCopy.Count));
                var part = target + ".part";
                try
                {
                    File.Copy(source.FullName, part, overwrite: true); // keeps the file's date, which the check above relies on
                    File.Move(part, target, overwrite: true);
                    copied++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "Couldn't copy {Source} to {Target}", source.FullName, target);
                    failed.Add($"{track.Artist} - {track.Title}");
                    try { File.Delete(part); }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(cleanup, "Couldn't remove the unfinished copy {Part}", part);
                    }
                }
            }
            _logger.LogInformation("Copied {Copied} tracks to {Folder}: {There} already there, {Missing} without a file, {Failed} failed",
                copied, folder, alreadyThere, missing, failed.Count);
            return new MusicCopyResult(copied, alreadyThere, missing, failed);
        }, ct);

    /// <summary>"Artist - Title [id].ext", the same name on every copy of the same track.</summary>
    internal static string CopyDestPath(string folder, PlaylistTrack track)
    {
        var id = string.IsNullOrEmpty(track.TrackUniqueHash) ? track.ResolvedFilePath : track.TrackUniqueHash;
        var shortId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)))[..8].ToLowerInvariant();
        return Path.Combine(folder, $"{UsbExportLayout.SafeFolder($"{track.Artist} - {track.Title}")} [{shortId}]{Path.GetExtension(track.ResolvedFilePath)}");
    }

    // ─── FilesAndXml ─────────────────────────────────────────────────────────

    private async Task ExportFilesAndXmlAsync(
        string playlistName,
        IReadOnlyList<PlaylistTrack> tracks,
        string usbRoot,
        IProgress<ExportProgress>? progress,
        CancellationToken ct,
        Guid? folderId = null,
        Func<RekordboxExportConflictReport, Task<bool>>? confirmOverwrite = null,
        UsbLayoutMode? layoutMode = null)
    {
        string audioDir = layoutMode is null
            ? Path.Combine(usbRoot, "OrbitAudio", Sanitize(playlistName))
            : usbRoot; // layout folders hang directly off the USB root
        Directory.CreateDirectory(audioDir);

        // Pre-flight: estimate total size vs. free space so a large export warns up front instead
        // of failing silently partway through a long copy with no indication of why. Also detects
        // FAT32 (still required by some older CDJ models) to catch its hard 4GB single-file limit
        // per-track below, rather than letting File-copy fail with an opaque IOException.
        long totalBytes = 0;
        foreach (var t in tracks)
        {
            if (string.IsNullOrEmpty(t.ResolvedFilePath) || !File.Exists(t.ResolvedFilePath)) continue;
            try { totalBytes += new FileInfo(t.ResolvedFilePath).Length; } catch { /* intentional: size estimate is optional; exact bytes are counted during copy */ }
        }
        string driveFormat = "";
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(usbRoot)) ?? usbRoot);
            driveFormat = drive.DriveFormat;
            if (drive.AvailableFreeSpace < totalBytes)
            {
                _logger.LogWarning(
                    "Export destination may not have enough free space: need ~{NeedMb}MB, {FreeMb}MB available on {Root}.",
                    totalBytes / 1024 / 1024, drive.AvailableFreeSpace / 1024 / 1024, usbRoot);
                progress?.Report(new(tracks.Count, 0, 0,
                    $"Warning: ~{totalBytes / 1024 / 1024}MB needed, only {drive.AvailableFreeSpace / 1024 / 1024}MB free", false));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check free space / filesystem type for {Root}", usbRoot);
        }
        bool isFat32 = string.Equals(driveFormat, "FAT32", StringComparison.OrdinalIgnoreCase);
        const long Fat32MaxFileSize = 4_294_967_295L; // 4GiB - 1 byte, FAT32's hard per-file limit

        // Phase A: copy files, building a map from local path → destination path
        var pathMap = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int copied = 0, skipped = 0, reused = 0;

        // Cheap, sequential pre-pass: missing-file/FAT32-oversize skips and the same-size-already-
        // there reuse fast path are all local stat checks (no actual copy I/O), so there's nothing
        // to gain from parallelizing them — only the tracks that genuinely need copying go into
        // toCopy below.
        var toCopy = new List<(PlaylistTrack Track, string DestPath)>();
        foreach (var track in tracks)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(track.ResolvedFilePath) || !File.Exists(track.ResolvedFilePath))
            {
                skipped++;
                progress?.Report(new(tracks.Count, copied, skipped, track.Title ?? "—", false));
                _logger.LogWarning("Skipping track with missing file: {Title}", track.Title);
                continue;
            }

            var sourceInfo = new FileInfo(track.ResolvedFilePath);

            if (isFat32 && sourceInfo.Length > Fat32MaxFileSize)
            {
                skipped++;
                progress?.Report(new(tracks.Count, copied, skipped, track.Title ?? "—", false));
                _logger.LogWarning(
                    "Skipping '{Title}' ({SizeMb}MB) — exceeds FAT32's 4GB file size limit on {Root}. Reformat the drive as exFAT to include it (check your CDJ model's supported filesystems first).",
                    track.Title, sourceInfo.Length / 1024 / 1024, usbRoot);
                continue;
            }

            var destPath = layoutMode is UsbLayoutMode mode
                ? LayoutDestPath(usbRoot, track, mode, playlistName)
                : BuildDeterministicDestPath(audioDir, track);

            // Re-export fast path: a same-size file already at the deterministic destination is
            // treated as already correctly copied — skips re-writing the entire playlist's worth
            // of files (and the USB wear that goes with it) on every re-export after new downloads.
            if (File.Exists(destPath) && new FileInfo(destPath).Length == sourceInfo.Length)
            {
                pathMap[track.ResolvedFilePath] = destPath;
                reused++;
                progress?.Report(new(tracks.Count, copied, skipped, Path.GetFileName(destPath), false));
                continue;
            }

            toCopy.Add((track, destPath));
        }

        // Copy the files that actually need it with bounded parallelism. USB/removable media
        // write throughput is the real bottleneck (SafeWriteService funnels every write through
        // one shared background writer), but each copy's read + crash-journal checkpoint + post-
        // copy verification + atomic rename can now overlap across files instead of one file's
        // entire copy completing before the next one's even starts reading.
        const int MaxConcurrentCopies = 4;
        using var copySemaphore = new SemaphoreSlim(MaxConcurrentCopies);
        var copyTasks = toCopy.Select(async item =>
        {
            await copySemaphore.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new(tracks.Count, copied, skipped, Path.GetFileName(item.DestPath), false));

                var destDir = Path.GetDirectoryName(item.DestPath);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                bool ok = await _fileWriteService.CopyFileAtomicAsync(item.Track.ResolvedFilePath!, item.DestPath, preserveTimestamps: true, ct);
                if (!ok)
                {
                    // CopyFileAtomicAsync already logged the specific cause (disk full, access
                    // denied, verification failure, etc.) — one bad file must not abort the export.
                    Interlocked.Increment(ref skipped);
                    progress?.Report(new(tracks.Count, copied, skipped, item.Track.Title ?? "—", false));
                    _logger.LogWarning("Failed to copy '{Title}' to {Dest} — skipping, see prior log entry for cause.", item.Track.Title, item.DestPath);
                    return;
                }

                pathMap[item.Track.ResolvedFilePath!] = item.DestPath;
                Interlocked.Increment(ref copied);
                _logger.LogDebug("Copied {Src} → {Dest}", item.Track.ResolvedFilePath, item.DestPath);
            }
            finally
            {
                copySemaphore.Release();
            }
        });

        await Task.WhenAll(copyTasks);

        var notCopied = tracks
            .Where(track => !pathMap.ContainsKey(track.ResolvedFilePath ?? ""))
            .Select(track =>
                $"{track.Artist ?? "Unknown Artist"} - {track.Title ?? "Unknown Title"} [{track.ResolvedFilePath}]: no verified USB copy was produced (copy failed or destination filesystem limit).")
            .ToList();
        if (notCopied.Count > 0)
            throw new TrackExportValidationException(notCopied);

        // Phase B: write XML with dest paths instead of local paths
        var pioneerDir = Path.Combine(usbRoot, "PIONEER");
        Directory.CreateDirectory(pioneerDir);
        var xmlPath = Path.Combine(pioneerDir, "rekordbox.xml");

        progress?.Report(new(tracks.Count, copied, skipped, "Writing rekordbox.xml…", false));
        await _exportService.ExportToRekordboxXmlAsync(playlistName, tracks, xmlPath, pathMap, folderId, confirmOverwrite);

        progress?.Report(new(tracks.Count, copied, skipped, "Done", true));
        _logger.LogInformation(
            "FilesAndXml export complete: {Copied} copied, {Reused} already up to date, {Skipped} skipped. XML → {Xml}",
            copied, reused, skipped, xmlPath);
    }

    // ─── XmlOnly ─────────────────────────────────────────────────────────────

    private async Task ExportXmlOnlyAsync(
        string playlistName,
        IReadOnlyList<PlaylistTrack> tracks,
        string xmlFilePath,
        IProgress<ExportProgress>? progress,
        CancellationToken ct,
        Guid? folderId = null,
        Func<RekordboxExportConflictReport, Task<bool>>? confirmOverwrite = null)
    {
        ct.ThrowIfCancellationRequested();
        progress?.Report(new(tracks.Count, 0, 0, "Writing rekordbox.xml…", false));
        await _exportService.ExportToRekordboxXmlAsync(playlistName, tracks, xmlFilePath, folderId: folderId, confirmOverwrite: confirmOverwrite);
        progress?.Report(new(tracks.Count, tracks.Count, 0, "Done", true));
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static readonly char[] _invalidChars = Path.GetInvalidFileNameChars();

    private static string Sanitize(string name) =>
        string.Concat(name.Select(c => _invalidChars.Contains(c) ? '_' : c)).Trim();

    /// <summary>
    /// Deterministic per-track destination filename, stable across repeated exports of the same
    /// playlist — a short suffix from the track's own content hash keeps two same-named tracks
    /// apart without depending on "does a file with this name already exist." A prior version did
    /// depend on that (appending "(2)", "(3)"... to the first available name), which meant every
    /// re-export of the same playlist to the same destination piled a fresh duplicate copy of
    /// every track on top of the previous export's files, since those files already existed —
    /// orphaning the old copies on the drive forever instead of updating them in place.
    /// Internal (not private) so UsbExportOrchestratorTests can verify determinism directly.
    /// </summary>
    internal static string BuildDeterministicDestPath(string audioDir, PlaylistTrack track)
    {
        var ext = Path.GetExtension(track.ResolvedFilePath ?? "");
        var stableSuffix = string.IsNullOrEmpty(track.TrackUniqueHash)
            ? ""
            : " [" + track.TrackUniqueHash.Substring(0, Math.Min(8, track.TrackUniqueHash.Length)) + "]";
        var safeName = Sanitize($"{track.Artist} - {track.Title}{stableSuffix}") + ext;
        return Path.Combine(audioDir, safeName);
    }

    /// <summary>LF7 (#349): destination path under a folder layout (By Key / BPM / Genre / Playlist).</summary>
    internal static string LayoutDestPath(string usbRoot, PlaylistTrack track, UsbLayoutMode mode, string playlistName)
    {
        var folder = UsbExportLayout.GetFolder(
            new SLSKDONET.Models.Track
            {
                MusicalKey = track.MusicalKey,
                BPM = track.BPM,
                Genres = track.Genres,
                Filename = track.ResolvedFilePath,
                Title = track.Title,
                Artist = track.Artist,
            },
            mode,
            playlistName);

        var ext = Path.GetExtension(track.ResolvedFilePath ?? "");
        var stableSuffix = string.IsNullOrEmpty(track.TrackUniqueHash)
            ? ""
            : " [" + track.TrackUniqueHash.Substring(0, Math.Min(8, track.TrackUniqueHash.Length)) + "]";
        var safeName = UsbExportLayout.SafeFolder($"{track.Artist} - {track.Title}{stableSuffix}") + ext;
        return Path.Combine(usbRoot, folder, safeName);
    }

}

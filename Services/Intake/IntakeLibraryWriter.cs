using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.Library;
using SLSKDONET.Services.Library.Files;

namespace SLSKDONET.Services.Intake;

/// <summary>One playlist Apply makes from a folder on the source (#654): its name and tracks in file order.</summary>
public sealed record IntakeFolderPlaylist(string Name, IReadOnlyList<string> TrackHashes);

/// <summary>
/// What adding copied files to the library did. A file in neither list was added.
/// <see cref="Owned"/>: file → hash of the library track it is another copy of. <see cref="Failed"/>: file → why.
/// </summary>
public sealed record IntakeImportReport(IReadOnlyDictionary<string, string> Owned, IReadOnlyDictionary<string, string> Failed)
{
    public static readonly IntakeImportReport AllAdded = new(new Dictionary<string, string>(), new Dictionary<string, string>());
}

/// <summary>What Apply needs from the library (a seam so Apply can be tested without the real library).</summary>
public interface IIntakeLibraryWriter
{
    /// <summary>The folder kept files are filed under (the library's download folder).</summary>
    string LibraryRoot { get; }

    /// <summary>Where the user's path template files this track (no directories created).</summary>
    string TargetPathFor(IntakeItemEntity item);

    /// <summary>Adds files already copied under <see cref="LibraryRoot"/> to the library, queues their analysis, and reports those that didn't get in.</summary>
    Task<IntakeImportReport> ImportFilesAsync(IReadOnlyList<string> paths, CancellationToken ct);

    /// <summary>Swaps the library track's file for <paramref name="newFile"/> (moved in), keeping cues and grid. Returns the new path.</summary>
    Task<string> ReplaceAsync(IntakeItemEntity item, string newFile, CancellationToken ct);

    /// <summary>Like <see cref="ReplaceAsync"/>, also returning the measured decoder offset (seconds) for Rekordbox cue shifting (#678).</summary>
    async Task<(string NewPath, double MeasuredOffsetSeconds)> ReplaceWithOffsetAsync(IntakeItemEntity item, string newFile, CancellationToken ct) =>
        (await ReplaceAsync(item, newFile, ct).ConfigureAwait(false), 0.0);

    /// <summary>Queues a Soulseek search for each track. Returns how many were queued.</summary>
    Task<int> QueueUpgradesAsync(string title, IReadOnlyList<IntakeItemEntity> items, CancellationToken ct);

    /// <summary>
    /// Creates (or tops up) one playlist per source folder inside a playlist folder named
    /// <paramref name="group"/>. Running it again for the same session adds only missing tracks.
    /// Returns how many playlists were created.
    /// </summary>
    Task<int> SyncFolderPlaylistsAsync(string group, IReadOnlyList<IntakeFolderPlaylist> playlists, CancellationToken ct);
}

/// <summary>
/// The real writer: the path template (<see cref="PathProviderService"/>), the library import
/// pipeline (<see cref="LibraryFolderScannerService"/>, files only), the quality upgrade swap
/// (<see cref="QualityUpgradeService"/>: old file to ORBIT's trash, cues and beatgrid shifted by the
/// measured decoder offset) and the download queue for upgrades.
/// </summary>
public sealed class IntakeLibraryWriter : IIntakeLibraryWriter
{
    private readonly AppConfig _config;
    private readonly PathProviderService _paths;
    private readonly LibraryFolderScannerService _scanner;
    private readonly QualityUpgradeService _upgrade;
    private readonly AudioContentHasher _hasher;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly Func<DownloadManager?> _downloads;
    private readonly ILogger<IntakeLibraryWriter> _logger;
    private readonly ILibraryService? _library;

    /// <summary>The SourceType of playlists made from a source's folders (#654).</summary>
    public const string FolderPlaylistSourceType = "IntakeFolder";

    public IntakeLibraryWriter(
        AppConfig config,
        PathProviderService paths,
        LibraryFolderScannerService scanner,
        QualityUpgradeService upgrade,
        AudioContentHasher hasher,
        IDbContextFactory<AppDbContext> dbFactory,
        Func<DownloadManager?> downloads,
        ILogger<IntakeLibraryWriter> logger,
        ILibraryService? library = null)
    {
        _library = library;
        _config = config;
        _paths = paths;
        _scanner = scanner;
        _upgrade = upgrade;
        _hasher = hasher;
        _dbFactory = dbFactory;
        _downloads = downloads;
        _logger = logger;
    }

    public string LibraryRoot => Path.GetFullPath(_config.DownloadDirectory ?? "Downloads");

    public string TargetPathFor(IntakeItemEntity item) => _paths.ResolveTrackPath(new Track
    {
        Artist = item.Artist ?? "Unknown Artist",
        Title = item.Title ?? Path.GetFileNameWithoutExtension(item.SourcePath),
        Album = item.Album,
        Filename = Path.GetFileName(item.SourcePath),
        Format = IntakeClassifier.Format(item.Extension),
        Length = item.DurationSeconds,
        Bitrate = item.BitrateKbps,
    });

    public async Task<IntakeImportReport> ImportFilesAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return IntakeImportReport.AllAdded;
        // Files are only imported when they sit under a Library Source; the download folder is one.
        await _scanner.EnsureDefaultFolderAsync(LibraryRoot).ConfigureAwait(false);
        var result = await _scanner.ImportFoldersAsync(new LibraryImportRequest
        {
            Files = paths,
            QueueAnalysis = true,
            AddOtherVersions = true,
            Trigger = LibraryImportTrigger.Manual,
        }, null, ct).ConfigureAwait(false);
        if (result.Error != null)
            throw new IOException($"Adding the files to the library failed: {result.Error}");

        // The library itself says which files it has now; the import result only explains the others.
        HashSet<string> inLibrary;
        await using (var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
            inLibrary = (await db.LibraryEntries.AsNoTracking().Where(e => paths.Contains(e.FilePath)).Select(e => e.FilePath)
                .ToListAsync(CancellationToken.None).ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Where(p => !inLibrary.Contains(p)))
        {
            if (result.DuplicateOf.TryGetValue(path, out var hash)) owned[path] = hash;
            else failed[path] = result.Issues.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase))?.Reason
                ?? "The library didn't take the file.";
        }
        return new IntakeImportReport(owned, failed);
    }

    public async Task<string> ReplaceAsync(IntakeItemEntity item, string newFile, CancellationToken ct) =>
        (await ReplaceWithOffsetAsync(item, newFile, ct).ConfigureAwait(false)).NewPath;

    public async Task<(string NewPath, double MeasuredOffsetSeconds)> ReplaceWithOffsetAsync(IntakeItemEntity item, string newFile, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(item.MatchedTrackHash) || string.IsNullOrEmpty(item.MatchedFilePath))
            throw new InvalidOperationException("This file isn't matched to a library track.");

        // Intake batches Rekordbox re-points once after the Apply loop (updateRekordbox: false here).
        var result = await _upgrade.ReplaceWithOffsetEstimationAsync(
            item.MatchedTrackHash, newFile, item.MatchedFilePath, LibraryRoot, allowProtectedOverride: false, ct, updateRekordbox: false).ConfigureAwait(false);

        // The swap moves the file and shifts cues; the row still describes the old file.
        var hash = await _hasher.ComputeAsync(result.NewPath, ct).ConfigureAwait(false);
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var entry = await db.LibraryEntries.FirstOrDefaultAsync(e => e.UniqueHash == item.MatchedTrackHash, ct).ConfigureAwait(false);
        if (entry != null)
        {
            entry.Format = IntakeClassifier.Format(item.Extension);
            entry.Bitrate = item.BitrateKbps;
            if (item.DurationSeconds > 0) entry.DurationSeconds = item.DurationSeconds;
            entry.AudioContentHash = hash?.Value;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        _logger.LogInformation("Intake: replaced {Old} with {New} (offset {Offset:0.0} ms, old file in {Trash})",
            item.MatchedFilePath, result.NewPath, result.MeasuredOffsetSeconds * 1000, result.TrashedOldPath);
        return (result.NewPath, result.MeasuredOffsetSeconds);
    }

    public async Task<int> QueueUpgradesAsync(string title, IReadOnlyList<IntakeItemEntity> items, CancellationToken ct)
    {
        var withNames = items.Where(i => !string.IsNullOrWhiteSpace(i.Artist) && !string.IsNullOrWhiteSpace(i.Title)).ToList();
        if (withNames.Count == 0) return 0;
        var downloads = _downloads() ?? throw new InvalidOperationException("The download manager isn't available.");

        var job = new PlaylistJob
        {
            Id = Guid.NewGuid(),
            SourceTitle = title,
            SourceType = "Intake",
            DestinationFolder = string.Empty,
            CreatedAt = DateTime.UtcNow,
            DateUpdated = DateTime.UtcNow,
        };
        foreach (var i in withNames)
            job.OriginalTracks.Add(new Track { Artist = i.Artist, Title = i.Title, Album = i.Album, Length = i.DurationSeconds });

        var r = await downloads.QueueProject(job, userInitiated: true).ConfigureAwait(false);
        return r.QueuedForDownload;
    }

    public async Task<int> SyncFolderPlaylistsAsync(string group, IReadOnlyList<IntakeFolderPlaylist> playlists, CancellationToken ct)
    {
        if (playlists.Count == 0) return 0;
        var library = _library ?? throw new InvalidOperationException("The library service isn't available.");

        Guid folderId;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var existing = await db.PlaylistFolders.AsNoTracking()
                .FirstOrDefaultAsync(f => f.Name == group && f.ParentFolderId == null, ct).ConfigureAwait(false);
            folderId = existing?.Id ?? (await library.CreatePlaylistFolderAsync(group, null).ConfigureAwait(false)).Id;
        }

        int created = 0;
        foreach (var pl in playlists)
        {
            ct.ThrowIfCancellationRequested();
            List<PlaylistTrack> tracks;
            Guid? existingId;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
            {
                var hashes = pl.TrackHashes.Distinct().ToList();
                var entries = await db.LibraryEntries.AsNoTracking()
                    .Where(e => hashes.Contains(e.UniqueHash))
                    .ToDictionaryAsync(e => e.UniqueHash, ct).ConfigureAwait(false);
                tracks = new List<PlaylistTrack>();
                foreach (var h in hashes)
                {
                    if (!entries.TryGetValue(h, out var e)) continue;
                    tracks.Add(new PlaylistTrack
                    {
                        Id = Guid.NewGuid(), TrackUniqueHash = e.UniqueHash, Artist = e.Artist, Title = e.Title, Album = e.Album,
                        ResolvedFilePath = e.FilePath, Format = e.Format, Bitrate = e.Bitrate, Status = TrackStatus.Downloaded,
                        SortOrder = tracks.Count, TrackNumber = tracks.Count + 1, AddedAt = DateTime.UtcNow,
                    });
                }
                existingId = (await db.Projects.AsNoTracking()
                    .Where(p => !p.IsDeleted && p.SourceType == FolderPlaylistSourceType && p.SourceTitle == pl.Name && p.FolderId == folderId)
                    .Select(p => (Guid?)p.Id)
                    .FirstOrDefaultAsync(ct).ConfigureAwait(false));
            }
            if (tracks.Count == 0) continue;

            if (existingId is Guid id)
            {
                await library.AddTracksToProjectAsync(tracks, id).ConfigureAwait(false); // skips tracks already in it
                continue;
            }
            var job = new PlaylistJob
            {
                Id = Guid.NewGuid(), SourceTitle = pl.Name, SourceType = FolderPlaylistSourceType, FolderId = folderId,
                CreatedAt = DateTime.UtcNow, TotalTracks = tracks.Count, SuccessfulCount = tracks.Count,
            };
            foreach (var t in tracks)
            {
                t.PlaylistId = job.Id;
                job.PlaylistTracks.Add(t);
            }
            await library.SavePlaylistJobWithTracksAsync(job).ConfigureAwait(false);
            created++;
        }
        _logger.LogInformation("Intake: {Created} folder playlists created in {Group} ({Total} folders)", created, group, playlists.Count);
        return created;
    }
}

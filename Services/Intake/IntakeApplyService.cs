using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;

namespace SLSKDONET.Services.Intake;

public sealed record IntakeApplyProgress(int Done, int Total, string? CurrentFile);

/// <summary>What one Apply did.</summary>
public sealed record IntakeApplyResult(int Kept, int Replaced, int Skipped, int UpgradesQueued, int Failed,
    int PlaylistsCreated = 0, string? PlaylistError = null,
    Services.Rekordbox.RekordboxRepointReport? RekordboxReport = null, int AlreadyOwned = 0)
{
    public bool HasProblems => Failed > 0 || PlaylistError != null || RekordboxReport is { Success: false };

    public string Summary =>
        (string.Join(", ", new[]
        {
            Kept > 0 ? $"{Kept} added to the library" : null,
            Replaced > 0 ? $"{Replaced} replaced with a better copy" : null,
            UpgradesQueued > 0 ? $"{UpgradesQueued} searches for a better copy queued" : null,
            AlreadyOwned > 0 ? $"{AlreadyOwned} not added: already in your library" : null,
            Skipped > 0 ? $"{Skipped} left on the drive" : null,
            Failed > 0 ? $"{Failed} failed" : null,
            PlaylistsCreated > 0 ? $"{PlaylistsCreated} folder playlist" + (PlaylistsCreated == 1 ? "" : "s") + " made" : null,
        }.Where(s => s != null)) is { Length: > 0 } s ? s : "Nothing to do")
        + (PlaylistError != null ? $". The folder playlists couldn't be made: {PlaylistError}" : string.Empty)
        + (RekordboxReport != null ? $". Rekordbox: {RekordboxReport.Message}" : string.Empty);
}

/// <summary>
/// Carries out the user's Intake decisions (epic #632). The source is never modified: Keep copies
/// the file into the library at the user's path template, Replace copies it next to the library
/// first and then swaps it in through the quality-upgrade path (old file to ORBIT's trash, cues and
/// beatgrid kept), Skip leaves it on the drive, and Upgrade queues one Soulseek search project.
/// Each file's outcome is saved as it happens, so an interrupted Apply resumes where it stopped and
/// never copies a file twice.
/// </summary>
public sealed class IntakeApplyService
{
    private const int ImportBatchSize = 200;
    private const string PartSuffix = ".orbit-intake-part";

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IIntakeLibraryWriter _writer;
    private readonly ILogger<IntakeApplyService> _logger;
    private readonly Services.Rekordbox.RekordboxDbWriteService? _rekordboxWrite;

    public IntakeApplyService(
        IDbContextFactory<AppDbContext> dbFactory,
        IIntakeLibraryWriter writer,
        ILogger<IntakeApplyService> logger,
        Services.Rekordbox.RekordboxDbWriteService? rekordboxWrite = null)
    {
        _dbFactory = dbFactory;
        _writer = writer;
        _logger = logger;
        _rekordboxWrite = rekordboxWrite;
    }

    public bool CanUpdateRekordbox => _rekordboxWrite is { IsEnabled: true, IsAvailable: true };

    /// <summary>Previews which tracks marked Replace exist in Rekordbox's master.db (#678).</summary>
    public async Task<Services.Rekordbox.RekordboxRepointReport> PreviewRekordboxRepointAsync(string sessionId, CancellationToken ct = default)
    {
        if (_rekordboxWrite == null)
            return Services.Rekordbox.RekordboxRepointReport.Fail("Rekordbox integration isn't available.", dryRun: true);

        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var replaceItems = await db.IntakeItems.AsNoTracking()
            .Where(i => i.SessionId == sessionId && i.Status == IntakeItemStatus.Scanned && i.Action == IntakeAction.Replace)
            .OrderBy(i => i.RelativePath)
            .ToListAsync(ct).ConfigureAwait(false);

        var plan = replaceItems
            .Where(i => !string.IsNullOrWhiteSpace(i.MatchedFilePath))
            .Select(i =>
            {
                var oldPath = i.MatchedFilePath!;
                var projectedNew = Path.Combine(
                    Path.GetDirectoryName(oldPath) ?? string.Empty,
                    Path.GetFileNameWithoutExtension(oldPath) + Path.GetExtension(i.SourcePath));
                return new Services.Rekordbox.RekordboxRepointItem(
                    oldPath, projectedNew, $"{i.Artist} - {i.Title}", i.SizeBytes, i.BitrateKbps > 0 ? i.BitrateKbps : null, CueOffsetMs: 0);
            })
            .ToList();

        if (plan.Count == 0)
            return Services.Rekordbox.RekordboxRepointReport.Fail("No tracks are marked Replace.", dryRun: true);

        return await _rekordboxWrite.PreviewRepointAsync(plan, ct).ConfigureAwait(false);
    }

    /// <summary>Sets the action for files (the user overriding the pre-ticked one). Returns how many changed.</summary>
    public async Task<int> SetActionAsync(IReadOnlyCollection<string> itemIds, IntakeAction action, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var items = await db.IntakeItems.Where(i => itemIds.Contains(i.Id) && i.Status == IntakeItemStatus.Scanned).ToListAsync(ct).ConfigureAwait(false);
        int changed = 0;
        foreach (var i in items)
        {
            var allowed = AllowedActions(i);
            if (!allowed.Contains(action) || i.Action == action) continue;
            i.Action = action;
            changed++;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return changed;
    }

    /// <summary>Where kept files go (the library's download folder, filed by the naming template).</summary>
    public string LibraryRoot => _writer.LibraryRoot;

    /// <summary>Saves the session's Apply choices (#654): folders as playlists, and where kept files go
    /// (null = the library's download folder).</summary>
    public async Task SetSessionOptionsAsync(string sessionId, bool foldersAsPlaylists, string? destinationFolder, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var session = await db.IntakeSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Intake session {sessionId} doesn't exist.");
        session.FoldersAsPlaylists = foldersAsPlaylists;
        session.DestinationFolder = string.IsNullOrWhiteSpace(destinationFolder) ? null : destinationFolder;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The library's folders kept files can go to (Library Sources that exist), for the destination picker.</summary>
    public async Task<IReadOnlyList<string>> GetDestinationChoicesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var folders = await db.LibraryFolders.AsNoTracking().Select(f => f.FolderPath).ToListAsync(ct).ConfigureAwait(false);
        return folders.Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f))
            .Select(f => Path.TrimEndingDirectorySeparator(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Where kept files of this session go.</summary>
    internal string DestinationRoot(IntakeSessionEntity session) =>
        string.IsNullOrWhiteSpace(session.DestinationFolder) ? _writer.LibraryRoot : session.DestinationFolder!;

    /// <summary>The template path for a kept file, moved under the session's destination folder.</summary>
    internal string TargetFor(IntakeItemEntity item, IntakeSessionEntity session)
    {
        var target = _writer.TargetPathFor(item);
        if (string.IsNullOrWhiteSpace(session.DestinationFolder)) return target;
        var relative = Path.GetRelativePath(_writer.LibraryRoot, target);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            relative = Path.GetFileName(target);
        return Path.Combine(session.DestinationFolder!, relative);
    }

    /// <summary>Bytes Apply will copy (Add + Replace) and the free space where they go (null when unknown).</summary>
    public async Task<(long Needed, long? Free)> CheckSpaceAsync(string sessionId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var needed = await db.IntakeItems
            .Where(i => i.SessionId == sessionId && i.Status == IntakeItemStatus.Scanned
                && (i.Action == IntakeAction.Keep || i.Action == IntakeAction.Replace))
            .SumAsync(i => (long?)i.SizeBytes, ct).ConfigureAwait(false) ?? 0;
        var session = await db.IntakeSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct).ConfigureAwait(false);
        return (needed, FreeBytes(session != null ? DestinationRoot(session) : _writer.LibraryRoot));
    }

    internal static long? FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Puts failed files back in line: a file whose check failed is checked again (Pending), a file
    /// whose apply step failed keeps its lane and action and is applied again. Returns both counts.
    /// </summary>
    public async Task<(int Recheck, int Reapply)> RetryFailedAsync(string sessionId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var failed = await db.IntakeItems.Where(i => i.SessionId == sessionId && i.Status == IntakeItemStatus.Failed).ToListAsync(ct).ConfigureAwait(false);
        int recheck = 0, reapply = 0;
        foreach (var i in failed)
        {
            i.Error = null;
            if (i.Lane == IntakeLane.Pending) { i.Status = IntakeItemStatus.Pending; recheck++; }
            else { i.Status = IntakeItemStatus.Scanned; reapply++; }
        }
        if (recheck > 0)
        {
            var s = await db.IntakeSessions.FirstAsync(x => x.Id == sessionId, ct).ConfigureAwait(false);
            s.Status = IntakeSessionStatus.Scanning;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (recheck, reapply);
    }

    /// <summary>The actions that make sense for a file: Replace needs a matched library track.</summary>
    public static IReadOnlyList<IntakeAction> AllowedActions(IntakeItemEntity item)
    {
        var list = new List<IntakeAction> { IntakeAction.Keep, IntakeAction.Skip };
        if (item.MatchKind != IntakeMatchKind.None && !string.IsNullOrEmpty(item.MatchedTrackHash)) list.Add(IntakeAction.Replace);
        if (!string.IsNullOrWhiteSpace(item.Artist) && !string.IsNullOrWhiteSpace(item.Title)) list.Add(IntakeAction.Upgrade);
        return list;
    }

    public async Task<IntakeApplyResult> ApplyAsync(
        string sessionId,
        IProgress<IntakeApplyProgress>? progress = null,
        CancellationToken ct = default,
        bool alsoUpdateRekordbox = false,
        bool shiftRekordboxCues = true)
    {
        IntakeSessionEntity session;
        List<IntakeItemEntity> items;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            session = await db.IntakeSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Intake session {sessionId} doesn't exist.");
            if (await db.IntakeItems.AnyAsync(i => i.SessionId == sessionId && i.Status == IntakeItemStatus.Pending, ct).ConfigureAwait(false))
                throw new InvalidOperationException("Finish the scan before applying: some files haven't been checked yet.");
            session.Status = IntakeSessionStatus.Applying;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            items = await db.IntakeItems.AsNoTracking()
                .Where(i => i.SessionId == sessionId && i.Status == IntakeItemStatus.Scanned)
                .OrderBy(i => i.RelativePath)
                .ToListAsync(ct).ConfigureAwait(false);
        }

        int kept = 0, owned = 0, replaced = 0, skipped = 0, failed = 0, done = 0, upgrades = 0;
        var toImport = new List<IntakeItemEntity>();
        var copiedNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // copies this Apply made itself
        var upgradeItems = new List<IntakeItemEntity>();
        var rekordboxRepoints = new List<Services.Rekordbox.RekordboxRepointItem>();
        bool needsSource = items.Any(i => i.Action is IntakeAction.Keep or IntakeAction.Replace);
        if (needsSource && !Directory.Exists(session.SourceRoot))
            throw new DirectoryNotFoundException($"{session.Label} isn't connected. Plug it in to apply.");
        long needed = items.Where(i => i.Action is IntakeAction.Keep or IntakeAction.Replace).Sum(i => i.SizeBytes);
        var destination = DestinationRoot(session);
        if (!string.IsNullOrWhiteSpace(session.DestinationFolder) && needsSource && !Directory.Exists(destination))
            throw new DirectoryNotFoundException($"The destination folder {destination} isn't there. Choose another one.");
        if (FreeBytes(destination) is long free && needed > free)
            throw new IOException($"Not enough space in {destination}: these files need {SLSKDONET.Utils.NumFormat.Size(needed)}, "
                + $"{SLSKDONET.Utils.NumFormat.Size(free)} is free. Free up space or leave some files on the drive.");

        foreach (var item in items)
        {
            if (ct.IsCancellationRequested) break;
            progress?.Report(new IntakeApplyProgress(done, items.Count, item.RelativePath));
            try
            {
                switch (item.Action)
                {
                    case IntakeAction.Keep:
                        (item.AppliedPath, var isNew) = await CopyIntoLibraryAsync(item, TargetFor(item, session), ct).ConfigureAwait(false);
                        if (isNew) copiedNow.Add(item.AppliedPath);
                        // Remembered before the import, so a crash in between can't make a second copy.
                        await MarkAsync(item, IntakeItemStatus.Scanned, null, ct).ConfigureAwait(false);
                        toImport.Add(item);
                        if (toImport.Count >= ImportBatchSize)
                        {
                            var batch = await ImportBatchAsync(toImport, copiedNow, ct).ConfigureAwait(false);
                            kept += batch.Imported;
                            owned += batch.Owned;
                            failed += batch.Failed;
                        }
                        break;
                    case IntakeAction.Replace:
                        var staged = await StageForReplaceAsync(item, ct).ConfigureAwait(false);
                        double measuredOffsetSeconds;
                        try
                        {
                            (item.AppliedPath, measuredOffsetSeconds) = await _writer.ReplaceWithOffsetAsync(item, staged, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            TryDelete(staged); // left behind only when the swap refused it
                        }
                        if (!string.IsNullOrWhiteSpace(item.MatchedFilePath) && !string.IsNullOrWhiteSpace(item.AppliedPath))
                        {
                            long? fileSize = File.Exists(item.AppliedPath) ? new FileInfo(item.AppliedPath).Length : item.SizeBytes > 0 ? item.SizeBytes : null;
                            long offsetMs = shiftRekordboxCues ? (long)Math.Round(measuredOffsetSeconds * 1000.0, MidpointRounding.AwayFromZero) : 0;
                            rekordboxRepoints.Add(new Services.Rekordbox.RekordboxRepointItem(
                                item.MatchedFilePath, item.AppliedPath, $"{item.Artist} - {item.Title}",
                                fileSize, item.BitrateKbps > 0 ? item.BitrateKbps : null, offsetMs));
                        }
                        await MarkAsync(item, IntakeItemStatus.Applied, null, ct).ConfigureAwait(false);
                        replaced++;
                        break;
                    case IntakeAction.Upgrade:
                        upgradeItems.Add(item);
                        break;
                    default:
                        await MarkAsync(item, IntakeItemStatus.Skipped, null, ct).ConfigureAwait(false);
                        skipped++;
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Intake apply: {Action} failed for {Path}", item.Action, item.SourcePath);
                await MarkAsync(item, IntakeItemStatus.Failed, ex.Message, ct).ConfigureAwait(false);
                failed++;
            }
            done++;
        }

        // Also when stopped: files already copied are added, so none sit in the library folder unlisted.
        var last = await ImportBatchAsync(toImport, copiedNow, CancellationToken.None).ConfigureAwait(false);
        kept += last.Imported;
        owned += last.Owned;
        failed += last.Failed;
        ct.ThrowIfCancellationRequested();

        if (upgradeItems.Count > 0)
        {
            try
            {
                upgrades = await _writer.QueueUpgradesAsync($"Intake upgrades: {session.Label}", upgradeItems, ct).ConfigureAwait(false);
                foreach (var u in upgradeItems)
                    await MarkAsync(u, IntakeItemStatus.Applied, null, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Intake apply: queueing {Count} upgrade searches failed", upgradeItems.Count);
                foreach (var u in upgradeItems)
                    await MarkAsync(u, IntakeItemStatus.Failed, "Couldn't queue the search: " + ex.Message, ct).ConfigureAwait(false);
                failed += upgradeItems.Count;
            }
        }

        int playlistsCreated = 0;
        string? playlistError = null;
        if (session.FoldersAsPlaylists)
        {
            try
            {
                var playlists = await BuildFolderPlaylistsAsync(session, ct).ConfigureAwait(false);
                playlistsCreated = await _writer.SyncFolderPlaylistsAsync($"Intake · {session.Label}", playlists, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Intake apply: making folder playlists for {Label} failed", session.Label);
                playlistError = ex.Message;
            }
        }

        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var s = await db.IntakeSessions.FirstAsync(x => x.Id == sessionId, ct).ConfigureAwait(false);
            bool open = await db.IntakeItems.AnyAsync(i => i.SessionId == sessionId
                && (i.Status == IntakeItemStatus.Scanned || i.Status == IntakeItemStatus.Failed), ct).ConfigureAwait(false);
            s.Status = open ? IntakeSessionStatus.Ready : IntakeSessionStatus.Done;
            if (!open) s.ClosedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        Services.Rekordbox.RekordboxRepointReport? rekordboxReport = null;
        if (alsoUpdateRekordbox && rekordboxRepoints.Count > 0 && _rekordboxWrite != null)
        {
            rekordboxReport = await _rekordboxWrite.RepointTracksAsync(rekordboxRepoints, ct).ConfigureAwait(false);
            if (!rekordboxReport.Success)
                _logger.LogWarning("Intake apply {Id}: Rekordbox re-point failed: {Message}", sessionId, rekordboxReport.Message);
        }

        progress?.Report(new IntakeApplyProgress(items.Count, items.Count, null));
        var result = new IntakeApplyResult(kept, replaced, skipped, upgrades, failed, playlistsCreated, playlistError, rekordboxReport, owned);
        _logger.LogInformation("Intake apply {Id}: {Summary}", sessionId, result.Summary);
        return result;
    }

    /// <summary>
    /// One playlist per source folder (#654), tracks in file order: files added to the library, files
    /// that replaced a library copy, and duplicates of tracks already owned (pointing at the owned
    /// track, as downloads do). Files left on the drive for other reasons aren't in the library and
    /// aren't listed. Files at the top of the source go in a playlist named after the source.
    /// </summary>
    internal async Task<IReadOnlyList<IntakeFolderPlaylist>> BuildFolderPlaylistsAsync(IntakeSessionEntity session, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var items = await db.IntakeItems.AsNoTracking()
            .Where(i => i.SessionId == session.Id && (i.Status == IntakeItemStatus.Applied || i.Status == IntakeItemStatus.Skipped))
            .ToListAsync(ct).ConfigureAwait(false);
        var keptPaths = items.Where(i => i.Action == IntakeAction.Keep && i.Status == IntakeItemStatus.Applied && i.AppliedPath != null)
            .Select(i => i.AppliedPath!).ToList();
        var hashByPath = (await db.LibraryEntries.AsNoTracking()
                .Where(e => keptPaths.Contains(e.FilePath))
                .Select(e => new { e.FilePath, e.UniqueHash })
                .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(e => e.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().UniqueHash, StringComparer.OrdinalIgnoreCase);

        string? HashOf(IntakeItemEntity i) => i switch
        {
            { Status: IntakeItemStatus.Applied, Action: IntakeAction.Keep } => i.AppliedPath != null && hashByPath.TryGetValue(i.AppliedPath, out var h) ? h : null,
            { Status: IntakeItemStatus.Applied, Action: IntakeAction.Replace } => i.MatchedTrackHash,
            { Lane: IntakeLane.Duplicate } when !string.IsNullOrEmpty(i.MatchedTrackHash) => i.MatchedTrackHash,
            _ => null,
        };

        return items
            .Select(i => (Item: i, Hash: HashOf(i)))
            .Where(x => x.Hash != null)
            .OrderBy(x => x.Item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .GroupBy(x => FolderOf(x.Item.RelativePath), StringComparer.OrdinalIgnoreCase)
            .Select(g => new IntakeFolderPlaylist(g.Key.Length == 0 ? session.Label : g.Key.Replace("/", " / "),
                g.Select(x => x.Hash!).Distinct().ToList()))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string FolderOf(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        int slash = normalized.LastIndexOf('/');
        return slash <= 0 ? string.Empty : normalized[..slash];
    }

    /// <summary>
    /// Copies the file to its template path through a temporary name, so a half-copied file never
    /// looks like a finished one. A copy of this very file already there (an interrupted Apply, a retry) is
    /// used as it is (IsNew false); any other file already there gets a " (2)" name instead of being overwritten.
    /// </summary>
    private async Task<(string Path, bool IsNew)> CopyIntoLibraryAsync(IntakeItemEntity item, string target, CancellationToken ct)
    {
        if (item.AppliedPath is { } earlier && await IsSameFileAsync(item.SourcePath, earlier, ct).ConfigureAwait(false))
            return (earlier, false);
        if (await IsSameFileAsync(item.SourcePath, target, ct).ConfigureAwait(false))
            return (target, false);
        target = FreeName(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await CopyVerifiedAsync(item.SourcePath, target, item.SizeBytes, ct).ConfigureAwait(false);
        return (target, true);
    }

    /// <summary>Same bytes, not just the same size: loops and CBR files of one length are equally large.</summary>
    private static async Task<bool> IsSameFileAsync(string source, string existing, CancellationToken ct)
    {
        if (!File.Exists(existing) || !File.Exists(source) || new FileInfo(existing).Length != new FileInfo(source).Length) return false;
        await using var a = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var b = new FileStream(existing, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hashA = await SHA256.HashDataAsync(a, ct).ConfigureAwait(false);
        var hashB = await SHA256.HashDataAsync(b, ct).ConfigureAwait(false);
        return hashA.AsSpan().SequenceEqual(hashB);
    }

    private async Task<string> StageForReplaceAsync(IntakeItemEntity item, CancellationToken ct)
    {
        var folder = Path.Combine(_writer.LibraryRoot, ".orbit-intake");
        Directory.CreateDirectory(folder);
        var staged = Path.Combine(folder, Guid.NewGuid().ToString("N") + item.Extension);
        await CopyVerifiedAsync(item.SourcePath, staged, item.SizeBytes, ct).ConfigureAwait(false);
        return staged;
    }

    private async Task CopyVerifiedAsync(string source, string target, long expectedSize, CancellationToken ct)
    {
        if (!File.Exists(source)) throw new FileNotFoundException("The file is gone from the source.", source);
        var part = target + PartSuffix;
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
                await input.CopyToAsync(output, 1 << 20, ct).ConfigureAwait(false);
            long copied = new FileInfo(part).Length;
            if (expectedSize > 0 && copied != expectedSize)
                throw new IOException($"The copy is incomplete ({copied} of {expectedSize} bytes).");
            File.Move(part, target);
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    /// <summary>
    /// Adds copied files to the library and records what really happened to each: only a file the library
    /// now has counts as added. A second copy of a track already owned isn't kept lying around: the copy
    /// made just now is removed again (the source still has it) and the file is marked a duplicate.
    /// </summary>
    private async Task<(int Imported, int Owned, int Failed)> ImportBatchAsync(List<IntakeItemEntity> batch, IReadOnlySet<string> copiedNow, CancellationToken ct)
    {
        if (batch.Count == 0) return (0, 0, 0);
        var snapshot = batch.ToList();
        batch.Clear();
        IntakeImportReport report;
        try
        {
            // Not stopped halfway: the report must say what really happened to files already copied.
            report = await _writer.ImportFilesAsync(snapshot.Select(i => i.AppliedPath!).ToList(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The copies stay where they are: a later library scan or a retry adds them.
            _logger.LogWarning(ex, "Intake apply: adding {Count} copied files to the library failed", snapshot.Count);
            foreach (var i in snapshot)
                await MarkAsync(i, IntakeItemStatus.Failed, $"Copied to {i.AppliedPath} but not added to the library: {ex.Message}", ct).ConfigureAwait(false);
            return (0, 0, snapshot.Count);
        }
        int owned = 0, failed = 0;
        foreach (var i in snapshot)
        {
            if (report.Failed.TryGetValue(i.AppliedPath!, out var why))
            {
                await MarkAsync(i, IntakeItemStatus.Failed, $"Copied to {i.AppliedPath} but not added to the library: {why}", ct).ConfigureAwait(false);
                failed++;
            }
            else if (report.Owned.TryGetValue(i.AppliedPath!, out var ownedHash))
            {
                if (copiedNow.Contains(i.AppliedPath!)) TryDelete(i.AppliedPath!);
                i.AppliedPath = null;
                await MarkAsync(i, IntakeItemStatus.Skipped, null, ct, ownedHash).ConfigureAwait(false);
                owned++;
            }
            else
            {
                await MarkAsync(i, IntakeItemStatus.Applied, null, ct).ConfigureAwait(false);
            }
        }
        return (snapshot.Count - owned - failed, owned, failed);
    }

    private async Task MarkAsync(IntakeItemEntity item, IntakeItemStatus status, string? error, CancellationToken ct, string? ownedHash = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        var row = await db.IntakeItems.FirstOrDefaultAsync(i => i.Id == item.Id, CancellationToken.None).ConfigureAwait(false);
        if (row == null) return;
        row.Status = status;
        row.Error = error;
        row.AppliedPath = item.AppliedPath;
        if (ownedHash != null)
        {
            row.Lane = IntakeLane.Duplicate;
            row.MatchedTrackHash = ownedHash; // so a folder playlist can list the track that is owned
            row.Reason = "Already in your library";
        }
        row.AppliedAt = status is IntakeItemStatus.Applied or IntakeItemStatus.Skipped ? DateTime.UtcNow : null;
        await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    internal static string FreeName(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Intake: couldn't remove the temporary file {Path}", path);
        }
    }
}

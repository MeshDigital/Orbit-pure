using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;

namespace SLSKDONET.Services.Vault;

/// <summary>
/// Vault phase 1 (epic #632): back the whole library up to a drive the user owns, as plain folders
/// they can open in a file browser. One backup = a consistent snapshot of the library database
/// (SQLite online backup, never a file copy of the live database) plus every music file the library
/// points at, laid out as <c>Music/&lt;root&gt;/&lt;path inside that Library Source&gt;</c>. Incremental:
/// a file whose copy in the Vault already has the same size, audio hash and last-write time is not
/// copied again (the time catches tag edits, which change neither the audio nor, often, the size).
/// Verified: every copy's SHA-256 is computed while copying and stored in the index; each backup
/// re-checks a sample, and "Verify vault" re-reads them all to catch copies that rot on the drive.
/// Restores resolve each root to a folder on THIS computer (remappable: another drive letter, a Mac)
/// and re-point the library at it. Nothing in the Vault is deleted: a removed track keeps its copy.
/// </summary>
public sealed class VaultService
{
    public const string VaultFolderName = "ORBIT Vault";
    public const string ManifestFile = "vault.json";
    public const string IndexFile = "music-index.json";
    public const string SnapshotFile = "library.db";
    /// <summary>0.5.2 kept one previous snapshot here; it is moved into <see cref="SnapshotsFolder"/>.</summary>
    public const string PreviousSnapshotFile = "library.previous.db";

    /// <summary>Older dated snapshots (#655): library-yyyyMMdd-HHmmss.db, the newest <see cref="KeepOlderSnapshots"/> kept.</summary>
    public const string SnapshotsFolder = "snapshots";

    /// <summary>Older snapshots kept next to the latest one (3 in all). A snapshot of a large library is
    /// ~0.5 GB, so this stays small; it covers a bad edit or corruption noticed a few backups later.</summary>
    public const int KeepOlderSnapshots = 2;

    /// <summary>Copies of tracks removed from the library, moved out of Music/ (#656).</summary>
    public const string RemovedFolder = "_Removed";
    private const string PartSuffix = ".orbit-vault-part";
    private const int SaveIndexEvery = 200;
    private static readonly TimeSpan SaveIndexInterval = TimeSpan.FromMinutes(1);
    private const int VerifySampleSize = 25;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly VaultLocalState _local;
    private readonly ILogger<VaultService> _logger;
    private readonly Func<string> _libraryDbPath;
    private readonly SLSKDONET.Services.Library.Files.FileRelocationService? _relocation;
    private readonly Func<IReadOnlyList<(string Name, string Path)>> _appDataFolders;

    public VaultService(IDbContextFactory<AppDbContext> dbFactory, VaultLocalState local, ILogger<VaultService> logger,
        SLSKDONET.Services.Library.Files.FileRelocationService? relocation = null)
        : this(dbFactory, local, logger, () => OrbitPaths.LibraryDbPath, relocation) { }

    internal VaultService(IDbContextFactory<AppDbContext> dbFactory, VaultLocalState local, ILogger<VaultService> logger, Func<string> libraryDbPath,
        SLSKDONET.Services.Library.Files.FileRelocationService? relocation = null,
        Func<IReadOnlyList<(string Name, string Path)>>? appDataFolders = null)
    {
        _dbFactory = dbFactory;
        _local = local;
        _logger = logger;
        _libraryDbPath = libraryDbPath;
        _relocation = relocation;
        _appDataFolders = appDataFolders ?? (() => DefaultAppDataFolders(libraryDbPath()));
    }

    /// <summary>
    /// The Vault folder for a folder the user picked: the folder itself when it already holds a
    /// Vault, else an "ORBIT Vault" folder inside it.
    /// </summary>
    public static string ResolveVaultRoot(string picked)
    {
        var full = Path.GetFullPath(picked);
        return File.Exists(Path.Combine(full, ManifestFile)) ? full : Path.Combine(full, VaultFolderName);
    }

    public static bool IsVault(string folder) => File.Exists(Path.Combine(folder, ManifestFile));

    public async Task<VaultBackupResult> BackupAsync(string vaultRoot, IProgress<VaultProgress>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(vaultRoot);
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false) ?? new VaultManifest();
        var device = _local.Device;
        var startedUtc = DateTime.UtcNow;

        // 1. Database snapshot first: the music copy can take hours, the snapshot is the part that
        //    holds cues, grids, tags and playlists, so it is never left out by a cancelled run.
        progress?.Report(new VaultProgress("Saving the library database", 0, 1, null));
        await SnapshotDatabaseAsync(vaultRoot, ct).ConfigureAwait(false);

        // 2. Music.
        var (tracks, folders) = await LoadLibraryAsync(ct).ConfigureAwait(false);
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        var byKey = index.ToDictionary(e => Key(e.RootId, e.RelativePath), StringComparer.OrdinalIgnoreCase);

        // Refuse up front rather than fill the drive halfway (the snapshot above is small and kept).
        long toCopy = EstimateAppData(vaultRoot).Bytes;
        foreach (var t in tracks)
        {
            if (!File.Exists(t.FilePath)) continue;
            var (r, rel) = AssignRoot(manifest, device.Id, folders, t.FilePath);
            var info = new FileInfo(t.FilePath);
            if (!IsUpToDate(byKey.GetValueOrDefault(Key(r.Id, rel)), info.Length, t.ContentHash, info.LastWriteTimeUtc))
                toCopy += info.Length;
        }
        if (FreeBytesAt(vaultRoot) is long free && toCopy > free)
        {
            await SaveProgressAsync(vaultRoot, manifest, byKey.Values, ct).ConfigureAwait(false);
            throw new IOException($"The backup drive is too small: this backup needs {SLSKDONET.Utils.NumFormat.Size(toCopy)} more, "
                + $"{SLSKDONET.Utils.NumFormat.Size(free)} is free. The library database was backed up; the music wasn't.");
        }

        int copied = 0, unchanged = 0, missing = 0, failed = 0, done = 0;
        long bytes = 0;
        var copiedThisRun = new List<VaultFileEntry>();

        // The list of copies is what makes the next backup skip them, so it is saved as the copying goes and
        // also when it stops: a stopped backup carries on where it was.
        int savedAt = 0;
        var lastSave = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            foreach (var t in tracks)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new VaultProgress("Copying music", done, tracks.Count, t.FilePath));
                done++;
                if (!File.Exists(t.FilePath)) { missing++; continue; }

                var (root, relative) = AssignRoot(manifest, device.Id, folders, t.FilePath);
                var target = VaultCopyPath(vaultRoot, root, relative);
                var source = new FileInfo(t.FilePath);
                long size = source.Length;
                var modified = source.LastWriteTimeUtc;
                var key = Key(root.Id, relative);

                if (byKey.TryGetValue(key, out var known) && IsUpToDate(known, size, t.ContentHash, modified)
                    && File.Exists(target) && new FileInfo(target).Length == size)
                {
                    known.TrackHash = t.TrackHash;
                    known.DeviceId = device.Id;
                    known.LastSeenUtc = startedUtc;
                    known.OriginalPath = t.FilePath;
                    known.SourceModifiedUtc ??= modified; // entries from before the time was recorded
                    unchanged++;
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var sha = await CopyHashedAsync(t.FilePath, target, size, ct).ConfigureAwait(false);
                    var entry = new VaultFileEntry
                    {
                        RootId = root.Id, RelativePath = relative, Size = size, ContentHash = t.ContentHash,
                        TrackHash = t.TrackHash, OriginalPath = t.FilePath, CopiedUtc = DateTime.UtcNow,
                        FileSha256 = sha, SourceModifiedUtc = modified,
                        DeviceId = device.Id, LastSeenUtc = startedUtc,
                    };
                    byKey[key] = entry;
                    copiedThisRun.Add(entry);
                    copied++;
                    bytes += size;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    _logger.LogWarning(ex, "Vault: copying {Path} failed", t.FilePath);
                }

                if (copied - savedAt >= SaveIndexEvery || (copied > savedAt && lastSave.Elapsed > SaveIndexInterval))
                {
                    await SaveProgressAsync(vaultRoot, manifest, byKey.Values, ct).ConfigureAwait(false);
                    savedAt = copied;
                    lastSave.Restart();
                }
            }
        }
        catch
        {
            await TrySaveProgressAsync(vaultRoot, manifest, byKey.Values).ConfigureAwait(false);
            throw;
        }
        await SaveProgressAsync(vaultRoot, manifest, byKey.Values, CancellationToken.None).ConfigureAwait(false);

        // 3. Re-check a sample against the checksums taken while copying: half from this run, half
        //    from older copies (those have left the OS cache, so this also catches a drive going bad).
        progress?.Report(new VaultProgress("Checking the copies", 0, 1, null));
        var thisRun = new HashSet<VaultFileEntry>(copiedThisRun);
        var older = byKey.Values.Where(e => !thisRun.Contains(e)).ToList();
        var fromThisRun = Sample(copiedThisRun, VerifySampleSize / 2 + 1);
        var sample = fromThisRun.Concat(Sample(older, VerifySampleSize - fromThisRun.Count)).ToList();
        int verified = 0, mismatches = 0;
        foreach (var e in sample)
        {
            ct.ThrowIfCancellationRequested();
            var root = manifest.Roots.FirstOrDefault(r => r.Id == e.RootId);
            if (root == null) continue;
            var copy = VaultCopyPath(vaultRoot, root, e.RelativePath);
            bool ok;
            if (e.FileSha256 != null)
                ok = File.Exists(copy) && string.Equals(await HashHexAsync(copy, ct).ConfigureAwait(false), e.FileSha256, StringComparison.OrdinalIgnoreCase);
            else if (File.Exists(e.OriginalPath))
                ok = File.Exists(copy) && await SameBytesAsync(e.OriginalPath, copy, ct).ConfigureAwait(false);
            else
                continue;
            verified++;
            e.Damaged = !ok;
            if (!ok)
            {
                mismatches++;
                _logger.LogWarning("Vault: the copy of {Path} doesn't match its checksum", e.OriginalPath);
            }
        }
        var (snapshotCheck, snapshotTracks) = CheckSnapshot(Path.Combine(vaultRoot, SnapshotFile));

        // 4. Copies of tracks removed from the library: moved out of the way when the Vault says so.
        int movedRemoved = 0;
        if (manifest.MoveRemovedOnBackup)
        {
            var currentIndex = byKey.Values.ToList();
            var removed = await FindRemovedAsync(vaultRoot, manifest, currentIndex, ct).ConfigureAwait(false);
            var gone = HandleRemoved(vaultRoot, manifest, removed, delete: false);
            movedRemoved = gone.Count;
            foreach (var e in gone) byKey.Remove(Key(e.RootId, e.RelativePath));
        }

        // 5. Album art, Edit Lab projects and fingerprints (not in library.db).
        var (appFiles, appBytes, appFailed) = await BackupAppDataAsync(vaultRoot, progress, ct).ConfigureAwait(false);
        bytes += appBytes;
        failed += appFailed;

        // 6. Record the backup.
        var me = manifest.Devices.FirstOrDefault(d => d.Id == device.Id);
        if (me == null) manifest.Devices.Add(me = new VaultDevice { Id = device.Id });
        me.Name = device.Name;
        me.Platform = device.Platform;
        me.LastBackupUtc = DateTime.UtcNow;
        me.LastBackupTracks = tracks.Count;
        await SaveProgressAsync(vaultRoot, manifest, byKey.Values, ct).ConfigureAwait(false);
        _local.RememberVault(vaultRoot);

        var result = new VaultBackupResult(copied, unchanged, missing, failed, bytes, verified, mismatches, snapshotTracks, snapshotCheck, appFiles);
        _logger.LogInformation("Vault backup to {Vault}: {Summary}", vaultRoot, result.Summary);
        return result;
    }

    /// <summary>
    /// What the next backup would copy (files new or changed since the last one) and the free space
    /// on the Vault's drive. Reads file sizes only; nothing is hashed or copied.
    /// </summary>
    public async Task<(int Files, long Bytes, long? FreeBytes)> EstimateAsync(string vaultRoot, CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false) ?? new VaultManifest();
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        var byKey = index.ToDictionary(e => Key(e.RootId, e.RelativePath), StringComparer.OrdinalIgnoreCase);
        var (tracks, folders) = await LoadLibraryAsync(ct).ConfigureAwait(false);
        var deviceId = _local.Device.Id;
        int files = 0;
        long bytes = 0;
        foreach (var t in tracks)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(t.FilePath)) continue;
            var info = new FileInfo(t.FilePath);
            var (root, relative) = AssignRoot(manifest, deviceId, folders, t.FilePath);
            if (IsUpToDate(byKey.GetValueOrDefault(Key(root.Id, relative)), info.Length, t.ContentHash, info.LastWriteTimeUtc))
                continue;
            files++;
            bytes += info.Length;
        }
        var (appFiles, appBytes) = EstimateAppData(vaultRoot);
        return (files + appFiles, bytes + appBytes, FreeBytes(vaultRoot));
    }

    /// <summary>Free space where a path is; replaceable in tests.</summary>
    internal Func<string, long?> FreeBytesAt { get; init; } = FreeBytes;

    internal static long? FreeBytes(string path)
    {
        try
        {
            // Windows wants the drive ("E:\\"). Elsewhere every path starts at "/", which is the system disk, so ask
            // for the folder itself (or its nearest existing parent).
            var at = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows()) at = Path.GetPathRoot(at);
            else while (!string.IsNullOrEmpty(at) && !Directory.Exists(at)) at = Path.GetDirectoryName(at);
            return string.IsNullOrEmpty(at) ? null : new DriveInfo(at).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<VaultStatus?> GetStatusAsync(string vaultRoot, CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false);
        if (manifest == null) return null;
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        var snapshot = Path.Combine(vaultRoot, SnapshotFile);
        return new VaultStatus(
            vaultRoot, manifest.VaultId,
            manifest.Devices.FirstOrDefault(d => d.Id == _local.Device.Id)?.LastBackupUtc,
            index.Count, index.Sum(e => e.Size),
            File.Exists(snapshot) ? File.GetLastWriteTimeUtc(snapshot) : null,
            manifest.Devices, manifest.LastVerifiedUtc);
    }

    /// <summary>
    /// The library snapshots in the Vault, newest first: the latest (<see cref="SnapshotFile"/>) and
    /// the older dated ones, each with its track/playlist/cue counts.
    /// </summary>
    public IReadOnlyList<VaultSnapshotInfo> ListSnapshots(string vaultRoot)
    {
        var list = new List<VaultSnapshotInfo>();
        var latest = Path.Combine(vaultRoot, SnapshotFile);
        if (File.Exists(latest)) list.Add(Describe(latest, isLatest: true));
        var folder = Path.Combine(vaultRoot, SnapshotsFolder);
        if (Directory.Exists(folder))
            list.AddRange(NewestFirst(Directory.GetFiles(folder, "library-*.db")).Select(f => Describe(f, isLatest: false)));
        return list;

        static VaultSnapshotInfo Describe(string path, bool isLatest)
        {
            int tracks = 0, playlists = 0, cues = 0;
            try { (tracks, playlists, cues) = CountSnapshot(path); }
            catch (SqliteException) { /* intentional: listed anyway; restoring it runs the integrity check and refuses if corrupt */ }
            return new VaultSnapshotInfo(path, File.GetLastWriteTimeUtc(path), isLatest, tracks, playlists, cues);
        }
    }

    /// <summary>What a restore would change. Reads only. <paramref name="snapshotPath"/> picks an older
    /// snapshot from <see cref="ListSnapshots"/>; null = the latest.</summary>
    public async Task<VaultRestorePlan> PlanRestoreAsync(string vaultRoot, CancellationToken ct = default) =>
        await PlanRestoreAsync(vaultRoot, null, ct).ConfigureAwait(false);

    public async Task<VaultRestorePlan> PlanRestoreAsync(string vaultRoot, string? snapshotPath, CancellationToken ct = default)
    {
        var snapshot = ResolveSnapshot(vaultRoot, snapshotPath);
        if (!File.Exists(snapshot)) throw new FileNotFoundException("This Vault has no library database yet. Back up first.", snapshot);
        var (sTracks, sPlaylists, sCues) = CountSnapshot(snapshot);

        int cTracks, cPlaylists, cCues;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            cTracks = await db.LibraryEntries.CountAsync(ct).ConfigureAwait(false);
            cPlaylists = await db.Projects.CountAsync(ct).ConfigureAwait(false);
            cCues = await db.CuePoints.CountAsync(ct).ConfigureAwait(false);
        }

        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false) ?? new VaultManifest();
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        var leftOut = await FindLeftOutAsync(manifest, index, ct).ConfigureAwait(false);
        var roots = PlanRoots(vaultRoot, manifest, index, _local.Device.Id, remap: null, leftOut);
        int missingInVault = index.Count(e => manifest.Roots.FirstOrDefault(r => r.Id == e.RootId) is not { } root
                                              || !File.Exists(VaultCopyPath(vaultRoot, root, e.RelativePath)));
        return new VaultRestorePlan(sTracks, cTracks, sPlaylists, cPlaylists, sCues, cCues,
            roots.Sum(r => r.MissingHere), missingInVault,
            File.GetLastWriteTimeUtc(snapshot), LibraryDatabaseMaintenance.GetBackupDirectory(_libraryDbPath()), roots,
            leftOut.Count(e => manifest.Roots.FirstOrDefault(r => r.Id == e.RootId) is { } root
                && ResolveLocalRoot(root, _local.Device.Id, null) is { Usable: true, Path: { } local } && !File.Exists(LocalFilePath(local, e.RelativePath))));
    }

    /// <summary>The Vault's music folders as seen from this computer, with any folders the user chose.</summary>
    public async Task<IReadOnlyList<VaultRootPlan>> PlanRootsAsync(string vaultRoot, IReadOnlyDictionary<string, string>? remap, CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false) ?? new VaultManifest();
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        var leftOut = await FindLeftOutAsync(manifest, index, ct).ConfigureAwait(false);
        return PlanRoots(vaultRoot, manifest, index, _local.Device.Id, remap, leftOut);
    }

    /// <summary>
    /// Each Vault root as seen from this computer: where it lives here (its recorded folder for this
    /// device, or a folder the user chose in <paramref name="remap"/>), whether that folder can be used,
    /// and how many of its files are missing there.
    /// </summary>
    internal static List<VaultRootPlan> PlanRoots(string vaultRoot, VaultManifest manifest, IReadOnlyList<VaultFileEntry> index,
        string deviceId, IReadOnlyDictionary<string, string>? remap, IReadOnlySet<VaultFileEntry>? leftOut = null)
    {
        var plans = new List<VaultRootPlan>();
        foreach (var root in manifest.Roots)
        {
            var entries = index.Where(e => e.RootId == root.Id).ToList();
            if (entries.Count == 0) continue;
            var wanted = leftOut == null ? entries : entries.Where(e => !leftOut.Contains(e)).ToList();
            var (local, usable) = ResolveLocalRoot(root, deviceId, remap);
            int missing = usable
                ? wanted.Count(e => File.Exists(VaultCopyPath(vaultRoot, root, e.RelativePath)) && !File.Exists(LocalFilePath(local!, e.RelativePath)))
                : wanted.Count;
            var others = root.LocalPaths.Where(kv => kv.Key != deviceId).Select(kv => kv.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            plans.Add(new VaultRootPlan(root.Id, root.Name, entries.Count, missing, local, usable, others));
        }
        return plans;
    }

    /// <summary>
    /// Where a root lives on this device: a folder chosen for it now, else the folder this device
    /// recorded for it. Usable when it's an absolute path for this OS and the folder, or the folder that
    /// holds it, exists: a deleted Music folder can be recreated, but a Windows "D:\Music" on a Mac, a
    /// drive letter that's gone, or an unplugged /Volumes/Drive is not (on macOS/Linux every path's
    /// "volume" is "/", so checking the volume alone would accept a drive that isn't mounted).
    /// </summary>
    internal static (string? Path, bool Usable) ResolveLocalRoot(VaultRoot root, string deviceId, IReadOnlyDictionary<string, string>? remap)
    {
        string? path = remap != null && remap.TryGetValue(root.Id, out var chosen) && !string.IsNullOrWhiteSpace(chosen)
            ? chosen
            : root.LocalPaths.TryGetValue(deviceId, out var mine) ? mine : null;
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) return (path, false);
        var trimmed = System.IO.Path.TrimEndingDirectorySeparator(path);
        var parent = System.IO.Path.GetDirectoryName(trimmed);
        return (path, Directory.Exists(trimmed) || (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)));
    }

    /// <summary>
    /// Copies back every file the Vault has that the library uses (<see cref="FindLeftOutAsync"/> says
    /// which copies are leftovers) and that is missing from its root's folder on this computer
    /// (see <see cref="ResolveLocalRoot"/>; <paramref name="remap"/> points roots at new folders, and is
    /// remembered for this device). Never overwrites a file that exists, and checks each restored copy
    /// against the checksum taken at backup. Then re-points library tracks that still point at a
    /// root's old folder (another drive letter, another machine's paths after a database restore).
    /// </summary>
    public async Task<VaultRestoreFilesResult> RestoreMissingFilesAsync(string vaultRoot, IReadOnlyDictionary<string, string>? remap = null,
        IProgress<VaultProgress>? progress = null, CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("This folder isn't an ORBIT Vault.");
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        var deviceId = _local.Device.Id;
        int restored = 0, failed = 0, skippedRoots = 0, repointed = 0, leftInVault = 0;
        var leftOut = await FindLeftOutAsync(manifest, index, ct).ConfigureAwait(false);

        foreach (var root in manifest.Roots)
        {
            var entries = index.Where(e => e.RootId == root.Id).ToList();
            if (entries.Count == 0) continue;
            var (local, usable) = ResolveLocalRoot(root, deviceId, remap);
            if (!usable)
            {
                skippedRoots++;
                _logger.LogInformation("Vault: {Root} has no usable folder on this computer ({Path}); skipped", root.Name, local ?? "none");
                continue;
            }

            root.LocalPaths.TryGetValue(deviceId, out var previousHere);
            root.LocalPaths[deviceId] = local!; // remember the choice: later backups from here use it too

            var gone = entries.Where(e => !File.Exists(LocalFilePath(local!, e.RelativePath))).ToList();
            var todo = gone.Where(e => !leftOut.Contains(e)).ToList();
            leftInVault += gone.Count - todo.Count;
            int done = 0;
            foreach (var e in todo)
            {
                ct.ThrowIfCancellationRequested();
                var target = LocalFilePath(local!, e.RelativePath);
                progress?.Report(new VaultProgress("Restoring missing files", done++, todo.Count, target));
                var copy = VaultCopyPath(vaultRoot, root, e.RelativePath);
                if (!File.Exists(copy)) continue;
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                    var sha = await CopyHashedAsync(copy, target, e.Size, ct).ConfigureAwait(false);
                    if (e.FileSha256 != null && !string.Equals(sha, e.FileSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(target);
                        throw new IOException("the Vault's copy is damaged (it doesn't match its checksum)");
                    }
                    restored++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    _logger.LogWarning(ex, "Vault: restoring {Path} failed", target);
                }
            }

            // Library rows may still point at where this root used to be: this device's old folder,
            // or another machine's (a database restored from it). Re-point the ones now found here.
            if (_relocation != null)
            {
                var oldFolders = root.LocalPaths.Where(kv => kv.Key != deviceId).Select(kv => kv.Value)
                    .Append(previousHere)
                    .Where(p => !string.IsNullOrWhiteSpace(p) && !SamePath(p!, local!))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (var old in oldFolders)
                {
                    var preview = await _relocation.PlanRepointFolderAsync(old!, local!, ct: ct).ConfigureAwait(false);
                    if (preview.Plan.Moves.Count == 0) continue;
                    var outcome = await _relocation.ExecuteRepointAsync(preview.Plan, ct).ConfigureAwait(false);
                    repointed += outcome.Moved;
                    _logger.LogInformation("Vault: re-pointed {Count} library tracks from {Old} to {New}", outcome.Moved, old, local);
                }
            }
        }

        restored += await RestoreAppDataAsync(vaultRoot, ct).ConfigureAwait(false);
        repointed += await RepointArtworkAsync(ct).ConfigureAwait(false);

        await WriteJsonAtomicAsync(System.IO.Path.Combine(vaultRoot, ManifestFile), manifest, ct).ConfigureAwait(false);
        var result = new VaultRestoreFilesResult(restored, failed, skippedRoots, repointed, leftInVault);
        _logger.LogInformation("Vault: restore from {Vault}: {Summary}", vaultRoot, result.Summary);
        return result;
    }

    /// <summary>
    /// Copies a restore leaves in the Vault because the library no longer uses them. The Vault never deletes,
    /// so it also holds files under names they had before a rename, the lower-quality file a better one
    /// replaced, and tracks the user removed; putting those back would fill the music folder with doubles.
    /// <para>
    /// A copy a library track points at is always wanted. Another copy of a track is left out when the
    /// library has that track's file under its current name (in the Vault or on disk); if the library's own
    /// file is nowhere, the most recently used copy is wanted. A copy of a track not in the library is left
    /// out only when this computer itself backed it up and so must have removed it since: on a new
    /// computer, with an empty library, or for music another computer put here, everything is wanted.
    /// </para>
    /// </summary>
    internal async Task<HashSet<VaultFileEntry>> FindLeftOutAsync(VaultManifest manifest, IReadOnlyList<VaultFileEntry> index, CancellationToken ct)
    {
        var leftOut = new HashSet<VaultFileEntry>();
        var deviceId = _local.Device.Id;
        List<LibraryTrack> tracks;
        List<string> folders;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            // Every row counts, also one marked "file missing": that is a track to get back, not a removed one.
            tracks = await db.LibraryEntries.AsNoTracking().Select(e => new LibraryTrack(e.UniqueHash, e.FilePath, null)).ToListAsync(ct).ConfigureAwait(false);
            folders = await db.LibraryFolders.AsNoTracking().Select(f => f.FolderPath).ToListAsync(ct).ConfigureAwait(false);
        }
        // The library about to replace this one at the next start decides, not the one on its way out.
        if (ReadScheduledLibrary() is { } scheduled) tracks = scheduled;

        var scratch = Scratch(manifest); // AssignRoot adds roots; planning must not
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in tracks)
        {
            fileOf[t.TrackHash] = t.FilePath;
            if (string.IsNullOrEmpty(t.FilePath)) continue;
            paths.Add(Slashes(t.FilePath));
            if (!Path.IsPathFullyQualified(t.FilePath)) continue; // another computer's kind of path
            var (root, relative) = AssignRoot(scratch, deviceId, folders, t.FilePath);
            keys.Add(Key(root.Id, relative));
        }
        bool IsUsed(VaultFileEntry e) => keys.Contains(Key(e.RootId, e.RelativePath)) || paths.Contains(Slashes(e.OriginalPath));

        bool knowsItsLibrary = tracks.Count > 0 && manifest.Devices.Any(d => d.Id == deviceId && d.LastBackupUtc != null);
        foreach (var copies in index.GroupBy(e => e.TrackHash, StringComparer.Ordinal))
        {
            var unused = copies.Where(e => !IsUsed(e)).ToList();
            if (unused.Count == 0) continue;
            bool inLibrary = fileOf.TryGetValue(copies.Key, out var file);
            if (!inLibrary && knowsItsLibrary && unused.All(e => BackedUpBy(e, deviceId, manifest)))
            {
                leftOut.UnionWith(unused);
                continue;
            }
            bool hasCurrent = unused.Count < copies.Count() || (inLibrary && File.Exists(file));
            var keep = hasCurrent || copies.Key.Length == 0 ? null : unused.MaxBy(e => e.LastSeenUtc ?? e.CopiedUtc);
            if (copies.Key.Length > 0) leftOut.UnionWith(unused.Where(e => !ReferenceEquals(e, keep)));
        }
        return leftOut;
    }

    private static string Slashes(string path) => path.Replace('\\', '/').Normalize(System.Text.NormalizationForm.FormC);

    private static VaultManifest Scratch(VaultManifest manifest) =>
        JsonSerializer.Deserialize<VaultManifest>(JsonSerializer.Serialize(manifest, Json), Json) ?? new VaultManifest();

    /// <summary>Whether this device put the copy in the Vault. Entries from before that was recorded: their
    /// original was in this device's folder for that root.</summary>
    private static bool BackedUpBy(VaultFileEntry e, string deviceId, VaultManifest manifest)
    {
        if (e.DeviceId != null) return e.DeviceId == deviceId;
        return manifest.Roots.FirstOrDefault(r => r.Id == e.RootId) is { } root
            && root.LocalPaths.TryGetValue(deviceId, out var local) && !string.IsNullOrEmpty(local)
            && Slashes(e.OriginalPath).StartsWith(Slashes(Path.TrimEndingDirectorySeparator(local)).TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The tracks of the snapshot scheduled to replace the library at the next start, or null when
    /// none is scheduled (or it can't be read: then the current library decides).</summary>
    private List<LibraryTrack>? ReadScheduledLibrary()
    {
        var marker = VaultPendingRestore.MarkerPath(_libraryDbPath());
        if (!File.Exists(marker)) return null;
        try
        {
            var snapshot = File.ReadAllText(marker).Trim();
            if (!File.Exists(snapshot)) return null;
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT UniqueHash, COALESCE(FilePath, '') FROM LibraryEntries;";
            using var r = cmd.ExecuteReader();
            var list = new List<LibraryTrack>();
            while (r.Read()) list.Add(new LibraryTrack(r.GetString(0), r.GetString(1), null));
            return list;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Vault: couldn't read the library scheduled to be restored");
            return null;
        }
    }

    // ── album art and other app data that isn't in library.db ─────────────

    /// <summary>The Vault folder holding copies of ORBIT's own data folders (album art, ...).</summary>
    public const string AppDataFolder = "AppData";

    /// <summary>
    /// ORBIT's data that lives next to the library database rather than in it, and can't (all) be
    /// rebuilt: album art (covers from tags and downloaded covers; library rows point at these files,
    /// and a downloaded cover is gone once its link dies), Edit Lab projects (your work) and acoustic
    /// fingerprints (slow to recompute). Pure caches (spectrograms, stems, Discover) are left out.
    /// </summary>
    /// <remarks>All three are taken next to the library database: that is where ORBIT keeps them
    /// (%AppData%\ORBIT), and a test or preview pointed at another database (ORBIT_DB_PATH) then
    /// never reads or writes the user's real artwork.</remarks>
    internal static IReadOnlyList<(string Name, string Path)> DefaultAppDataFolders(string libraryDbPath)
    {
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(libraryDbPath))!;
        return new[]
        {
            ("artwork", Path.Combine(dbDir, "artwork")),
            ("Fingerprints", Path.Combine(dbDir, "Fingerprints")),
            ("EditLab", Path.Combine(dbDir, "EditLab")),
        };
    }

    private static IEnumerable<FileInfo> AppDataFiles(string folder) =>
        Directory.Exists(folder)
            ? new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !f.Name.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase))
            : Enumerable.Empty<FileInfo>();

    private static bool SameFile(FileInfo source, string target) =>
        File.Exists(target) && new FileInfo(target) is var t && t.Length == source.Length
        && Math.Abs((t.LastWriteTimeUtc - source.LastWriteTimeUtc).TotalSeconds) < 2;

    /// <summary>Files and bytes the next backup copies from the app data folders.</summary>
    internal (int Files, long Bytes) EstimateAppData(string vaultRoot)
    {
        int files = 0;
        long bytes = 0;
        foreach (var (name, folder) in _appDataFolders())
            foreach (var f in AppDataFiles(folder))
                if (!SameFile(f, Path.Combine(vaultRoot, AppDataFolder, name, Path.GetRelativePath(folder, f.FullName))))
                {
                    files++;
                    bytes += f.Length;
                }
        return (files, bytes);
    }

    /// <summary>Mirrors the app data folders into the Vault: new or changed files only, nothing deleted.</summary>
    private async Task<(int Files, long Bytes, int Failed)> BackupAppDataAsync(string vaultRoot, IProgress<VaultProgress>? progress, CancellationToken ct)
    {
        int copied = 0, failed = 0, done = 0;
        long bytes = 0;
        var folders = _appDataFolders().Select(f => (f.Name, f.Path, Files: AppDataFiles(f.Path).ToList())).ToList();
        int total = folders.Sum(f => f.Files.Count);
        foreach (var (name, folder, files) in folders)
        {
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new VaultProgress("Copying album art and Edit Lab projects", done++, total, f.Name));
                var target = Path.Combine(vaultRoot, AppDataFolder, name, Path.GetRelativePath(folder, f.FullName));
                if (SameFile(f, target)) continue;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await CopyHashedAsync(f.FullName, target, f.Length, ct).ConfigureAwait(false);
                    File.SetLastWriteTimeUtc(target, f.LastWriteTimeUtc);
                    copied++;
                    bytes += f.Length;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    _logger.LogWarning(ex, "Vault: copying {Path} failed", f.FullName);
                }
            }
        }
        return (copied, bytes, failed);
    }

    /// <summary>Copies back app data files missing on this computer (never overwriting).</summary>
    private async Task<int> RestoreAppDataAsync(string vaultRoot, CancellationToken ct)
    {
        int restored = 0;
        foreach (var (name, folder) in _appDataFolders())
        {
            var source = Path.Combine(vaultRoot, AppDataFolder, name);
            foreach (var f in AppDataFiles(source))
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(folder, Path.GetRelativePath(source, f.FullName));
                if (File.Exists(target)) continue;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await CopyHashedAsync(f.FullName, target, f.Length, ct).ConfigureAwait(false);
                    restored++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Vault: restoring {Path} failed", target);
                }
            }
        }
        return restored;
    }

    /// <summary>
    /// Library rows whose cover points into an artwork folder that isn't this computer's (another
    /// machine, an old profile) are pointed at the same file here, when it is here. Returns how many rows changed.
    /// </summary>
    internal async Task<int> RepointArtworkAsync(CancellationToken ct)
    {
        var local = _appDataFolders().FirstOrDefault(f => f.Name == "artwork").Path;
        if (string.IsNullOrEmpty(local) || !Directory.Exists(local)) return 0;

        string? Fix(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
            var normalized = url.Replace('\\', '/');
            int at = normalized.IndexOf("/ORBIT/artwork/", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            var candidate = Path.Combine(local, normalized[(at + "/ORBIT/artwork/".Length)..].Replace('/', Path.DirectorySeparatorChar));
            return !string.Equals(candidate, url, StringComparison.OrdinalIgnoreCase) && !File.Exists(url) && File.Exists(candidate) ? candidate : null;
        }

        int changed = 0;
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        foreach (var e in await db.LibraryEntries.Where(x => x.AlbumArtUrl != null && !x.AlbumArtUrl.StartsWith("http")).ToListAsync(ct).ConfigureAwait(false))
            if (Fix(e.AlbumArtUrl) is { } u) { e.AlbumArtUrl = u; changed++; }
        foreach (var e in await db.PlaylistTracks.Where(x => x.AlbumArtUrl != null && !x.AlbumArtUrl.StartsWith("http")).ToListAsync(ct).ConfigureAwait(false))
            if (Fix(e.AlbumArtUrl) is { } u) { e.AlbumArtUrl = u; changed++; }
        foreach (var e in await db.Tracks.Where(x => x.AlbumArtUrl != null && !x.AlbumArtUrl.StartsWith("http")).ToListAsync(ct).ConfigureAwait(false))
            if (Fix(e.AlbumArtUrl) is { } u) { e.AlbumArtUrl = u; changed++; }
        foreach (var e in await db.Projects.Where(x => x.AlbumArtUrl != null && !x.AlbumArtUrl.StartsWith("http")).ToListAsync(ct).ConfigureAwait(false))
            if (Fix(e.AlbumArtUrl) is { } u) { e.AlbumArtUrl = u; changed++; }
        if (changed > 0) await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return changed;
    }

    // ── copies of tracks no longer in the library (#656) ──────────────────

    /// <summary>
    /// Copies in the Vault whose track is no longer in the library, and what the _Removed folder
    /// holds. A copy counts as removed only when no current library track points at it by id or by
    /// file (a track re-imported under a new id keeps its copy). Reads only.
    /// </summary>
    public async Task<VaultRemovedPlan> PlanRemovedAsync(string vaultRoot, CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false) ?? new VaultManifest();
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        var removed = await FindRemovedAsync(vaultRoot, manifest, index, ct).ConfigureAwait(false);
        var (inFolder, folderBytes) = RemovedFolderStats(vaultRoot);
        return new VaultRemovedPlan(removed.Count, removed.Sum(e => e.Size),
            removed.Take(20).Select(e => e.RelativePath).ToList(), inFolder, folderBytes, manifest.MoveRemovedOnBackup);
    }

    /// <summary>Moves copies of removed tracks out of Music/ into _Removed/ (kept, out of the way).</summary>
    public Task<int> MoveRemovedAsync(string vaultRoot, CancellationToken ct = default) => HandleRemovedAsync(vaultRoot, delete: false, ct);

    /// <summary>Deletes copies of removed tracks from the Vault for good.</summary>
    public Task<int> DeleteRemovedAsync(string vaultRoot, CancellationToken ct = default) => HandleRemovedAsync(vaultRoot, delete: true, ct);

    /// <summary>Deletes everything in _Removed. Returns the bytes freed.</summary>
    public long EmptyRemovedFolder(string vaultRoot)
    {
        var folder = Path.Combine(vaultRoot, RemovedFolder);
        var (_, bytes) = RemovedFolderStats(vaultRoot);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        _logger.LogInformation("Vault: emptied {Folder} ({Bytes} bytes)", folder, bytes);
        return bytes;
    }

    /// <summary>Whether each backup moves copies of removed tracks to _Removed automatically.</summary>
    public async Task SetMoveRemovedOnBackupAsync(string vaultRoot, bool value, CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("This folder isn't an ORBIT Vault.");
        manifest.MoveRemovedOnBackup = value;
        await WriteJsonAtomicAsync(Path.Combine(vaultRoot, ManifestFile), manifest, ct).ConfigureAwait(false);
    }

    private async Task<int> HandleRemovedAsync(string vaultRoot, bool delete, CancellationToken ct)
    {
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("This folder isn't an ORBIT Vault.");
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        var removed = await FindRemovedAsync(vaultRoot, manifest, index, ct).ConfigureAwait(false);
        var gone = HandleRemoved(vaultRoot, manifest, removed, delete);
        var keep = index.Except(gone).ToList();
        await SaveProgressAsync(vaultRoot, manifest, keep, ct).ConfigureAwait(false);
        _logger.LogInformation("Vault: {Verb} {Count} copies of tracks no longer in the library", delete ? "deleted" : "moved to _Removed", gone.Count);
        return gone.Count;
    }

    /// <summary>
    /// Moves or deletes the copies and returns the entries whose copy is no longer in Music/. A copy that
    /// couldn't be moved (in use) isn't returned: it must stay in the index, or nothing would find it again.
    /// </summary>
    private List<VaultFileEntry> HandleRemoved(string vaultRoot, VaultManifest manifest, IReadOnlyList<VaultFileEntry> removed, bool delete)
    {
        var gone = new List<VaultFileEntry>();
        foreach (var e in removed)
        {
            var root = manifest.Roots.FirstOrDefault(r => r.Id == e.RootId);
            if (root == null) continue;
            var copy = VaultCopyPath(vaultRoot, root, e.RelativePath);
            try
            {
                if (!File.Exists(copy)) { gone.Add(e); continue; }
                if (delete)
                {
                    File.Delete(copy);
                }
                else
                {
                    var target = Path.Combine(vaultRoot, RemovedFolder, root.Folder, e.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(copy, target, overwrite: true);
                }
                gone.Add(e);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Vault: couldn't {Verb} {Path}", delete ? "delete" : "move", copy);
            }
        }
        return gone;
    }

    private async Task<List<VaultFileEntry>> FindRemovedAsync(string vaultRoot, VaultManifest manifest, List<VaultFileEntry> index, CancellationToken ct)
    {
        HashSet<string> liveHashes;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
            liveHashes = (await db.LibraryEntries.AsNoTracking().Select(e => e.UniqueHash).ToListAsync(ct).ConfigureAwait(false))
                .ToHashSet(StringComparer.Ordinal);

        // Also live: any copy a current library file maps to (AssignRoot on a scratch manifest copy, so
        // planning never adds roots to the real one).
        var (tracks, folders) = await LoadLibraryAsync(ct).ConfigureAwait(false);
        var scratch = Scratch(manifest);
        var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tracks)
        {
            var (root, relative) = AssignRoot(scratch, _local.Device.Id, folders, t.FilePath);
            liveKeys.Add(Key(root.Id, relative));
        }

        return index.Where(e => !liveHashes.Contains(e.TrackHash) && !liveKeys.Contains(Key(e.RootId, e.RelativePath))).ToList();
    }

    private static (int Files, long Bytes) RemovedFolderStats(string vaultRoot)
    {
        var folder = Path.Combine(vaultRoot, RemovedFolder);
        if (!Directory.Exists(folder)) return (0, 0);
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
        return (files.Length, files.Sum(f => new FileInfo(f).Length));
    }

    /// <summary>
    /// Re-reads every copy in the Vault and checks it against the checksum taken while copying, to
    /// catch copies that went missing or rotted on the backup drive. Copies from before checksums
    /// existed are compared with their original instead and get a checksum when they match.
    /// </summary>
    public async Task<VaultVerifyResult> VerifyVaultAsync(string vaultRoot, IProgress<VaultProgress>? progress = null, CancellationToken ct = default)
    {
        var manifest = await LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("This folder isn't an ORBIT Vault.");
        var index = await LoadIndexAsync(vaultRoot, ct).ConfigureAwait(false);
        int ok = 0, missing = 0, damaged = 0, added = 0, unknown = 0, done = 0;
        var problems = new List<string>();

        foreach (var e in index)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new VaultProgress("Verifying the Vault", done++, index.Count, e.RelativePath));
            var root = manifest.Roots.FirstOrDefault(r => r.Id == e.RootId);
            var copy = root == null ? null : VaultCopyPath(vaultRoot, root, e.RelativePath);
            if (copy == null || !File.Exists(copy))
            {
                missing++;
                if (problems.Count < 50) problems.Add($"Missing: {e.RelativePath}");
                continue;
            }

            var hash = await HashHexAsync(copy, ct).ConfigureAwait(false);
            if (e.FileSha256 != null)
            {
                e.Damaged = !string.Equals(hash, e.FileSha256, StringComparison.OrdinalIgnoreCase);
                if (!e.Damaged) ok++;
                else
                {
                    damaged++;
                    if (problems.Count < 50) problems.Add($"Damaged: {e.RelativePath}");
                }
                continue;
            }

            // No checksum yet: the original is the reference, if it hasn't changed since the copy.
            var original = File.Exists(e.OriginalPath) ? new FileInfo(e.OriginalPath) : null;
            bool originalUnchanged = original != null && original.Length == e.Size
                && (e.SourceModifiedUtc is not DateTime m || Math.Abs((original.LastWriteTimeUtc - m).TotalSeconds) < 2);
            if (!originalUnchanged)
            {
                unknown++;
                continue;
            }
            if (string.Equals(hash, await HashHexAsync(original!.FullName, ct).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase))
            {
                e.FileSha256 = hash;
                e.Damaged = false;
                e.SourceModifiedUtc ??= original.LastWriteTimeUtc;
                added++;
                ok++;
            }
            else if (e.SourceModifiedUtc != null)
            {
                damaged++; // same file, same time, different bytes: the copy changed
                e.Damaged = true;
                if (problems.Count < 50) problems.Add($"Damaged: {e.RelativePath}");
            }
            else
            {
                unknown++; // can't tell an in-place tag edit from a damaged copy
            }
        }

        manifest.LastVerifiedUtc = DateTime.UtcNow;
        await SaveProgressAsync(vaultRoot, manifest, index, ct).ConfigureAwait(false);
        var result = new VaultVerifyResult(index.Count, ok, missing, damaged, added, unknown, problems);
        _logger.LogInformation("Vault verify {Vault}: {Summary}", vaultRoot, result.Summary);
        return result;
    }

    /// <summary>
    /// Stages the Vault's database snapshot to replace the library database the next time ORBIT
    /// starts (the live database can't be swapped while it is open). The current database is
    /// backed up first at that moment; see <see cref="VaultPendingRestore"/>.
    /// </summary>
    public void ScheduleDatabaseRestore(string vaultRoot, string? snapshotPath = null)
    {
        var snapshot = ResolveSnapshot(vaultRoot, snapshotPath);
        if (!File.Exists(snapshot)) throw new FileNotFoundException("This Vault has no library database yet.", snapshot);
        var (check, _) = CheckSnapshot(snapshot);
        if (check != "ok") throw new InvalidDataException($"The Vault's database snapshot failed its check ({check}); not restoring it.");
        VaultPendingRestore.Schedule(_libraryDbPath(), snapshot);
        _logger.LogWarning("Vault: database restore from {Snapshot} scheduled for the next start", snapshot);
    }

    // ── internals ─────────────────────────────────────────────────────────

    /// <summary>The latest snapshot, or a chosen one that must be one of this Vault's snapshots.</summary>
    private static string ResolveSnapshot(string vaultRoot, string? snapshotPath)
    {
        if (string.IsNullOrWhiteSpace(snapshotPath)) return Path.Combine(vaultRoot, SnapshotFile);
        var full = Path.GetFullPath(snapshotPath);
        var latest = Path.GetFullPath(Path.Combine(vaultRoot, SnapshotFile));
        var folder = Path.GetFullPath(Path.Combine(vaultRoot, SnapshotsFolder)) + Path.DirectorySeparatorChar;
        if (!string.Equals(full, latest, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("That file isn't one of this Vault's library snapshots.", nameof(snapshotPath));
        return full;
    }

    /// <summary>
    /// Moves the replaced latest snapshot (and a 0.5.2 library.previous.db) into the dated history,
    /// then keeps only the newest <see cref="KeepOlderSnapshots"/>.
    /// </summary>
    internal static void RotateSnapshots(string vaultRoot, string? replacedLatest)
    {
        var folder = Path.Combine(vaultRoot, SnapshotsFolder);
        void Archive(string file)
        {
            Directory.CreateDirectory(folder);
            var stamp = File.GetLastWriteTimeUtc(file).ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var target = Path.Combine(folder, $"library-{stamp}.db");
            for (int n = 2; File.Exists(target); n++) target = Path.Combine(folder, $"library-{stamp}-{n}.db");
            File.Move(file, target);
        }

        var legacy = Path.Combine(vaultRoot, PreviousSnapshotFile);
        if (File.Exists(legacy)) Archive(legacy);
        if (replacedLatest != null && File.Exists(replacedLatest)) Archive(replacedLatest);

        if (!Directory.Exists(folder)) return;
        foreach (var old in NewestFirst(Directory.GetFiles(folder, "library-*.db")).Skip(KeepOlderSnapshots))
            File.Delete(old);
    }

    /// <summary>By when the snapshot was taken (its last write), not by name: two in the same second
    /// get a "-2" suffix that sorts before the plain name.</summary>
    private static IEnumerable<string> NewestFirst(IEnumerable<string> files) =>
        files.OrderByDescending(File.GetLastWriteTimeUtc).ThenByDescending(f => f, StringComparer.Ordinal);

    private sealed record LibraryTrack(string TrackHash, string FilePath, string? ContentHash);

    private async Task<(List<LibraryTrack> Tracks, List<string> Folders)> LoadLibraryAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var tracks = await db.LibraryEntries.AsNoTracking()
            .Where(e => e.AvailabilityState != SLSKDONET.Models.TrackAvailabilityState.Ghost && e.FilePath != "")
            .OrderBy(e => e.FilePath)
            .Select(e => new LibraryTrack(e.UniqueHash, e.FilePath, e.AudioContentHash))
            .ToListAsync(ct).ConfigureAwait(false);
        var folders = await db.LibraryFolders.AsNoTracking().Select(f => f.FolderPath).ToListAsync(ct).ConfigureAwait(false);
        // The same file listed by two entries is backed up once.
        var distinct = tracks.GroupBy(t => Path.GetFullPath(t.FilePath), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        return (distinct, folders);
    }

    /// <summary>
    /// The root a file belongs to (the deepest Library Source containing it) and its path inside
    /// that root. Files outside every source go to an "Other" root keyed by their drive.
    /// </summary>
    internal static (VaultRoot Root, string Relative) AssignRoot(VaultManifest manifest, string deviceId, IReadOnlyList<string> folders, string filePath)
    {
        var full = Path.GetFullPath(filePath);
        var source = folders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f)))
            .Where(f => full.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Length)
            .FirstOrDefault();

        string rootPath, relative;
        if (source != null)
        {
            rootPath = source;
            relative = Path.GetRelativePath(source, full);
        }
        else
        {
            rootPath = Path.GetPathRoot(full) ?? string.Empty;
            relative = full.Substring(rootPath.Length);
        }
        relative = relative.Replace('\\', '/').TrimStart('/').Normalize(System.Text.NormalizationForm.FormC);

        var root = manifest.Roots.FirstOrDefault(r => r.LocalPaths.TryGetValue(deviceId, out var p)
            && string.Equals(p, rootPath, StringComparison.OrdinalIgnoreCase));
        if (root == null)
        {
            var name = source != null ? Path.GetFileName(source) : "Other " + rootPath.TrimEnd(':', '\\', '/');
            root = new VaultRoot { Name = name, Folder = UniqueFolder(manifest, Slug(name)) };
            root.LocalPaths[deviceId] = rootPath;
            manifest.Roots.Add(root);
        }
        return (root, relative);
    }

    private static string UniqueFolder(VaultManifest manifest, string slug)
    {
        var candidate = slug;
        for (int n = 2; manifest.Roots.Any(r => string.Equals(r.Folder, candidate, StringComparison.OrdinalIgnoreCase)); n++)
            candidate = $"{slug}-{n}";
        return candidate;
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray();
        var s = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s.Length == 0 ? "music" : s;
    }

    private static string Key(string rootId, string relative) => rootId + "|" + relative;

    /// <summary>
    /// Whether the Vault's copy is still the file on disk: not found damaged, same size and audio hash, and the source
    /// hasn't been rewritten since (a tag edit). Entries from before the time was recorded count as
    /// current rather than re-copying the whole library once after an upgrade.
    /// </summary>
    internal static bool IsUpToDate(VaultFileEntry? known, long size, string? contentHash, DateTime sourceModifiedUtc) =>
        known is { Damaged: false }
        && known.Size == size
        && string.Equals(known.ContentHash ?? "", contentHash ?? "", StringComparison.Ordinal)
        && (known.SourceModifiedUtc is not DateTime m || Math.Abs((sourceModifiedUtc - m).TotalSeconds) < 2);

    private static string VaultCopyPath(string vaultRoot, VaultRoot root, string relative) =>
        System.IO.Path.Combine(vaultRoot, "Music", root.Folder, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    private static string LocalFilePath(string localRoot, string relative) =>
        System.IO.Path.Combine(localRoot, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    private static bool SamePath(string a, string b) =>
        string.Equals(System.IO.Path.TrimEndingDirectorySeparator(a.Replace('\\', '/')),
                      System.IO.Path.TrimEndingDirectorySeparator(b.Replace('\\', '/')), StringComparison.OrdinalIgnoreCase);


    private async Task SnapshotDatabaseAsync(string vaultRoot, CancellationToken ct)
    {
        var target = Path.Combine(vaultRoot, SnapshotFile);
        var temp = target + PartSuffix;
        if (File.Exists(temp)) File.Delete(temp);
        ct.ThrowIfCancellationRequested();
        await LibraryDatabaseMaintenance.CreateBackupAsync(_libraryDbPath(), temp).ConfigureAwait(false);
        SqliteConnection.ClearAllPools();
        var (check, _) = CheckSnapshot(temp);
        if (check != "ok")
        {
            File.Delete(temp);
            throw new InvalidDataException($"The database snapshot failed its check ({check}); the Vault's previous snapshot is kept.");
        }
        RotateSnapshots(vaultRoot, SwapSnapshot(temp, target));
        SnapshotRekordboxDatabase(vaultRoot);
    }

    /// <summary>
    /// Snapshots Rekordbox's <c>master.db</c> (+ WAL/SHM if present) into <c>&lt;vaultRoot&gt;/rekordbox/</c>
    /// when Rekordbox is closed (#657). Fail-open: never aborts an ORBIT Vault backup.
    /// </summary>
    internal bool SnapshotRekordboxDatabase(string vaultRoot, string? masterDbPath = null, Func<bool>? isRekordboxRunning = null)
    {
        var source = masterDbPath ?? DefaultRekordboxMasterDbPath();
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
            return false;

        if ((isRekordboxRunning ?? IsRekordboxProcessRunning)())
        {
            _logger.LogInformation("Vault: Rekordbox is running; skipping master.db snapshot.");
            return false;
        }

        try
        {
            var destDir = Path.Combine(vaultRoot, "rekordbox");
            Directory.CreateDirectory(destDir);
            var destDb = Path.Combine(destDir, "master.db");
            var tempDb = destDb + PartSuffix;
            File.Copy(source, tempDb, overwrite: true);
            File.Move(tempDb, destDb, overwrite: true);

            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var sideSource = source + suffix;
                var sideDest = destDb + suffix;
                if (File.Exists(sideSource))
                    File.Copy(sideSource, sideDest, overwrite: true);
                else if (File.Exists(sideDest))
                    File.Delete(sideDest);
            }

            _logger.LogInformation("Vault: snapshotted Rekordbox master.db to {Dest}", destDb);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Vault: could not snapshot Rekordbox master.db (continuing backup)");
            return false;
        }
    }

    private static string DefaultRekordboxMasterDbPath() =>
        OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Pioneer", "rekordbox", "master.db")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pioneer", "rekordbox", "master.db");

    private bool IsRekordboxProcessRunning()
    {
        try
        {
            return System.Diagnostics.Process.GetProcessesByName("rekordbox").Length > 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            _logger.LogDebug(ex, "Vault: could not query Rekordbox process state");
            return false;
        }
    }

    /// <summary>
    /// Puts the new snapshot in place and returns where the previous one went (null when there was none),
    /// to be archived under the time it was taken (moves keep the last-write time). If the new one can't be
    /// moved in, the previous one is put back: the Vault is never left without a library.db.
    /// </summary>
    internal static string? SwapSnapshot(string temp, string target)
    {
        var outgoing = target + ".outgoing";
        if (File.Exists(target)) File.Move(target, outgoing, overwrite: true);
        // else: an .outgoing left by a swap that was cut off (drive unplugged) is still the previous snapshot
        bool hasPrevious = File.Exists(outgoing);
        try
        {
            File.Move(temp, target);
        }
        catch
        {
            if (hasPrevious) File.Move(outgoing, target);
            throw;
        }
        return hasPrevious ? outgoing : null;
    }

    internal static (string Check, int Tracks) CheckSnapshot(string path)
    {
        if (!File.Exists(path)) return ("missing", 0);
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check;";
            var check = Convert.ToString(cmd.ExecuteScalar()) ?? "no answer";
            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='LibraryEntries';";
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return ("no library table", 0);
            cmd.CommandText = "SELECT count(*) FROM LibraryEntries;";
            return (check, Convert.ToInt32(cmd.ExecuteScalar()));
        }
        catch (SqliteException ex)
        {
            return (ex.Message, 0);
        }
    }

    private static (int Tracks, int Playlists, int Cues) CountSnapshot(string path)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        int Count(string table)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='{table}';";
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return 0;
            cmd.CommandText = $"SELECT count(*) FROM \"{table}\";";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        return (Count("LibraryEntries"), Count("Projects"), Count("CuePoints"));
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="target"/> via a temporary file, hashing the
    /// bytes as they pass (no second read) and flushing to the drive before the rename. Returns the
    /// SHA-256 in hex.
    /// </summary>
    private async Task<string> CopyHashedAsync(string source, string target, long expectedSize, CancellationToken ct)
    {
        var part = target + PartSuffix;
        try
        {
            string hex;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
                {
                    var buffer = new byte[1 << 20];
                    int read;
                    while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                    {
                        sha.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                    await output.FlushAsync(ct).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                }
                hex = Convert.ToHexString(sha.GetHashAndReset());
            }
            long copied = new FileInfo(part).Length;
            if (copied != expectedSize) throw new IOException($"The copy is incomplete ({copied} of {expectedSize} bytes).");
            File.Move(part, target, overwrite: true);
            return hex;
        }
        catch
        {
            try { if (File.Exists(part)) File.Delete(part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Vault: couldn't remove the partial copy {Path}", part);
            }
            throw;
        }
    }

    private static async Task<string> HashHexAsync(string path, CancellationToken ct) =>
        Convert.ToHexString(await HashAsync(path, ct).ConfigureAwait(false));

    private static async Task<bool> SameBytesAsync(string a, string b, CancellationToken ct)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        var ha = await HashAsync(a, ct).ConfigureAwait(false);
        var hb = await HashAsync(b, ct).ConfigureAwait(false);
        return ha.AsSpan().SequenceEqual(hb);
    }

    private static async Task<byte[]> HashAsync(string path, CancellationToken ct)
    {
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await SHA256.HashDataAsync(s, ct).ConfigureAwait(false);
    }

    private static List<VaultFileEntry> Sample(List<VaultFileEntry> entries, int n)
    {
        if (entries.Count <= n) return entries;
        return entries.OrderBy(_ => Random.Shared.Next()).Take(n).ToList();
    }

    internal static async Task<VaultManifest?> LoadManifestAsync(string vaultRoot, CancellationToken ct)
    {
        var path = Path.Combine(vaultRoot, ManifestFile);
        if (!File.Exists(path)) return null;
        await using var s = File.OpenRead(path);
        var m = await JsonSerializer.DeserializeAsync<VaultManifest>(s, Json, ct).ConfigureAwait(false);
        if (m != null && m.FormatVersion > VaultManifest.CurrentFormatVersion)
            throw new NotSupportedException("This Vault was written by a newer ORBIT. Update ORBIT to use it.");
        return m;
    }

    private static async Task<List<VaultFileEntry>> LoadIndexAsync(string vaultRoot, CancellationToken ct)
    {
        var path = Path.Combine(vaultRoot, IndexFile);
        if (!File.Exists(path)) return new List<VaultFileEntry>();
        await using var s = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<List<VaultFileEntry>>(s, Json, ct).ConfigureAwait(false) ?? new List<VaultFileEntry>();
    }

    private static async Task SaveProgressAsync(string vaultRoot, VaultManifest manifest, IEnumerable<VaultFileEntry> index, CancellationToken ct)
    {
        await WriteJsonAtomicAsync(Path.Combine(vaultRoot, IndexFile), index.OrderBy(e => e.RootId).ThenBy(e => e.RelativePath, StringComparer.Ordinal).ToList(), ct).ConfigureAwait(false);
        await WriteJsonAtomicAsync(Path.Combine(vaultRoot, ManifestFile), manifest, ct).ConfigureAwait(false);
    }

    /// <summary>Saves the list of copies after a stop or failure. The drive may be gone; the original
    /// problem is what the user hears about, so a failure here is only logged.</summary>
    private async Task TrySaveProgressAsync(string vaultRoot, VaultManifest manifest, IEnumerable<VaultFileEntry> index)
    {
        try
        {
            await SaveProgressAsync(vaultRoot, manifest, index, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Vault: couldn't save the list of copies after the backup stopped");
        }
    }

    private static async Task WriteJsonAtomicAsync<T>(string path, T value, CancellationToken ct)
    {
        var temp = path + PartSuffix;
        await using (var s = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(s, value, Json, ct).ConfigureAwait(false);
            s.Flush(flushToDisk: true); // before the rename, or unplugging the drive can leave an empty file under the real name
        }
        File.Move(temp, path, overwrite: true);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;

namespace SLSKDONET.Services.Vault;

/// <summary>Where this computer's library came from: written when a Vault restore is applied.</summary>
public sealed class GigEditBaseInfo
{
    public string VaultId { get; set; } = string.Empty;
    public DateTime RestoredUtc { get; set; }
    /// <summary>When edits were last sent to the Vault (the base then moved to that moment).</summary>
    public DateTime? LastSentUtc { get; set; }
}

/// <summary>Applies one reviewed edit to this computer's library. Returns null on success, else why it failed.</summary>
public interface IGigEditApplier
{
    Task<string?> ApplyAsync(GigEdit edit, CancellationToken ct);
}

/// <summary>One line of the review list on the computer importing edits.</summary>
public sealed record GigEditReviewItem(GigEdit Edit, GigEditStatus Status, string DeviceName, string? CurrentHere, int TracksNotHere = 0)
{
    public string KindText => GigEdits.KindName(Edit.Kind);

    /// <summary>What the other computer did, from its starting value.</summary>
    public string ChangeText => GigEdits.DescribeChange(Edit, Edit.Old)
        + (TracksNotHere > 0 ? $", {TracksNotHere} of them not in this library" : string.Empty);

    /// <summary>What this computer has now, shown for conflicts.</summary>
    public string HereText => Edit.Kind == GigEditKind.Playlist && CurrentHere is null ? "not here" : GigEdits.Describe(Edit.Kind, CurrentHere);

    /// <summary>Applied unless the user unticks it: only clean edits start ticked.</summary>
    public bool TickedByDefault => Status == GigEditStatus.Clean;

    public bool CanApply => Status is GigEditStatus.Clean or GigEditStatus.Conflict;
}

public sealed record GigEditReview(IReadOnlyList<GigEditReviewItem> Items, IReadOnlyList<string> Files, IReadOnlyList<string> Devices, int SkippedFiles)
{
    public int Clean => Items.Count(i => i.Status == GigEditStatus.Clean);
    public int Conflicts => Items.Count(i => i.Status == GigEditStatus.Conflict);
    public int AlreadyHere => Items.Count(i => i.Status == GigEditStatus.AlreadyHere);
    public int NotHere => Items.Count(i => i.Status == GigEditStatus.NotHere);
}

public sealed record GigEditSendResult(int Edits, string? FilePath);

public sealed record GigEditApplyResult(int Applied, int Failed, int LeftOut, bool FilesArchived, IReadOnlyList<string> Failures)
{
    public string Summary =>
        $"Applied {Applied} edit" + (Applied == 1 ? "" : "s")
        + (LeftOut > 0 ? $", left out {LeftOut}" : "")
        + (Failed > 0 ? $", {Failed} failed: {string.Join("; ", Failures.Take(3))}" + (Failures.Count > 3 ? "…" : "") : "")
        + (FilesArchived ? "." : ". The edits stay in the Vault so you can try again.");
}

/// <summary>
/// Vault phase 2, "gig edits come home" (epic #632). A computer whose library was restored from a
/// Vault keeps that database as its base. <see cref="SendAsync"/> writes everything edited since
/// (ratings, colours, energy, the user's grids and cues, playlists) to <c>changes/&lt;device&gt;/</c>
/// in the Vault, each with the value it started from, and moves the base forward. The main computer
/// reviews them (<see cref="ReviewAsync"/>): an edit whose starting value still matches here is
/// clean, one this computer also changed is a conflict the user decides. Nothing is synced as a
/// database file, and nothing is applied without the review.
/// </summary>
public sealed class VaultGigEditService
{
    public const string ChangesFolder = "changes";
    public const string ImportedFolder = "imported";
    public const string BaseFile = "vault-base.db";
    public const string BaseInfoFile = "vault-base.json";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly VaultLocalState _local;
    private readonly IGigEditApplier _applier;
    private readonly ILogger<VaultGigEditService> _logger;
    private readonly Func<string> _libraryDbPath;

    public VaultGigEditService(VaultLocalState local, IGigEditApplier applier, ILogger<VaultGigEditService> logger)
        : this(local, applier, logger, () => OrbitPaths.LibraryDbPath) { }

    internal VaultGigEditService(VaultLocalState local, IGigEditApplier applier, ILogger<VaultGigEditService> logger, Func<string> libraryDbPath)
    {
        _local = local;
        _applier = applier;
        _logger = logger;
        _libraryDbPath = libraryDbPath;
    }

    public static string BasePath(string dbPath) => Path.Combine(Path.GetDirectoryName(dbPath)!, BaseFile);
    public static string BaseInfoPath(string dbPath) => Path.Combine(Path.GetDirectoryName(dbPath)!, BaseInfoFile);

    /// <summary>
    /// Called by <see cref="VaultPendingRestore"/> with the verified copy of the snapshot just before
    /// it becomes the library: keeps it as the base later edits are measured against. Never throws:
    /// without a base this computer simply can't send edits until its next restore.
    /// </summary>
    internal static void KeepBase(string verifiedSnapshotCopy, string dbPath, string snapshotPath)
    {
        try
        {
            var vaultId = FindVaultId(snapshotPath);
            if (vaultId is null)
            {
                Serilog.Log.Warning("Vault restore: no vault.json near {Snapshot}; edits made here can't be sent back", snapshotPath);
                return;
            }
            var basePath = BasePath(dbPath);
            File.Copy(verifiedSnapshotCopy, basePath, overwrite: true);
            File.WriteAllText(BaseInfoPath(dbPath), JsonSerializer.Serialize(new GigEditBaseInfo { VaultId = vaultId, RestoredUtc = DateTime.UtcNow }, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Serilog.Log.Warning(ex, "Vault restore: couldn't keep the restored library as the base for gig edits");
        }
    }

    /// <summary>vault.json next to the snapshot, or one folder up for a dated snapshot.</summary>
    private static string? FindVaultId(string snapshotPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(snapshotPath));
        for (int i = 0; i < 2 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        {
            var manifest = Path.Combine(dir, VaultService.ManifestFile);
            if (File.Exists(manifest))
                return JsonSerializer.Deserialize<VaultManifest>(File.ReadAllText(manifest))?.VaultId;
        }
        return null;
    }

    /// <summary>This computer's base, or null when its library didn't come from a Vault.</summary>
    public GigEditBaseInfo? LoadBaseInfo()
    {
        var db = _libraryDbPath();
        var info = BaseInfoPath(db);
        if (!File.Exists(info) || !File.Exists(BasePath(db))) return null;
        try
        {
            return JsonSerializer.Deserialize<GigEditBaseInfo>(File.ReadAllText(info));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Vault: couldn't read {Info}", info);
            return null;
        }
    }

    /// <summary>Edits made here since the base (what Send would write). Empty without a base.</summary>
    public Task<IReadOnlyList<GigEdit>> PendingHereAsync(CancellationToken ct = default) => Task.Run<IReadOnlyList<GigEdit>>(() =>
    {
        var db = _libraryDbPath();
        if (LoadBaseInfo() is null) return Array.Empty<GigEdit>();
        return GigEdits.Diff(GigEdits.Read(BasePath(db)), GigEdits.Read(db));
    }, ct);

    /// <summary>
    /// Writes the edits made here since the base to the Vault and moves the base to now. The library
    /// is copied first and the edits are taken from that copy, so an edit made while sending is
    /// neither lost nor sent twice.
    /// </summary>
    public async Task<GigEditSendResult> SendAsync(string vaultRoot, CancellationToken ct = default)
    {
        var db = _libraryDbPath();
        var info = LoadBaseInfo() ?? throw new InvalidOperationException(
            "This computer's library wasn't restored from a Vault, so there's nothing to compare its edits with. Edits are sent from a computer that restored its library from the Vault.");
        var manifest = await VaultService.LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("That folder isn't a Vault.");
        if (!string.Equals(manifest.VaultId, info.VaultId, StringComparison.Ordinal))
            throw new InvalidOperationException("This computer's library came from a different Vault. Connect that Vault to send its edits.");

        var basePath = BasePath(db);
        var incoming = basePath + ".incoming";
        try
        {
            await SqliteBackupHelper.BackupWithRetryAsync(db, incoming, ct: ct).ConfigureAwait(false);
            var edits = await Task.Run(() => GigEdits.Diff(GigEdits.Read(basePath), GigEdits.Read(incoming)), ct).ConfigureAwait(false);
            if (edits.Count == 0)
            {
                File.Delete(incoming);
                return new GigEditSendResult(0, null);
            }

            var device = _local.Device;
            var file = new GigEditFile
            {
                VaultId = manifest.VaultId,
                DeviceId = device.Id,
                DeviceName = device.Name,
                CreatedUtc = DateTime.UtcNow,
                Edits = edits,
            };
            var folder = Path.Combine(vaultRoot, ChangesFolder, device.Id);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{file.CreatedUtc:yyyyMMdd-HHmmss-fff}.json");
            var part = path + ".part";
            await using (var s = File.Create(part))
            {
                await JsonSerializer.SerializeAsync(s, file, Json, ct).ConfigureAwait(false);
                s.Flush(flushToDisk: true); // before the rename: the drive may be unplugged right after
            }
            File.Move(part, path, overwrite: false);

            // Only once the edits are safely in the Vault does the base move forward.
            File.Move(incoming, basePath, overwrite: true);
            info.LastSentUtc = file.CreatedUtc;
            File.WriteAllText(BaseInfoPath(db), JsonSerializer.Serialize(info, Json));
            _logger.LogInformation("Vault: sent {Count} gig edits to {Path}", edits.Count, path);
            return new GigEditSendResult(edits.Count, path);
        }
        finally
        {
            foreach (var leftover in new[] { incoming, incoming + "-wal", incoming + "-shm" })
            {
                try { if (File.Exists(leftover)) File.Delete(leftover); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Vault: couldn't remove {Path}", leftover);
                }
            }
        }
    }

    /// <summary>Change files from other computers that haven't been imported here, oldest first.</summary>
    public IReadOnlyList<string> IncomingFiles(string vaultRoot)
    {
        var changes = Path.Combine(vaultRoot, ChangesFolder);
        if (!Directory.Exists(changes)) return Array.Empty<string>();
        var own = _local.Device.Id;
        return Directory.EnumerateDirectories(changes)
            .Where(d => !string.Equals(Path.GetFileName(d), own, StringComparison.OrdinalIgnoreCase))
            .SelectMany(d => Directory.EnumerateFiles(d, "*.json", SearchOption.TopDirectoryOnly))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Every incoming edit, merged per item and compared with this library. Changes nothing.</summary>
    public async Task<GigEditReview> ReviewAsync(string vaultRoot, CancellationToken ct = default)
    {
        var manifest = await VaultService.LoadManifestAsync(vaultRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("That folder isn't a Vault.");

        var files = new List<(GigEditFile File, string Path)>();
        int skipped = 0;
        foreach (var path in IncomingFiles(vaultRoot))
        {
            try
            {
                await using var s = File.OpenRead(path);
                var file = await JsonSerializer.DeserializeAsync<GigEditFile>(s, Json, ct).ConfigureAwait(false);
                if (file is null || file.FormatVersion > GigEditFile.CurrentFormatVersion || !string.Equals(file.VaultId, manifest.VaultId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Vault: skipping {Path}: newer format or another Vault", path);
                    skipped++;
                    continue;
                }
                files.Add((file, path));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Vault: couldn't read the edits in {Path}", path);
                skipped++;
            }
        }

        var ordered = files.OrderBy(f => f.File.CreatedUtc).ToList();
        var merged = GigEdits.Merge(ordered.Select(f => f.File));
        var here = await Task.Run(() => GigEdits.Read(_libraryDbPath()), ct).ConfigureAwait(false);
        var items = merged
            .Select(m => new GigEditReviewItem(m.Edit, GigEdits.Classify(m.Edit, here), m.Source.DeviceName, GigEdits.CurrentValue(m.Edit, here).Current,
                m.Edit.Kind == GigEditKind.Playlist ? (GigEdits.ParsePlaylist(m.Edit.New)?.Tracks.Distinct().Count(h => !here.Tracks.ContainsKey(h)) ?? 0) : 0))
            .OrderBy(i => i.Status switch { GigEditStatus.Conflict => 0, GigEditStatus.Clean => 1, GigEditStatus.NotHere => 2, _ => 3 })
            .ThenBy(i => i.Edit.Kind == GigEditKind.Playlist ? 1 : 0)
            .ThenBy(i => i.Edit.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new GigEditReview(items, ordered.Select(f => f.Path).ToList(),
            ordered.Select(f => f.File.DeviceName).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), skipped);
    }

    /// <summary>
    /// Applies the chosen edits. When every one of them worked, the reviewed files move to
    /// <c>imported/</c> (kept, never deleted) so they aren't offered again; otherwise they stay, and
    /// the next review shows the applied ones as already here.
    /// </summary>
    public async Task<GigEditApplyResult> ApplyAsync(GigEditReview review, IReadOnlyCollection<GigEditReviewItem> chosen, CancellationToken ct = default)
    {
        int applied = 0;
        var failures = new List<string>();
        // Tracks before playlists, so a playlist's tracks have their edits when it is rebuilt.
        foreach (var item in chosen.Where(i => i.CanApply).OrderBy(i => i.Edit.Kind == GigEditKind.Playlist ? 1 : 0))
        {
            ct.ThrowIfCancellationRequested();
            string? error;
            try
            {
                error = await _applier.ApplyAsync(item.Edit, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Vault: applying {Kind} for {Label} failed", item.Edit.Kind, item.Edit.Label);
                error = ex.Message;
            }
            if (error is null) applied++;
            else failures.Add($"{item.Edit.Label} ({item.KindText}): {error}");
        }

        int leftOut = review.Items.Count(i => i.CanApply) - chosen.Count(i => i.CanApply);
        bool archived = false;
        if (failures.Count == 0)
        {
            archived = true;
            foreach (var path in review.Files)
            {
                try
                {
                    var target = Path.Combine(Path.GetDirectoryName(path)!, ImportedFolder);
                    Directory.CreateDirectory(target);
                    File.Move(path, Path.Combine(target, Path.GetFileName(path)), overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Vault: couldn't move {Path} to imported", path);
                    archived = false;
                }
            }
        }
        var result = new GigEditApplyResult(applied, failures.Count, leftOut, archived, failures);
        _logger.LogInformation("Vault: gig edits imported: {Summary}", result.Summary);
        return result;
    }
}

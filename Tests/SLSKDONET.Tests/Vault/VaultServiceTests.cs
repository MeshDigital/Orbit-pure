using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.Vault;
using Xunit;

namespace SLSKDONET.Tests.Vault;

public sealed class VaultServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"orbit-vault-{Guid.NewGuid():N}");
    private readonly string _music;
    private readonly string _drive;
    private readonly string _dbPath;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly VaultService _service;

    public VaultServiceTests()
    {
        _music = Path.Combine(_root, "Music");
        _drive = Path.Combine(_root, "BackupDrive");
        Directory.CreateDirectory(_music);
        Directory.CreateDirectory(_drive);
        _dbPath = Path.Combine(_root, "AppData", "library.db");
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        CreateSqliteLibrary(_dbPath, tracks: 3);

        _options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"vault-{Guid.NewGuid():N}").Options;
        using (var db = new AppDbContext(_options))
        {
            db.LibraryFolders.Add(new LibraryFolderEntity { FolderPath = _music });
            db.SaveChanges();
        }
        var local = new VaultLocalState(Path.Combine(_root, "AppData", "vault-device.json"), NullLogger<VaultLocalState>.Instance);
        _service = new VaultService(new Factory(_options), local, NullLogger<VaultService>.Instance, () => _dbPath);
    }

    private static void CreateSqliteLibrary(string path, int tracks)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE LibraryEntries (UniqueHash TEXT PRIMARY KEY); CREATE TABLE Projects (Id TEXT); CREATE TABLE CuePoints (Id TEXT);";
        cmd.ExecuteNonQuery();
        for (int i = 0; i < tracks; i++)
        {
            cmd.CommandText = $"INSERT INTO LibraryEntries VALUES ('t{i}');";
            cmd.ExecuteNonQuery();
        }
    }

    private string Track(string relative, int size = 64, string? underRoot = null)
    {
        var path = Path.GetFullPath(Path.Combine(underRoot ?? _music, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Range(0, size).Select(i => (byte)(i * 7 + relative.Length)).ToArray());
        using var db = new AppDbContext(_options);
        db.LibraryEntries.Add(new LibraryEntryEntity
        {
            UniqueHash = "h-" + relative, FilePath = path, AvailabilityState = TrackAvailabilityState.Ready,
            AudioContentHash = "pcm:" + relative + size,
        });
        db.SaveChanges();
        return path;
    }

    private string Vault => VaultService.ResolveVaultRoot(_drive);

    [Fact]
    public async Task Backup_CopiesMusicUnderItsRoot_WithManifestIndexAndCheckedSnapshot()
    {
        Track("Artist/One.flac");
        Track("Artist/Two.mp3");

        var result = await _service.BackupAsync(Vault);

        Assert.True(result.IsHealthy, result.Summary);
        Assert.Equal(2, result.Copied);
        Assert.Equal(3, result.SnapshotTracks);
        Assert.True(File.Exists(Path.Combine(Vault, "Music", "music", "Artist", "One.flac")));
        Assert.True(File.Exists(Path.Combine(Vault, VaultService.ManifestFile)));
        Assert.True(File.Exists(Path.Combine(Vault, VaultService.IndexFile)));
        Assert.Empty(Directory.GetFiles(Vault, "*.orbit-vault-part", SearchOption.AllDirectories));

        var status = await _service.GetStatusAsync(Vault);
        Assert.NotNull(status!.LastBackupUtc);
        Assert.Equal(2, status.FilesInVault);
    }

    [Fact]
    public async Task AppData_CountsTowardsTheFreeSpace_AndItsProgressNeverPassesTheTotal()
    {
        var folders = new[] { ("artwork", 3), ("edits", 2) }.Select(f =>
        {
            var path = Directory.CreateDirectory(Path.Combine(_root, "AppData", f.Item1)).FullName;
            for (int i = 0; i < f.Item2; i++) File.WriteAllBytes(Path.Combine(path, $"{i}.bin"), new byte[100]);
            return (Name: f.Item1, Path: path);
        }).ToList();
        VaultService Service(long free) => new(new Factory(_options),
            new VaultLocalState(Path.Combine(_root, "AppData", "vault-device.json"), NullLogger<VaultLocalState>.Instance),
            NullLogger<VaultService>.Instance, () => _dbPath, appDataFolders: () => folders) { FreeBytesAt = _ => free };

        await Assert.ThrowsAsync<IOException>(() => Service(free: 499).BackupAsync(Vault)); // 5 files of 100 bytes

        var reports = new Reports();
        await Service(free: 500).BackupAsync(Vault, reports);
        var appData = reports.All.Where(p => p.Phase.StartsWith("Copying album art")).ToList();
        Assert.Equal(5, appData.Count);
        Assert.All(appData, p => Assert.True(p.Done < p.Total && p.Total == 5, $"{p.Done} of {p.Total}"));
    }

    private sealed class Reports : IProgress<VaultProgress>
    {
        public System.Collections.Generic.List<VaultProgress> All { get; } = new();
        public void Report(VaultProgress value) => All.Add(value);
    }

    [Fact]
    public async Task SecondBackup_CopiesOnlyWhatChanged_AndKeepsThePreviousSnapshot()
    {
        var one = Track("One.flac");
        Track("Two.flac");
        await _service.BackupAsync(Vault);

        var again = await _service.BackupAsync(Vault);
        Assert.Equal((0, 2), (again.Copied, again.Unchanged));

        File.WriteAllBytes(one, new byte[200]); // re-encoded / retagged
        await using (var db = new AppDbContext(_options))
        {
            var e = await db.LibraryEntries.SingleAsync(x => x.FilePath == one);
            e.AudioContentHash = "pcm:new";
            await db.SaveChangesAsync();
        }
        var third = await _service.BackupAsync(Vault);
        Assert.Equal((1, 1), (third.Copied, third.Unchanged));
        Assert.Equal(200, new FileInfo(Path.Combine(Vault, "Music", "music", "One.flac")).Length);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Vault, VaultService.SnapshotsFolder), "library-*.db").Length); // the 2 replaced snapshots
    }

    [Fact]
    public async Task Backup_CountsTracksWhoseFileIsGone_AndFilesOutsideSourcesGoToAnOtherRoot()
    {
        var gone = Track("Gone.flac");
        File.Delete(gone);
        Track("Loose.flac", underRoot: Path.Combine(_root, "Elsewhere"));

        var result = await _service.BackupAsync(Vault);

        Assert.Equal((1, 1), (result.Copied, result.MissingOnDisk));
        var manifest = await VaultService.LoadManifestAsync(Vault, default);
        var other = Assert.Single(manifest!.Roots);
        Assert.StartsWith("Other", other.Name);
    }

    [Fact]
    public async Task RestoreMissingFiles_PutsBackDeletedFiles_AndNeverOverwrites()
    {
        var lost = Track("Lost.flac");
        var kept = Track("Kept.flac");
        await _service.BackupAsync(Vault);
        var lostBytes = File.ReadAllBytes(lost);
        File.Delete(lost);
        File.WriteAllBytes(kept, new byte[] { 9 }); // changed since the backup: must not be overwritten

        var plan = await _service.PlanRestoreAsync(Vault);
        Assert.Equal(1, plan.FilesMissingLocally);

        var restored = await _service.RestoreMissingFilesAsync(Vault);

        Assert.Equal(1, restored.Restored);
        Assert.Equal(lostBytes, File.ReadAllBytes(lost));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(kept));
    }

    [Fact]
    public async Task PlanRestore_ComparesTheSnapshotWithTheCurrentLibrary()
    {
        Track("A.flac");
        await _service.BackupAsync(Vault);
        var plan = await _service.PlanRestoreAsync(Vault);
        Assert.Equal(3, plan.SnapshotTracks);
        Assert.Equal(1, plan.CurrentTracks);
    }

    [Fact]
    public async Task ScheduledRestore_SwapsTheDatabaseAtStartup_AfterSavingTheCurrentOne()
    {
        Track("A.flac");
        await _service.BackupAsync(Vault);

        // The live library changes after the backup.
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO LibraryEntries VALUES ('later');";
            cmd.ExecuteNonQuery();
        }
        File.WriteAllText(_dbPath + "-wal", "stale");

        _service.ScheduleDatabaseRestore(Vault);
        Assert.True(VaultPendingRestore.IsScheduled(_dbPath));

        var outcome = VaultPendingRestore.ApplyIfScheduled(_dbPath);

        Assert.True(outcome!.Applied, outcome.Message);
        Assert.False(VaultPendingRestore.IsScheduled(_dbPath));
        Assert.False(File.Exists(_dbPath + "-wal"));
        Assert.Equal(3, VaultService.CheckSnapshot(_dbPath).Tracks);
        Assert.Equal(4, VaultService.CheckSnapshot(outcome.SafetyBackupPath!).Tracks);
        Assert.True(File.Exists(outcome.SafetyBackupPath + "-wal"));
    }

    [Fact]
    public void ScheduledRestore_SnapshotUnreachable_IsSkippedOnce()
    {
        VaultPendingRestore.Schedule(_dbPath, Path.Combine(_root, "unplugged", "library.db"));
        var outcome = VaultPendingRestore.ApplyIfScheduled(_dbPath);
        Assert.False(outcome!.Applied);
        Assert.Contains("isn't reachable", outcome.Message);
        Assert.Null(VaultPendingRestore.ApplyIfScheduled(_dbPath)); // no loop on the next start
        Assert.Equal(3, VaultService.CheckSnapshot(_dbPath).Tracks);
    }

    [Fact]
    public async Task VaultFromANewerOrbit_IsRefused()
    {
        Directory.CreateDirectory(Vault);
        File.WriteAllText(Path.Combine(Vault, VaultService.ManifestFile), "{\"FormatVersion\": 99}");
        await Assert.ThrowsAsync<NotSupportedException>(() => _service.BackupAsync(Vault));
    }

    [Fact]
    public void ResolveVaultRoot_UsesAnExistingVault_OrMakesOneInside()
    {
        Assert.Equal(Path.Combine(Path.GetFullPath(_drive), "ORBIT Vault"), VaultService.ResolveVaultRoot(_drive));
        Directory.CreateDirectory(Path.Combine(_drive, "Mine"));
        File.WriteAllText(Path.Combine(_drive, "Mine", VaultService.ManifestFile), "{}");
        Assert.Equal(Path.GetFullPath(Path.Combine(_drive, "Mine")), VaultService.ResolveVaultRoot(Path.Combine(_drive, "Mine")));
    }

    // ── checksums, tag edits, verify (feedback 2026-11-28) ─────────────────────

    private async Task<System.Collections.Generic.List<VaultFileEntry>> IndexAsync()
    {
        await using var s = File.OpenRead(Path.Combine(Vault, VaultService.IndexFile));
        return (await System.Text.Json.JsonSerializer.DeserializeAsync<System.Collections.Generic.List<VaultFileEntry>>(s))!;
    }

    private string CopyOf(string relative) => Path.Combine(Vault, "Music", "music", relative.Replace('/', Path.DirectorySeparatorChar));

    [Fact]
    public async Task Backup_StoresTheChecksumOfEachCopy()
    {
        var one = Track("One.flac");
        await _service.BackupAsync(Vault);

        var entry = Assert.Single(await IndexAsync());
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(one)));
        Assert.Equal(expected, entry.FileSha256);
        Assert.Equal(File.GetLastWriteTimeUtc(one), entry.SourceModifiedUtc);
    }

    [Fact]
    public async Task TagOnlyEdit_SameSizeSameAudio_IsCopiedAgain()
    {
        var one = Track("One.flac");
        await _service.BackupAsync(Vault);

        // A tag edit: same length, same audio hash in the library, different bytes and a newer time.
        var bytes = File.ReadAllBytes(one);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(one, bytes);
        File.SetLastWriteTimeUtc(one, DateTime.UtcNow.AddMinutes(5));

        var again = await _service.BackupAsync(Vault);

        Assert.Equal(1, again.Copied);
        Assert.Equal(bytes, File.ReadAllBytes(CopyOf("One.flac")));
    }

    [Fact]
    public async Task OlderIndexWithoutTimes_IsNotRecopied_AndGetsTheTimeFilledIn()
    {
        Track("One.flac");
        await _service.BackupAsync(Vault);
        var index = await IndexAsync();
        index[0].SourceModifiedUtc = null; // as written by 0.5.2
        await File.WriteAllTextAsync(Path.Combine(Vault, VaultService.IndexFile), System.Text.Json.JsonSerializer.Serialize(index));

        var again = await _service.BackupAsync(Vault);

        Assert.Equal((0, 1), (again.Copied, again.Unchanged));
        Assert.NotNull((await IndexAsync())[0].SourceModifiedUtc);
    }

    [Fact]
    public async Task VerifyVault_FindsDamagedAndMissingCopies()
    {
        Track("Good.flac");
        Track("Rot.flac");
        Track("Gone.flac");
        await _service.BackupAsync(Vault);
        var rot = File.ReadAllBytes(CopyOf("Rot.flac"));
        rot[3] ^= 0x01; // one flipped bit on the backup drive
        File.WriteAllBytes(CopyOf("Rot.flac"), rot);
        File.Delete(CopyOf("Gone.flac"));

        var result = await _service.VerifyVaultAsync(Vault);

        Assert.False(result.IsHealthy);
        Assert.Equal((3, 1, 1, 1), (result.Checked, result.Ok, result.Damaged, result.Missing));
        Assert.Contains(result.Problems, p => p.Contains("Rot.flac"));
        Assert.NotNull((await _service.GetStatusAsync(Vault))!.LastVerifiedUtc);
    }

    [Fact]
    public async Task VerifyVault_GivesOlderCopiesAChecksum_WhenTheOriginalIsUnchanged()
    {
        Track("Old.flac");
        await _service.BackupAsync(Vault);
        var index = await IndexAsync();
        index[0].FileSha256 = null; // copied before checksums existed
        await File.WriteAllTextAsync(Path.Combine(Vault, VaultService.IndexFile), System.Text.Json.JsonSerializer.Serialize(index));

        var result = await _service.VerifyVaultAsync(Vault);

        Assert.True(result.IsHealthy, result.Summary);
        Assert.Equal(1, result.ChecksumsAdded);
        Assert.NotNull((await IndexAsync())[0].FileSha256);
    }

    // ── restore to another folder / another computer ────────────────────────

    // ── a backup repairs, resumes, and a restore brings back only what the library uses ──

    private void EditLibrary(Action<AppDbContext> edit)
    {
        using var db = new AppDbContext(_options);
        edit(db);
        db.SaveChanges();
    }

    [Fact]
    public async Task DamagedCopy_IsReplacedByTheNextBackup()
    {
        Track("A/One.flac");
        Track("A/Two.flac");
        await _service.BackupAsync(Vault);
        var copy = File.ReadAllBytes(CopyOf("A/One.flac"));
        copy[5] ^= 0xFF; // same size, as a rotting drive leaves it
        File.WriteAllBytes(CopyOf("A/One.flac"), copy);
        Assert.Equal(1, (await _service.VerifyVaultAsync(Vault)).Damaged);
        Assert.Equal(1, (await _service.EstimateAsync(Vault)).Files);

        var again = await _service.BackupAsync(Vault);

        Assert.Equal((1, 1), (again.Copied, again.Unchanged));
        Assert.True((await _service.VerifyVaultAsync(Vault)).IsHealthy);
    }

    [Fact]
    public async Task DamagedCopy_FoundByTheBackupsOwnCheck_IsReplacedByTheNextOne()
    {
        Track("A/One.flac");
        await _service.BackupAsync(Vault);
        var copy = File.ReadAllBytes(CopyOf("A/One.flac"));
        copy[5] ^= 0xFF;
        File.WriteAllBytes(CopyOf("A/One.flac"), copy);

        var found = await _service.BackupAsync(Vault);
        Assert.False(found.IsHealthy);
        Assert.Contains("the next backup copies them again", found.Summary);
        var repaired = await _service.BackupAsync(Vault);

        Assert.Equal(1, repaired.Copied);
        Assert.True(repaired.IsHealthy);
    }

    [Fact]
    public async Task StoppedBackup_CarriesOnWhereItWas()
    {
        for (int i = 0; i < 20; i++) Track($"A/{i:00}.flac");
        using var cts = new System.Threading.CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.BackupAsync(Vault, new StopAt(cts, 10), cts.Token));

        var again = await _service.BackupAsync(Vault);

        Assert.Equal((10, 10), (again.Copied, again.Unchanged));
    }

    private sealed class StopAt(System.Threading.CancellationTokenSource cts, int done) : IProgress<VaultProgress>
    {
        public void Report(VaultProgress v) { if (v.Phase == "Copying music" && v.Done == done) cts.Cancel(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenamedFile_DoesNotComeBackUnderItsOldName(bool backedUpAgain)
    {
        var old = Track("A/One.flac");
        await _service.BackupAsync(Vault);
        var now = Path.Combine(_music, "A", "Better name.flac");
        File.Move(old, now);
        EditLibrary(db => db.LibraryEntries.Single().FilePath = now);
        if (backedUpAgain) await _service.BackupAsync(Vault);

        var plan = await _service.PlanRestoreAsync(Vault);
        var result = await _service.RestoreMissingFilesAsync(Vault);

        Assert.Equal((0, 1), (plan.FilesMissingLocally, plan.LeftInVault));
        Assert.Equal((0, 1), (result.Restored, result.LeftInVault));
        Assert.False(File.Exists(old));

        if (!backedUpAgain) return;
        File.Delete(now); // the renamed file itself still comes back
        Assert.Equal(1, (await _service.RestoreMissingFilesAsync(Vault)).Restored);
        Assert.True(File.Exists(now));
        Assert.False(File.Exists(old));
    }

    [Fact]
    public async Task RenamedFile_LostBeforeTheNextBackup_StillComesBack()
    {
        var old = Track("A/One.flac");
        await _service.BackupAsync(Vault);
        File.Delete(old);
        EditLibrary(db => db.LibraryEntries.Single().FilePath = Path.Combine(_music, "A", "Better name.flac")); // nowhere to be found

        Assert.Equal(1, (await _service.RestoreMissingFilesAsync(Vault)).Restored);
    }

    [Fact]
    public async Task TrackMarkedFileMissing_ComesBack()
    {
        var lost = Track("A/One.flac");
        await _service.BackupAsync(Vault);
        File.Delete(lost);
        Track("A/Two.flac");
        EditLibrary(db =>
        {
            var e = db.LibraryEntries.Single(x => x.FilePath == lost);
            e.AvailabilityState = TrackAvailabilityState.Ghost;
            e.FilePath = "";
        });

        Assert.Equal(1, (await _service.RestoreMissingFilesAsync(Vault)).Restored);
        Assert.True(File.Exists(lost));
    }

    [Fact]
    public async Task RemovedTrack_DoesNotComeBack_ButAnEmptyLibraryGetsEverything()
    {
        var gone = Track("A/One.flac");
        Track("A/Two.flac");
        await _service.BackupAsync(Vault);
        File.Delete(gone);
        EditLibrary(db => db.LibraryEntries.Remove(db.LibraryEntries.Single(e => e.FilePath == gone)));

        var result = await _service.RestoreMissingFilesAsync(Vault);
        Assert.Equal((0, 1), (result.Restored, result.LeftInVault));
        Assert.Contains("stays only in the backup", result.Summary);
        Assert.False(File.Exists(gone));

        EditLibrary(db => db.LibraryEntries.RemoveRange(db.LibraryEntries)); // the library itself was lost
        Assert.Equal(1, (await _service.RestoreMissingFilesAsync(Vault)).Restored);
        Assert.True(File.Exists(gone));
    }

    [Fact]
    public async Task MusicAnotherComputerBackedUp_IsStillOffered()
    {
        Track("A/Mine.flac");
        await _service.BackupAsync(Vault);
        var other = new VaultService(new Factory(_options),
            new VaultLocalState(Path.Combine(_root, "AppData", "other-device.json"), NullLogger<VaultLocalState>.Instance),
            NullLogger<VaultService>.Instance, () => _dbPath);
        var theirs = Track("A/Theirs.flac");
        await other.BackupAsync(Vault);
        File.Delete(theirs);
        EditLibrary(db => db.LibraryEntries.Remove(db.LibraryEntries.Single(e => e.FilePath == theirs)));
        // The other computer keeps the same folder in the Vault's own copy of this root.
        var homes = (await _service.PlanRootsAsync(Vault, null)).ToDictionary(r => r.RootId, _ => _music);

        await _service.RestoreMissingFilesAsync(Vault, homes);

        Assert.True(File.Exists(theirs));
    }

    [Fact]
    public async Task RestoringAnOlderLibrary_BringsBackTheTracksItHas()
    {
        var gone = Track("A/One.flac");
        Track("A/Two.flac");
        await _service.BackupAsync(Vault);
        File.Delete(gone);
        EditLibrary(db => db.LibraryEntries.Remove(db.LibraryEntries.Single(e => e.FilePath == gone)));
        // The Vault's snapshot (still with the track) is waiting for the next start.
        var snapshot = Path.Combine(Vault, VaultService.SnapshotFile);
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "ALTER TABLE LibraryEntries ADD COLUMN FilePath TEXT; INSERT INTO LibraryEntries VALUES ('h-A/One.flac', $p);";
            cmd.Parameters.AddWithValue("$p", gone);
            cmd.ExecuteNonQuery();
        }
        _service.ScheduleDatabaseRestore(Vault);

        Assert.Equal(1, (await _service.RestoreMissingFilesAsync(Vault)).Restored);
        Assert.True(File.Exists(gone));
    }

    [Fact]
    public void ResolveLocalRoot_AnotherComputersPathOrAGoneDrive_IsNotUsable()
    {
        var root = new VaultRoot { Id = "r" };
        root.LocalPaths["this"] = OperatingSystem.IsWindows() ? @"Q:\Nowhere\Music" : "/Volumes/GoneDrive/Music";
        root.LocalPaths["mac"] = "/Users/dj/Music";

        Assert.False(VaultService.ResolveLocalRoot(root, "this", null).Usable);  // its drive isn't here
        Assert.False(VaultService.ResolveLocalRoot(root, "other-pc", null).Usable); // nothing recorded for this computer
        root.LocalPaths["this"] = Path.Combine(_root, "DeletedMusic"); // the folder is gone, the drive isn't
        Assert.True(VaultService.ResolveLocalRoot(root, "this", null).Usable);
        var chosen = VaultService.ResolveLocalRoot(root, "this", new System.Collections.Generic.Dictionary<string, string> { ["r"] = _music });
        Assert.True(chosen.Usable);
        Assert.Equal(_music, chosen.Path);

        if (!OperatingSystem.IsWindows())
        {
            root.LocalPaths["this"] = @"D:\Music"; // a Windows path is meaningless on a Mac
            Assert.False(VaultService.ResolveLocalRoot(root, "this", null).Usable);
        }
    }

    [Fact]
    public async Task RestoreToAChosenFolder_PutsTheFilesThere_AndRemembersItForThisComputer()
    {
        var one = Track("Artist/One.flac");
        await _service.BackupAsync(Vault);
        var bytes = File.ReadAllBytes(one);
        var newHome = Path.Combine(_root, "NewDrive", "Music");
        Directory.CreateDirectory(newHome);
        var rootId = (await _service.PlanRootsAsync(Vault, null)).Single().RootId;

        var result = await _service.RestoreMissingFilesAsync(Vault, new System.Collections.Generic.Dictionary<string, string> { [rootId] = newHome });

        Assert.Equal(1, result.Restored);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(newHome, "Artist", "One.flac")));
        var plan = Assert.Single(await _service.PlanRootsAsync(Vault, null));
        Assert.Equal(newHome, plan.LocalPath); // remembered: the next restore or backup from here uses it
        Assert.Equal(0, plan.MissingHere);
    }

    [Fact]
    public async Task RestoredCopy_ThatDoesntMatchItsChecksum_IsRefused()
    {
        var lost = Track("Lost.flac");
        await _service.BackupAsync(Vault);
        File.Delete(lost);
        var copy = File.ReadAllBytes(CopyOf("Lost.flac"));
        copy[1] ^= 0x10;
        File.WriteAllBytes(CopyOf("Lost.flac"), copy);

        var result = await _service.RestoreMissingFilesAsync(Vault);

        Assert.Equal((0, 1), (result.Restored, result.Failed));
        Assert.False(File.Exists(lost)); // never leave a damaged file where the library expects a good one
    }

    // ── dated snapshot history (#655) ───────────────────────────────────────

    private void AddLibraryTracks(int count)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        for (int i = 0; i < count; i++)
        {
            cmd.CommandText = $"INSERT INTO LibraryEntries VALUES ('x{Guid.NewGuid():N}');";
            cmd.ExecuteNonQuery();
        }
    }

    private static void Age(string folder, int minutes)
    {
        // Snapshots are ordered by when they were taken; space the test's quick backups out.
        foreach (var f in Directory.GetFiles(folder, "*.db", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(f, File.GetLastWriteTimeUtc(f).AddMinutes(-minutes));
    }

    [Fact]
    public async Task Snapshots_KeepTheLatestAndTwoOlder_NewestFirst_WithTheirCounts()
    {
        Track("One.flac");
        for (int run = 0; run < 4; run++)
        {
            if (Directory.Exists(Vault)) Age(Vault, 10);
            AddLibraryTracks(1); // 4, 5, 6, 7 tracks
            await _service.BackupAsync(Vault);
        }

        var snapshots = _service.ListSnapshots(Vault);

        Assert.Equal(3, snapshots.Count);
        Assert.True(snapshots[0].IsLatest);
        Assert.Equal(new[] { 7, 6, 5 }, snapshots.Select(s => s.Tracks));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Vault, VaultService.SnapshotsFolder)).Length);
    }

    [Fact]
    public async Task A052PreviousSnapshot_MovesIntoTheHistory()
    {
        Track("One.flac");
        await _service.BackupAsync(Vault);
        File.Copy(Path.Combine(Vault, VaultService.SnapshotFile), Path.Combine(Vault, VaultService.PreviousSnapshotFile));
        Age(Vault, 10);

        await _service.BackupAsync(Vault);

        Assert.False(File.Exists(Path.Combine(Vault, VaultService.PreviousSnapshotFile)));
        Assert.Equal(3, _service.ListSnapshots(Vault).Count);
    }

    [Fact]
    public async Task PlanAndRestore_AnOlderSnapshot()
    {
        Track("One.flac");
        await _service.BackupAsync(Vault);
        Age(Vault, 10);
        AddLibraryTracks(5);
        await _service.BackupAsync(Vault);
        var older = _service.ListSnapshots(Vault)[1];

        var plan = await _service.PlanRestoreAsync(Vault, older.Path);
        Assert.Equal(3, plan.SnapshotTracks);

        _service.ScheduleDatabaseRestore(Vault, older.Path);
        Assert.True(VaultPendingRestore.IsScheduled(_dbPath));
        VaultPendingRestore.Cancel(_dbPath);

        Assert.Throws<ArgumentException>(() => _service.ScheduleDatabaseRestore(Vault, _dbPath)); // not one of the Vault's snapshots
    }

    // ── copies of tracks no longer in the library (#656) ────────────────────

    private async Task RemoveFromLibrary(string path)
    {
        await using var db = new AppDbContext(_options);
        db.LibraryEntries.Remove(await db.LibraryEntries.SingleAsync(e => e.FilePath == path));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task RemovedTracks_AreFound_KeptByDefault_AndMovedToRemovedOnRequest()
    {
        var gone = Track("Gone.flac");
        Track("Kept.flac");
        await _service.BackupAsync(Vault);
        await RemoveFromLibrary(gone);

        var plan = await _service.PlanRemovedAsync(Vault);
        Assert.Equal(1, plan.Copies);
        Assert.Equal(new[] { "Gone.flac" }, plan.Sample);

        await _service.BackupAsync(Vault); // default policy: kept
        Assert.True(File.Exists(CopyOf("Gone.flac")));

        Assert.Equal(1, await _service.MoveRemovedAsync(Vault));
        Assert.False(File.Exists(CopyOf("Gone.flac")));
        Assert.True(File.Exists(Path.Combine(Vault, VaultService.RemovedFolder, "music", "Gone.flac")));
        Assert.DoesNotContain(await IndexAsync(), e => e.RelativePath == "Gone.flac");
        var after = await _service.PlanRemovedAsync(Vault);
        Assert.Equal((0, 1), (after.Copies, after.InRemovedFolder));

        Assert.True(_service.EmptyRemovedFolder(Vault) > 0);
        Assert.False(Directory.Exists(Path.Combine(Vault, VaultService.RemovedFolder)));
    }

    [Fact]
    public async Task ATrackReimportedUnderANewId_IsNotTreatedAsRemoved()
    {
        var path = Track("Same.flac");
        await _service.BackupAsync(Vault);
        await using (var db = new AppDbContext(_options))
        {
            var e = await db.LibraryEntries.SingleAsync(x => x.FilePath == path);
            db.LibraryEntries.Remove(e);
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "new-id", FilePath = path, AvailabilityState = TrackAvailabilityState.Ready, AudioContentHash = e.AudioContentHash });
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, (await _service.PlanRemovedAsync(Vault)).Copies);
    }

    [Fact]
    public async Task MoveRemovedOnBackup_MovesThemDuringTheBackup()
    {
        var gone = Track("Gone.flac");
        await _service.BackupAsync(Vault);
        await RemoveFromLibrary(gone);
        await _service.SetMoveRemovedOnBackupAsync(Vault, true);

        await _service.BackupAsync(Vault);

        Assert.False(File.Exists(CopyOf("Gone.flac")));
        Assert.True(File.Exists(Path.Combine(Vault, VaultService.RemovedFolder, "music", "Gone.flac")));
        Assert.True((await _service.PlanRemovedAsync(Vault)).MoveOnBackup);
    }

    [Fact]
    public async Task DeleteRemoved_DeletesOnlyCopiesOfRemovedTracks()
    {
        var gone = Track("Gone.flac");
        Track("Kept.flac");
        await _service.BackupAsync(Vault);
        await RemoveFromLibrary(gone);

        Assert.Equal(1, await _service.DeleteRemovedAsync(Vault));
        Assert.False(File.Exists(CopyOf("Gone.flac")));
        Assert.True(File.Exists(CopyOf("Kept.flac")));
        Assert.False(Directory.Exists(Path.Combine(Vault, VaultService.RemovedFolder)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARemovedTracksCopy_ThatIsInUse_StaysListed_AndIsHandledNextTime(bool duringBackup)
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere an open file can be moved
        var gone = Track("Gone.flac");
        await _service.BackupAsync(Vault);
        await RemoveFromLibrary(gone);
        if (duringBackup) await _service.SetMoveRemovedOnBackupAsync(Vault, true);

        using (new FileStream(CopyOf("Gone.flac"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (duringBackup) await _service.BackupAsync(Vault);
            else Assert.Equal(0, await _service.MoveRemovedAsync(Vault));
        }

        Assert.True(File.Exists(CopyOf("Gone.flac")));
        Assert.Contains(await IndexAsync(), e => e.RelativePath == "Gone.flac");
        Assert.Equal(1, await _service.MoveRemovedAsync(Vault));
        Assert.False(File.Exists(CopyOf("Gone.flac")));
    }

    [Fact]
    public async Task ScheduledRestore_SnapshotDamagedSinceItWasChosen_LeavesTheLibraryAlone()
    {
        Track("A.flac");
        await _service.BackupAsync(Vault);
        _service.ScheduleDatabaseRestore(Vault);
        File.WriteAllBytes(Path.Combine(Vault, VaultService.SnapshotFile), new byte[4096]); // the drive went bad before the restart
        var before = File.ReadAllBytes(_dbPath);

        var outcome = VaultPendingRestore.ApplyIfScheduled(_dbPath);

        Assert.False(outcome!.Applied);
        Assert.Equal(before, File.ReadAllBytes(_dbPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_dbPath)!, "*.vault-incoming*"));
    }

    [Fact]
    public void SwapSnapshot_NewOneCantBeMovedIn_PutsThePreviousOneBack()
    {
        var target = Path.Combine(_drive, "library.db");
        File.WriteAllText(target, "previous");

        Assert.ThrowsAny<IOException>(() => VaultService.SwapSnapshot(Path.Combine(_drive, "gone.part"), target));
        Assert.Equal("previous", File.ReadAllText(target));
    }

    [Fact]
    public void SwapSnapshot_AfterASwapThatWasCutOff_StillArchivesThePreviousOne()
    {
        var target = Path.Combine(_drive, "library.db");
        File.WriteAllText(target + ".outgoing", "previous");
        File.WriteAllText(target + ".part", "new");

        var previous = VaultService.SwapSnapshot(target + ".part", target);

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("previous", File.ReadAllText(previous!));
    }

    // ── album art, Edit Lab projects, fingerprints ──────────────────────────

    private string AppData(string relative, string content = "cover-bytes")
    {
        var path = Path.Combine(Path.GetDirectoryName(_dbPath)!, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Backup_CopiesAlbumArtEditLabAndFingerprints_OnlyWhatChanged()
    {
        Track("One.flac");
        var cover = AppData("artwork/embedded/abc123.jpg");
        AppData("artwork/DEADBEEF.cache");
        AppData("EditLab/projects/p1.json", "{}");
        AppData("Fingerprints/h1.fp", "fp");
        AppData("Spectrograms/s.png", "cache"); // a pure cache: not backed up

        var first = await _service.BackupAsync(Vault);

        Assert.Equal(4, first.AppFilesCopied);
        Assert.True(File.Exists(Path.Combine(Vault, VaultService.AppDataFolder, "artwork", "embedded", "abc123.jpg")));
        Assert.True(File.Exists(Path.Combine(Vault, VaultService.AppDataFolder, "EditLab", "projects", "p1.json")));
        Assert.False(Directory.Exists(Path.Combine(Vault, VaultService.AppDataFolder, "Spectrograms")));
        Assert.Contains("album art", first.Summary);

        Assert.Equal(0, (await _service.BackupAsync(Vault)).AppFilesCopied);
        File.WriteAllText(cover, "new-cover");
        File.SetLastWriteTimeUtc(cover, DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(1, (await _service.BackupAsync(Vault)).AppFilesCopied);
    }

    [Fact]
    public async Task Restore_BringsBackAlbumArt_AndPointsCoversFromAnotherComputerHere()
    {
        var track = Track("One.flac");
        var cover = AppData("artwork/embedded/abc123.jpg");
        await _service.BackupAsync(Vault);
        File.Delete(cover);
        await using (var db = new AppDbContext(_options))
        {
            // As restored from another machine's library.
            (await db.LibraryEntries.SingleAsync(e => e.FilePath == track)).AlbumArtUrl =
                @"C:\Users\other-dj\AppData\Roaming\ORBIT\artwork\embedded\abc123.jpg";
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "web", FilePath = "x", AlbumArtUrl = "https://i.scdn.co/image/1" });
            await db.SaveChangesAsync();
        }

        var result = await _service.RestoreMissingFilesAsync(Vault);

        Assert.True(File.Exists(cover));
        Assert.True(result.LibraryPathsRepointed >= 1);
        await using var check = new AppDbContext(_options);
        Assert.Equal(cover, (await check.LibraryEntries.SingleAsync(e => e.FilePath == track)).AlbumArtUrl);
        Assert.Equal("https://i.scdn.co/image/1", (await check.LibraryEntries.SingleAsync(e => e.UniqueHash == "web")).AlbumArtUrl);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public Factory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
    }
}

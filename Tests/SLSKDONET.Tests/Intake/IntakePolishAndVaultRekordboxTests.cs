using System;
using System.IO;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.Services.Intake;
using SLSKDONET.Services.Vault;
using Xunit;

namespace SLSKDONET.Tests.Intake;

public sealed class IntakePolishAndVaultRekordboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"orbit-657-{Guid.NewGuid():N}");

    public IntakePolishAndVaultRekordboxTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void ResolveLowBitrateFloor_FollowsSearchQualityProfiles()
    {
        var nonStrict = new AppConfig();
        SearchQualityProfiles.Apply(nonStrict, SearchQualityProfileKind.NonStrict);
        Assert.Equal(192, IntakeClassifier.ResolveLowBitrateFloor(nonStrict));

        var strict = new AppConfig();
        SearchQualityProfiles.Apply(strict, SearchQualityProfileKind.Strict);
        Assert.Equal(320, IntakeClassifier.ResolveLowBitrateFloor(strict));

        // 256 kbps MP3 is Good under NonStrict (192 floor) and Suspicious under Strict (320 floor)
        var mp3256 = new IntakeFacts(".mp3", true, "Bicep", "Glue", 260, 256, 0, null, 0, null);
        Assert.Equal(IntakeLane.Good, IntakeClassifier.Classify(mp3256, null, IntakeClassifier.ResolveLowBitrateFloor(nonStrict)).Lane);
        Assert.Equal(IntakeLane.Suspicious, IntakeClassifier.Classify(mp3256, null, IntakeClassifier.ResolveLowBitrateFloor(strict)).Lane);
    }

    [Fact]
    public void TagCleanupPreview_ReusesTagIssueDetector_AndParsesBlankTagsFromFilename()
    {
        var blank = new IntakeItemEntity
        {
            Id = "1",
            Lane = IntakeLane.Good,
            SourcePath = @"D:\USB\Bicep - Glue.flac",
            Artist = null,
            Title = null,
        };
        var blankPreview = IntakeTagCleanupPreview.Build(blank);
        Assert.NotNull(blankPreview);
        Assert.Contains("Bicep", blankPreview!);
        Assert.Contains("Glue", blankPreview!);

        var promo = new IntakeItemEntity
        {
            Id = "2",
            Lane = IntakeLane.Good,
            SourcePath = @"D:\USB\track.mp3",
            Artist = "Bicep",
            Title = "Glue [Free Download]",
        };
        var promoPreview = IntakeTagCleanupPreview.Build(promo);
        Assert.NotNull(promoPreview);
        Assert.Contains("Glue", promoPreview!);
    }

    [Fact]
    public void CsvExporter_ExportsOnlyRejectSuspiciousAndFailed_WithProperEscaping()
    {
        var items = new[]
        {
            new IntakeItemEntity { Lane = IntakeLane.Good, Artist = "Good", Title = "Track", Extension = ".flac", RelativePath = "a.flac", SourcePath = @"D:\a.flac" },
            new IntakeItemEntity { Lane = IntakeLane.Reject, Action = IntakeAction.Skip, Artist = "Bad, Artist", Title = "Broken \"File\"", Extension = ".flac", BitrateKbps = 900, DurationSeconds = 200, Reason = "Doesn't decode cleanly", RelativePath = "b.flac", SourcePath = @"D:\b.flac" },
            new IntakeItemEntity { Lane = IntakeLane.Suspicious, Action = IntakeAction.Skip, Artist = "DJ", Title = "Tool", Extension = ".mp3", BitrateKbps = 320, DurationSeconds = 25, Reason = "Short (25 s): a DJ tool?", RelativePath = "c.mp3", SourcePath = @"D:\c.mp3" },
        };

        var outPath = Path.Combine(_dir, "issues.csv");
        int count = IntakeCsvExporter.WriteToFile(outPath, items);
        Assert.Equal(2, count);

        var text = File.ReadAllText(outPath);
        Assert.Contains(IntakeCsvExporter.Header, text);
        Assert.Contains("\"Bad, Artist\"", text);
        Assert.Contains("\"Broken \"\"File\"\"\"", text);
        Assert.Contains("Short (25 s): a DJ tool?", text);
        Assert.DoesNotContain("Good,Track", text);
    }

    [Fact]
    public void Vault_SnapshotsRekordboxMasterDb_OnlyWhenRekordboxIsClosed()
    {
        var rbDir = Directory.CreateDirectory(Path.Combine(_dir, "rb")).FullName;
        var vaultDir = Directory.CreateDirectory(Path.Combine(_dir, "vault")).FullName;
        var masterDb = Path.Combine(rbDir, "master.db");
        File.WriteAllText(masterDb, "fake-rekordbox-db");
        File.WriteAllText(masterDb + "-wal", "fake-wal");

        var opts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={Path.Combine(_dir, "lib.db")}").Options;
        var vault = new VaultService(
            new TestDbFactory(opts),
            new VaultLocalState(Path.Combine(_dir, "device.json"), NullLogger<VaultLocalState>.Instance),
            NullLogger<VaultService>.Instance);

        // Skipped while Rekordbox is running
        Assert.False(vault.SnapshotRekordboxDatabase(vaultDir, masterDb, isRekordboxRunning: () => true));
        Assert.False(File.Exists(Path.Combine(vaultDir, "rekordbox", "master.db")));

        // Snapshotted when Rekordbox is closed
        Assert.True(vault.SnapshotRekordboxDatabase(vaultDir, masterDb, isRekordboxRunning: () => false));
        Assert.Equal("fake-rekordbox-db", File.ReadAllText(Path.Combine(vaultDir, "rekordbox", "master.db")));
        Assert.Equal("fake-wal", File.ReadAllText(Path.Combine(vaultDir, "rekordbox", "master.db-wal")));
    }

    private sealed class TestDbFactory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public TestDbFactory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
    }
}

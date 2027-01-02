using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Intake;
using SLSKDONET.Services.Vault;
using SLSKDONET.Tests.Services;
using SLSKDONET.Utils;
using Xunit;

namespace SLSKDONET.Tests.Intake;

/// <summary>
/// Two versions of a track with the same artist and title (radio edit and extended) through the real
/// import: the second must become a track of its own, and never take over the first one's cues.
/// </summary>
[Collection(NonParallelCollection.Name)]
public sealed class IntakeOtherVersionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orbit-intake-version-" + Guid.NewGuid().ToString("N"));
    private readonly string _title = "Song " + Guid.NewGuid().ToString("N");
    private readonly string _library;
    private readonly string _ssd;
    private readonly LibraryFolderScannerService _scanner = new(NullLogger<LibraryFolderScannerService>.Instance, null!, null!, null!);
    private readonly IntakeLibraryWriter _writer;

    private sealed class Factory : IDbContextFactory<AppDbContext> { public AppDbContext CreateDbContext() => new(); }

    public IntakeOtherVersionTests()
    {
        _library = Path.Combine(_root, "library");
        _ssd = Path.Combine(_root, "ssd");
        var config = new AppConfig { DownloadDirectory = _library };
        _writer = new IntakeLibraryWriter(config,
            new PathProviderService(config, new SLSKDONET.Services.FileNameFormatter(), NullLogger<PathProviderService>.Instance),
            _scanner, null!, null!, new Factory(), () => null, NullLogger<IntakeLibraryWriter>.Instance);
    }

    public void Dispose()
    {
        using (var db = new AppDbContext())
        {
            db.LibraryEntries.RemoveRange(db.LibraryEntries.Where(e => e.Title == _title));
            db.LibraryFolders.RemoveRange(db.LibraryFolders.Where(f => f.FolderPath.StartsWith(_root)));
            db.SaveChanges();
        }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Wav(string folder, string name, double seconds, int rate = 8000)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        using (var w = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(rate, 16, 1)))
            for (int i = 0; i < seconds * rate; i++) w.WriteSample((float)Math.Sin(i * 0.05 + seconds) * 0.3f);
        using var tag = TagLib.File.Create(path);
        tag.Tag.Title = _title;
        tag.Tag.Performers = new[] { "Version Artist" };
        tag.Save();
        return path;
    }

    private async Task<IntakeApplyResult> ApplyAsync(string file, int seconds)
    {
        var id = Guid.NewGuid().ToString();
        await using (var db = new AppDbContext())
        {
            db.IntakeSessions.Add(new IntakeSessionEntity { Id = id, SourceRoot = _ssd, Label = "SSD", Status = IntakeSessionStatus.Ready });
            db.IntakeItems.Add(new IntakeItemEntity
            {
                SessionId = id, SourcePath = file, RelativePath = Path.GetFileName(file), SizeBytes = new FileInfo(file).Length,
                Extension = ".wav", Status = IntakeItemStatus.Scanned, Lane = IntakeLane.Good, Action = IntakeAction.Keep,
                Artist = "Version Artist", Title = _title, DurationSeconds = seconds,
            });
            await db.SaveChangesAsync();
        }
        return await new IntakeApplyService(new Factory(), _writer, NullLogger<IntakeApplyService>.Instance).ApplyAsync(id);
    }

    private LibraryEntryEntity[] Tracks()
    {
        using var db = new AppDbContext();
        return db.LibraryEntries.AsNoTracking().Where(e => e.Title == _title).OrderBy(e => e.DurationSeconds).ToArray();
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(44100)] // better quality: this one used to take over the track that was there
    public async Task ALongerVersion_IsAddedAsItsOwnTrack_AndLeavesTheOwnedOneAlone(int rate)
    {
        var owned = Wav(_library, "radio.wav", 2);
        await _writer.ImportFilesAsync(new[] { owned }, CancellationToken.None);
        var before = Assert.Single(Tracks());

        var result = await ApplyAsync(Wav(_ssd, "extended.wav", 8, rate), 8);

        Assert.Equal((1, 0, 0), (result.Kept, result.AlreadyOwned, result.Failed));
        var tracks = Tracks();
        Assert.Equal(2, tracks.Length);
        Assert.Equal((before.UniqueHash, owned), (tracks[0].UniqueHash, tracks[0].FilePath));
        Assert.True(File.Exists(tracks[1].FilePath));
        Assert.Equal(before.UniqueHash, TrackVersionHash.IdentityOf(tracks[1].UniqueHash));

        // Both on one USB stick: two files, not one overwriting the other.
        PlaylistTrack T(LibraryEntryEntity e) => new() { Artist = e.Artist, Title = e.Title, TrackUniqueHash = e.UniqueHash, ResolvedFilePath = e.FilePath };
        Assert.NotEqual(DriveCopyService.TrackPath(_root, "Set", T(tracks[0])), DriveCopyService.TrackPath(_root, "Set", T(tracks[1])));

        // A second copy of the extended one is recognised as that version.
        var again = await ApplyAsync(Wav(_ssd, "extended again.wav", 8.5, 8000), 8);
        Assert.Equal((0, 1), (again.Kept, again.AlreadyOwned));
        Assert.Equal(2, Tracks().Length);
        Assert.Equal(2, Directory.GetFiles(_library, "*.wav", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task AnOrdinaryFolderScan_NeverSwapsATrackToAFileOfAnotherLength()
    {
        var owned = Wav(_library, "radio.wav", 2);
        await _writer.ImportFilesAsync(new[] { owned }, CancellationToken.None);
        Wav(_library, "extended.wav", 8, 44100);

        var id = (await _scanner.RegisterFolderAsync(_library)).Id;
        var result = await _scanner.ImportFoldersAsync(new LibraryImportRequest { FolderIds = new[] { id } });

        Assert.Equal((0, 0, 1), (result.Added, result.Upgraded, result.Duplicates));
        Assert.Equal(owned, Assert.Single(Tracks()).FilePath);
    }

    [Fact]
    public async Task ABetterCopyOfTheSameLength_StillReplacesTheFile()
    {
        var owned = Wav(_library, "low.wav", 4);
        await _writer.ImportFilesAsync(new[] { owned }, CancellationToken.None);
        var better = Wav(_library, "high.wav", 4, 44100);

        var id = (await _scanner.RegisterFolderAsync(_library)).Id;
        var result = await _scanner.ImportFoldersAsync(new LibraryImportRequest { FolderIds = new[] { id } });

        Assert.Equal(1, result.Upgraded);
        Assert.Equal(better, Assert.Single(Tracks()).FilePath);
    }

    [Fact]
    public void VersionHash_KeepsTheIdentity()
    {
        Assert.Equal("480s~artist-title", TrackVersionHash.ForVersion("artist-title", 480));
        Assert.Equal("500s~artist-title", TrackVersionHash.ForVersion("480s~artist-title", 500));
        Assert.Equal("artist-title", TrackVersionHash.IdentityOf("480s~artist-title"));
        Assert.Equal("90sbeat-title", TrackVersionHash.IdentityOf("90sbeat-title"));
    }
}

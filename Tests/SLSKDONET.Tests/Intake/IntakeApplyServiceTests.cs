using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.Intake;
using Xunit;

namespace SLSKDONET.Tests.Intake;

public sealed class IntakeApplyServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"orbit-intake-apply-{Guid.NewGuid():N}");
    private readonly string _source;
    private readonly string _library;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly FakeWriter _writer;
    private readonly IntakeApplyService _service;
    private readonly string _sessionId = Guid.NewGuid().ToString();

    public IntakeApplyServiceTests()
    {
        _source = Path.Combine(_root, "ssd");
        _library = Path.Combine(_root, "library");
        Directory.CreateDirectory(_source);
        Directory.CreateDirectory(_library);
        _options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"intake-apply-{Guid.NewGuid():N}").Options;
        _writer = new FakeWriter(_library) { Db = _options };
        _service = new IntakeApplyService(new Factory(_options), _writer, NullLogger<IntakeApplyService>.Instance);
        using var db = new AppDbContext(_options);
        db.IntakeSessions.Add(new IntakeSessionEntity { Id = _sessionId, SourceRoot = _source, Label = "SSD", Status = IntakeSessionStatus.Ready });
        db.SaveChanges();
    }

    private IntakeItemEntity Item(string name, IntakeAction action, string artist = "Artist", string? title = null,
        IntakeMatchKind match = IntakeMatchKind.None, int size = 4)
    {
        var path = Path.Combine(_source, name);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, size).ToArray());
        var item = new IntakeItemEntity
        {
            SessionId = _sessionId, SourcePath = path, RelativePath = name, SizeBytes = size,
            Extension = Path.GetExtension(name), Status = IntakeItemStatus.Scanned, Lane = IntakeLane.Good,
            Action = action, Artist = artist, Title = title ?? Path.GetFileNameWithoutExtension(name),
            MatchKind = match, MatchedTrackHash = match == IntakeMatchKind.None ? null : "lib1",
            MatchedFilePath = match == IntakeMatchKind.None ? null : Path.Combine(_library, "old.mp3"),
        };
        using var db = new AppDbContext(_options);
        db.IntakeItems.Add(item);
        db.SaveChanges();
        return item;
    }

    private Dictionary<string, IntakeItemEntity> Items()
    {
        using var db = new AppDbContext(_options);
        return db.IntakeItems.AsNoTracking().ToDictionary(i => i.RelativePath);
    }

    [Fact]
    public async Task Apply_KeepCopiesIntoTheLibrary_SkipLeavesIt_AndTheSourceIsUntouched()
    {
        Item("keep.flac", IntakeAction.Keep);
        Item("skip.flac", IntakeAction.Skip);
        var before = Directory.GetFiles(_source).OrderBy(p => p).ToArray();

        var result = await _service.ApplyAsync(_sessionId);

        Assert.Equal((1, 0, 1, 0, 0), (result.Kept, result.Replaced, result.Skipped, result.UpgradesQueued, result.Failed));
        var items = Items();
        Assert.Equal(IntakeItemStatus.Applied, items["keep.flac"].Status);
        Assert.True(File.Exists(items["keep.flac"].AppliedPath));
        Assert.Equal(new[] { items["keep.flac"].AppliedPath }, _writer.Imported);
        Assert.Equal(IntakeItemStatus.Skipped, items["skip.flac"].Status);
        Assert.Equal(before, Directory.GetFiles(_source).OrderBy(p => p).ToArray());
        Assert.Empty(Directory.GetFiles(_library, "*.orbit-intake-part", SearchOption.AllDirectories));

        await using var db = new AppDbContext(_options);
        Assert.Equal(IntakeSessionStatus.Done, (await db.IntakeSessions.SingleAsync()).Status);
    }

    [Fact]
    public async Task Apply_NeverOverwritesADifferentFileAtTheTarget()
    {
        Item("track.flac", IntakeAction.Keep, size: 10);
        var target = Path.Combine(_library, "Artist", "track.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, new byte[] { 1 });

        await _service.ApplyAsync(_sessionId);

        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(Path.Combine(_library, "Artist", "track (2).flac"), Items()["track.flac"].AppliedPath);
    }

    [Fact]
    public async Task Apply_ReplaceStagesACopy_AndCleansUpWhenTheSwapRefuses()
    {
        Item("better.flac", IntakeAction.Replace, match: IntakeMatchKind.Metadata);
        Item("locked.flac", IntakeAction.Replace, match: IntakeMatchKind.Metadata);
        _writer.RefuseReplace.Add("locked.flac");

        var result = await _service.ApplyAsync(_sessionId);

        Assert.Equal((1, 1), (result.Replaced, result.Failed));
        var items = Items();
        Assert.Equal(IntakeItemStatus.Applied, items["better.flac"].Status);
        Assert.Equal(IntakeItemStatus.Failed, items["locked.flac"].Status);
        Assert.Contains("path is locked", items["locked.flac"].Error);
        Assert.Empty(Directory.GetFiles(Path.Combine(_library, ".orbit-intake")));
        Assert.True(File.Exists(Path.Combine(_source, "locked.flac")));

        await using var db = new AppDbContext(_options);
        Assert.Equal(IntakeSessionStatus.Ready, (await db.IntakeSessions.SingleAsync()).Status); // a failure stays open
    }

    [Fact]
    public async Task Apply_UpgradesAreQueuedAsOneProjectNamedForTheDrive()
    {
        Item("a.mp3", IntakeAction.Upgrade, title: "A");
        Item("b.mp3", IntakeAction.Upgrade, title: "B");

        var result = await _service.ApplyAsync(_sessionId);

        Assert.Equal(2, result.UpgradesQueued);
        Assert.Equal("Intake upgrades: SSD", _writer.UpgradeTitle);
        Assert.Equal(new[] { "A", "B" }, _writer.Upgrades.Select(i => i.Title).OrderBy(t => t));
        Assert.All(Items().Values, i => Assert.Equal(IntakeItemStatus.Applied, i.Status));
    }

    [Fact]
    public async Task Apply_ImportFailure_KeepsTheCopiesAndSaysWhere()
    {
        Item("keep.flac", IntakeAction.Keep);
        _writer.ImportThrows = true;

        var result = await _service.ApplyAsync(_sessionId);

        Assert.Equal((0, 1), (result.Kept, result.Failed));
        Assert.Equal("1 failed", result.Summary);
        var item = Items()["keep.flac"];
        Assert.Equal(IntakeItemStatus.Failed, item.Status);
        Assert.Contains("not added to the library", item.Error);
        Assert.True(File.Exists(item.AppliedPath));
    }

    [Fact]
    public async Task Apply_OnlyCountsWhatTheLibraryReallyTook()
    {
        Item("ok.flac", IntakeAction.Keep);
        Item("owned.flac", IntakeAction.Keep);
        Item("bad.flac", IntakeAction.Keep);
        string At(string name) => Path.Combine(_library, "Artist", name);
        _writer.Report = new IntakeImportReport(
            new Dictionary<string, string> { [At("owned.flac")] = "lib1" },
            new Dictionary<string, string> { [At("bad.flac")] = "Not a recognised audio file." });

        var result = await _service.ApplyAsync(_sessionId);

        Assert.Equal((1, 1, 1), (result.Kept, result.AlreadyOwned, result.Failed));
        Assert.Equal("1 added to the library, 1 not added: already in your library, 1 failed", result.Summary);
        var items = Items();
        Assert.Equal(IntakeItemStatus.Applied, items["ok.flac"].Status);
        Assert.Equal((IntakeItemStatus.Skipped, "lib1"), (items["owned.flac"].Status, items["owned.flac"].MatchedTrackHash));
        Assert.False(File.Exists(At("owned.flac"))); // no unlisted second copy is left in the music folder
        Assert.True(File.Exists(Path.Combine(_source, "owned.flac")));
        Assert.Equal(IntakeItemStatus.Failed, items["bad.flac"].Status);
        Assert.Contains("Not a recognised audio file", items["bad.flac"].Error);
        Assert.True(File.Exists(At("bad.flac")));
    }

    [Fact]
    public async Task Apply_NeverRemovesAFileThatWasAlreadyInTheLibraryFolder()
    {
        Item("owned.flac", IntakeAction.Keep);
        var there = Path.Combine(_library, "Artist", "owned.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(there)!);
        File.Copy(Path.Combine(_source, "owned.flac"), there); // the very same file, not copied by Intake
        _writer.Report = new IntakeImportReport(new Dictionary<string, string> { [there] = "lib1" }, new Dictionary<string, string>());

        await _service.ApplyAsync(_sessionId);

        Assert.True(File.Exists(there));
    }

    [Fact]
    public async Task Apply_TwoDifferentFilesOfTheSameNameAndSize_AreBothCopied()
    {
        Folders("A/kick.wav", "B/kick.wav"); // loops of the same length are the same size to the byte
        Item("A/kick.wav", IntakeAction.Keep);
        Item("B/kick.wav", IntakeAction.Keep);
        File.WriteAllBytes(Path.Combine(_source, "B/kick.wav"), new byte[] { 1, 2, 3, 4 });

        await _service.ApplyAsync(_sessionId);

        var items = Items();
        Assert.Equal(new byte[] { 7, 7, 7, 7 }, File.ReadAllBytes(items["A/kick.wav"].AppliedPath!));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(items["B/kick.wav"].AppliedPath!));
    }

    [Fact]
    public async Task Apply_Stopped_AddsTheFilesAlreadyCopiedToTheLibrary()
    {
        Item("a.flac", IntakeAction.Keep);
        Item("b.flac", IntakeAction.Keep);
        using var cts = new CancellationTokenSource();
        _writer.OnTargetPath = i => { if (i.RelativePath == "b.flac") cts.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.ApplyAsync(_sessionId, null, cts.Token));

        var items = Items();
        Assert.Equal(IntakeItemStatus.Applied, items["a.flac"].Status);
        Assert.Equal(IntakeItemStatus.Scanned, items["b.flac"].Status);
        Assert.Equal(new[] { items["a.flac"].AppliedPath }, _writer.Imported);
    }

    [Fact]
    public async Task Apply_RetryAfterAFailedImport_ReusesTheCopy()
    {
        Item("track.flac", IntakeAction.Keep, size: 10);
        Directory.CreateDirectory(Path.Combine(_library, "Artist"));
        File.WriteAllBytes(Path.Combine(_library, "Artist", "track.flac"), new byte[] { 1 }); // so the copy is "track (2).flac"
        _writer.ImportThrows = true;
        await _service.ApplyAsync(_sessionId);
        _writer.ImportThrows = false;
        await _service.RetryFailedAsync(_sessionId);

        await _service.ApplyAsync(_sessionId);

        Assert.Equal(new[] { "track (2).flac", "track.flac" },
            Directory.GetFiles(Path.Combine(_library, "Artist")).Select(Path.GetFileName).OrderBy(n => n));
    }

    [Fact]
    public async Task Apply_SecondRunAfterSuccess_CopiesNothingAgain()
    {
        Item("keep.flac", IntakeAction.Keep);
        await _service.ApplyAsync(_sessionId);
        var again = await _service.ApplyAsync(_sessionId);
        Assert.Equal("Nothing to do", again.Summary);
        Assert.Single(_writer.Imported);
    }

    [Fact]
    public async Task SetAction_RefusesReplaceWithoutAMatch()
    {
        var item = Item("x.flac", IntakeAction.Keep);
        Assert.Equal(0, await _service.SetActionAsync(new[] { item.Id }, IntakeAction.Replace));
        Assert.Equal(1, await _service.SetActionAsync(new[] { item.Id }, IntakeAction.Skip));
        Assert.Equal(IntakeAction.Skip, Items()["x.flac"].Action);
    }

    [Fact]
    public async Task Apply_DriveUnplugged_Throws_AndChangesNothing()
    {
        Item("keep.flac", IntakeAction.Keep);
        Directory.Delete(_source, recursive: true);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _service.ApplyAsync(_sessionId));
        Assert.Equal(IntakeItemStatus.Scanned, Items()["keep.flac"].Status);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ── #654: folders become playlists, destination folder ────────────────

    private void Folders(params string[] relative)
    {
        foreach (var r in relative) Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_source, r))!);
    }

    private async Task Options(bool playlists, string? destination = null) =>
        await _service.SetSessionOptionsAsync(_sessionId, playlists, destination);

    [Fact]
    public async Task FoldersAsPlaylists_OnePerFolder_InFileOrder_WithOwnedDuplicatesPointingAtTheOwnedTrack()
    {
        Folders("Summer 2025/Warmup/b.flac", "Techno/c.flac");
        Item("Summer 2025/Warmup/b.flac", IntakeAction.Keep);
        Item("Summer 2025/Warmup/a.flac", IntakeAction.Keep);
        Item("Techno/c.flac", IntakeAction.Keep);
        var dup = Item("Techno/owned.flac", IntakeAction.Skip, match: IntakeMatchKind.ContentHash);
        Item("Techno/left.flac", IntakeAction.Skip); // not in the library, not in the playlist
        Item("top.flac", IntakeAction.Keep);
        using (var db = new AppDbContext(_options))
        {
            (await db.IntakeItems.SingleAsync(i => i.Id == dup.Id)).Lane = IntakeLane.Duplicate;
            await db.SaveChangesAsync();
        }
        await Options(playlists: true);

        var result = await _service.ApplyAsync(_sessionId);

        Assert.Equal(3, result.PlaylistsCreated);
        Assert.Equal("Intake · SSD", _writer.PlaylistGroup);
        var byName = _writer.Playlists.ToDictionary(p => p.Name);
        Assert.Equal(new[] { "h:a.flac", "h:b.flac" }, byName["Summer 2025 / Warmup"].TrackHashes);
        Assert.Equal(new[] { "h:c.flac", "lib1" }, byName["Techno"].TrackHashes);
        Assert.Equal(new[] { "h:top.flac" }, byName["SSD"].TrackHashes); // the top of the source is named after it
        Assert.Contains("3 folder playlists made", result.Summary);
    }

    [Fact]
    public async Task FoldersAsPlaylists_Off_MakesNone()
    {
        Folders("Techno/c.flac");
        Item("Techno/c.flac", IntakeAction.Keep);

        await _service.ApplyAsync(_sessionId);

        Assert.Null(_writer.PlaylistGroup);
    }

    [Fact]
    public async Task DestinationFolder_FilesKeptCopiesUnderIt_KeepingTheTemplateLayout()
    {
        var archive = Path.Combine(_root, "Archive");
        Directory.CreateDirectory(archive);
        Item("keep.flac", IntakeAction.Keep, artist: "Netsky");
        await Options(playlists: false, destination: archive);

        await _service.ApplyAsync(_sessionId);

        var expected = Path.Combine(archive, "Netsky", "keep.flac"); // the fake template files under <artist>/
        Assert.True(File.Exists(expected));
        Assert.Equal(expected, Items()["keep.flac"].AppliedPath);
        Assert.Equal(new[] { expected }, _writer.Imported);
    }

    [Fact]
    public async Task DestinationFolder_ThatIsGone_IsRefusedBeforeCopying()
    {
        Item("keep.flac", IntakeAction.Keep);
        await Options(playlists: false, destination: Path.Combine(_root, "Unplugged"));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _service.ApplyAsync(_sessionId));
        Assert.Empty(_writer.Imported);
    }

    private sealed class FakeWriter : IIntakeLibraryWriter
    {
        public FakeWriter(string root) => LibraryRoot = root;
        public string LibraryRoot { get; }
        public readonly List<string> Imported = new();
        public readonly HashSet<string> RefuseReplace = new();
        public readonly List<IntakeItemEntity> Upgrades = new();
        public string? UpgradeTitle;
        public bool ImportThrows;
        public IntakeImportReport? Report;
        public DbContextOptions<AppDbContext>? Db;
        public string? PlaylistGroup;
        public readonly List<IntakeFolderPlaylist> Playlists = new();

        public Action<IntakeItemEntity>? OnTargetPath;

        public string TargetPathFor(IntakeItemEntity item)
        {
            OnTargetPath?.Invoke(item);
            return Path.Combine(LibraryRoot, item.Artist ?? "Unknown", Path.GetFileName(item.SourcePath));
        }

        public Task<IntakeImportReport> ImportFilesAsync(IReadOnlyList<string> paths, CancellationToken ct)
        {
            if (ImportThrows) throw new IOException("database is locked");
            Imported.AddRange(paths);
            if (Db != null)
            {
                using var db = new AppDbContext(Db);
                foreach (var p in paths) db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "h:" + Path.GetFileName(p), FilePath = p });
                db.SaveChanges();
            }
            return Task.FromResult(Report ?? IntakeImportReport.AllAdded);
        }

        public Task<string> ReplaceAsync(IntakeItemEntity item, string newFile, CancellationToken ct)
        {
            if (RefuseReplace.Contains(item.RelativePath))
                throw new InvalidOperationException("Track lib1 path is locked (exported/protected); unlock before upgrading.");
            var target = Path.Combine(LibraryRoot, "replaced-" + item.RelativePath);
            File.Move(newFile, target);
            return Task.FromResult(target);
        }

        public Task<int> QueueUpgradesAsync(string title, IReadOnlyList<IntakeItemEntity> items, CancellationToken ct)
        {
            UpgradeTitle = title;
            Upgrades.AddRange(items);
            return Task.FromResult(items.Count);
        }

        public Task<int> SyncFolderPlaylistsAsync(string group, IReadOnlyList<IntakeFolderPlaylist> playlists, CancellationToken ct)
        {
            PlaylistGroup = group;
            Playlists.AddRange(playlists);
            return Task.FromResult(playlists.Count);
        }
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public Factory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
    }
}

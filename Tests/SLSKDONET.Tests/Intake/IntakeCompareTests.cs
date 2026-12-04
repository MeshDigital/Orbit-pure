using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Intake;
using SLSKDONET.ViewModels.Intake;
using Xunit;

namespace SLSKDONET.Tests.Intake;

/// <summary>
/// #653: before Intake swaps in a "better copy", the DJ sees both files side by side, what their copy
/// carries, and can A/B them at the same musical moment.
/// </summary>
public sealed class IntakeCompareTests : IDisposable
{
    private readonly DbContextOptions<AppDbContext> _options =
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"intake-compare-{Guid.NewGuid():N}").Options;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"orbit-intake-compare-{Guid.NewGuid():N}");
    private readonly string _mine;
    private readonly string _incoming;

    public IntakeCompareTests()
    {
        Directory.CreateDirectory(_dir);
        _mine = Path.Combine(_dir, "mine.mp3");
        _incoming = Path.Combine(_dir, "incoming.flac");
        File.WriteAllBytes(_mine, new byte[3000]);
        File.WriteAllBytes(_incoming, new byte[9000]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string SeedMatchedItem(bool matched = true)
    {
        using var db = new AppDbContext(_options);
        var session = new IntakeSessionEntity { SourceRoot = _dir, Label = "SSD", Status = IntakeSessionStatus.Ready };
        db.IntakeSessions.Add(session);
        var item = new IntakeItemEntity
        {
            SessionId = session.Id, SourcePath = _incoming, RelativePath = "incoming.flac", Extension = ".flac",
            Status = IntakeItemStatus.Scanned, Lane = IntakeLane.BetterCopy, Action = IntakeAction.Replace,
            Reason = "Better than your copy (MP3 192 kbps)", Artist = "Artist", Title = "Track",
            BitrateKbps = 980, SampleRate = 44100, BitsPerSample = 16, SizeBytes = 9000, DurationSeconds = 300,
            SpectralCutoffHz = 21500, SpectralVerdict = "GenuineLossless",
        };
        if (matched)
        {
            item.MatchKind = IntakeMatchKind.Metadata;
            item.MatchedTrackHash = "lib1";
            item.MatchedFilePath = _mine;
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "lib1", FilePath = _mine, Format = "mp3", Bitrate = 192, DurationSeconds = 300 });
            var warmup = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "Warmup" };
            var peak = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "Peak time" };
            var gone = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "Deleted one", IsDeleted = true };
            db.Projects.AddRange(warmup, peak, gone);
            foreach (var p in new[] { warmup, peak, gone })
                db.PlaylistTracks.Add(new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = p.Id, TrackUniqueHash = "lib1", Artist = "Artist", Title = "Track" });
            db.CuePoints.AddRange(
                new CuePointEntity { TrackUniqueHash = "lib1", TimestampInSeconds = 32 },
                new CuePointEntity { TrackUniqueHash = "lib1", TimestampInSeconds = 96 });
        }
        db.IntakeItems.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private IntakeCompareService Service() =>
        new(new Factory(_options), NullLogger<IntakeCompareService>.Instance, integrity: null, decoder: null,
            readFacts: _ => new AudioFileFacts("Artist", "Track", null, TimeSpan.FromSeconds(300), 192, 44100, 0, null, null, "MPEG-1 Layer 3"));

    [Fact]
    public async Task Compare_ShowsBothSides_ThePlaylistsAndCuesMyCopyCarries()
    {
        var id = SeedMatchedItem();

        var c = await Service().CompareAsync(id);

        Assert.NotNull(c);
        Assert.Equal(("mp3", 192, 44100, 3000L), (c!.Existing.Format, c.Existing.BitrateKbps, c.Existing.SampleRate, c.Existing.SizeBytes));
        Assert.Equal(("flac", 980, 21500.0), (c.Incoming.Format, c.Incoming.BitrateKbps, c.Incoming.CutoffHz!.Value));
        Assert.Equal(new[] { "Peak time", "Warmup" }, c.Playlists); // deleted playlists left out
        Assert.Equal(2, c.CueCount);
    }

    [Fact]
    public async Task Compare_WithoutALibraryMatch_IsNull()
    {
        var id = SeedMatchedItem(matched: false);
        Assert.Null(await Service().CompareAsync(id));
    }

    [Fact]
    public void Facts_MarkTheBetterSide()
    {
        var mine = new IntakeCompareSide("m", true, "mp3", 192, 44100, 0, 3000, 300, 16000, null);
        var incoming = new IntakeCompareSide("i", true, "flac", 980, 44100, 16, 9000, 300, 21500, null);

        var facts = IntakeCompareViewModel.BuildFacts(new IntakeComparison(mine, incoming, Array.Empty<string>(), 0, 0));

        var highs = facts.Single(f => f.Label == "Highs reach");
        Assert.Equal(("16.0 kHz", "21.5 kHz", true, false), (highs.Mine, highs.Incoming, highs.IncomingIsBetter, highs.MineIsBetter));
        Assert.True(facts.Single(f => f.Label == "Bitrate").IncomingIsBetter);
    }

    private sealed class FakePlayer : ILibraryPreviewPlayer
    {
        public readonly List<(string Path, double Start)> Requests = new();
        public double? Position;
        public bool IsPreviewPlaying => Requests.Count > 0;
        public string? CurrentPreviewPath => Requests.LastOrDefault().Path;
        public double? PositionSeconds => Position;
        public event EventHandler<float[]>? SpectrumChanged { add { } remove { } }
        public event EventHandler? PreviewStopped { add { } remove { } }
        public void RequestPreview(string filePath, double? bpm = null, double startSeconds = 0) => Requests.Add((filePath, startSeconds));
        public void StopPreview() { }
        public void Dispose() { }
    }

    private static IntakeRowViewModel Row(IntakeItemEntity item, Func<IntakeRowViewModel, IntakeAction, Task> set) =>
        new(item, set, togglePreview: null, compare: _ => { });

    [Fact]
    public async Task AB_SwitchesAtTheSameMusicalMoment_UsingTheMeasuredOffset()
    {
        var id = SeedMatchedItem();
        var service = new Mock<IIntakeCompareService>();
        service.Setup(s => s.CompareAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new IntakeComparison(
            new IntakeCompareSide(_mine, true, "mp3", 192, 44100, 0, 3000, 300, 16000, null),
            new IntakeCompareSide(_incoming, true, "flac", 980, 44100, 16, 9000, 300, 21500, null),
            Array.Empty<string>(), 0, OffsetSeconds: 0.05)); // the incoming file's audio starts 50 ms later
        IntakeItemEntity item;
        await using (var db = new AppDbContext(_options)) item = await db.IntakeItems.SingleAsync();
        var player = new FakePlayer();
        var vm = new IntakeCompareViewModel(Row(item, (_, _) => Task.CompletedTask), player, (_, _) => Task.CompletedTask, () => { }, NullLogger.Instance);
        await vm.LoadAsync(service.Object);

        vm.PlayMineCommand.Execute(null);
        Assert.Equal((_mine, 105.0), player.Requests[^1]); // a third in, past the intro

        player.Position = 120.0;
        vm.SwitchCommand.Execute(null);
        Assert.Equal(_incoming, player.Requests[^1].Path);
        Assert.Equal(120.05, player.Requests[^1].Start, 6);

        player.Position = 130.05;
        vm.SwitchCommand.Execute(null);
        Assert.Equal(_mine, player.Requests[^1].Path);
        Assert.Equal(130.0, player.Requests[^1].Start, 6);
        Assert.Equal("Playing: your copy", vm.NowPlayingText);
    }

    [Fact]
    public async Task UseIncoming_SetsReplace_AndKeepMine_SetsSkip_ThenCloses()
    {
        var id = SeedMatchedItem();
        IntakeItemEntity item;
        await using (var db = new AppDbContext(_options)) item = await db.IntakeItems.SingleAsync();
        var service = Service();
        var chosen = new List<IntakeAction>();
        int closed = 0;
        var row = Row(item, (_, _) => Task.CompletedTask);
        var vm = new IntakeCompareViewModel(row, new FakePlayer(), (_, a) => { chosen.Add(a); return Task.CompletedTask; }, () => closed++, NullLogger.Instance);
        await vm.LoadAsync(service);

        await vm.KeepMineCommand.ExecuteAsync(null);
        await vm.UseIncomingCommand.ExecuteAsync(null);

        Assert.Equal(new[] { IntakeAction.Skip, IntakeAction.Replace }, chosen);
        Assert.Equal(IntakeAction.Replace, row.SelectedAction!.Action);
        Assert.Equal(2, closed);
    }

    [Fact]
    public async Task OnlyRowsMatchedToALibraryTrack_OfferCompare()
    {
        var matched = SeedMatchedItem();
        await using var db = new AppDbContext(_options);
        var item = await db.IntakeItems.SingleAsync(i => i.Id == matched);
        Assert.True(Row(item, (_, _) => Task.CompletedTask).CanCompare);

        item.MatchKind = IntakeMatchKind.None;
        item.MatchedTrackHash = null;
        Assert.False(Row(item, (_, _) => Task.CompletedTask).CanCompare);
    }

    [Fact]
    public async Task Dispose_CancelsInFlightComparisonWithoutSettingError()
    {
        var id = SeedMatchedItem();
        IntakeItemEntity item;
        await using (var db = new AppDbContext(_options)) item = await db.IntakeItems.SingleAsync(i => i.Id == id);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowService = new SlowCompareService(started, cancelled);

        var row = Row(item, (_, _) => Task.CompletedTask);
        var vm = new IntakeCompareViewModel(row, new FakePlayer(), (_, _) => Task.CompletedTask, () => { }, NullLogger.Instance);

        var loadTask = vm.LoadAsync(slowService);
        await started.Task;
        vm.Dispose();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await loadTask;
        Assert.False(vm.HasError);
    }

    private sealed class SlowCompareService : IIntakeCompareService
    {
        private readonly TaskCompletionSource _started;
        private readonly TaskCompletionSource _cancelled;
        public SlowCompareService(TaskCompletionSource started, TaskCompletionSource cancelled) { _started = started; _cancelled = cancelled; }
        public async Task<IntakeComparison?> CompareAsync(string itemId, CancellationToken ct = default)
        {
            _started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return null;
            }
            catch (OperationCanceledException)
            {
                _cancelled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public Factory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
    }
}

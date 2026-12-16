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
using SLSKDONET.Services.Intake;
using SLSKDONET.ViewModels.Intake;
using Xunit;

namespace SLSKDONET.Tests.Intake;

public sealed class IntakeViewModelTests
{
    private readonly DbContextOptions<AppDbContext> _options =
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"intake-vm-{Guid.NewGuid():N}").Options;

    private IntakeViewModel Create(SLSKDONET.Services.Audio.ILibraryPreviewPlayer? preview = null)
    {
        var factory = new Factory(_options);
        var scan = new IntakeScanService(factory, Mock.Of<IIntakeFileInspector>(), NullLogger<IntakeScanService>.Instance);
        var apply = new IntakeApplyService(factory, Mock.Of<IIntakeLibraryWriter>(), NullLogger<IntakeApplyService>.Instance);
        return new IntakeViewModel(scan, apply, factory, Mock.Of<IDialogService>(), NullLogger<IntakeViewModel>.Instance, preview: preview);
    }

    private void Seed(IntakeSessionStatus status, params (string Name, IntakeLane Lane, IntakeAction Action, IntakeItemStatus Status)[] items)
    {
        using var db = new AppDbContext(_options);
        var session = new IntakeSessionEntity { SourceRoot = @"E:\", Label = "SSD", Status = status };
        db.IntakeSessions.Add(session);
        foreach (var (name, lane, action, st) in items)
            db.IntakeItems.Add(new IntakeItemEntity
            {
                SessionId = session.Id, SourcePath = @"E:\" + name, RelativePath = name, Extension = Path.GetExtension(name),
                Lane = lane, Action = action, Status = st, Artist = "A", Title = name,
            });
        db.SaveChanges();
    }

    [Fact]
    public async Task NoSession_ShowsTheStartState()
    {
        var vm = Create();
        await vm.LoadAsync();
        Assert.True(vm.IsStart);
        Assert.False(vm.IsReviewing);
        Assert.False(vm.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Folders_AreChosenBeforeTheCheck_AndRememberedForTheDrive()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"orbit-intake-folders-{Guid.NewGuid():N}")).FullName;
        try
        {
            foreach (var file in new[] { "loose.mp3", "House/a.mp3", "House/Deep/b.mp3", "Samples/kick.wav", "Samples/Vocals/ah.wav" })
            {
                var path = Path.Combine(root, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
            }
            var factory = new Factory(_options);
            var inspector = new Mock<IIntakeFileInspector>();
            inspector.Setup(i => i.InspectAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("test"));
            var dialogs = new Mock<IDialogService>();
            dialogs.Setup(d => d.OpenFolderDialogAsync(It.IsAny<string>())).ReturnsAsync(root);
            IntakeViewModel Vm() => new(new IntakeScanService(factory, inspector.Object, NullLogger<IntakeScanService>.Instance),
                new IntakeApplyService(factory, Mock.Of<IIntakeLibraryWriter>(), NullLogger<IntakeApplyService>.Instance),
                factory, dialogs.Object, NullLogger<IntakeViewModel>.Instance);

            var vm = Vm();
            await ((SLSKDONET.Views.AsyncRelayCommand)vm.ChooseSourceCommand).ExecuteAsync(null);
            Assert.True(vm.IsChoosingFolders);
            Assert.False(vm.IsStart);
            var choice = vm.FolderChoice!;
            Assert.Equal(new[] { Path.GetFileName(root), "House", "Samples" }, choice.Rows.Select(r => r.Name));
            Assert.Equal(5, choice.SelectedCount);

            choice.Rows[1].ToggleCommand.Execute(null); // open House
            choice.Rows[2].IsChecked = false;           // House/Deep
            Assert.Null(choice.Rows[1].IsChecked);      // House is now partly ticked
            choice.Rows.Single(r => r.Name == "Samples").IsChecked = false;
            Assert.Equal(2, choice.SelectedCount);
            await ((SLSKDONET.Views.AsyncRelayCommand)vm.StartChosenCommand).ExecuteAsync(null);
            Assert.False(vm.IsChoosingFolders);
            using (var db = new AppDbContext(_options))
            {
                Assert.Equal(new[] { "House/a.mp3", "loose.mp3" }, db.IntakeItems.Select(i => i.RelativePath).AsEnumerable().Order(StringComparer.Ordinal));
                db.IntakeSessions.Single().Status = IntakeSessionStatus.Done;
                db.SaveChanges();
            }

            // Next time: the same folders are unticked, including one added to an unticked folder since.
            Directory.CreateDirectory(Path.Combine(root, "Samples", "New"));
            File.WriteAllText(Path.Combine(root, "Samples", "New", "c.wav"), "x");
            vm = Vm();
            await ((SLSKDONET.Views.AsyncRelayCommand)vm.ChooseSourceCommand).ExecuteAsync(null);
            Assert.Equal(2, vm.FolderChoice!.SelectedCount);
            vm.CancelChoiceCommand.Execute(null);
            Assert.True(vm.IsStart);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task OpenSession_IsReopened_WithLaneCountsAndAFilter()
    {
        Seed(IntakeSessionStatus.Ready,
            ("a.flac", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned),
            ("b.flac", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned),
            ("c.mp3", IntakeLane.Suspicious, IntakeAction.Upgrade, IntakeItemStatus.Scanned),
            ("d.mp3", IntakeLane.Reject, IntakeAction.Skip, IntakeItemStatus.Failed));
        var vm = Create();
        await vm.LoadAsync();

        Assert.True(vm.IsReviewing);
        Assert.Equal("Intake · SSD", vm.SessionTitle);
        Assert.Equal(4, vm.Rows.Count);
        Assert.Equal(2, vm.LaneFilters.Single(f => f.Lane == IntakeLane.Good).Count);
        Assert.Equal(1, vm.LaneFilters.Single(f => f.IsFailedFilter).Count);
        Assert.Equal(0, vm.LaneFilters.Single(f => f.Lane == IntakeLane.Reject).Count); // failed rows aren't double-counted
        Assert.Equal("2 to add · 1 to search for", vm.DecisionsSummary);
        Assert.Equal("Apply 3 decisions", vm.ApplyText);

        vm.LaneFilters.Single(f => f.Lane == IntakeLane.Suspicious).SelectCommand!.Execute(null);
        Assert.Equal(new[] { "c.mp3" }, vm.Rows.Select(r => r.PathText));
        vm.LaneFilters.Single(f => f.Lane == IntakeLane.BetterCopy).SelectCommand!.Execute(null);
        Assert.True(vm.IsFilterEmpty);
    }

    [Fact]
    public async Task OpenSession_LoadsItsRows_UnderAQueuedUiContext()
    {
        // Regression: the session used to be set through a posted callback, so on the real UI
        // thread the rows were reloaded before the session existed and the review showed 0 files.
        Seed(IntakeSessionStatus.Ready, ("a.flac", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned),
            ("b.flac", IntakeLane.Reject, IntakeAction.Skip, IntakeItemStatus.Scanned));
        var context = new QueueContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var vm = Create();
            var load = vm.LoadAsync();
            context.RunUntil(() => load.IsCompleted);
            await load;
            Assert.Equal(2, vm.Rows.Count);
            Assert.Equal(1, vm.LaneFilters.Single(f => f.Lane == IntakeLane.Reject).Count);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task SetAllShown_ChangesEveryFileInTheLane()
    {
        Seed(IntakeSessionStatus.Ready,
            ("a.mp3", IntakeLane.Suspicious, IntakeAction.Upgrade, IntakeItemStatus.Scanned),
            ("b.mp3", IntakeLane.Suspicious, IntakeAction.Upgrade, IntakeItemStatus.Scanned),
            ("c.flac", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned));
        var vm = Create();
        await vm.LoadAsync();
        vm.LaneFilters.Single(f => f.Lane == IntakeLane.Suspicious).SelectCommand!.Execute(null);
        Assert.Equal("Set all 2 shown to", vm.SetShownText);

        await vm.SetShownSkipCommand.ExecuteAsync(null);

        await using var db = new AppDbContext(_options);
        var actions = await db.IntakeItems.ToDictionaryAsync(i => i.RelativePath, i => i.Action);
        Assert.Equal(IntakeAction.Skip, actions["a.mp3"]);
        Assert.Equal(IntakeAction.Skip, actions["b.mp3"]);
        Assert.Equal(IntakeAction.Keep, actions["c.flac"]);
        Assert.All(vm.Rows, r => Assert.Equal(IntakeAction.Skip, r.SelectedAction!.Action));
    }

    [Fact]
    public async Task Listen_PlaysFromAThirdIn_AndTogglesOff()
    {
        Seed(IntakeSessionStatus.Ready, ("a.flac", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned));
        using (var db = new AppDbContext(_options))
        {
            (await db.IntakeItems.SingleAsync()).DurationSeconds = 300;
            await db.SaveChangesAsync();
        }
        var player = new Mock<SLSKDONET.Services.Audio.ILibraryPreviewPlayer>();
        var vm = Create(player.Object);
        await vm.LoadAsync();
        var row = vm.Rows.Single();

        row.PreviewCommand!.Execute(null);
        player.Verify(p => p.RequestPreview(@"E:\a.flac", null, 105), Times.Once);
        Assert.True(row.IsPreviewing);

        row.PreviewCommand.Execute(null);
        player.Verify(p => p.StopPreview(), Times.Once);
        Assert.False(row.IsPreviewing);
    }

    [Fact]
    public async Task ChangingARowsAction_IsSaved()
    {
        Seed(IntakeSessionStatus.Ready, ("a.flac", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned));
        var vm = Create();
        await vm.LoadAsync();

        var row = vm.Rows.Single();
        Assert.DoesNotContain(row.ActionOptions, o => o.Action == IntakeAction.Replace); // no library match
        row.SelectedAction = row.ActionOptions.Single(o => o.Action == IntakeAction.Skip);
        await TestTimeouts.Until(async () =>
        {
            await using var saved = new AppDbContext(_options);
            return (await saved.IntakeItems.AsNoTracking().SingleAsync()).Action == IntakeAction.Skip;
        });

        await using var db = new AppDbContext(_options);
        Assert.Equal(IntakeAction.Skip, (await db.IntakeItems.SingleAsync()).Action);
        Assert.Equal("1 to leave", vm.DecisionsSummary);
    }

    [Fact]
    public async Task UnfinishedScan_OffersResume()
    {
        Seed(IntakeSessionStatus.Scanning, ("a.flac", IntakeLane.Pending, IntakeAction.None, IntakeItemStatus.Pending));
        var vm = Create();
        await vm.LoadAsync();
        Assert.True(vm.HasUnfinishedScan);
        Assert.True(vm.ResumeScanCommand.CanExecute(null));
        Assert.False(vm.IsReviewing);
    }

    [Fact]
    public async Task Apply_FolderPlaylistsFailed_IsAWarning_NotASuccess()
    {
        Seed(IntakeSessionStatus.Ready, ("a.flac", IntakeLane.Good, IntakeAction.Skip, IntakeItemStatus.Scanned));
        using (var db = new AppDbContext(_options))
        {
            (await db.IntakeSessions.SingleAsync()).FoldersAsPlaylists = true;
            await db.SaveChangesAsync();
        }
        var writer = new Mock<IIntakeLibraryWriter>();
        writer.SetupGet(w => w.LibraryRoot).Returns(Path.GetTempPath());
        writer.Setup(w => w.SyncFolderPlaylistsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<IntakeFolderPlaylist>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("database is locked"));
        var notifications = new Mock<SLSKDONET.Views.INotificationService>();
        var factory = new Factory(_options);
        var vm = new IntakeViewModel(
            new IntakeScanService(factory, Mock.Of<IIntakeFileInspector>(), NullLogger<IntakeScanService>.Instance),
            new IntakeApplyService(factory, writer.Object, NullLogger<IntakeApplyService>.Instance),
            factory, Mock.Of<IDialogService>(), NullLogger<IntakeViewModel>.Instance, notifications.Object);
        await vm.LoadAsync();

        await vm.ApplyCommand.ExecuteAsync(null);

        notifications.Verify(n => n.Show(It.IsAny<string>(), It.Is<string>(m => m.Contains("database is locked")),
            SLSKDONET.Views.NotificationType.Warning, It.IsAny<TimeSpan?>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task ApplyOptions_OfferTheLibraryFolders_AndAreSavedOnTheSession()
    {
        Seed(IntakeSessionStatus.Ready, ("a.flac", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned));
        var archive = Path.Combine(Path.GetTempPath(), $"orbit-archive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(archive);
        try
        {
            using (var db = new AppDbContext(_options))
            {
                db.LibraryFolders.Add(new LibraryFolderEntity { FolderPath = archive });
                db.SaveChanges();
            }
            var vm = Create();
            await vm.LoadAsync();

            Assert.True(vm.HasDestinationChoice);
            Assert.Null(vm.SelectedDestination!.Path); // the download folder by default
            vm.SelectedDestination = vm.DestinationChoices.Single(c => c.Path == archive);
            vm.FoldersAsPlaylists = true;
            await TestTimeouts.Until(async () =>
            {
                await using var saved = new AppDbContext(_options);
                var s = await saved.IntakeSessions.AsNoTracking().SingleAsync();
                return s.FoldersAsPlaylists && s.DestinationFolder == archive;
            });

            await using var check = new AppDbContext(_options);
            var session = await check.IntakeSessions.SingleAsync();
            Assert.Equal((true, archive), (session.FoldersAsPlaylists, session.DestinationFolder));
            Assert.Contains(archive, vm.DestinationText);
        }
        finally
        {
            Directory.Delete(archive);
        }
    }

    [Fact]
    public async Task SearchFiltersAndSort_NarrowAndOrderTheList_AndClearResetsThem()
    {
        Seed(IntakeSessionStatus.Ready,
            ("DnB/Netsky - Rio.flac", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned),
            ("House/Fisher - Losing It.mp3", IntakeLane.Good, IntakeAction.Keep, IntakeItemStatus.Scanned),
            ("Old/track03.mp3", IntakeLane.Suspicious, IntakeAction.Skip, IntakeItemStatus.Scanned));
        using (var db = new AppDbContext(_options))
        {
            var untagged = await db.IntakeItems.SingleAsync(i => i.RelativePath == "Old/track03.mp3");
            untagged.Artist = null;
            untagged.Title = null;
            var rio = await db.IntakeItems.SingleAsync(i => i.RelativePath.Contains("Rio"));
            rio.MatchKind = IntakeMatchKind.Metadata;
            rio.MatchedTrackHash = "lib";
            (await db.IntakeItems.SingleAsync(i => i.RelativePath.Contains("Fisher"))).DurationSeconds = 400;
            rio.DurationSeconds = 270;
            await db.SaveChangesAsync();
        }
        var vm = Create();
        await vm.LoadAsync();

        vm.SearchText = "fisher";
        Assert.Equal(new[] { "House/Fisher - Losing It.mp3" }, vm.Rows.Select(r => r.Item.RelativePath));
        Assert.True(vm.HasActiveFilters);

        vm.ClearFiltersCommand.Execute(null);
        vm.FilterUntagged = true;
        Assert.Equal(new[] { "Old/track03.mp3" }, vm.Rows.Select(r => r.Item.RelativePath));

        vm.ClearFiltersCommand.Execute(null);
        vm.FilterLossless = true;
        Assert.Equal(new[] { "DnB/Netsky - Rio.flac" }, vm.Rows.Select(r => r.Item.RelativePath));
        vm.FilterLossless = false;
        vm.FilterInLibrary = true;
        Assert.Equal(new[] { "DnB/Netsky - Rio.flac" }, vm.Rows.Select(r => r.Item.RelativePath));

        vm.ClearFiltersCommand.Execute(null);
        Assert.False(vm.HasActiveFilters);
        Assert.Equal(3, vm.Rows.Count);

        vm.SortCommand.Execute("Time");
        Assert.Equal("House/Fisher - Losing It.mp3", vm.Rows.Last().Item.RelativePath);
        Assert.Equal(" ↑", vm.SortTimeGlyph);
        vm.SortCommand.Execute("Time");
        Assert.Equal("House/Fisher - Losing It.mp3", vm.Rows.First().Item.RelativePath);
        vm.SortCommand.Execute("Time"); // third click: back to drive order
        Assert.Equal("DnB/Netsky - Rio.flac", vm.Rows.First().Item.RelativePath);
        Assert.Equal(string.Empty, vm.SortTimeGlyph);
    }

    private sealed class QueueContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));
        public void RunUntil(Func<bool> done)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!done() && DateTime.UtcNow < until)
                if (_queue.TryTake(out var work, 20)) work.Item1(work.Item2);
        }
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public Factory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
    }
}

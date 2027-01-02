using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Models;
using SLSKDONET.ViewModels.Downloads;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>The Download Center shows what the engine is doing: speed, stalls, search log and queue order.</summary>
[Collection(NonParallelCollection.Name)]
public class DownloadRowsTruthTests
{
    private readonly EventBusService _bus = new();

    [Fact]
    public void OnlyARowThatIsDownloading_RunsTheStallTimer()
    {
        var row = Row("a");
        Assert.False(StallTimer(row).IsEnabled);

        row.State = PlaylistTrackState.Downloading;
        Assert.True(StallTimer(row).IsEnabled);

        row.State = PlaylistTrackState.Completed;
        Assert.False(StallTimer(row).IsEnabled);
    }

    [Fact]
    public void ADownloadThatWaitedLongInTheQueue_IsNotStalledTheMomentItStarts()
    {
        var row = Row("a");
        typeof(UnifiedTrackViewModel).GetProperty(nameof(row.LastActivity))!.SetValue(row, DateTime.UtcNow.AddMinutes(-10));

        row.State = PlaylistTrackState.Downloading;
        Invoke(row, "GhostStallCheck_Tick", null, EventArgs.Empty);

        Assert.Equal(PlaylistTrackState.Downloading, row.State);
    }

    [Fact]
    public void TransferMessages_DoNotRestartTheSearchClock_OrFillTheSearchLog()
    {
        var row = Row("a");
        row.State = PlaylistTrackState.Searching;
        Invoke(row, "OnDetailedStatus", new TrackDetailedStatusEvent("a", "Rejected lofi_larry: Bitrate too low", true));
        row.State = PlaylistTrackState.Downloading;
        Assert.False(SearchClockRuns(row));

        Invoke(row, "OnDetailedStatus", new TrackDetailedStatusEvent("a", "📥 Transfer started | user:vinyl_vault | file:a.flac | bitrate:987kbps | format:flac"));
        for (var i = 0; i < 200; i++)
            Invoke(row, "OnDetailedStatus", new TrackDetailedStatusEvent("a", "↔ Transfer progress | user:vinyl_vault | file:a.flac | speed:1 MB/s | received:1 MB | total:9 MB"));

        Assert.False(SearchClockRuns(row));
        Assert.Equal(new[] { "lofi_larry", "vinyl_vault" }, row.IncomingResults.Select(r => r.Username));
    }

    [Fact]
    public void SpeedHistory_IsOldestFirst_AndANewListPerSample()
    {
        var row = Row("a");
        row.State = PlaylistTrackState.Downloading;
        var at = DateTime.UtcNow;
        long bytes = 0;
        var lists = new List<IReadOnlyList<double>>();
        for (var i = 0; i < 36; i++)
        {
            bytes += 1_000 * (i + 1) * (i + 1); // ever faster
            Invoke(row, "OnProgressChanged", new TrackProgressChangedEvent("a", i, bytes, 100_000_000), at.AddSeconds(i * 0.25));
            lists.Add(row.SpeedHistory);
        }

        Assert.Equal(30, row.SpeedHistory.Count);
        Assert.Equal(row.CurrentSpeedBytes, row.SpeedHistory[^1]);
        Assert.True(row.SpeedHistory[0] < row.SpeedHistory[^1]);
        Assert.NotSame(lists[^2], lists[^1]);
    }

    [Fact]
    public void ALateProgressSample_DoesNotReopenAFinishedDownload()
    {
        var row = Row("a");
        row.State = PlaylistTrackState.Downloading;
        Invoke(row, "OnStateChanged", new TrackStateChangedEvent("a", Guid.Empty, PlaylistTrackState.Completed));

        Invoke(row, "OnProgressChanged", new TrackProgressChangedEvent("a", 97, 97, 100), DateTime.UtcNow);

        Assert.Equal(100, row.Progress);
        Assert.Equal(0, row.CurrentSpeedBytes);
    }

    [Fact]
    public async Task TotalSpeed_GoesBackToZero_WhenTheLastDownloadEnds()
    {
        using var center = Center();
        var row = await Add(center, "a");
        row.State = PlaylistTrackState.Downloading;
        Invoke(row, "OnProgressChanged", new TrackProgressChangedEvent("a", 1, 1_000_000, 90_000_000), DateTime.UtcNow);
        Invoke(row, "OnProgressChanged", new TrackProgressChangedEvent("a", 9, 9_000_000, 90_000_000), DateTime.UtcNow.AddSeconds(1));
        center.RefreshGlobalSpeed();
        Assert.NotEqual("0 KB/s", center.GlobalSpeed);

        row.State = PlaylistTrackState.Completed;
        center.RefreshGlobalSpeed();

        Assert.Equal("0 KB/s", center.GlobalSpeed);
    }

    [Fact]
    public void SamplesThatArriveTogether_DoNotMakeAnImpossibleSpeed()
    {
        // 34457.7 MB/s was the peak on 2026-12-30: two samples handled microseconds apart.
        var row = Row("a");
        row.State = PlaylistTrackState.Downloading;
        var at = DateTime.UtcNow;
        void Sample(long bytes, double seconds) =>
            Invoke(row, "OnProgressChanged", new TrackProgressChangedEvent("a", 1, bytes, 90_000_000), at.AddSeconds(seconds));

        Sample(1_000_000, 0);
        Sample(2_000_000, 0.00001);
        Assert.Equal(0, row.CurrentSpeedBytes);
        Assert.Equal(2_000_000, row.BytesReceived);

        Sample(3_000_000, 1); // 2 MB in one second, smoothed: 30 % of a new value counts
        Assert.Equal(600_000, row.CurrentSpeedBytes, 0);
    }

    [Theory]
    [InlineData(PlaylistTrackState.Failed)]
    [InlineData(PlaylistTrackState.Pending)]
    public async Task ATrackSearchedAgain_ShowsAsActiveAgain(PlaylistTrackState between)
    {
        // 2026-12-30: 16 tracks were searching and the page showed 5, the ones on their first search.
        using var center = Center();
        await Add(center, "a");
        bool Active() => center.HubActiveRows.Any(r => r.Track.GlobalId == "a");
        void Engine(PlaylistTrackState state) => _bus.Publish(new TrackStateChangedEvent("a", Guid.Empty, state));

        Engine(PlaylistTrackState.Searching);
        await Until(Active, () => "the first search never showed");
        Engine(between);
        await Until(() => !Active(), () => "the first search never ended");
        Engine(PlaylistTrackState.Searching);

        await Until(Active, () => "the second search never showed");
        await Until(() => center.SearchingCount == 1, () => $"{center.SearchingCount} searching");
    }

    [Fact]
    public async Task ASearchThatWaitsItsTurn_SaysSo_UntilItIsSent()
    {
        using var center = Center();
        var row = await Add(center, "a");
        string Line() => DownloadRowInfo.Activity(row, DownloadRowStatus.Searching, DateTime.Now);

        row.State = PlaylistTrackState.Searching;
        Assert.StartsWith("Waiting its turn to search", Line());

        _bus.Publish(new TrackSearchSentEvent("a"));
        await Until(() => row.SearchSent, () => "the row never heard its search was sent");
        Assert.StartsWith("No offers yet", Line());

        row.State = PlaylistTrackState.Failed;
        row.State = PlaylistTrackState.Searching;
        Assert.False(row.SearchSent);
    }

    [Fact]
    public void Retries_AreRetries_NotRejectedFiles()
    {
        var row = Row("a");
        row.RejectionDetails = new() { new RejectedResult(), new RejectedResult(), new RejectedResult() };
        using (var shown = new DownloadRowViewModel(row)) Assert.Equal("No retries yet", shown.RetrySummary);

        row.Model.SearchRetryCount = 2;
        using (var shown = new DownloadRowViewModel(row)) Assert.Equal("2 retries", shown.RetrySummary);
    }

    [Fact]
    public async Task TheQueuedSection_ListsWhatStartsNextFirst()
    {
        using var center = Center();
        var start = new DateTime(2026, 1, 1);
        await Add(center, "late", t => t.AddedAt = start.AddHours(2));
        await Add(center, "early", t => t.AddedAt = start);
        await Add(center, "critical", t => { t.AddedAt = start.AddHours(3); t.JobPriority = 0; });
        var moved = await Add(center, "moved", t => t.AddedAt = start.AddHours(4));
        var paused = await Add(center, "paused", t => t.AddedAt = start.AddHours(-1));
        paused.State = PlaylistTrackState.Paused;
        moved.Model.AddedAt = DownloadManager.PinnedToTop; // what "Move to top of queue" does
        _bus.Publish(new DownloadQueueReorderedEvent());

        await Until(() => center.HubQueuedRows.Select(r => r.Track.GlobalId).SequenceEqual(new[] { "moved", "critical", "early", "late", "paused" }),
            () => string.Join(",", center.HubQueuedRows.Select(r => r.Track.GlobalId)));
    }

    [Fact]
    public async Task DraggingAPlaylist_ChangesWhatTheEngineStartsFirst()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var contexts = new List<DownloadContext>();
        using var center = Center(contexts);
        var a = await Add(center, "a", t => { t.PlaylistId = first; t.SourcePlaylistId = first; t.SourcePlaylistName = "First"; t.AddedAt = new DateTime(2026, 1, 1); });
        var b = await Add(center, "b", t => { t.PlaylistId = second; t.SourcePlaylistId = second; t.SourcePlaylistName = "Second"; t.AddedAt = new DateTime(2026, 1, 2); });
        contexts.Add(new DownloadContext(a.Model));
        contexts.Add(new DownloadContext(b.Model));
        Assert.Equal(new[] { "First", "Second" }, center.ActiveGroups.Select(g => g.Title));

        center.ReorderActiveGroup(center.ActiveGroups[1], center.ActiveGroups[0]);

        Assert.Equal(new[] { "Second", "First" }, center.ActiveGroups.Select(g => g.Title));
        Assert.Equal("b", contexts.Select(c => c.Model).OrderBy(m => m, DownloadQueueOrder.Instance).First().TrackUniqueHash);
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────────

    private static DispatcherTimer StallTimer(UnifiedTrackViewModel row) => (DispatcherTimer)Field(row, "_ghostStallTimer").GetValue(row)!;
    private static bool SearchClockRuns(UnifiedTrackViewModel row) => (bool)Field(row, "_isSearchClockRunning").GetValue(row)!;

    private static FieldInfo Field(object o, string name) => o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void Invoke(object target, string method, params object?[] args) =>
        target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static async Task Until(Func<bool> condition, Func<string> actual)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.True(condition(), actual());
    }

    private static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private DownloadManager Manager(List<DownloadContext>? contexts = null)
    {
        var manager = Empty<DownloadManager>();
        Field(manager, "_downloads").SetValue(manager, contexts ?? new List<DownloadContext>());
        Field(manager, "_collectionLock").SetValue(manager, new object());
        Field(manager, "_eventBus").SetValue(manager, _bus);
        foreach (var name in new[] { "_jobFocused", "_jobEffectivePriority", "_jobBasePriority", "_jobManualSortOrder" })
            Field(manager, name).SetValue(manager, Activator.CreateInstance(Field(manager, name).FieldType));
        return manager;
    }

    private UnifiedTrackViewModel Row(string hash) => new(Track(hash), Manager(), _bus, Empty<ArtworkCacheService>(), Mock.Of<ILibraryService>(), Empty<DatabaseService>(), new AppConfig());

    private static PlaylistTrack Track(string hash) => new()
    {
        Id = Guid.NewGuid(), PlaylistId = Guid.NewGuid(), TrackUniqueHash = hash, Artist = "Artist", Title = hash, Status = TrackStatus.Missing, JobPriority = 2,
    };

    private DownloadCenterViewModel Center(List<DownloadContext>? contexts = null) => new(
        Manager(contexts), _bus, new AppConfig(), Empty<ArtworkCacheService>(), Mock.Of<ILibraryService>(), Empty<DatabaseService>(),
        Mock.Of<IDbContextFactory<AppDbContext>>(), Mock.Of<IDialogService>(), Mock.Of<INotificationService>());

    private async Task<UnifiedTrackViewModel> Add(DownloadCenterViewModel center, string hash, Action<PlaylistTrack>? with = null)
    {
        var track = Track(hash);
        with?.Invoke(track);
        var row = (UnifiedTrackViewModel)typeof(DownloadCenterViewModel)
            .GetMethod("CreateTrackViewModel", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(center, new object?[] { track, PlaylistTrackState.Pending })!;
        ((DynamicData.SourceCache<UnifiedTrackViewModel, string>)Field(center, "_downloadsSource").GetValue(center)!).Edit(u => u.AddOrUpdate(row));
        await Until(() => center.HubQueuedRows.Any(r => ReferenceEquals(r.Track, row)), () => $"{hash} never reached the queue");
        return row;
    }
}

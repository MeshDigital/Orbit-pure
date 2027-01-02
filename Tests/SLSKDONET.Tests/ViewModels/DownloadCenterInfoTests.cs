using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Models;
using SLSKDONET.ViewModels.Downloads;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>The figures and the words on the Download Center: what they say, and when they say nothing.</summary>
[Collection(NonParallelCollection.Name)]
public class DownloadCenterInfoTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 20, 0, 0, DateTimeKind.Utc);

    // ── This session ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void ARetryThatWorks_NoLongerCountsAsFailed()
    {
        var session = new DownloadSessionStats();
        Assert.Null(session.SuccessRate);

        session.Failed("a");
        session.Completed("b", 10, Now);
        Assert.Equal(0.5, session.SuccessRate);

        session.Restarted("a");
        Assert.Equal(0, session.FailedCount);
        session.Completed("a", 20, Now);
        Assert.Equal((2, 30L, 1.0), (session.CompletedCount, session.CompletedBytes, session.SuccessRate!.Value));
    }

    [Fact]
    public void AFinishReportedTwice_CountsOnce_AndKeepsItsSize()
    {
        var session = new DownloadSessionStats();
        session.Completed("a", 31_400_000, Now);
        session.Completed("a", 0, Now);
        Assert.Equal((1, 31_400_000L), (session.CompletedCount, session.CompletedBytes));
    }

    [Fact]
    public void TimeLeft_NeedsThreeRecentDownloads_AndFollowsTheirPace()
    {
        var session = new DownloadSessionStats();
        session.Completed("old", 1, Now.AddHours(-2));
        session.Completed("a", 1, Now.AddMinutes(-4));
        session.Completed("b", 1, Now.AddMinutes(-2));
        Assert.Null(session.EstimateTimeLeft(10, Now));

        session.Completed("c", 1, Now);
        Assert.Equal(TimeSpan.FromMinutes(20), session.EstimateTimeLeft(10, Now)); // one every 2 minutes
        Assert.Null(session.EstimateTimeLeft(0, Now));
    }

    [Theory]
    [InlineData(30, "under a minute")]
    [InlineData(24.2 * 60, "about 25 min")]
    [InlineData(3 * 3600, "about 3 h")]
    [InlineData(3 * 3600 + 11 * 60, "about 3 h 10 min")]
    [InlineData(30 * 3600, "more than a day")]
    public void TimeLeft_IsRoundedToWhatIsKnown(double seconds, string expected) =>
        Assert.Equal(expected, DownloadSessionStats.Describe(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void SpeedGraph_StaysEmptyWhileIdle_AndKeepsTheLastTwoMinutes()
    {
        var session = new DownloadSessionStats();
        session.SampleSpeed(0);
        Assert.Empty(session.SpeedHistory);

        for (var i = 1; i <= 130; i++) session.SampleSpeed(i);
        Assert.Equal(DownloadSessionStats.SpeedSamples, session.SpeedHistory.Count);
        Assert.Equal((11.0, 130.0), (session.SpeedHistory[0], session.SpeedHistory[^1]));

        session.SampleSpeed(0);
        Assert.Equal((0.0, 130.0), (session.SpeedHistory[^1], session.PeakSpeed));
    }

    [Fact]
    public void Overview_SaysWhatTheEngineDoes()
    {
        var overview = new DownloadOverviewViewModel();
        overview.Update(0, 3, 0, 0, 0, 0, true, Now);
        Assert.Equal(("0 of 3", "Nothing running", "The queue is empty", "Nothing finished yet"),
            (overview.Slots, overview.Activity, overview.TimeLeft, overview.Outcome));

        foreach (var (id, ago) in new[] { ("a", 4), ("b", 2), ("c", 0) }) overview.Session.Completed(id, 10_485_760, Now.AddMinutes(-ago));
        overview.Session.Failed("d");
        overview.Update(2, 3, 1, 1, 1, 7, true, Now);
        Assert.Equal("2 of 3", overview.Slots);
        Assert.Equal("1 searching · 1 in a peer's queue", overview.Activity);
        Assert.Equal("about 20 min left at this pace", overview.TimeLeft);
        Assert.Equal(("3", "30.0 MB · 1 failed", 0.75), (overview.Downloaded, overview.Outcome, overview.SuccessRate));

        overview.Update(2, 3, 1, 1, 1, 7, engineRuns: false, Now);
        Assert.Equal("Waiting for the engine", overview.TimeLeft);
    }

    [Theory]
    [InlineData(16, 1, "1 searching · 15 waiting to search")]
    [InlineData(3, 0, "3 waiting to search")]
    [InlineData(1, 2, "1 searching")] // a count from a moment ago never makes it negative
    public void Overview_TellsSearchesApartFromTracksWaitingToSearch(int searching, int sent, string expected)
    {
        var overview = new DownloadOverviewViewModel();
        overview.Update(0, 16, searching, sent, 0, 480, true, Now);
        Assert.Equal(expected, overview.Activity);
    }

    [Fact]
    public void SearchLimit_IsExplained_AndSaysNothingWhenAllIsWell()
    {
        static string Text(ThrottleStatus status) =>
            DownloadCenterViewModel.DescribeSearchLimit(new SLSKDONET.Events.SearchLimitChangedEvent(status, null), 3);

        Assert.Contains("isn't answering our searches", Text(ThrottleStatus.Confirmed));
        Assert.Contains("at most 3 tracks", Text(ThrottleStatus.Confirmed));
        Assert.Contains("may be limiting", Text(ThrottleStatus.Suspected));
        Assert.Empty(Text(ThrottleStatus.None));
        Assert.Empty(DownloadCenterViewModel.DescribeSearchLimit(null, 16));
    }

    [Fact]
    public void Overview_CountsStalledRowsAsNeedingAttention_NotAsNoneFailed()
    {
        // #867, from the live test drive: two finished, three stalled. A stall is not a failure the
        // session counted, and the card said "none failed" next to the chip's 3.
        var overview = new DownloadOverviewViewModel();
        overview.Session.Completed("a", 26_100_000, Now);
        overview.Session.Completed("b", 12_500_000, Now);

        overview.Update(0, 3, 0, 0, 0, 0, true, Now, needsAttention: 3);
        Assert.Equal("36.8 MB · 3 need attention", overview.Outcome);

        overview.Update(0, 3, 0, 0, 0, 0, true, Now, needsAttention: 1);
        Assert.Equal("36.8 MB · 1 needs attention", overview.Outcome);

        overview.Update(0, 3, 0, 0, 0, 0, true, Now, needsAttention: 0);
        Assert.Equal("36.8 MB · none failed", overview.Outcome);

        var fresh = new DownloadOverviewViewModel();
        fresh.Update(0, 3, 0, 0, 0, 0, true, Now, needsAttention: 2);
        Assert.Equal("2 need attention", fresh.Outcome); // nothing finished yet, but something to look at
    }

    // ── Rows ───────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Bicep", "Isles", "Bicep · Isles")]
    [InlineData("Bicep", "Glue", "Bicep")] // a single named after the track says nothing new
    [InlineData("Bicep", null, "Bicep")]
    [InlineData("", "Isles", "Isles")]
    public void Subtitle_IsArtistAndAlbum(string artist, string? album, string expected) =>
        Assert.Equal(expected, DownloadRowInfo.Subtitle(new PlaylistTrack { Title = "Glue", Artist = artist, Album = album! }));

    [Fact]
    public void ADownload_SaysHowFarItIs_AndThatNoDataComesIn()
    {
        var track = Row();
        track.State = PlaylistTrackState.Downloading;
        Assert.Equal("Starting the transfer", Activity(track, DownloadRowStatus.Downloading));

        Invoke(track, "OnProgressChanged", new TrackProgressChangedEvent("a", 50, 5_242_880, 10_485_760), DateTime.UtcNow);
        Assert.Equal("5.0 of 10.0 MB", DownloadRowInfo.Transferred(track));
        Assert.StartsWith("5.0 of 10.0 MB", Activity(track, DownloadRowStatus.Downloading));
    }

    [Fact]
    public void ASearch_CountsOffersAndRejections_AndGroupsTheReasons()
    {
        var track = Row();
        track.State = PlaylistTrackState.Searching;
        Assert.StartsWith("Waiting its turn to search", Activity(track, DownloadRowStatus.Searching));
        typeof(UnifiedTrackViewModel).GetProperty(nameof(UnifiedTrackViewModel.SearchSent))!.SetValue(track, true);
        Assert.StartsWith("No offers yet", Activity(track, DownloadRowStatus.Searching));

        foreach (var (peer, why) in new[] { ("p1", "Bitrate Too Low (Lossy Fallback)"), ("p2", "Bitrate too low"), ("p3", "Duration mismatch: 12s") })
            Invoke(track, "OnDetailedStatus", new TrackDetailedStatusEvent("a", $"Rejected {peer}: {why}", true));

        Assert.StartsWith("3 offers · 3 rejected", Activity(track, DownloadRowStatus.Searching));
        Assert.Equal(new[] { ("Bitrate too low", 2), ("Duration mismatch", 1) }, DownloadRowInfo.Rejections(track).Select(r => (r.Label, r.Count)));

        track.State = PlaylistTrackState.Failed;
        Assert.Equal("3 rejected: bitrate too low, duration mismatch", Activity(track, DownloadRowStatus.Failed));
    }

    [Fact]
    public void AWaitingTrack_NamesItsPlaylist_ExceptUnderThatPlaylist()
    {
        var track = Row(t => t.SourcePlaylistName = "Friday");
        Assert.Equal("For Friday", Activity(track, DownloadRowStatus.Queued));
        Assert.Equal("Waiting for a free slot", DownloadRowInfo.Activity(track, DownloadRowStatus.Queued, Now, underItsPlaylist: true));
    }

    [Fact]
    public void AFinishedTrack_WarnsAboutFakeLossless()
    {
        var track = Row(t => { t.Integrity = IntegrityLevel.Suspicious; t.CompletedAt = null; });
        Assert.Equal("Probably not real lossless", Activity(track, DownloadRowStatus.Completed));
        track.Model.Integrity = default;
        Assert.Equal("In your library", Activity(track, DownloadRowStatus.Completed));
    }

    [Fact]
    public void TheFailureBox_DoesNotRepeatItself()
    {
        var track = Row();
        track.FailureReason = "All results rejected";
        track.FailureEnum = DownloadFailureReason.AllResultsRejectedQuality;
        track.State = PlaylistTrackState.Failed;
        Assert.Contains("All results rejected", track.FailureDisplayMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, DownloadRowInfo.FailureExtra(track));

        track.FailureReason = "Connection reset by peer";
        Assert.Equal("Connection reset by peer", DownloadRowInfo.FailureExtra(track));
    }

    [Fact]
    public void Dates_AreAsShortAsTheyCanBe()
    {
        Assert.Equal("14:32", DownloadRowInfo.When(new DateTime(2026, 12, 15, 14, 32, 0), Now));
        Assert.Equal("yesterday 14:32", DownloadRowInfo.When(new DateTime(2026, 12, 14, 14, 32, 0), Now));
        Assert.Equal("1 Dec", DownloadRowInfo.When(new DateTime(2026, 12, 1), Now));
        Assert.Equal("12 Dec 2025", DownloadRowInfo.When(new DateTime(2025, 12, 12), Now));
        Assert.Equal("over a day", DownloadRowInfo.TimeLeft(TimeSpan.FromDays(3)));
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────────

    private static string Activity(UnifiedTrackViewModel track, DownloadRowStatus status) => DownloadRowInfo.Activity(track, status, Now);

    private static void Invoke(object target, string method, params object?[] args) =>
        target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static UnifiedTrackViewModel Row(Action<PlaylistTrack>? with = null)
    {
        var track = new PlaylistTrack { Id = Guid.NewGuid(), PlaylistId = Guid.NewGuid(), TrackUniqueHash = "a", Artist = "Artist", Title = "a", Status = TrackStatus.Missing };
        with?.Invoke(track);
        return new(track, Empty<DownloadManager>(), new EventBusService(), Empty<ArtworkCacheService>(), Mock.Of<ILibraryService>(), Empty<DatabaseService>(), new AppConfig());
    }
}

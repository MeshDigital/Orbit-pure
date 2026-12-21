using SLSKDONET.Models;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>Every search that finds nothing must say which kind of nothing it was.</summary>
public class SearchReplySummaryTests
{
    private static readonly SearchReplySummary Sent = SearchReplySummary.Empty with { Searches = 1 };
    private static readonly SearchReplySummary Answered = Sent with { PeersAnswered = 3, FilesOffered = 5 };

    [Fact]
    public void FailureReason_FollowsWhatPeersAnswered()
    {
        Assert.Equal(DownloadFailureReason.NoSearchResults, Reason(SearchReplySummary.Empty));
        Assert.Equal(DownloadFailureReason.NoSearchResults, Reason(Sent));
        Assert.Equal(DownloadFailureReason.AllResultsRejectedFormat, Reason(Answered with { RejectedByFormat = 5 }));
        Assert.Equal(DownloadFailureReason.AllResultsRejectedQuality, Reason(Answered with { RejectedByBitrate = 1, RejectedByFormat = 4 }));
        Assert.Equal(DownloadFailureReason.OnlyLockedFiles, Reason(Answered with { LockedFiles = 1, UsableLockedFiles = 1, RejectedByFormat = 5 }));
        Assert.Equal(DownloadFailureReason.OnlyBusyPeers, Reason(Answered with { RejectedByQueue = 1, RejectedByFormat = 4 }));
    }

    [Fact]
    public void FailureReason_LooksAtTheResults_WhenSomeGotThrough()
    {
        var log = new SearchAttemptLog { ResultsCount = 2, RejectedByBlacklist = 2, Replies = Answered with { UsableFiles = 2 } };
        Assert.Equal(DownloadFailureReason.AllResultsBlacklisted, log.ToFailureReason());

        log.TimedOut = true;
        Assert.Equal(DownloadFailureReason.DiscoveryTimeout, log.ToFailureReason());
    }

    [Fact]
    public void LaterSearches_AddUp()
    {
        var both = Sent + (Answered with { RejectedByFormat = 5 });

        Assert.Equal((2, 3), (both.Searches, both.PeersAnswered));
        Assert.Equal("3 peers answered, but only with other formats (5 files).", both.Describe());
    }

    private static DownloadFailureReason Reason(SearchReplySummary replies)
        => new SearchAttemptLog { Replies = replies }.ToFailureReason();
}

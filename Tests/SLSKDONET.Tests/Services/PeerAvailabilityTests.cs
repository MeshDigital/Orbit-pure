using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.InputParsers;
using SLSKDONET.Services.Ranking;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>A free slot starts now, however long the queue is; every ranker must agree on that.</summary>
public class PeerAvailabilityTests
{
    private static readonly TargetMetadata Target = new("Artist", "Track", null, 200);

    private static Track Copy(bool freeSlot, int queue) => new()
    {
        Artist = "Artist", Title = "Track", Filename = "Artist - Track.flac", Format = "flac", Bitrate = 900,
        Length = 200, HasFreeUploadSlot = freeSlot, QueueLength = queue, UploadSpeed = 1_000_000
    };

    [Theory]
    [InlineData(true, 3_000, 120, true)]
    [InlineData(false, 3_000, 120, false)]
    [InlineData(false, 120, 120, true)]
    [InlineData(false, 3_000, 0, true)] // 0 = no limit
    public void QueueLimit_OnlyAppliesWithoutAFreeSlot(bool freeSlot, int queue, int limit, bool within)
        => Assert.Equal(within, PeerAvailability.IsWithinQueueLimit(freeSlot, queue, limit));

    [Fact]
    public void QueueLimit_AppliesToEveryone_WithTheOffSwitch()
        => Assert.False(PeerAvailability.IsWithinQueueLimit(true, 3_000, 120, freeSlotIgnoresQueue: false));

    [Fact]
    public void Rankers_ScoreALongQueueWithAFreeSlot_LikeAnEmptyOne()
    {
        var idle = Copy(freeSlot: true, queue: 0);
        var popular = Copy(freeSlot: true, queue: 3_000);

        Assert.Equal(FinalScore(idle), FinalScore(popular));
        Assert.True(FinalScore(popular) > 85); // what the search needs to stop early
        Assert.Equal(Rank(idle), Rank(popular));
        Assert.Equal(0, new TieredTrackComparer(SearchPolicy.QualityFirst(), new Track()).Compare(idle, popular));
    }

    [Fact]
    public void Rankers_PreferAFreeSlot_OverAShortQueue()
    {
        var waiting = Copy(freeSlot: false, queue: 10);
        var popular = Copy(freeSlot: true, queue: 3_000);

        Assert.True(FinalScore(popular) > FinalScore(waiting));
        Assert.True(Rank(popular) > Rank(waiting));
        Assert.Same(popular, new[] { waiting, popular }.OrderBy(t => t, new TieredTrackComparer(SearchPolicy.QualityFirst(), new Track())).First());
    }

    [Fact]
    public void AFreeSlot_NeverMakesAnotherTrackAcceptable()
    {
        var requested = new PlaylistTrack { Artist = "Artist", Title = "Track", CanonicalDuration = 200_000 };
        var matcher = new SearchResultMatcher(NullLogger<SearchResultMatcher>.Instance, new AppConfig());
        var other = Copy(freeSlot: true, queue: 0);
        (other.Artist, other.Title, other.Filename) = ("Somebody", "Else", "Somebody - Else.flac");

        var result = matcher.FindBestMatch(requested, [other, Copy(freeSlot: false, queue: 40)],
            SearchResultMatcher.MatchOptions.StrictLossless(3));

        Assert.Equal("Track", result.BestMatch?.Title);
        Assert.Null(matcher.FindBestMatch(requested, [other], SearchResultMatcher.MatchOptions.StrictLossless(3)).BestMatch);
    }

    private static double FinalScore(Track track) => SearchCandidateRankingPolicy.CalculateFinalScore(
        matchScore: 95,
        SearchCandidateFitScorer.CalculateScore(track, Target, ["flac"], 320, 15),
        reliability: 0.5,
        track.QueueLength,
        track.HasFreeUploadSlot);

    private static double Rank(Track track)
        => ResultSorter.OrderResults([track], new Track { Title = "Artist Track" }).Single().CurrentRank;
}

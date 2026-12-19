using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Network;
using Xunit;

namespace SLSKDONET.Tests.Ranking;

/// <summary>
/// The Search page's Ranking sliders (Quality, Reliability, Match) used to write weights that
/// nothing read (#884). Each slider must now move a known pair of results.
/// </summary>
public class ResultSorterWeightsTests
{
    private const string Query = "Wilkinson Afterglow";

    // Lossless, but from a peer with a full queue and no free slot.
    private static Track LosslessSlowPeer() => new()
    {
        Artist = "Wilkinson", Title = "Afterglow", Filename = "Wilkinson - Afterglow.flac",
        Format = "flac", Bitrate = 1000, HasFreeUploadSlot = false, QueueLength = 50, UploadSpeed = 0,
    };

    // 128 kbps MP3, but from a peer with a free slot and a fast line.
    private static Track LossyFastPeer() => new()
    {
        Artist = "Wilkinson", Title = "Afterglow", Filename = "Wilkinson - Afterglow.mp3",
        Format = "mp3", Bitrate = 128, HasFreeUploadSlot = true, QueueLength = 0, UploadSpeed = 2_000_000,
    };

    private static ScoringWeights Weights(double quality, double reliability, double match) => new()
    {
        QualityWeight = quality, AvailabilityWeight = reliability,
        MusicalWeight = match, MetadataWeight = match, StringWeight = match,
    };

    private static double Rank(Track track, ScoringWeights? weights)
    {
        ResultSorter.CalculateRank(track, new Track { Title = Query }, new FileConditionEvaluator(), weights);
        return track.CurrentRank;
    }

    [Fact]
    public void QualitySlider_PutsTheLosslessFileFirst_ReliabilitySlider_TheFastPeer()
    {
        Assert.True(Rank(LosslessSlowPeer(), Weights(3, 0.5, 1)) > Rank(LossyFastPeer(), Weights(3, 0.5, 1)));
        Assert.True(Rank(LossyFastPeer(), Weights(0.5, 3, 1)) > Rank(LosslessSlowPeer(), Weights(0.5, 3, 1)));
    }

    [Fact]
    public void MatchSlider_PutsTheMatchingNameFirst()
    {
        // Same peer and quality-ish file, one named after the query, one not.
        Track Matching() => new()
        {
            Artist = "Wilkinson", Title = "Afterglow", Filename = "Wilkinson - Afterglow.mp3",
            Format = "mp3", Bitrate = 192, HasFreeUploadSlot = true, QueueLength = 0,
        };
        Track Unrelated() => new()
        {
            Filename = "track07.flac", Format = "flac", Bitrate = 1000, SampleRate = 96000, BitDepth = 24,
            HasFreeUploadSlot = true, QueueLength = 0,
        };

        Assert.True(Rank(Matching(), Weights(1, 1, 3)) > Rank(Unrelated(), Weights(1, 1, 3)));
        Assert.True(Rank(Unrelated(), Weights(1, 1, 0)) > Rank(Matching(), Weights(1, 1, 0)));
    }

    [Fact]
    public void DefaultWeights_ScoreLikeNoWeights_AndAllZeroFallsBackToTheDefaults()
    {
        var none = Rank(LosslessSlowPeer(), null);
        Assert.Equal(none, Rank(LosslessSlowPeer(), ScoringWeights.Balanced), 10);
        Assert.Equal(none, Rank(LosslessSlowPeer(), Weights(0, 0, 0)), 10);
        Assert.InRange(Rank(LosslessSlowPeer(), Weights(3, 3, 3)), 0.0, 1.0);
    }

#pragma warning disable CS0618 // CustomWeights is what the Search page's sliders write.
    [Fact]
    public void RescoringOnTheSearchPage_FollowsTheSlidersInTheConfig()
    {
        var config = new AppConfig();
        var sut = CreateService(config);
        // The final score keeps fixed peer terms (free slot +12, long queue up to -22.5) that no
        // slider moves, so this pair is a lossless file behind a short queue: the case the sliders
        // decide.
        var lossless = LosslessSlowPeer();
        lossless.QueueLength = 10;
        var fast = LossyFastPeer();

        config.CustomWeights = ScoringWeights.Balanced;
        sut.RescoreResults(new[] { lossless, fast }, Query, "", 0, 0);
        Assert.True(fast.CurrentRank > lossless.CurrentRank);

        config.CustomWeights = Weights(3, 0, 1);
        sut.RescoreResults(new[] { lossless, fast }, Query, "", 0, 0);
        Assert.True(lossless.CurrentRank > fast.CurrentRank);

        config.CustomWeights = Weights(0, 3, 1);
        sut.RescoreResults(new[] { lossless, fast }, Query, "", 0, 0);
        Assert.True(fast.CurrentRank > lossless.CurrentRank);
    }
#pragma warning restore CS0618

    private static SearchOrchestrationService CreateService(AppConfig config)
    {
        var eventBus = new EventBusService();
        return new SearchOrchestrationService(
            NullLogger<SearchOrchestrationService>.Instance,
            Mock.Of<ISoulseekAdapter>(),
            new SearchQueryNormalizer(),
            new SearchNormalizationService(NullLogger<SearchNormalizationService>.Instance),
            Mock.Of<ISafetyFilterService>(),
            config,
            new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, config, eventBus),
            Mock.Of<ILibraryService>(),
            eventBus,
            new EngineDiagnosticsService(
                Mock.Of<IDbContextFactory<AppDbContext>>(),
                eventBus,
                NullLogger<EngineDiagnosticsService>.Instance));
    }
}

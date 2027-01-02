using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Network;
using Xunit;

namespace SLSKDONET.Tests.Services.Search;

/// <summary>Plan S4: one planner, at most two queries a track, never the same words twice.</summary>
public class TrackQueryPlanTests
{
    private readonly SearchNormalizationService _normalization = new(NullLogger<SearchNormalizationService>.Instance);

    [Fact]
    public void APlainTitle_GivesOneQuery()
        => Assert.Equal(["Sub Focus Tidal Wave"], _normalization.PlanTrackQueries("Sub Focus", "Tidal Wave"));

    [Theory]
    [InlineData("Turn It Up (Netsky Remix)", "Turn It Up")]
    [InlineData("Turn It Up (feat. Someone)", "Turn It Up")]
    [InlineData("Turn It Up (Extended Mix)", "Turn It Up")]
    [InlineData("Turn It Up [VIP]", "Turn It Up")]
    public void AVersion_GivesASecondQueryWithoutIt(string title, string shortTitle)
    {
        var queries = _normalization.PlanTrackQueries("Artist", title);

        Assert.Equal(2, queries.Count);
        Assert.Equal($"Artist {title}", queries[0]);
        Assert.Equal($"Artist {shortTitle}", queries[1]);
    }

    [Fact]
    public void Accents_GiveASecondQueryWithout()
        => Assert.Equal(["Röyksopp Eple", "Royksopp Eple"], _normalization.PlanTrackQueries("Röyksopp", "Eple"));

    [Fact]
    public void TheArtistAloneIsNeverSearched()
        => Assert.DoesNotContain("Artist", _normalization.PlanTrackQueries("Artist", "Title (Remix)"));

    [Theory]
    [InlineData("Artist - Title", "title artist")]
    [InlineData("ARTIST TITLE", "Title  Artist")]
    [InlineData("Artist & Title", "Artist Title")]
    public void TheNetworkIgnoresCaseOrderAndOneCharacterWords(string a, string b)
        => Assert.Equal(SearchNormalizationService.NetworkKey(a), SearchNormalizationService.NetworkKey(b));

    [Fact]
    public void DifferentWords_AreDifferentSearches()
        => Assert.NotEqual(SearchNormalizationService.NetworkKey("Artist Title"), SearchNormalizationService.NetworkKey("Artist Title Remix"));

    [Fact]
    public void ALongQuery_IsCutAtAWordBoundary()
    {
        var hardening = new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, new AppConfig(), new EventBusService());
        var query = string.Join(' ', System.Linq.Enumerable.Repeat("abcdefghij", 9)); // 98 characters

        var cut = hardening.NormalizeSearchQuery(query)!;

        Assert.True(cut.Length <= 80);
        Assert.All(cut.Split(' '), word => Assert.Equal("abcdefghij", word));
    }

    [Fact]
    public async Task AnAutomaticTrackSearch_SendsOnlyTheQueryItIsGiven()
    {
        var config = new AppConfig { MaxSearchVariations = 3, SearchThrottleDelayMs = 10 };
        var bus = new EventBusService();
        var sent = new List<string>();
        var soulseek = new Mock<ISoulseekAdapter>();
        soulseek.SetupGet(s => s.IsConnected).Returns(true);
        soulseek.Setup(s => s.StreamResultsAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<(int? Min, int? Max)>(),
                It.IsAny<DownloadMode>(), It.IsAny<SearchExecutionProfile?>(), It.IsAny<CancellationToken>(), It.IsAny<SearchScopeKind>()))
            .Returns((string query, IEnumerable<string> _, (int? Min, int? Max) _, DownloadMode _, SearchExecutionProfile? _, CancellationToken token, SearchScopeKind _) =>
            {
                sent.Add(query);
                return Nothing(token);
            });
        var sut = new SearchOrchestrationService(NullLogger<SearchOrchestrationService>.Instance, soulseek.Object, new SearchQueryNormalizer(),
            _normalization, Mock.Of<ISafetyFilterService>(), config,
            new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, config, bus), Mock.Of<ILibraryService>(), bus,
            new EngineDiagnosticsService(Mock.Of<IDbContextFactory<AppDbContext>>(), bus, NullLogger<EngineDiagnosticsService>.Instance));

        var track = new PlaylistTrack { Artist = "Artist", Title = "Track (Original Mix)" };
        await foreach (var _ in sut.SearchAsync(track, "Artist Track (Original Mix)", "flac", 0, 0, isAlbumSearch: false)) { }

        var only = Assert.Single(sent);
        Assert.Contains("Original Mix", only); // not the relaxed "Artist Track", nor "Artist" alone
    }

    private static async IAsyncEnumerable<Track> Nothing([EnumeratorCancellation] CancellationToken token)
    {
        await Task.CompletedTask;
        yield break;
    }
}

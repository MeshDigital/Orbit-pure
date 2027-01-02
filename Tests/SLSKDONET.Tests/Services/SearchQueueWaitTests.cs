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
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Network;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>Searches that wait for their turn must still be sent, and must not block the ones behind them.</summary>
/// <remarks>On its own: these measure real waits, and other tests holding the thread pool made 2 s last over a minute.</remarks>
[Collection(NonParallelCollection.Name)]
public class SearchQueueWaitTests
{
    [Fact]
    public async Task AutomaticSearch_ThatWaitsLongerThanItsTimeLimit_StillReturnsResults()
    {
        // The shortest limit the orchestrator allows is 7 s.
        var config = new AppConfig { SearchTimeout = 5000, MinSearchDurationSeconds = 5 };
        SearchExecutionProfile? profile = null;
        var soulseek = new Mock<ISoulseekAdapter>();
        soulseek.Setup(s => s.StreamResultsAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(),
                It.IsAny<(int? Min, int? Max)>(), It.IsAny<DownloadMode>(), It.IsAny<SearchExecutionProfile?>(),
                It.IsAny<CancellationToken>(), It.IsAny<SearchScopeKind>()))
            .Returns((string _, IEnumerable<string>? _, (int? Min, int? Max) _, DownloadMode _, SearchExecutionProfile? p,
                CancellationToken ct, SearchScopeKind _) => { profile = p; return SentAfter(TimeSpan.FromSeconds(8), p, ct); });

        var bus = new EventBusService();
        var sent = new List<string>();
        using var listening = bus.GetEvent<TrackSearchSentEvent>().Subscribe(e => sent.Add(e.TrackHash));
        using var budget = new SearchTimeBudget(TimeSpan.FromSeconds(5), CancellationToken.None);
        var found = new List<Track>();
        await foreach (var track in CreateOrchestrator(config, soulseek.Object, bus).SearchAsync(
            new PlaylistTrack { Artist = "Artist", Title = "Track", TrackUniqueHash = "a" }, "Artist - Track", "flac,mp3", 320, 0,
            isAlbumSearch: false, timeBudget: budget, cancellationToken: budget.Token))
        {
            found.Add(track);
        }

        Assert.NotEmpty(found);
        Assert.False(budget.Token.IsCancellationRequested);
        Assert.False(profile!.Interactive);
        Assert.Equal(new[] { "a" }, sent); // the Download Center tells a sent search from a waiting one
    }

    [Fact]
    public async Task SearchWhileNotConnected_DoesNotBlockTheNextOne()
    {
        var config = new AppConfig();
        var bus = new EventBusService();
        var adapter = new SoulseekAdapter(NullLogger<SoulseekAdapter>.Instance, config,
            new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, config, bus), bus,
            Mock.Of<INetworkHealthService>(), new ShareIndexService(config, null, NullLogger<ShareIndexService>.Instance),
            new ChatAttachmentService(Mock.Of<IServiceProvider>(), NullLogger<ChatAttachmentService>.Instance));

        for (var i = 0; i < 2; i++)
        {
            // The first search gives up after 2 s without a connection and used to keep the only slot.
            // The limit is generous because a busy CI machine stretches those 2 s.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await foreach (var _ in adapter.StreamResultsAsync("artist track", null, (null, null), DownloadMode.Normal, null, limit.Token)) { }
            Assert.False(limit.IsCancellationRequested);
        }
    }

    private static async IAsyncEnumerable<Track> SentAfter(TimeSpan wait, SearchExecutionProfile? profile,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(wait, ct);
        profile?.Dispatched?.Invoke();
        yield return new Track
        {
            Artist = "Artist", Title = "Track", Filename = "Artist - Track.flac", Format = "flac",
            Bitrate = 980, UploadSpeed = 5_000_000, Username = "peer", HasFreeUploadSlot = true
        };
    }

    private static SearchOrchestrationService CreateOrchestrator(AppConfig config, ISoulseekAdapter soulseek, EventBusService bus)
    {
        return new SearchOrchestrationService(NullLogger<SearchOrchestrationService>.Instance, soulseek,
            new SearchQueryNormalizer(), new SearchNormalizationService(NullLogger<SearchNormalizationService>.Instance),
            Mock.Of<ISafetyFilterService>(), config,
            new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, config, bus),
            Mock.Of<ILibraryService>(), bus,
            new EngineDiagnosticsService(Mock.Of<IDbContextFactory<AppDbContext>>(), bus, NullLogger<EngineDiagnosticsService>.Instance));
    }
}

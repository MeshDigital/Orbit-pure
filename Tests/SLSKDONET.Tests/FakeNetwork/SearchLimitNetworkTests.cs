using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.FakeNetwork;

/// <summary>A server that quietly stops passing on our searches: noticed, waited out, and over by itself.</summary>
[Collection(NonParallelCollection.Name)]
public class SearchLimitNetworkTests
{
    [Fact]
    public async Task WhenEvenAKnownSearchGetsNoReply_SearchesWait_UntilItIsAnsweredAgain()
    {
        await using var session = await FakeNetworkSession.StartAsync(
            new[] { "a", "b", "c" }.Select(name => new FakePeer(name) { Files = [FakeNetworkSession.Flac] }).ToArray());
        session.Adapter.SearchSilence = new SearchSilenceWatch { SilentBeforeCheck = 1, CheckAgainAfter = TimeSpan.FromSeconds(3) };
        var said = new ConcurrentQueue<ThrottleStatus>();
        using var listening = session.Bus.GetEvent<SearchLimitChangedEvent>().Subscribe(e => said.Enqueue(e.Status));

        await session.SearchAsync("known song");
        session.Network.IgnoresSearch = _ => true;
        await session.SearchAsync("rare song");
        await Until(() => said.Contains(ThrottleStatus.Confirmed));

        var waiting = session.SearchAsync("next song");
        await Task.Delay(1500);
        Assert.DoesNotContain("next song", session.Network.SearchesSent); // or it would be "not found"

        session.Network.IgnoresSearch = _ => false;
        var (tracks, _) = await waiting.WaitAsync(TimeSpan.FromSeconds(40));

        Assert.NotEmpty(tracks);
        Assert.Equal(new[] { ThrottleStatus.Confirmed, ThrottleStatus.None }, said);
        Assert.Equal(new[] { "known song", "rare song", "known song" }, session.Network.SearchesSent.Take(3));
        Assert.Equal("next song", session.Network.SearchesSent.Last());
    }

    [Fact]
    public async Task WhenTheKnownSearchIsAnswered_TheSilentOnesWereJustRare()
    {
        await using var session = await FakeNetworkSession.StartAsync(
            new[] { "a", "b", "c" }.Select(name => new FakePeer(name) { Files = [FakeNetworkSession.Flac] }).ToArray());
        session.Adapter.SearchSilence = new SearchSilenceWatch { SilentBeforeCheck = 1 };
        var said = 0;
        using var listening = session.Bus.GetEvent<SearchLimitChangedEvent>().Subscribe(_ => said++);

        await session.SearchAsync("known song");
        session.Network.IgnoresSearch = text => text == "rare song";
        await session.SearchAsync("rare song");
        await Until(() => session.Network.SearchesSent.Count == 3 && session.Adapter.SearchSilence.CheckAt == null);

        Assert.Equal(0, said);
        Assert.False(session.Adapter.SearchSilence.HoldsSearches);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.True(condition());
    }
}

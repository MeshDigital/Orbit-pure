using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Services.Network;
using Xunit;

namespace SLSKDONET.Tests.FakeNetwork;

public sealed class SoulseekReachabilityTests
{
    private sealed class FakeRouter : IRouter
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public Func<int, Exception?> Answer { get; set; } = _ => null;
        private int _asked;

        public Task OpenAsync(int port, TimeSpan lease, CancellationToken ct)
        {
            Calls.Enqueue($"open {port}");
            return Answer(Interlocked.Increment(ref _asked)) is { } error ? Task.FromException(error) : Task.CompletedTask;
        }

        public Task CloseAsync(int port, CancellationToken ct)
        {
            Calls.Enqueue($"close {port}");
            return Task.CompletedTask;
        }
    }

    private static RouterPortKeeper Keeper(FakeRouter router, SoulseekReachability status, TimeSpan? lease = null) =>
        new(router, status, NullLogger.Instance)
        {
            Lease = lease ?? TimeSpan.FromHours(1), RenewEvery = TimeSpan.FromMilliseconds(40), RetryAfter = TimeSpan.FromMilliseconds(40)
        };

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    [Fact]
    public async Task ThePort_IsRenewed_AndClosedWhenStopped()
    {
        var (router, status) = (new FakeRouter(), new SoulseekReachability());
        using var keeper = Keeper(router, status);
        keeper.Start(5000);
        await Until(() => router.Calls.Count >= 3);
        Assert.Equal(RouterPortState.Open, status.Router);

        await keeper.StopAsync();
        Assert.Equal("close 5000", router.Calls.Last());
        Assert.Equal(RouterPortState.Off, status.Router);
        var calls = router.Calls.Count;
        await Task.Delay(150);
        Assert.Equal(calls, router.Calls.Count);
    }

    [Fact]
    public async Task AnotherPort_ClosesTheFirst_AndReconnectingDoesNot()
    {
        var (router, status) = (new FakeRouter(), new SoulseekReachability());
        using var keeper = Keeper(router, status);
        keeper.Start(5000);
        await Until(() => status.Router == RouterPortState.Open);
        keeper.Start(5000);
        await Until(() => router.Calls.Count >= 3);
        Assert.DoesNotContain("close 5000", router.Calls);

        keeper.Start(5001);
        await Until(() => router.Calls.Contains("open 5001"));
        Assert.Equal(1, router.Calls.Count(c => c == "close 5000"));
    }

    [Fact]
    public async Task OneFailedRenewal_KeepsTheLease_AndIsTriedAgain()
    {
        var (router, status) = (new FakeRouter { Answer = n => n == 2 ? new InvalidOperationException("no") : null }, new SoulseekReachability());
        var seen = new ConcurrentQueue<RouterPortState>();
        status.Changed += () => seen.Enqueue(status.Router);
        using var keeper = Keeper(router, status);
        keeper.Start(5000);
        await Until(() => router.Calls.Count >= 4);
        Assert.DoesNotContain(RouterPortState.Refused, seen);
    }

    [Fact]
    public async Task ARouterThatDoesNotAnswer_IsSaid_AndIsAskedAgain()
    {
        var (router, status) = (new FakeRouter { Answer = n => n <= 2 ? new OperationCanceledException() : null }, new SoulseekReachability());
        var seen = new ConcurrentQueue<RouterPortState>();
        status.Changed += () => seen.Enqueue(status.Router);
        using var keeper = Keeper(router, status);
        keeper.Start(5000);
        await Until(() => status.Router == RouterPortState.Open);
        Assert.Contains(RouterPortState.NoRouter, seen);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("192.168.1.4", false)]
    [InlineData("172.20.0.1", false)]
    [InlineData("100.64.3.2", false)]
    [InlineData("fe80::1", false)]
    public void OnlyPeopleFromOutside_Count(string address, bool outside) =>
        Assert.Equal(outside, SoulseekReachability.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public void NobodyGetsIn_NeedsManyDifferentPeople_AndOneVisitorProvesTheOpposite()
    {
        var status = new SoulseekReachability();
        status.Reset(5000);
        for (var i = 0; i < 100; i++) status.Observe("Received message ConnectToPeer request from same (one) (8.8.8.8:1)");
        Assert.Equal(PeerReach.Unknown, status.Reach);

        for (var i = 0; i < SoulseekReachability.PeopleForNo; i++) status.Observe($"Received message ConnectToPeer request from p{i} (8.8.8.8:1)");
        Assert.Equal(PeerReach.No, status.Reach);
        Assert.Contains("5000", status.Explain(connected: true));

        status.Observe("Accepted incoming connection from 192.168.1.4 on 0.0.0.0:5000 (id: x)");
        Assert.Equal(PeerReach.No, status.Reach);
        status.Observe("Accepted incoming connection from 8.8.4.4 on 0.0.0.0:5000 (id: x)");
        Assert.Equal(PeerReach.Yes, status.Reach);
    }

    /// <summary>The library's own messages, so a new version of it that words them differently is noticed.</summary>
    [Fact]
    public async Task TheRealLibrary_TellsWhoGetsInAndWhoCant()
    {
        var peers = Enumerable.Range(0, SoulseekReachability.PeopleForNo)
            .Select(i => new FakePeer($"peer{i}") { Files = [FakeNetworkSession.Flac] }).ToArray();
        await using var session = await FakeNetworkSession.StartAsync(peers);
        var status = session.Adapter.Reachability;
        status.IsOutside = _ => true;
        Assert.Equal(session.Config.ListenPort, status.Port);

        await session.SearchAsync();
        await Until(() => status.Reach == PeerReach.No);

        using var visitor = new TcpClient();
        await visitor.ConnectAsync(IPAddress.Loopback, session.Config.ListenPort);
        await Until(() => status.Reach == PeerReach.Yes);
    }

    [Fact]
    public async Task TheSwitch_OpensAndClosesThePort_WhileConnected()
    {
        await using var session = await FakeNetworkSession.StartAsync();
        var router = new FakeRouter();
        session.Adapter.RouterPort = Keeper(router, session.Adapter.Reachability);
        await session.Adapter.ApplyRuntimeNetworkConfigurationAsync();
        Assert.Empty(router.Calls);

        session.Config.UseUPnP = true;
        await session.Adapter.ApplyRuntimeNetworkConfigurationAsync();
        await Until(() => session.Adapter.Reachability.Router == RouterPortState.Open);

        var (old, moved) = (session.Config.ListenPort, FakeSoulseekNetwork.FreePort());
        session.Config.ListenPort = moved;
        await session.Adapter.ApplyRuntimeNetworkConfigurationAsync();
        await Until(() => router.Calls.Contains($"open {moved}"));
        Assert.Contains($"close {old}", router.Calls);
        Assert.Equal(moved, session.Adapter.Reachability.Port);

        session.Config.UseUPnP = false;
        await session.Adapter.ApplyRuntimeNetworkConfigurationAsync();
        await Until(() => session.Adapter.Reachability.Router == RouterPortState.Off);
        Assert.Contains($"close {moved}", router.Calls);
    }
}

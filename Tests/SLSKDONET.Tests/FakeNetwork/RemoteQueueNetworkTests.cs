using System;
using System.IO;
using System.Threading.Tasks;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Downloads;
using Xunit;

namespace SLSKDONET.Tests.FakeNetwork;

/// <summary>Waiting in a peer's upload queue.</summary>
// Real sockets and timers: alone, so a busy CI machine doesn't starve the fake server.
[Collection(NonParallelCollection.Name)]
public class RemoteQueueNetworkTests
{
    [Fact]
    public async Task Download_WaitsInThePeersQueue_ReportsItsPlace_AndGetsTheFile()
    {
        await using var session = await FakeNetworkSession.StartAsync(
            new FakePeer("peer") { SendAfter = TimeSpan.FromSeconds(4), Places = [415, 415, 398] });

        var (done, places) = await session.DownloadAsync("peer");

        Assert.True(done);
        Assert.Equal([415, 398], places);
        Assert.Equal(FakeSoulseekNetwork.FileSize, new FileInfo(session.TargetPath).Length);
    }

    [Fact]
    public async Task Download_StaysQueued_WhenThePeerNeverReportsAPlace()
    {
        await using var session = await FakeNetworkSession.StartAsync(new FakePeer("quiet") { SendAfter = TimeSpan.FromSeconds(4) });

        var (done, places) = await session.DownloadAsync("quiet");

        Assert.True(done);
        Assert.Empty(places);
        Assert.True(session.Network.PlaceQuestions("quiet") > 0);
    }

    [Fact]
    public async Task Download_LeavesTheQueue_WhenThePeerStopsAnswering()
    {
        await using var session = await FakeNetworkSession.StartAsync(new FakePeer("silent"));
        session.LeaveWhenSilentFor = TimeSpan.FromSeconds(3);

        var ex = await Assert.ThrowsAsync<PeerQueueAbandonedException>(() => session.DownloadAsync("silent"));

        Assert.Contains("hasn't answered", ex.Message);
    }

    [Fact]
    public async Task Download_LeavesTheQueue_WhenThePeerGoesOffline()
    {
        await using var session = await FakeNetworkSession.StartAsync(
            new FakePeer("leaving") { Places = [7], OfflineAfterQuestions = 1 });

        var ex = await Assert.ThrowsAsync<PeerQueueAbandonedException>(() => session.DownloadAsync("leaving"));

        Assert.Contains("offline", ex.Message);
    }

    [Fact]
    public async Task Download_ReportsARefusal_SoAnotherPeerCanBeTried()
    {
        await using var session = await FakeNetworkSession.StartAsync(new FakePeer("strict") { RequestAnswer = "Banned" });

        var ex = await Assert.ThrowsAsync<Soulseek.TransferRejectedException>(() => session.DownloadAsync("strict"));

        var disposition = DownloadManager.ClassifyTransferFailure(ex);
        Assert.Equal(DownloadFailureReason.RemoteAccessDenied, disposition.RetryFailureReason);
        Assert.True(disposition.AllowHedgeFailover);
        Assert.True(disposition.RetryFailureReason.ShouldAutoRetry());
    }
}

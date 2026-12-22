using System;
using Moq;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services.Downloads;

/// <summary>
/// A transfer that ended because of us doesn't count against the peer. Leaving a queue was even
/// recorded as a stall, and a stall the health monitor found was counted again by its own cancel.
/// </summary>
[Collection(NonParallelCollection.Name)]
public sealed class PeerTrustTests
{
    [Theory]
    [InlineData(DownloadCompletedEventArgs.CancelledError, 0)]
    [InlineData(DownloadCompletedEventArgs.LeftQueueError, 0)]
    [InlineData("Timeout", 1)]
    [InlineData("Rejected: Banned", 1)]
    public void OnlyThePeersOwnFailuresCount(string error, int failures)
    {
        using var env = new DownloadTestEnv();
        var peer = "peer-" + Guid.NewGuid().ToString("N");

        env.Soulseek.Raise(s => s.DownloadCompleted += null, env.Soulseek.Object,
            new DownloadCompletedEventArgs(@"@@music\a.flac", peer, false, error));

        Assert.Equal(failures, env.Peers.GetSnapshot(peer)?.DownloadFailures ?? 0);
    }
}

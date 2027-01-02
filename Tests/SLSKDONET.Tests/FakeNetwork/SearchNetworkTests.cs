using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SLSKDONET.Models;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.FakeNetwork;

/// <summary>Which replies become results, and what is said about the others.</summary>
// Real sockets and timers: alone, so a busy CI machine doesn't starve the fake server.
[Collection(NonParallelCollection.Name)]
public class SearchNetworkTests
{
    private const string Flac = FakeNetworkSession.Flac;
    private const string Mp3 = @"Music\Artist - Track.mp3";

    [Fact]
    public async Task Search_AcceptsALongQueue_WhenThePeerHasAFreeSlot()
    {
        await using var session = await FakeNetworkSession.StartAsync(new FakePeer("peer") { Files = [Flac], QueueLength = 3_000 });

        var (tracks, _) = await session.SearchAsync();

        Assert.Equal("peer", Assert.Single(tracks).Username);
    }

    [Fact]
    public async Task Search_RejectsALongQueue_WhenThePeerHasNoFreeSlot_AndSaysSo()
    {
        await using var session = await FakeNetworkSession.StartAsync(
            new FakePeer("busy") { Files = [Flac], QueueLength = 3_000, FreeSlot = false });

        var (tracks, replies) = await session.SearchAsync();

        Assert.Empty(tracks);
        Assert.Equal((1, 1), (replies.PeersAnswered, replies.RejectedByQueue));
        Assert.Equal(SearchReplyOutcome.OnlyBusyPeers, replies.Outcome);
    }

    [Fact]
    public async Task Search_WithTheOffSwitch_AppliesTheLimitToFreeSlotsToo()
    {
        await using var session = await FakeNetworkSession.StartAsync(new FakePeer("peer") { Files = [Flac], QueueLength = 3_000 });
        session.Config.FreeSlotIgnoresQueueLimit = false;

        Assert.Empty((await session.SearchAsync()).Tracks);
    }

    [Fact]
    public async Task Search_CountsPeersWhoseFilesAreAllInAnotherFormat()
    {
        await using var session = await FakeNetworkSession.StartAsync(
            new FakePeer("a") { Files = [Mp3] }, new FakePeer("b") { Files = [Mp3, Mp3] });

        var (tracks, replies) = await session.SearchAsync();

        Assert.Empty(tracks);
        Assert.Equal((2, 3, 3), (replies.PeersAnswered, replies.FilesOffered, replies.RejectedByFormat));
        Assert.Equal(SearchReplyOutcome.WrongFormat, replies.Outcome);
    }

    [Fact]
    public async Task Search_CountsLockedFilesSeparately()
    {
        await using var session = await FakeNetworkSession.StartAsync(new FakePeer("locked") { LockedFiles = [Flac] });

        var (tracks, replies) = await session.SearchAsync();

        Assert.Empty(tracks);
        Assert.Equal((1, 0, 1), (replies.PeersAnswered, replies.FilesOffered, replies.LockedFiles));
        Assert.Equal(SearchReplyOutcome.OnlyLockedFiles, replies.Outcome);
    }

    [Fact]
    public async Task Search_KeepsTheCopyWithAFreeSlot_WhenTwoPeersHaveTheSameFile()
    {
        var firstResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeNetworkSession.StartAsync(
            new FakePeer("waits") { Files = [Flac], QueueLength = 10, FreeSlot = false },
            new FakePeer("free") { Files = [Flac], QueueLength = 900, ReplyOnce = firstResult.Task });

        var users = new List<string?>();
        await foreach (var track in session.Adapter.StreamResultsAsync("artist track", ["flac"], (null, null), DownloadMode.Normal))
        {
            users.Add(track.Username);
            firstResult.TrySetResult();
        }

        Assert.Equal(["waits", "free"], users);
    }

    [Fact]
    public async Task AnAutomaticSearch_EndsAtTheLongestSearchTime_ThoughRepliesKeepComing()
    {
        // A reply every second keeps the 5 s idle timer from ever running out until the last one.
        var peers = Enumerable.Range(1, 9)
            .Select(i => new FakePeer($"peer{i}") { Files = [Flac], ReplyAfter = TimeSpan.FromSeconds(i) })
            .ToArray();
        await using var session = await FakeNetworkSession.StartAsync(peers);
        session.Adapter.LongestAutomaticSearch = TimeSpan.FromSeconds(3);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (tracks, _) = await session.SearchAsync();

        Assert.InRange(clock.Elapsed.TotalSeconds, 2.5, 8); // not 9 + 5 s
        Assert.InRange(tracks.Count, 1, 8);                 // keeps what arrived
    }

    [Fact]
    public async Task Search_EndsAtOnce_WhenTheCallerHasWhatItNeeds()
    {
        await using var session = await FakeNetworkSession.StartAsync(new FakePeer("peer") { Files = [Flac] });

        // The search itself would go on for 5 s after the last reply, holding the only outbound slot.
        // Timed from the first result, so a slow start on a busy machine doesn't count.
        System.Diagnostics.Stopwatch? sinceFirstResult = null;
        await foreach (var _ in session.Adapter.StreamResultsAsync("artist track", ["flac"], (null, null), DownloadMode.Normal))
        {
            sinceFirstResult = System.Diagnostics.Stopwatch.StartNew();
            break;
        }

        Assert.NotNull(sinceFirstResult);
        Assert.InRange(sinceFirstResult!.Elapsed.TotalSeconds, 0, 3);
    }
}

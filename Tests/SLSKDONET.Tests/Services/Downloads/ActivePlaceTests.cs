using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Downloads;
using SLSKDONET.Services.Models;
using Xunit;

namespace SLSKDONET.Tests.Services.Downloads;

/// <summary>Plan S9: a track waiting in a peer's queue gives its active place back, exactly once.</summary>
[Collection(NonParallelCollection.Name)]
public class ActivePlaceTests
{
    [Fact]
    public void APlace_IsGivenBackOnce_HoweverOftenItIsAsked()
    {
        var free = new SemaphoreSlim(1, 50);
        var pool = new ActivePlacePool(free);
        Assert.True(free.Wait(0));
        var place = pool.AlreadyTaken();

        Assert.True(place.GiveBack());
        Assert.False(place.GiveBack());

        Assert.Equal(1, free.CurrentCount);
    }

    [Fact]
    public async Task WhileSoulseekHoldsSearchesBack_FewerTracksRun_AndTheUsersNumberComesBackByItself()
    {
        using var env = new DownloadTestEnv();
        env.Manager.MaxActiveDownloads = 6;
        env.Config.StallTimeoutSeconds = 60; // these downloads send nothing; restarting one would count it twice
        var running = 0;
        var finish = new TaskCompletionSource();
        env.Soulseek.Setup(s => s.DownloadAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<IProgress<double>?>(),
                It.IsAny<Action<TransferLifecycleUpdate>?>(), It.IsAny<CancellationToken>(), It.IsAny<long>(), It.IsAny<bool>()))
            .Returns(async (string _, string _, string _, long? _, IProgress<double>? _, Action<TransferLifecycleUpdate>? lifecycle,
                      CancellationToken ct, long _, bool _) =>
            {
                Interlocked.Increment(ref running);
                lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.Transferring, "Transfer started"));
                await finish.Task.WaitAsync(ct);
                return false;
            });

        env.Bus.Publish(new SearchLimitChangedEvent(ThrottleStatus.Confirmed, null));
        for (var i = 0; i < 6; i++) await env.QueueAsync($"peer{i}");
        await WaitUntilAsync(() => Volatile.Read(ref running) == 3);
        await Task.Delay(1000); // several rounds of the scheduler
        Assert.Equal((3, 3, 6), (Volatile.Read(ref running), env.Manager.CurrentDownloadLimit, env.Manager.MaxActiveDownloads));

        env.Bus.Publish(new SearchLimitChangedEvent(ThrottleStatus.None, null));
        await WaitUntilAsync(() => Volatile.Read(ref running) == 6);
        Assert.Equal(6, env.Manager.CurrentDownloadLimit);
        finish.SetResult();
    }

    [Fact]
    public void APeerStartingWhileAllPlacesAreBusy_RunsAsAnExtra_ThatIsPaidBackFirst()
    {
        var free = new SemaphoreSlim(1, 50);
        var pool = new ActivePlacePool(free);
        Assert.True(free.Wait(0));
        var waiting = pool.AlreadyTaken();
        waiting.GiveBack();
        Assert.True(free.Wait(0)); // the next track took the place
        var next = pool.AlreadyTaken();

        Assert.True(waiting.TakeBackEvenIfFull());
        Assert.Equal(1, pool.Extra);

        next.GiveBack(); // pays the extra back: no new track may start yet
        Assert.Equal(0, pool.Extra);
        Assert.Equal(0, free.CurrentCount);

        waiting.GiveBack();
        Assert.Equal(1, free.CurrentCount);
    }

    [Fact]
    public async Task AWaitThatEndsWithoutADownload_WaitsForAFreePlace()
    {
        var free = new SemaphoreSlim(1, 50);
        var pool = new ActivePlacePool(free);
        Assert.True(free.Wait(0));
        var waiting = pool.AlreadyTaken();
        waiting.GiveBack();
        Assert.True(free.Wait(0));
        var next = pool.AlreadyTaken();

        var retake = waiting.TakeBackWhenFreeAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(retake.IsCompleted);

        next.GiveBack();
        await retake.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(waiting.IsHeld);
        Assert.Equal(0, free.CurrentCount);
    }

    [Fact]
    public async Task GivingAndTakingFromManyThreads_NeverLeaksAPlace()
    {
        var free = new SemaphoreSlim(4, 50);
        var pool = new ActivePlacePool(free);
        var places = Enumerable.Range(0, 4).Select(_ => { Assert.True(free.Wait(0)); return pool.AlreadyTaken(); }).ToList();

        await Task.WhenAll(places.Select(place => Task.Run(() =>
        {
            for (var i = 0; i < 2_000; i++)
            {
                place.GiveBack();
                place.TakeBackEvenIfFull();
                place.GiveBack();
                place.GiveBack();
                place.TakeBackEvenIfFull();
            }
        })));
        foreach (var place in places) place.GiveBack();

        Assert.Equal(0, pool.Extra);
        Assert.Equal(4, free.CurrentCount);
    }

    [Fact]
    public async Task WithOnePlace_AQueuedTrackLetsTheNextOneStart_AndTakesAPlaceWhenThePeerStarts()
    {
        using var env = new DownloadTestEnv();
        var requested = new ConcurrentQueue<string>();
        var slowPeerStarts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        env.Soulseek.Setup(s => s.DownloadAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(), It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<long>(), It.IsAny<bool>()))
            .Returns((string user, string _, string _, long? _, IProgress<double>? _, Action<TransferLifecycleUpdate>? lifecycle,
                      CancellationToken ct, long _, bool _) => PeerAsync(user, lifecycle, ct));

        async Task<bool> PeerAsync(string user, Action<TransferLifecycleUpdate>? lifecycle, CancellationToken ct)
        {
            requested.Enqueue(user);
            if (user == "slow")
            {
                lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.RemoteQueued, "Queued remotely by peer"));
                await slowPeerStarts.Task.WaitAsync(ct);
            }
            lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.Transferring, "Transfer started"));
            await finish.Task.WaitAsync(ct);
            return false;
        }

        await env.QueueAsync("slow");
        await WaitUntilAsync(() => requested.Contains("slow"));
        await env.QueueAsync("fast");

        await WaitUntilAsync(() => requested.Contains("fast"));
        Assert.Equal(1, env.Manager.ActiveWorkerSlots);
        Assert.Equal(1, env.Manager.WaitingForPeerCount);

        slowPeerStarts.SetResult();
        await WaitUntilAsync(() => env.Manager.ActiveWorkerSlots == 2);
        Assert.Equal(0, env.Manager.WaitingForPeerCount);

        finish.SetResult();
        await WaitUntilAsync(() => env.Manager.ActiveWorkerSlots == 0);
    }

    [Fact]
    public async Task AfterALongWait_ASearchThatFindsAFreeCopy_LeavesTheQueueForIt()
    {
        using var env = new DownloadTestEnv();
        env.Manager.SearchAgainWhileWaitingAfter = TimeSpan.FromMilliseconds(300);
        env.SearchResults.Add(new Track
        {
            Artist = "Artist", Title = "Title from slow", Username = "free", Filename = @"@@music\Artist\Artist - Title from slow.flac",
            Size = 30_000_000, Bitrate = 1000, Format = "flac", Length = 240, HasFreeUploadSlot = true, QueueLength = 0,
        });
        var requested = new ConcurrentQueue<string>();
        var slowCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        env.Soulseek.Setup(s => s.DownloadAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(), It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<long>(), It.IsAny<bool>()))
            .Returns((string user, string _, string _, long? _, IProgress<double>? _, Action<TransferLifecycleUpdate>? lifecycle,
                      CancellationToken ct, long _, bool _) => PeerAsync(user, lifecycle, ct));

        async Task<bool> PeerAsync(string user, Action<TransferLifecycleUpdate>? lifecycle, CancellationToken ct)
        {
            requested.Enqueue(user);
            if (user != "slow")
                return false; // only that it was asked matters here
            lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.RemoteQueued, "Queued remotely by peer"));
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                slowCancelled.TrySetResult();
                throw;
            }
            return false;
        }

        await env.QueueAsync("slow");

        await WaitUntilAsync(() => requested.Contains("free"));
        Assert.True(slowCancelled.Task.IsCompleted);
        Assert.Equal(1, requested.Count(user => user == "slow"));
    }

    [Fact]
    public async Task TryAnotherSource_LeavesThePeersQueue_AndDoesNotAskThatPeerAgain()
    {
        using var env = new DownloadTestEnv();
        var slowCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Soulseek.Setup(s => s.DownloadAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(), It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<long>(), It.IsAny<bool>()))
            .Returns(async (string _, string _, string _, long? _, IProgress<double>? _, Action<TransferLifecycleUpdate>? lifecycle,
                            CancellationToken ct, long _, bool _) =>
            {
                lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.RemoteQueued, "Queued remotely by peer"));
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { slowCancelled.TrySetResult(); throw; }
                return false;
            });

        await env.QueueAsync("slow");
        var ctx = await WaitForOneAsync(env.Manager);
        await WaitUntilAsync(() => ctx.State == PlaylistTrackState.Queued);

        Assert.True(env.Manager.TryAnotherSource(ctx.GlobalId));

        await slowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => ctx.State != PlaylistTrackState.Queued);
        Assert.True(ctx.IsUserBlacklisted("slow"));
    }

    private static RecoveryCheckpoint Checkpoint(string trackHash, DateTime createdAt, int bitrate = 1000) => new()
    {
        OperationType = SLSKDONET.Services.OperationType.Download,
        CreatedAt = createdAt,
        StateJson = System.Text.Json.JsonSerializer.Serialize(new DownloadCheckpointState
        {
            TrackGlobalId = trackHash, Artist = "Artist", Title = "Title", SoulseekUsername = "peer",
            SoulseekFilename = @"@@music\Artist - Title.flac", ExpectedSize = 30_000_000, Bitrate = bitrate, Format = "flac", Length = 240,
        }),
    };

    [Fact]
    public async Task AfterARestart_TheSamePeerIsAskedForTheSameFile_SpreadOverThreeMinutes()
    {
        using var env = new DownloadTestEnv();
        await env.Manager.TogglePauseEngineAsync();
        await env.QueueAsync("none", withSource: false);
        var ctx = await WaitForOneAsync(env.Manager);

        var before = DateTime.UtcNow;
        env.Manager.AskAgainAfterRestart(Checkpoint(ctx.GlobalId, DateTime.UtcNow.AddHours(-2)));

        Assert.Equal("peer", ctx.OverrideCandidate?.Username);
        Assert.Equal(1000, ctx.OverrideCandidate?.Bitrate);
        Assert.False(ctx.OverrideIsHandPicked);
        Assert.InRange(ctx.NextRetryTime!.Value, before, DateTime.UtcNow.AddMinutes(3));
    }

    [Theory]
    [InlineData(30, 0)] // written before checkpoints kept the bitrate: can't be checked against the settings
    [InlineData(25 * 60, 1000)] // more than a day old
    public async Task AfterARestart_AnOldOrIncompleteCheckpoint_SearchesInstead(int minutesOld, int bitrate)
    {
        using var env = new DownloadTestEnv();
        await env.Manager.TogglePauseEngineAsync();
        await env.QueueAsync("none", withSource: false);
        var ctx = await WaitForOneAsync(env.Manager);

        env.Manager.AskAgainAfterRestart(Checkpoint(ctx.GlobalId, DateTime.UtcNow.AddMinutes(-minutesOld), bitrate));

        Assert.Null(ctx.OverrideCandidate);
    }

    /// <summary>Failed at random before: closing threw when the loop's cancellation arrived before the wait for it.</summary>
    [Fact]
    public void Closing_WithTheLoopAlreadyCancelled_DoesNotThrow()
    {
        var env = new DownloadTestEnv();
        typeof(DownloadManager).GetField("_processingTask", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(env.Manager, Task.FromCanceled(new System.Threading.CancellationToken(true)));
        env.Dispose();
    }

    private static async Task<DownloadContext> WaitForOneAsync(DownloadManager manager)
    {
        await WaitUntilAsync(() => manager.ActiveDownloads.Count == 1);
        return manager.ActiveDownloads[0];
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met within 15 s.");
            await Task.Delay(25);
        }
    }
}

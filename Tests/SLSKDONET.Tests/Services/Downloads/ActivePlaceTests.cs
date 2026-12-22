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
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Downloads;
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
        using var env = new Env();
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

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met within 15 s.");
            await Task.Delay(25);
        }
    }

    private sealed class Env : IDisposable
    {
        private readonly string? _prevProfileDir = Environment.GetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable);
        private readonly string? _prevDbPath = Environment.GetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable);
        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"orbit-places-{Guid.NewGuid():N}");
        private readonly ServiceProvider _provider;

        public Mock<ISoulseekAdapter> Soulseek { get; } = new();
        public DownloadManager Manager { get; }

        public Env()
        {
            Directory.CreateDirectory(_dir);
            Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _dir);
            Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, Path.Combine(_dir, "library.db"));

            Soulseek.SetupGet(s => s.IsConnected).Returns(true);
            Soulseek.SetupGet(s => s.IsLoggedIn).Returns(true);
            Soulseek.Setup(s => s.RefreshShareStateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            Soulseek.Setup(s => s.StreamResultsAsync(
                    It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<(int?, int?)>(), It.IsAny<DownloadMode>(),
                    It.IsAny<SearchExecutionProfile?>(), It.IsAny<CancellationToken>(), It.IsAny<SearchScopeKind>()))
                .Returns(NoResults);

            var services = new ServiceCollection();
            SLSKDONET.App.ConfigureSharedServices(services);
            services.Replace(ServiceDescriptor.Singleton(Soulseek.Object));
            _provider = services.BuildServiceProvider();
            _provider.GetRequiredService<DatabaseService>().InitAsync().GetAwaiter().GetResult();
            _provider.GetRequiredService<CrashRecoveryJournal>().InitAsync().GetAwaiter().GetResult();

            var config = _provider.GetRequiredService<AppConfig>();
            config.DownloadDirectory = Path.Combine(_dir, "Downloads");
            config.MaxConcurrentDownloads = 1;
            config.StallTimeoutSeconds = 1; // the heartbeat that gives the place back ticks every second
            config.CheckForDuplicates = false;
            config.AnalyzeNewDownloads = false;
            config.EnableHedgedSearch = false;
            config.EnableHedgedDownloadFailover = false;
            config.PreferredFormats = new List<string> { "flac" };
            config.MinSearchDurationSeconds = 0;

            Manager = _provider.GetRequiredService<DownloadManager>();
            Manager.SamePeerRetryDelay = TimeSpan.Zero;
            Manager.GivePlaceBackAfter = TimeSpan.FromMilliseconds(100);
        }

        private static async IAsyncEnumerable<Track> NoResults(
            string _, IEnumerable<string>? __, (int?, int?) ___, DownloadMode ____, SearchExecutionProfile? _____,
            [EnumeratorCancellation] CancellationToken ct, SearchScopeKind ______)
        {
            await Task.Yield();
            yield break;
        }

        public Task QueueAsync(string peer) => Manager.QueueTracksAsync(new List<PlaylistTrack>
        {
            new()
            {
                Id = Guid.NewGuid(),
                TrackUniqueHash = $"{peer}-{Guid.NewGuid():N}",
                Artist = "Artist",
                Title = $"Title from {peer}",
                Status = TrackStatus.Missing,
                Priority = 0, // asked for by the user, not a background import
                ChosenSource = new Track
                {
                    Artist = "Artist", Title = $"Title from {peer}", Username = peer, Filename = $@"@@music\{peer}.flac",
                    Size = 30_000_000, Bitrate = 1000, Format = "flac", Length = 240, HasFreeUploadSlot = peer != "slow",
                },
            },
        });

        public void Dispose()
        {
            try
            {
                Manager.StopAsync().GetAwaiter().GetResult();
                _provider.Dispose();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            }
            finally
            {
                Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _prevProfileDir);
                Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, _prevDbPath);
                try { Directory.Delete(_dir, recursive: true); }
                catch (IOException) { /* a file still held by SQLite; the temp folder is cleaned by the OS */ }
            }
        }
    }
}

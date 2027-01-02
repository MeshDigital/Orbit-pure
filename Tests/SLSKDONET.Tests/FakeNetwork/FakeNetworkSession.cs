using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Downloads;
using SLSKDONET.Services.Network;

namespace SLSKDONET.Tests.FakeNetwork;

/// <summary>The real adapter and the real Soulseek.NET library, logged in to a <see cref="FakeSoulseekNetwork"/>.</summary>
internal sealed class FakeNetworkSession : IAsyncDisposable
{
    public const string Flac = @"Music\Artist - Track.flac";

    private readonly string _folder = Directory.CreateTempSubdirectory("orbit-fake-soulseek-").FullName;

    public required FakeSoulseekNetwork Network { get; init; }
    public required SoulseekAdapter Adapter { get; init; }
    public required AppConfig Config { get; init; }
    public required EventBusService Bus { get; init; }
    public TimeSpan LeaveWhenSilentFor { get; set; } = TimeSpan.FromMinutes(1);
    public string TargetPath => Path.Combine(_folder, "track.flac.part");

    public static async Task<FakeNetworkSession> StartAsync(params FakePeer[] peers)
    {
        var listenPort = FakeSoulseekNetwork.FreePort();
        var network = new FakeSoulseekNetwork(listenPort, peers);
        var config = new AppConfig
        {
            Username = "orbit-test",
            SoulseekServer = "127.0.0.1",
            SoulseekPort = network.Port,
            ListenPort = listenPort,
            SearchTimeout = 5000,
            MaxPeerQueueLength = 120,
            EnableLibrarySharing = false,
            SearchTokenBucketCapacity = 5,
            SearchTokenBucketRefillMs = 500
        };
        var bus = new EventBusService();
        var adapter = new SoulseekAdapter(NullLogger<SoulseekAdapter>.Instance, config,
            new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, config, bus), bus,
            Mock.Of<INetworkHealthService>(), new ShareIndexService(config, null, NullLogger<ShareIndexService>.Instance),
            new ChatAttachmentService(Mock.Of<IServiceProvider>(), NullLogger<ChatAttachmentService>.Instance));
        var session = new FakeNetworkSession { Network = network, Adapter = adapter, Config = config, Bus = bus };
        adapter.RemoteQueueWatchFactory = maxWait => new RemoteQueueWatch(maxWait)
        {
            FirstAskAfter = TimeSpan.FromMilliseconds(300),
            AskEvery = TimeSpan.FromMilliseconds(300),
            LeaveWhenSilentFor = session.LeaveWhenSilentFor
        };

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await adapter.ConnectAsync("password", limit.Token);
        return session;
    }

    public async Task<(List<Track> Tracks, SearchReplySummary Replies)> SearchAsync(string query = "artist track")
    {
        var replies = SearchReplySummary.Empty;
        var profile = SearchLoadSheddingPolicy.Compute(Config, 0) with { Replied = r => replies += r };
        var tracks = new List<Track>();
        await foreach (var track in Adapter.StreamResultsAsync(query, ["flac"], (null, null), DownloadMode.Normal, profile))
            tracks.Add(track);
        return (tracks, replies);
    }

    public async Task<(bool Done, List<int> Places)> DownloadAsync(string peer)
    {
        var places = new ConcurrentQueue<int>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var done = await Adapter.DownloadAsync(peer, Flac, TargetPath, FakeSoulseekNetwork.FileSize,
            lifecycleUpdate: update =>
            {
                if (update.Phase == TransferLifecyclePhase.QueuePositionUpdate)
                    places.Enqueue(update.QueuePosition!.Value);
            },
            ct: limit.Token);
        return (done, [.. places]);
    }

    public async ValueTask DisposeAsync()
    {
        await Adapter.DisconnectAsync();
        await Network.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }
}

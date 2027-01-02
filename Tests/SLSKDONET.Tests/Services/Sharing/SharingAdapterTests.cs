using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Services;
using SLSKDONET.Services.Network;
using Xunit;

namespace SLSKDONET.Tests.Services.Sharing;

/// <summary>
/// What peers get from ORBIT's share: the switch really stops it, blocked people get nothing, requests
/// wait their turn, and peers are told the truth about the queue. Runs the adapter's own request
/// handlers with the upload itself replaced, so nothing goes on the network.
/// </summary>
public sealed class SharingAdapterTests : IDisposable
{
    private static readonly IPEndPoint Peer = new(IPAddress.Loopback, 1);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "orbit-share-" + Guid.NewGuid().ToString("N"));
    private readonly AppConfig _config;
    private readonly SoulseekAdapter _adapter;
    private readonly ShareIndexService _share;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _uploads = new();
    private readonly ConcurrentQueue<string> _started = new();
    private readonly EventBusService _bus = new();

    public SharingAdapterTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var name in new[] { "Song One.flac", "Song Two.flac", "Song Three.flac" })
            File.WriteAllBytes(Path.Combine(_dir, name), new byte[] { 1, 2, 3 });

        _config = new AppConfig
        {
            EnableLibrarySharing = true,
            SharedFolderPath = _dir,
            DownloadDirectory = null,
            UploadSlots = 1,
            UploadFilesPerPerson = 100,
        };
        var bus = _bus;
        _share = new ShareIndexService(_config, null, NullLogger<ShareIndexService>.Instance);
        _adapter = new SoulseekAdapter(NullLogger<SoulseekAdapter>.Instance, _config,
            new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, _config, bus), bus,
            Mock.Of<INetworkHealthService>(), _share,
            new ChatAttachmentService(Mock.Of<IServiceProvider>(), NullLogger<ChatAttachmentService>.Instance));

        // An upload "runs" until the test finishes it, or until it is stopped.
        _adapter.StartUpload = async (person, file, _, ct) =>
        {
            _started.Enqueue($"{person}:{Name(file)}");
            var done = _uploads.GetOrAdd($"{person}:{Name(file)}", _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            // Off the test's own context, like the real upload: xUnit's few workers can be busy for seconds.
            await done.Task.WaitAsync(ct).ConfigureAwait(false);
        };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // intentional: a temp folder left behind is harmless.
        }
    }

    private string SharedFile(string title) => _share.Search(Soulseek.SearchQuery.FromText(title)).Single().VirtualPath;

    private static string Name(string virtualPath) => Path.GetFileNameWithoutExtension(virtualPath.Split('\\').Last());

    private Task Ask(string person, string title) => _adapter.HandleEnqueueDownloadAsync(person, Peer, SharedFile(title));

    private void Finish(string person, string title)
        => _uploads.GetOrAdd($"{person}:{title}", _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition never came true.");
            await Task.Delay(10).ConfigureAwait(false); // keeps checking while xUnit's workers are busy
        }
    }

    [Fact]
    public async Task WithSharingOff_PeersCanNotSearchBrowseOrDownload()
    {
        var file = SharedFile("Song One");
        _config.EnableLibrarySharing = false;

        Assert.Null(await _adapter.ResolveSearchResponseAsync("ann", 1, Soulseek.SearchQuery.FromText("Song One")));
        Assert.Empty((await _adapter.ResolveBrowseResponseAsync("ann", Peer)).Directories);
        var refused = await Assert.ThrowsAsync<Soulseek.DownloadEnqueueException>(() => _adapter.HandleEnqueueDownloadAsync("ann", Peer, file));
        Assert.Equal("File not shared.", refused.Message);
        Assert.Empty(_started);
    }

    [Fact]
    public async Task ABlockedPerson_GetsNothing_AndIsToldBanned()
    {
        _config.BlacklistedUsers = new() { "Mallory" };

        Assert.Null(await _adapter.ResolveSearchResponseAsync("mallory", 1, Soulseek.SearchQuery.FromText("Song One")));
        Assert.Empty((await _adapter.ResolveBrowseResponseAsync("mallory", Peer)).Directories);
        var refused = await Assert.ThrowsAsync<Soulseek.DownloadEnqueueException>(() => Ask("mallory", "Song One"));
        Assert.Equal("Banned", refused.Message);

        Assert.NotNull(await _adapter.ResolveSearchResponseAsync("ann", 1, Soulseek.SearchQuery.FromText("Song One")));
    }

    [Fact]
    public async Task RequestsWaitTheirTurn_AndPeersAreToldTheTruth()
    {
        await Ask("ann", "Song One");
        await Ask("ann", "Song Two");
        await Ask("bob", "Song Three");
        await Until(() => _started.Count == 1);

        Assert.Equal("ann:Song One", _started.Single());
        var info = await _adapter.ResolveUserInfoAsync("carl", Peer);
        Assert.Equal(1, info.UploadSlots);
        Assert.Equal(2, info.QueueLength);
        Assert.False(info.HasFreeUploadSlot);

        var reply = await _adapter.ResolveSearchResponseAsync("carl", 1, Soulseek.SearchQuery.FromText("Song"));
        Assert.Equal(2, reply.QueueLength);
        Assert.False(reply.HasFreeUploadSlot);

        Assert.Equal(0, await _adapter.ResolvePlaceInQueueAsync("ann", Peer, SharedFile("Song One")));
        Assert.Equal(1, await _adapter.ResolvePlaceInQueueAsync("bob", Peer, SharedFile("Song Three")));
        Assert.Equal(2, await _adapter.ResolvePlaceInQueueAsync("ann", Peer, SharedFile("Song Two")));

        // Bob goes before Ann's second file: people take turns.
        Finish("ann", "Song One");
        await Until(() => _started.Count == 2);
        Assert.Equal("bob:Song Three", _started.Last());
    }

    [Fact]
    public async Task PastTheLimitPerPerson_ThePeerIsToldTooManyFiles()
    {
        _config.UploadFilesPerPerson = 1;
        await Ask("ann", "Song One");

        var refused = await Assert.ThrowsAsync<Soulseek.DownloadEnqueueException>(() => Ask("ann", "Song Two"));
        Assert.Equal("Too many files", refused.Message);
    }

    [Fact]
    public async Task TurningSharingOff_StopsWaitingAndRunningUploads()
    {
        await Ask("ann", "Song One");
        await Ask("bob", "Song Two");
        await Until(() => _adapter.Uploads.RunningCount == 1 && _adapter.Uploads.WaitingCount == 1);

        _config.EnableLibrarySharing = false;
        await _adapter.RefreshShareStateAsync();

        await Until(() => _adapter.Uploads.RunningCount == 0 && _adapter.Uploads.WaitingCount == 0);
        Assert.Single(_started);
    }

    [Fact]
    public async Task EveryFinishedUpload_IsReported_AsSentStoppedOrNotSent()
    {
        var finished = new ConcurrentQueue<SLSKDONET.Data.Entities.UploadHistoryEntity>();
        using var subscription = _bus.GetEvent<SLSKDONET.Models.UploadFinishedEvent>().Subscribe(e => finished.Enqueue(e.Record));
        await Ask("ann", "Song One");
        await Ask("bob", "Song Two");
        await Ask("carl", "Song Three");
        await Until(() => _started.Count == 1);
        Assert.Equal(3, _adapter.CurrentUploads().Count);

        Finish("ann", "Song One");
        await Until(() => _started.Count == 2);
        _config.EnableLibrarySharing = false;
        await _adapter.RefreshShareStateAsync();

        await Until(() => finished.Count == 3);
        var outcomes = finished.ToDictionary(f => f.PeerUsername, f => f.Outcome);
        Assert.Equal(SLSKDONET.Data.Entities.UploadHistoryEntity.Completed, outcomes["ann"]);
        Assert.Equal(SLSKDONET.Data.Entities.UploadHistoryEntity.Stopped, outcomes["bob"]);
        Assert.Equal(SLSKDONET.Data.Entities.UploadHistoryEntity.Dropped, outcomes["carl"]);
        Assert.Equal(3, finished.Single(f => f.PeerUsername == "ann").SizeBytes);
        Assert.Empty(_adapter.CurrentUploads());
    }

    [Fact]
    public async Task BlockingSomeone_StopsTheirUploads_AndMoreSlotsStartTheNextAtOnce()
    {
        _config.UploadSlots = 1;
        await Ask("ann", "Song One");
        await Ask("bob", "Song Two");
        await Ask("carl", "Song Three");
        await Until(() => _started.Count == 1);

        _config.BlacklistedUsers = new() { "ann" };
        _config.UploadSlots = 2;
        await _adapter.ApplySharingLimitsAsync();

        await Until(() => _started.Count == 3);
        // Bob and Carl start together, in either order.
        Assert.Equal(new[] { "ann:Song One", "bob:Song Two", "carl:Song Three" }, _started.OrderBy(s => s).ToArray());
        await Until(() => _adapter.Uploads.RunningCount == 2);
    }
}

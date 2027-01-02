using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Services;
using SLSKDONET.Services.Network;
using SLSKDONET.Services.Sharing;
using Xunit;

namespace SLSKDONET.Tests.Services.Sharing;

/// <summary>
/// The download gate end to end through the adapter's own request handler and DownloadGateService,
/// with the upload and the chat replaced, so nothing goes on the network.
/// </summary>
public sealed class DownloadGateAdapterTests : IDisposable
{
    private static readonly IPEndPoint Peer = new(IPAddress.Loopback, 1);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "orbit-gate-" + Guid.NewGuid().ToString("N"));
    private readonly AppConfig _config;
    private readonly ShareIndexService _share;
    private readonly ConcurrentQueue<string> _started = new();
    private readonly ConcurrentQueue<(string To, string Text)> _sent = new();
    private DateTime _now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    public DownloadGateAdapterTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var name in new[] { "Song One.flac", "Song Two.flac" })
            File.WriteAllBytes(Path.Combine(_dir, name), new byte[] { 1, 2, 3 });

        _config = new AppConfig
        {
            EnableLibrarySharing = true,
            SharedFolderPath = _dir,
            DownloadDirectory = null,
            UploadSlots = 5,
            DownloadGateEnabled = true,
        };
        _share = new ShareIndexService(_config, null, NullLogger<ShareIndexService>.Instance);
    }

    private string StorePath => Path.Combine(_dir, "unlocks.json");

    private (SoulseekAdapter Adapter, DownloadGateService Service) Build()
    {
        var bus = new EventBusService();
        var adapter = new SoulseekAdapter(NullLogger<SoulseekAdapter>.Instance, _config,
            new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, _config, bus), bus,
            Mock.Of<INetworkHealthService>(), _share,
            new ChatAttachmentService(Mock.Of<IServiceProvider>(), NullLogger<ChatAttachmentService>.Instance));
        adapter.GateClock = () => _now;
        adapter.StartUpload = async (person, file, _, ct) =>
        {
            _started.Enqueue($"{person}:{Path.GetFileNameWithoutExtension(file.Split('\\').Last())}");
            // Off the test's own context, like the real upload: xUnit's few workers can be busy for seconds.
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        };
        var service = new DownloadGateService(adapter, (to, text) =>
        {
            _sent.Enqueue((to, text));
            return Task.CompletedTask;
        }, StorePath, NullLogger<DownloadGateService>.Instance, sweep: false);
        return (adapter, service);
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

    private static Task Ask(SoulseekAdapter adapter, string person, string title, ShareIndexService share)
        => adapter.HandleEnqueueDownloadAsync(person, Peer, share.Search(Soulseek.SearchQuery.FromText(title)).Single().VirtualPath);

    private string WordSentTo(string person)
    {
        var message = _sent.Single(m => m.To == person && m.Text.Contains("Reply only with this word")).Text;
        return Regex.Match(message, @"Wort: (\d+)").Groups[1].Value;
    }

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
    public async Task FilesWaitForTheWord_ThenStart_AndTheUnlockSurvivesARestart()
    {
        var (adapter, service) = Build();
        await Ask(adapter, "ann", "Song One", _share);
        await Ask(adapter, "ann", "Song Two", _share);
        await Task.Delay(50);

        Assert.Empty(_started);
        Assert.Equal(2, adapter.Uploads.WaitingCount);
        Assert.Single(_sent); // one message for both files
        var word = WordSentTo("ann");

        service.HandleIncomingMessage("ann", "wrong");
        await Task.Delay(50);
        Assert.Empty(_started);

        service.HandleIncomingMessage("ann", word);
        await Until(() => _started.Count == 1);
        Assert.Contains(_sent, m => m.To == "ann" && m.Text == DownloadGate.UnlockedMessage);
        service.Dispose();

        // After a restart Ann goes straight in.
        var (again, _) = Build();
        await Ask(again, "ann", "Song One", _share);
        await Until(() => _started.Count == 2);
    }

    [Fact]
    public async Task NoReplyWithinTheHour_DropsTheFiles_AndAskingAgainIsTurnedDown()
    {
        var (adapter, _) = Build();
        await Ask(adapter, "ann", "Song One", _share);
        Assert.Equal(1, adapter.Uploads.WaitingCount);

        _now += DownloadGate.HoldFor;
        adapter.DropExpiredHolds();

        await Until(() => adapter.Uploads.WaitingCount == 0);
        var refused = await Assert.ThrowsAsync<Soulseek.DownloadEnqueueException>(() => Ask(adapter, "ann", "Song One", _share));
        Assert.Equal(DownloadGate.RefuseReply, refused.Message);
        Assert.Empty(_started);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task TheUsersOwnMessage_IsWhatGetsSent()
    {
        _config.DownloadGateMessage = "Hoi! Stuur {word} terug voor {days} dagen.";
        var (adapter, service) = Build();

        await Ask(adapter, "ann", "Song One", _share);

        var (to, text) = Assert.Single(_sent);
        Assert.Equal("ann", to);
        var word = Regex.Match(text, @"^Hoi! Stuur (\d{4}) terug voor 7 dagen\.$").Groups[1].Value;
        Assert.NotEmpty(word);

        service.HandleIncomingMessage("ann", word);
        await Until(() => _started.Count == 1);
    }

    [Fact]
    public async Task TrustedPeople_AndEveryoneWithTheGateOff_StartAtOnce()
    {
        var (adapter, _) = Build();
        _config.TrustedUsers = new() { "Friend" };

        await Ask(adapter, "friend", "Song One", _share);
        await Until(() => _started.Count == 1);

        await Ask(adapter, "ann", "Song Two", _share);
        await Task.Delay(50);
        Assert.Single(_started);

        // Turning the gate off lets held files start.
        _config.DownloadGateEnabled = false;
        await adapter.ApplySharingLimitsAsync();
        await Until(() => _started.Count == 2);
        Assert.Single(_sent);
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Models;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Downloads;
using Xunit;

namespace SLSKDONET.Tests.Services;

[Collection(NonParallelCollection.Name)]
public class ChosenSourceDownloadTests
{
    private sealed class IsolatedEnv : IDisposable
    {
        private readonly string? _prevProfileDir;
        private readonly string? _prevDbPath;
        public string TempDir { get; }
        public ServiceProvider Provider { get; }
        public Mock<ISoulseekAdapter> Soulseek { get; }
        public DownloadManager DownloadManager { get; }
        public IEventBus EventBus { get; }
        public AppConfig Config { get; }

        public IsolatedEnv()
        {
            _prevProfileDir = Environment.GetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable);
            _prevDbPath = Environment.GetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable);

            TempDir = Path.Combine(Path.GetTempPath(), $"orbit-chosen-dl-{Guid.NewGuid():N}");
            Directory.CreateDirectory(TempDir);
            Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, TempDir);
            Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, Path.Combine(TempDir, "library.db"));

            Soulseek = new Mock<ISoulseekAdapter>();
            Soulseek.SetupGet(s => s.IsConnected).Returns(true);
            Soulseek.SetupGet(s => s.IsLoggedIn).Returns(true);
            Soulseek.Setup(s => s.RefreshShareStateAsync(It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            var services = new ServiceCollection();
            SLSKDONET.App.ConfigureSharedServices(services);
            services.Replace(ServiceDescriptor.Singleton(Soulseek.Object));

            Provider = services.BuildServiceProvider();
            Provider.GetRequiredService<DatabaseService>().InitAsync().GetAwaiter().GetResult();
            Provider.GetRequiredService<CrashRecoveryJournal>().InitAsync().GetAwaiter().GetResult();

            Config = Provider.GetRequiredService<AppConfig>();
            Config.DownloadDirectory = Path.Combine(TempDir, "Downloads");
            Config.CheckForDuplicates = false;
            Config.AnalyzeNewDownloads = false;
            Config.EnableAutoDownloadStrictMode = false;
            Config.EnableHedgedDownloadFailover = false;
            Config.PreferredFormats = new List<string> { "wav", "flac", "mp3" };
            Config.PreferredMinBitrate = 128;
            Config.EnableHedgedSearch = false;
            Config.EnableSpeculativeEarlyAccept = false;
            Config.MinSearchDurationSeconds = 0;
            Config.RelaxationTimeoutSeconds = 1;
            Config.SearchThrottleDelayMs = 50;

            DownloadManager = Provider.GetRequiredService<DownloadManager>();
            DownloadManager.SamePeerRetryDelay = TimeSpan.Zero;
            DownloadManager.TogglePauseEngineAsync().GetAwaiter().GetResult();
            EventBus = Provider.GetRequiredService<IEventBus>();
        }

        public void Dispose()
        {
            try
            {
                DownloadManager.StopAsync().GetAwaiter().GetResult();
                Provider.Dispose();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            }
            catch
            {
                /* best effort cleanup */
            }
            finally
            {
                Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _prevProfileDir);
                Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, _prevDbPath);
                try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    private static Track MakeTrack(string username, string filename, long size = 35_000_000, int bitrate = 965) =>
        new()
        {
            Artist = "Shynee",
            Title = "Basstripper - In The City",
            Album = "City EP",
            Username = username,
            Filename = filename,
            Size = size,
            Bitrate = bitrate,
            Format = Path.GetExtension(filename).TrimStart('.'),
            Length = 240,
            HasFreeUploadSlot = true,
            QueueLength = 0,
        };

    private static async Task<DownloadContext> WaitForSingleQueuedAsync(DownloadManager manager)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var list = manager.ActiveDownloads;
            if (list.Count == 1) return list[0];
            await Task.Delay(15);
        }
        return Assert.Single(manager.ActiveDownloads);
    }

    [Fact]
    public async Task EnqueueTrack_FromSearchResult_KeepsChosenUserFileAndSize()
    {
        using var env = new IsolatedEnv();
        var chosen = MakeTrack("peer_alpha", @"@@music\Basstripper - In The City.flac", size: 35_123_456, bitrate: 965);

        Assert.True(env.DownloadManager.EnqueueTrack(chosen, priority: 0));
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);

        Assert.NotNull(ctx.OverrideCandidate);
        Assert.Equal("peer_alpha", ctx.OverrideCandidate!.Username);
        Assert.Equal(@"@@music\Basstripper - In The City.flac", ctx.OverrideCandidate.Filename);
        Assert.Equal(35_123_456L, ctx.OverrideCandidate.Size);
    }

    [Fact]
    public async Task UserCollectionViewModel_QueueSelected_PreservesChosenPeerFileAndSize()
    {
        using var env = new IsolatedEnv();
        var sharedFile = MakeTrack(string.Empty, @"@@shares\DnB\Basstripper - In The City.flac", size: 29_500_000, bitrate: 950);
        env.Soulseek.Setup(s => s.GetUserSharesAsync("share_peer", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { sharedFile });

        var browser = new UserCollectionViewModel(
            NullLogger<UserCollectionViewModel>.Instance,
            env.Soulseek.Object,
            env.DownloadManager,
            databaseService: null);

        await browser.LoadUserAsync("share_peer");
        var fileNode = browser.RootNodes
            .SelectMany(n => n.EnumerateFiles())
            .First();
        browser.SelectedNode = fileNode;

        Assert.Equal("share_peer", browser.CurrentUsername);
        Assert.Equal("share_peer", fileNode.Track.Username is { Length: > 0 } u ? u : browser.CurrentUsername);

        await browser.QueueSelectedCommand.Execute().ToTask();
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);

        Assert.NotNull(ctx.OverrideCandidate);
        Assert.Equal("share_peer", ctx.OverrideCandidate!.Username);
        Assert.Equal(@"@@shares\DnB\Basstripper - In The City.flac", ctx.OverrideCandidate.Filename);
        Assert.Equal(29_500_000L, ctx.OverrideCandidate.Size);
    }

    private static byte[] CreateValidFlacBytes()
    {
        var bytes = new byte[120 * 1024];
        // "fLaC" magic + last STREAMINFO header (type 0, length 34)
        bytes[0] = (byte)'f';
        bytes[1] = (byte)'L';
        bytes[2] = (byte)'a';
        bytes[3] = (byte)'C';
        bytes[4] = 0x80;
        bytes[5] = 0x00;
        bytes[6] = 0x00;
        bytes[7] = 0x22;

        // min/max block size = 4096
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(8, 2), 4096);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(10, 2), 4096);

        // 44100 Hz (20b) | 2 channels-1 (3b) | 16bps-1 (5b) | 220500 samples = 5.0s (36b)
        ulong packed = ((ulong)44100 << 44) | ((ulong)1 << 41) | ((ulong)15 << 36) | 220500UL;
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(18, 8), packed);
        return bytes;
    }

    private static async IAsyncEnumerable<Track> YieldTracksAsync(params Track[] tracks)
    {
        foreach (var t in tracks)
        {
            yield return t;
            await Task.Yield();
        }
    }

    [Fact]
    public async Task ProcessTrack_FromChosenResult_RequestsExactUserAndFile_WithoutSearching()
    {
        using var env = new IsolatedEnv();
        var flacBytes = CreateValidFlacBytes();
        var chosen = MakeTrack("peer_alpha", @"@@music\Basstripper - In The City.flac", size: flacBytes.Length, bitrate: 965);

        env.Soulseek.Setup(s => s.DownloadAsync(
                "peer_alpha",
                @"@@music\Basstripper - In The City.flac",
                It.IsAny<string>(),
                flacBytes.Length,
                It.IsAny<IProgress<double>?>(),
                It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<long>(),
                It.IsAny<bool>()))
            .Returns(async (
                string _,
                string _,
                string outputPath,
                long? _,
                IProgress<double>? _,
                Action<TransferLifecycleUpdate>? lifecycle,
                CancellationToken _,
                long _,
                bool _) =>
            {
                lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.Transferring, Detail: "Transferring"));
                await File.WriteAllBytesAsync(outputPath, flacBytes);
                return true;
            });

        Assert.True(env.DownloadManager.EnqueueTrack(chosen, priority: 0));
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);

        await env.DownloadManager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
        env.Soulseek.Verify(s => s.DownloadAsync(
            "peer_alpha",
            @"@@music\Basstripper - In The City.flac",
            It.IsAny<string>(),
            flacBytes.Length,
            It.IsAny<IProgress<double>?>(),
            It.IsAny<Action<TransferLifecycleUpdate>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<long>(),
            It.IsAny<bool>()), Times.Once);

        env.Soulseek.Verify(s => s.StreamResultsAsync(
            It.IsAny<string>(),
            It.IsAny<IEnumerable<string>?>(),
            It.IsAny<(int?, int?)>(),
            It.IsAny<DownloadMode>(),
            It.IsAny<SearchExecutionProfile?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<SearchScopeKind>()), Times.Never);
        env.Soulseek.Verify(s => s.SearchUserForTrackAsync(
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<IEnumerable<string>?>(),
            It.IsAny<(int?, int?)>(),
            It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StalledHandPickedDownload_RetriedByHealthMonitor_GoesBackToPending_NotCancelled()
    {
        // #866: the health monitor's stall retry cancels the transfer and sets Pending. The
        // cancelled transfer then reached "unexpected cancellation" and set Cancelled over it, so
        // the track never retried.
        using var env = new IsolatedEnv();
        var chosen = MakeTrack("peer_alpha", @"@@music\Basstripper - In The City.flac", size: 35_000_000, bitrate: 965);
        var transferring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        env.Soulseek.Setup(s => s.DownloadAsync(
                "peer_alpha",
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<long>(),
                It.IsAny<bool>()))
            .Returns(async (
                string _,
                string _,
                string _,
                long? _,
                IProgress<double>? _,
                Action<TransferLifecycleUpdate>? lifecycle,
                CancellationToken ct,
                long _,
                bool _) =>
            {
                lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.Transferring, Detail: "Transferring"));
                transferring.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct); // a stalled peer: no bytes until cancelled
                }
                catch (OperationCanceledException)
                {
                    // The adapter takes a moment to tear the transfer down, so the cancellation
                    // reaches the download loop after the health monitor has set Pending.
                    await Task.Delay(300, CancellationToken.None);
                    throw;
                }
                return false;
            });

        Assert.True(env.DownloadManager.EnqueueTrack(chosen, priority: 0));
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);

        var processing = env.DownloadManager.ProcessTrackForTestAsync(ctx, CancellationToken.None);
        await transferring.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await env.DownloadManager.AutoRetryStalledDownloadAsync(ctx.GlobalId);
        await processing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(PlaylistTrackState.Pending, ctx.State);
    }

    [Fact]
    public async Task ProcessTrack_WhenChosenUserFails_BlacklistsUser_ShowsFallbackNotice_AndSearchesOthers()
    {
        using var env = new IsolatedEnv();
        var flacBytes = CreateValidFlacBytes();
        var chosen = MakeTrack("offline_peer", @"@@music\Basstripper - In The City.flac", size: flacBytes.Length, bitrate: 965);
        chosen.Length = 1;
        var backup = MakeTrack("backup_peer", @"@@music\Shynee - Basstripper - In The City.flac", size: flacBytes.Length, bitrate: 965);
        backup.Length = 1;

        env.Soulseek.Setup(s => s.DownloadAsync(
                "offline_peer",
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<long>(),
                It.IsAny<bool>()))
            .ReturnsAsync(false);

        env.Soulseek.Setup(s => s.DownloadAsync(
                "backup_peer",
                backup.Filename!,
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<long>(),
                It.IsAny<bool>()))
            .Returns(async (
                string _,
                string _,
                string outputPath,
                long? _,
                IProgress<double>? _,
                Action<TransferLifecycleUpdate>? lifecycle,
                CancellationToken _,
                long _,
                bool _) =>
            {
                lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.Transferring, Detail: "Transferring"));
                await File.WriteAllBytesAsync(outputPath, flacBytes);
                return true;
            });

        env.Soulseek.Setup(s => s.StreamResultsAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<(int?, int?)>(),
                It.IsAny<DownloadMode>(),
                It.IsAny<SearchExecutionProfile?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<SearchScopeKind>()))
            .Returns((string _, IEnumerable<string>? _, (int?, int?) _, DownloadMode _, SearchExecutionProfile? _, CancellationToken _, SearchScopeKind _) =>
                YieldTracksAsync(backup));

        var stateEvents = new List<TrackStateChangedEvent>();
        var detailEvents = new List<TrackDetailedStatusEvent>();
        using var subState = env.EventBus.GetEvent<TrackStateChangedEvent>().Subscribe(e => stateEvents.Add(e));
        using var subDetail = env.EventBus.GetEvent<TrackDetailedStatusEvent>().Subscribe(e => detailEvents.Add(e));

        Assert.True(env.DownloadManager.EnqueueTrack(chosen, priority: 0));
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);

        await env.DownloadManager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.True(ctx.IsUserBlacklisted("offline_peer"), $"Expected offline_peer blacklisted; state={ctx.State}, err={ctx.ErrorMessage}");
        Assert.True(ctx.State == PlaylistTrackState.Completed,
            $"Expected Completed; actual={ctx.State}, err={ctx.ErrorMessage}, detail={string.Join(" | ", detailEvents.Select(d => d.Message))}");
        Assert.Contains(detailEvents, e => e.Message == "Chosen user didn't respond, searching others");
        Assert.Contains(stateEvents, e => e.State == PlaylistTrackState.Searching && e.Error == "Chosen user didn't respond, searching others");
        env.Soulseek.Verify(s => s.DownloadAsync(
            "backup_peer",
            backup.Filename!,
            It.IsAny<string>(),
            It.IsAny<long?>(),
            It.IsAny<IProgress<double>?>(),
            It.IsAny<Action<TransferLifecycleUpdate>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<long>(),
            It.IsAny<bool>()), Times.Once);
    }

    /// <summary>MPEG-1 Layer III, 320 kbps, 44.1 kHz frames (1044 bytes each), enough for a short file.</summary>
    private static byte[] CreateMp3Bytes()
    {
        const int frameSize = 1044;
        var bytes = new byte[frameSize * 120];
        for (var offset = 0; offset + frameSize <= bytes.Length; offset += frameSize)
        {
            bytes[offset] = 0xFF;
            bytes[offset + 1] = 0xFB;
            bytes[offset + 2] = 0xE0;
            bytes[offset + 3] = 0x00;
        }
        return bytes;
    }

    private static void SetupDownloadWrites(IsolatedEnv env, string username, string filename, byte[] payload) =>
        env.Soulseek.Setup(s => s.DownloadAsync(
                username,
                filename,
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<long>(),
                It.IsAny<bool>()))
            .Returns(async (
                string _,
                string _,
                string outputPath,
                long? _,
                IProgress<double>? _,
                Action<TransferLifecycleUpdate>? lifecycle,
                CancellationToken _,
                long _,
                bool _) =>
            {
                lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.Transferring, Detail: "Transferring"));
                await File.WriteAllBytesAsync(outputPath, payload);
                return true;
            });

    [Fact]
    public async Task EnqueueTrack_HandPickedFileOutsideQualityFilters_IsQueued()
    {
        // #842: the owner saw "MP3 320" in the result and chose it; a FLAC-only profile must not
        // turn that choice into "Queue rejected".
        using var env = new IsolatedEnv();
        env.Config.PreferredFormats = new List<string> { "flac" };
        env.Config.EnableMp3Fallback = false;
        env.Config.PreferredMinBitrate = 900;
        var chosen = MakeTrack("peer_mp3", @"@@music\Basstripper - In The City.mp3", size: 9_000_000, bitrate: 320);

        Assert.True(env.DownloadManager.EnqueueTrack(chosen, priority: 0));
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);

        Assert.Equal("peer_mp3", ctx.OverrideCandidate?.Username);
        Assert.True(ctx.OverrideIsHandPicked);
    }

    [Fact]
    public async Task ProcessTrack_HandPickedFileOutsideQualityFilters_RequestsThatUserAndFile_WithoutSearching()
    {
        using var env = new IsolatedEnv();
        env.Config.PreferredFormats = new List<string> { "flac" };
        env.Config.EnableMp3Fallback = false;
        env.Config.PreferredMinBitrate = 900;
        var mp3Bytes = CreateMp3Bytes();
        var chosen = MakeTrack("peer_mp3", @"@@music\Basstripper - In The City.mp3", size: mp3Bytes.Length, bitrate: 320);
        SetupDownloadWrites(env, "peer_mp3", chosen.Filename!, mp3Bytes);

        Assert.True(env.DownloadManager.EnqueueTrack(chosen, priority: 0));
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);
        await env.DownloadManager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        env.Soulseek.Verify(s => s.DownloadAsync(
            "peer_mp3",
            chosen.Filename!,
            It.IsAny<string>(),
            It.IsAny<long?>(),
            It.IsAny<IProgress<double>?>(),
            It.IsAny<Action<TransferLifecycleUpdate>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<long>(),
            It.IsAny<bool>()), Times.Once);
        env.Soulseek.Verify(s => s.StreamResultsAsync(
            It.IsAny<string>(),
            It.IsAny<IEnumerable<string>?>(),
            It.IsAny<(int?, int?)>(),
            It.IsAny<DownloadMode>(),
            It.IsAny<SearchExecutionProfile?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<SearchScopeKind>()), Times.Never);
        Assert.False(ctx.IsUserBlacklisted("peer_mp3"));
    }

    /// <summary><see cref="CreateMp3Bytes"/> with ID3 artist, title and album tags.</summary>
    private static byte[] CreateTaggedMp3Bytes(string artist, string title, string album)
    {
        var path = Path.Combine(Path.GetTempPath(), $"orbit-tagged-{Guid.NewGuid():N}.mp3");
        try
        {
            File.WriteAllBytes(path, CreateMp3Bytes());
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Performers = new[] { artist };
                file.Tag.Title = title;
                file.Tag.Album = album;
                file.Save();
            }
            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Track MakeGuessedTrack(string username, string filename, long size) => new()
    {
        // What the search parser guessed from a peer's folders (#861).
        Artist = "DNB albums FLAC",
        Title = "basstripper_-_in_the_city",
        Album = "Basstripper",
        Username = username,
        Filename = filename,
        Size = size,
        Bitrate = 320,
        Format = "mp3",
        Length = 240,
        HasFreeUploadSlot = true,
    };

    [Fact]
    public async Task HandPickedDownload_WithTags_IsNamedAndFiledByItsTags()
    {
        using var env = new IsolatedEnv();
        var bytes = CreateTaggedMp3Bytes("Basstripper", "In The City", "In The City / Wasted");
        var chosen = MakeGuessedTrack("peer_tags", @"@@share\DNB albums FLAC\Basstripper\01_basstripper_-_in_the_city.mp3", bytes.Length);
        SetupDownloadWrites(env, "peer_tags", chosen.Filename!, bytes);

        Assert.True(env.DownloadManager.EnqueueTrack(chosen, priority: 0));
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);
        var guessedPath = ctx.Model.ResolvedFilePath;
        await env.DownloadManager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
        Assert.Equal("Basstripper", ctx.Model.Artist);
        Assert.Equal("In The City", ctx.Model.Title);
        Assert.Equal("In The City / Wasted", ctx.Model.Album);
        var filed = ctx.Model.ResolvedFilePath!;
        Assert.True(File.Exists(filed), $"The download should be at {filed}.");
        Assert.Contains("Basstripper", Path.GetFileName(filed));
        Assert.Contains("In The City", Path.GetFileName(filed));
        Assert.DoesNotContain("DNB albums FLAC", filed);
        Assert.False(guessedPath != null && File.Exists(guessedPath) && guessedPath != filed, "No copy stays under the guessed name.");
    }

    [Fact]
    public async Task HandPickedDownload_WithoutTags_KeepsTheNamesFromTheSearchResult()
    {
        using var env = new IsolatedEnv();
        var bytes = CreateMp3Bytes();
        var chosen = MakeGuessedTrack("peer_notags", @"@@share\DNB albums FLAC\Basstripper\01_basstripper_-_in_the_city.mp3", bytes.Length);
        SetupDownloadWrites(env, "peer_notags", chosen.Filename!, bytes);

        Assert.True(env.DownloadManager.EnqueueTrack(chosen, priority: 0));
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);
        await env.DownloadManager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
        Assert.Equal("DNB albums FLAC", ctx.Model.Artist);
        Assert.True(File.Exists(ctx.Model.ResolvedFilePath!));
    }

    [Fact]
    public async Task ProcessTrack_AutomaticOverrideOutsideQualityFilters_IsRejected_WithQualityNotice()
    {
        // Picks ORBIT made itself (e.g. the Ghost orchestrator) still respect the filters, and the
        // row says why instead of claiming the user didn't respond.
        using var env = new IsolatedEnv();
        env.Config.PreferredFormats = new List<string> { "flac" };
        env.Config.EnableMp3Fallback = false;
        env.Config.PreferredMinBitrate = 900;
        env.Soulseek.Setup(s => s.StreamResultsAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<(int?, int?)>(),
                It.IsAny<DownloadMode>(),
                It.IsAny<SearchExecutionProfile?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<SearchScopeKind>()))
            .Returns((string _, IEnumerable<string>? _, (int?, int?) _, DownloadMode _, SearchExecutionProfile? _, CancellationToken _, SearchScopeKind _) =>
                YieldTracksAsync());

        var detailEvents = new List<TrackDetailedStatusEvent>();
        using var subDetail = env.EventBus.GetEvent<TrackDetailedStatusEvent>().Subscribe(e => detailEvents.Add(e));

        await env.DownloadManager.QueueTracksAsync(new List<PlaylistTrack>
        {
            new()
            {
                Id = Guid.NewGuid(),
                TrackUniqueHash = $"auto-{Guid.NewGuid():N}",
                Artist = "Shynee",
                Title = "Basstripper - In The City",
                Album = "City EP",
                Priority = 0,
                Status = TrackStatus.Missing,
                ResolvedFilePath = Path.Combine(env.Config.DownloadDirectory!, "Basstripper - In The City.flac"),
            },
        });
        var ctx = await WaitForSingleQueuedAsync(env.DownloadManager);
        ctx.OverrideCandidate = MakeTrack("auto_peer", @"@@music\Basstripper - In The City.mp3", size: 9_000_000, bitrate: 320);

        await env.DownloadManager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        env.Soulseek.Verify(s => s.DownloadAsync(
            "auto_peer",
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<long?>(),
            It.IsAny<IProgress<double>?>(),
            It.IsAny<Action<TransferLifecycleUpdate>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<long>(),
            It.IsAny<bool>()), Times.Never);
        Assert.Contains(detailEvents, e => e.Message.StartsWith("Chosen file doesn't match your quality settings", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, 0, "Free slot")]
    [InlineData(false, 12, "No free slot, queue 12")]
    public void DownloadDetails_ChosenUser_ShowTheirSlotsWhenPicked(bool freeSlot, int queue, string expected)
    {
        // #848: the details of a download from one chosen user say whether that user had a free
        // upload slot, in words.
        var chosen = MakeTrack("peer_alpha", @"@@music\Basstripper - In The City.flac");
        chosen.HasFreeUploadSlot = freeSlot;
        chosen.QueueLength = queue;
        using var track = new UnifiedTrackViewModel(
            new PlaylistTrack
            {
                Id = Guid.NewGuid(),
                TrackUniqueHash = "hash-slots",
                Artist = "Shynee",
                Title = "Basstripper - In The City",
                Status = TrackStatus.Missing,
                ChosenSource = chosen,
            },
            (DownloadManager)RuntimeHelpers.GetUninitializedObject(typeof(DownloadManager)),
            new EventBusService(),
            (ArtworkCacheService)RuntimeHelpers.GetUninitializedObject(typeof(ArtworkCacheService)),
            Mock.Of<ILibraryService>(),
            (DatabaseService)RuntimeHelpers.GetUninitializedObject(typeof(DatabaseService)),
            new AppConfig());

        var facts = DownloadRowInfo.Facts(track, DownloadRowStatus.Queued, "35 MB", DateTime.Now);
        Assert.Contains(("Their slots when picked", expected), facts);

        var done = DownloadRowInfo.Facts(track, DownloadRowStatus.Completed, "35 MB", DateTime.Now);
        Assert.DoesNotContain(done, f => f.Label == "Their slots when picked");
    }

    [Fact]
    public void DownloadRowInfo_ChosenUserStates_ShowWaitingAndQueuedPosition()
    {
        using var track = new UnifiedTrackViewModel(
            new PlaylistTrack
            {
                Id = Guid.NewGuid(),
                TrackUniqueHash = "hash-waiting",
                Artist = "Shynee",
                Title = "Basstripper - In The City",
                Status = TrackStatus.Missing,
                ChosenSource = MakeTrack("peer_alpha", @"@@music\Basstripper - In The City.flac"),
            },
            (DownloadManager)RuntimeHelpers.GetUninitializedObject(typeof(DownloadManager)),
            new EventBusService(),
            (ArtworkCacheService)RuntimeHelpers.GetUninitializedObject(typeof(ArtworkCacheService)),
            Mock.Of<ILibraryService>(),
            (DatabaseService)RuntimeHelpers.GetUninitializedObject(typeof(DatabaseService)),
            new AppConfig());

        track.State = PlaylistTrackState.WaitingForConnection;
        Assert.Equal("Waiting for peer_alpha", DownloadRowInfo.Activity(track, DownloadRowStatus.Queued, DateTime.UtcNow));

        track.State = PlaylistTrackState.Downloading;
        Assert.Equal("Waiting for peer_alpha", DownloadRowInfo.Activity(track, DownloadRowStatus.Downloading, DateTime.UtcNow));

        track.State = PlaylistTrackState.Queued;
        track.RemoteQueuePosition = 4;
        Assert.Equal("In the queue of peer_alpha", DownloadRowInfo.Activity(track, DownloadRowStatus.Queued, DateTime.UtcNow));

        var (label, _, _) = DownloadRowViewModel.BuildStatusLabel(track, DownloadRowStatus.Queued);
        Assert.Equal("Waiting · place 4", label);
        Assert.Equal("Waiting · place 4 · 6 min", DownloadRowViewModel.WaitingLabel(track, "peer_alpha", track.QueuedSince!.Value.AddMinutes(6.5)));

        track.Model.ChosenSource = null;
        track.Model.ChosenPeerFallbackMessage = "Chosen user didn't respond, searching others";
        track.State = PlaylistTrackState.Searching;
        Assert.Equal("Chosen user didn't respond, searching others", DownloadRowInfo.Activity(track, DownloadRowStatus.Searching, DateTime.UtcNow));
    }
}

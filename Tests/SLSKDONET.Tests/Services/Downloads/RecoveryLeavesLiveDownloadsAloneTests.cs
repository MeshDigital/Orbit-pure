using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Models;
using Xunit;

namespace SLSKDONET.Tests.Services.Downloads;

[Collection(NonParallelCollection.Name)]
public class RecoveryLeavesLiveDownloadsAloneTests
{
    /// <summary>Crash recovery took a download that had just started for a leftover of a crash: it cut the file
    /// to 0 bytes while the peer was sending it, and the track failed.</summary>
    [Fact]
    public async Task ADownloadInProgress_KeepsItsFileAndItsState()
    {
        using var env = new DownloadTestEnv();
        var written = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Soulseek.Setup(s => s.DownloadAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<IProgress<double>?>(),
                It.IsAny<Action<TransferLifecycleUpdate>?>(), It.IsAny<CancellationToken>(), It.IsAny<long>(), It.IsAny<bool>()))
            .Returns(async (string _, string _, string path, long? _, IProgress<double>? _,
                Action<TransferLifecycleUpdate>? lifecycle, CancellationToken ct, long _, bool _) =>
            {
                lifecycle?.Invoke(new TransferLifecycleUpdate(TransferLifecyclePhase.Transferring, Detail: "Transferring"));
                await File.WriteAllBytesAsync(path, new byte[50_000], CancellationToken.None);
                written.TrySetResult(path);
                await Task.Delay(Timeout.Infinite, ct);
                return false;
            });

        env.Config.StallTimeoutSeconds = 600;
        await env.QueueAsync("peer"); // starts the engine
        var part = await written.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var download = Assert.Single(env.Manager.ActiveDownloads);
        Assert.True(download.IsInProgress);

        await env.Manager.RecoverInterruptedDownloadsAsync();

        Assert.Equal(50_000, new FileInfo(part).Length);
        Assert.Equal(PlaylistTrackState.Downloading, download.State);
    }

    [Fact]
    public async Task ATrackNobodyIsWorkingOn_IsStillMarkedInterrupted()
    {
        using var env = new DownloadTestEnv();
        await env.Manager.TogglePauseEngineAsync(); // nothing is picked up
        await env.QueueAsync("peer");
        var stuck = Assert.Single(env.Manager.ActiveDownloads);
        stuck.State = PlaylistTrackState.Downloading;

        await env.Manager.RecoverInterruptedDownloadsAsync();

        Assert.Equal(PlaylistTrackState.Failed, stuck.State);
    }
}

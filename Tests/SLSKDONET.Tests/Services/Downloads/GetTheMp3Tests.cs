using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services.Downloads;

/// <summary>Plan S13 and decision 3: on a lossless-only profile an MP3 is offered per track, never taken by itself.</summary>
[Collection(NonParallelCollection.Name)]
public class GetTheMp3Tests
{
    [Fact]
    public async Task OnALosslessOnlyProfile_TheMp3IsTakenOnlyAfterAskingForIt_AndOnlyForThatTrack()
    {
        using var env = new DownloadTestEnv();
        env.Config.EnableMp3Fallback = false;
        SearchQualityProfiles.Apply(env.Config, SearchQualityProfileKind.Strict); // lossless only; MP3s need 320 kbps
        await env.Manager.TogglePauseEngineAsync(); // the test drives each search itself
        var mp3 = new Track
        {
            Artist = "Artist", Title = "Title from none", Username = "mp3peer", Filename = @"@@music\Artist\Artist - Title from none.mp3",
            Size = 9_700_000, Bitrate = 320, Format = "mp3", Length = 240, HasFreeUploadSlot = true, QueueLength = 0,
        };
        // Like the adapter: a lossless search drops the MP3 and reports that one peer offered only another format.
        env.Search = (formats, profile) =>
        {
            if (formats.Contains("mp3")) return new() { mp3 };
            profile?.Replied?.Invoke(new SearchReplySummary(1, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0));
            return new();
        };
        var requested = new ConcurrentQueue<string>();
        env.Soulseek.Setup(s => s.DownloadAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(), It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<long>(), It.IsAny<bool>()))
            .Returns((string user, string _, string _, long? _, IProgress<double>? _, Action<TransferLifecycleUpdate>? _,
                      CancellationToken _, long _, bool _) => { requested.Enqueue(user); return Task.FromResult(false); });

        await env.QueueAsync("none", withSource: false);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (env.Manager.ActiveDownloads.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(25);
        var ctx = env.Manager.ActiveDownloads.Single();

        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);
        Assert.Empty(requested);
        Assert.Equal(DownloadFailureReason.AllResultsRejectedFormat, ctx.FailureReason);

        Assert.True(await env.Manager.GetTheMp3Async(ctx.GlobalId));
        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);
        Assert.Contains("mp3peer", requested);

        // A retry goes back to looking for lossless.
        await env.Manager.HardRetryTrack(ctx.GlobalId);
        Assert.False(ctx.Model.Mp3AskedFor);
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Library.Files;
using SLSKDONET.Services.Models;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Library;
using Xunit;

namespace SLSKDONET.Tests.Services.Downloads;

/// <summary>Cancelling, retrying or downloading over a music file must never lose the file the user already had.</summary>
[Collection(NonParallelCollection.Name)]
public class KeepOwnedFilesTests
{
    private static readonly byte[] OldBytes = Enumerable.Repeat((byte)7, 50_000).ToArray();

    private static byte[] Flac()
    {
        var bytes = new byte[120 * 1024];
        "fLaC"u8.CopyTo(bytes);
        bytes[4] = 0x80;
        bytes[7] = 0x22;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(8, 2), 4096);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(10, 2), 4096);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(18, 8), ((ulong)44100 << 44) | ((ulong)1 << 41) | ((ulong)15 << 36) | 220500UL);
        return bytes;
    }

    /// <summary>A queued track with a file of the user's already at the path the download would get.</summary>
    private static async Task<(DownloadContext Ctx, string Owned)> QueueOverOwnedFileAsync(DownloadTestEnv env, byte[]? sent)
    {
        await env.Manager.TogglePauseEngineAsync(); // the test drives the download itself
        env.Soulseek.Setup(s => s.DownloadAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(),
                It.IsAny<IProgress<double>?>(), It.IsAny<Action<TransferLifecycleUpdate>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<long>(), It.IsAny<bool>()))
            .Returns(async (string _, string _, string part, long? _, IProgress<double>? _, Action<TransferLifecycleUpdate>? _,
                CancellationToken _, long _, bool _) =>
            {
                if (sent == null) return false;
                await File.WriteAllBytesAsync(part, sent);
                return true;
            });
        var track = new Track
        {
            Artist = "Artist", Title = "Owned", Album = "Album", Username = "peer", Filename = @"@@m\Artist - Owned.flac",
            Size = sent?.Length ?? 120 * 1024, Bitrate = 965, Format = "flac", Length = 240, HasFreeUploadSlot = true,
        };
        env.Manager.EnqueueTrack(track);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (env.Manager.ActiveDownloads.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(15);
        var ctx = env.Manager.ActiveDownloads.Single();
        var owned = ctx.Model.ResolvedFilePath!;
        Directory.CreateDirectory(Path.GetDirectoryName(owned)!);
        await File.WriteAllBytesAsync(owned, OldBytes);
        return (ctx, owned);
    }

    private static string[] Trashed(DownloadTestEnv env)
    {
        var dir = OrbitTrash.GetTrashDirectory(env.Config.DownloadDirectory!);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.flac") : Array.Empty<string>();
    }

    private static int Requests(DownloadTestEnv env) =>
        env.Soulseek.Invocations.Count(i => i.Method.Name == nameof(ISoulseekAdapter.DownloadAsync));

    [Fact]
    public async Task Cancel_KeepsTheFileAlreadyThere()
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, null);

        env.Manager.CancelTrack(ctx.GlobalId);

        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(owned));
    }

    [Fact]
    public async Task Cancel_StillRemovesThePartFile()
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, null);
        await File.WriteAllTextAsync(owned + ".part", "half");

        env.Manager.CancelTrack(ctx.GlobalId);

        Assert.False(File.Exists(owned + ".part"));
    }

    [Fact]
    public async Task PeerFails_KeepsTheFileAlreadyThere_AndDoesNotTakeItForTheDownload()
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, null);
        ctx.Model.ResolvedFilePath = ""; // as every row of an imported playlist has it

        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.True(Requests(env) > 0);
        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(owned));
        Assert.NotEqual(PlaylistTrackState.Completed, ctx.State);
        Assert.NotEqual(owned, ctx.Model.ResolvedFilePath);
    }

    [Fact]
    public async Task FinishedDownload_MovesTheOldFileToTheTrash()
    {
        using var env = new DownloadTestEnv();
        var fresh = Flac();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, fresh);
        ctx.Model.ResolvedFilePath = "";

        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
        Assert.Equal(fresh.Length, new FileInfo(owned).Length);
        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(Assert.Single(Trashed(env))));
    }

    [Fact]
    public async Task DownloadThatTurnsOutBroken_PutsTheOldFileBack()
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, new byte[120 * 1024]); // not audio
        ctx.Model.ResolvedFilePath = "";

        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.True(Requests(env) > 0);
        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(owned));
        Assert.Empty(Trashed(env));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_KeepsTheOldFile_WhenNoNewCopyArrives(bool batch)
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, null);

        if (batch) await env.Manager.HardRetryTracksAsync(new[] { ctx.GlobalId });
        else await env.Manager.HardRetryTrack(ctx.GlobalId);
        Assert.True(File.Exists(owned));
        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.True(Requests(env) > 0, "the retry must really ask for a new copy");
        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(owned));
    }

    [Fact]
    public async Task Retry_ReplacesTheOldFile_EvenOneOfTheSameSize()
    {
        using var env = new DownloadTestEnv();
        var fresh = Flac();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, fresh);
        var bad = Enumerable.Repeat((byte)7, fresh.Length).ToArray();
        await File.WriteAllBytesAsync(owned, bad);

        await env.Manager.HardRetryTrack(ctx.GlobalId);
        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
        Assert.Equal(bad, await File.ReadAllBytesAsync(Assert.Single(Trashed(env))));
        Assert.Equal((byte)'f', (await File.ReadAllBytesAsync(owned))[0]);
        Assert.Null(ctx.Model.ReplaceFilePath);
    }

    [Fact]
    public async Task Retry_TrashesAnOldFileUnderAnotherName_OnlyAfterTheNewOneIsChecked()
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, Flac());
        var old = Path.Combine(Path.GetDirectoryName(owned)!, "an older name.flac");
        File.Move(owned, old);
        ctx.Model.ResolvedFilePath = old;

        await env.Manager.HardRetryTrack(ctx.GlobalId);
        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
        Assert.False(File.Exists(old));
        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(Assert.Single(Trashed(env))));
        Assert.NotEqual(old, ctx.Model.ResolvedFilePath);
    }

    [Fact]
    public async Task HardRetryInTheLibrary_KeepsTheOldFile_AndAsksForANewCopy()
    {
        using var env = new DownloadTestEnv();
        await env.Manager.TogglePauseEngineAsync();
        var owned = Path.Combine(env.Config.DownloadDirectory!, "finished long ago.flac");
        Directory.CreateDirectory(env.Config.DownloadDirectory!);
        await File.WriteAllBytesAsync(owned, OldBytes);
        var row = new PlaylistTrack
        {
            Id = Guid.NewGuid(), Artist = "Artist", Title = "Finished", TrackUniqueHash = "finished-long-ago",
            Status = TrackStatus.Downloaded, ResolvedFilePath = owned,
        };

        env.Get<TrackOperationsViewModel>().HardRetryCommand.Execute(new PlaylistTrackViewModel(row));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (env.Manager.ActiveDownloads.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(15);
        var ctx = Assert.Single(env.Manager.ActiveDownloads);
        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Contains(env.Soulseek.Invocations, i => i.Method.Name == nameof(ISoulseekAdapter.StreamResultsAsync));
        Assert.NotEqual(PlaylistTrackState.Completed, ctx.State);
        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(owned));
    }

    [Fact]
    public async Task CancellingARetry_KeepsTheOldFileInUse()
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, null);

        await env.Manager.HardRetryTrack(ctx.GlobalId);
        env.Manager.CancelTrack(ctx.GlobalId);

        Assert.True(File.Exists(owned));
        Assert.Equal(owned, ctx.Model.ResolvedFilePath);
        Assert.Null(ctx.Model.ReplaceFilePath);
    }

    private static Track Picked(byte[]? sent) => new()
    {
        Artist = "Artist", Title = "Owned", Album = "Album", Username = "peer", Filename = @"@@m\Artist - Owned.flac",
        Size = sent?.Length ?? 120 * 1024, Bitrate = 965, Format = "flac", Length = 240, HasFreeUploadSlot = true,
    };

    [Fact]
    public async Task PickedCopyOfAnOwnedSong_IsReallyDownloaded()
    {
        using var env = new DownloadTestEnv();
        var fresh = Flac();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, fresh);

        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(1, Requests(env));
        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
        Assert.Equal(fresh.Length, new FileInfo(owned).Length);
        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(Assert.Single(Trashed(env))));
    }

    [Fact]
    public async Task PickedCopyOfAnOwnedSong_ThatIsTheSameFile_IsNotDownloadedAgain()
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, Flac());
        await File.WriteAllBytesAsync(owned, Flac());

        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(0, Requests(env));
        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
    }

    [Fact]
    public async Task PickedCopyThatDoesNotArrive_KeepsTheSongDownloaded_AndSearchesNothingElse()
    {
        using var env = new DownloadTestEnv();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, null);
        var job = new PlaylistJob { Id = Guid.NewGuid(), SourceTitle = "Set", SourceType = "Manual" };
        var row = new PlaylistTrack
        {
            Id = Guid.NewGuid(), PlaylistId = job.Id, Artist = "Artist", Title = "Owned", TrackUniqueHash = ctx.GlobalId,
            Status = TrackStatus.Downloaded, ResolvedFilePath = owned,
        };
        job.PlaylistTracks.Add(row);
        await env.Get<DatabaseService>().SavePlaylistJobWithTracksAsync(job);

        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.True(Requests(env) > 0);
        Assert.Equal(PlaylistTrackState.Failed, ctx.State);
        Assert.Contains("your own copy", ctx.ErrorMessage);
        Assert.DoesNotContain(env.Soulseek.Invocations, i => i.Method.Name == nameof(ISoulseekAdapter.StreamResultsAsync));
        using var db = new SLSKDONET.Data.AppDbContext();
        var saved = db.PlaylistTracks.Single(t => t.Id == row.Id);
        Assert.Equal(TrackStatus.Downloaded, saved.Status);
        Assert.Equal(owned, saved.ResolvedFilePath);
    }

    [Fact]
    public async Task AnotherCopyPickedAfterTheFirstFinished_IsQueuedAgain()
    {
        using var env = new DownloadTestEnv();
        var (ctx, _) = await QueueOverOwnedFileAsync(env, Flac());
        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);
        Assert.Equal(PlaylistTrackState.Completed, ctx.State);

        var other = Picked(Flac());
        other.Username = "other";
        env.Manager.EnqueueTrack(other);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (ctx.State == PlaylistTrackState.Completed && DateTime.UtcNow < deadline) await Task.Delay(15);

        Assert.Equal(PlaylistTrackState.Pending, ctx.State);
        Assert.Equal("other", ctx.OverrideCandidate?.Username);
    }

    [Fact]
    public async Task AutomaticUpgrade_DownloadsTheBetterCopyThatWasFound()
    {
        using var env = new DownloadTestEnv();
        var fresh = Flac();
        var (ctx, owned) = await QueueOverOwnedFileAsync(env, fresh);
        ctx.OverrideCandidate = null;
        ctx.Model.ChosenSource = null;
        ctx.Model.DownloadEvenIfOwned = false;
        await env.Manager.UpdateStateAsync(ctx, PlaylistTrackState.Completed);

        env.Bus.Publish(new AutoDownloadUpgradeEvent(ctx.GlobalId, Picked(fresh)));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (ctx.State != PlaylistTrackState.Pending && DateTime.UtcNow < deadline) await Task.Delay(15);
        await env.Manager.ProcessTrackForTestAsync(ctx, CancellationToken.None);

        Assert.Equal(1, Requests(env));
        Assert.Equal(PlaylistTrackState.Completed, ctx.State);
        Assert.Equal(OldBytes, await File.ReadAllBytesAsync(Assert.Single(Trashed(env))));
        Assert.Equal(fresh.Length, new FileInfo(owned).Length);
    }
}

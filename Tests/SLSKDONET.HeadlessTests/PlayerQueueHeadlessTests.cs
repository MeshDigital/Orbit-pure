using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>The same song queued twice, and what a restart brings back.</summary>
[Collection("HeadlessMainWindow")]
public sealed class PlayerQueueHeadlessTests
{
    private static PlaylistTrackViewModel Row(string title) =>
        new(new PlaylistTrack { Id = Guid.NewGuid(), Artist = "Artist", Title = title, TrackUniqueHash = "queue-" + title });

    private static void WithEmptyQueue(Action<HeadlessSession, PlayerViewModel> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var player = s.MainVm.PlayerViewModel;
        player.ClearQueue();
        s.PumpUi(10);
        try { test(s, player); }
        finally
        {
            player.ClearQueue();
            player.CurrentTrack = null;
            s.PumpUi(10);
            s.Reset();
        }
    });

    [Fact]
    public void TheSameSongQueuedTwice_IsTwoRows_AndTheSecondCanGoOrMove() => WithEmptyQueue((s, player) =>
    {
        var a = Row("a");
        player.Queue.Add(Row("first"));
        player.AddToQueue(a);
        player.AddToQueue(Row("b"));
        player.AddToQueue(a); // the Library hands over the same row both times
        player.CurrentQueueIndex = 1;
        s.PumpUi(10);

        Assert.Equal(new[] { 1, 2, 3, 4 }, player.Queue.Select(t => t.QueueNumber));
        Assert.Equal(new[] { false, true, false, false }, player.Queue.Select(t => t.IsQueueCurrent));

        player.MoveTrack(player.Queue[3], 2);
        s.PumpUi(10);
        Assert.Equal(new[] { "first", "a", "a", "b" }, player.Queue.Select(t => t.Title));
        Assert.Equal(1, player.CurrentQueueIndex);
        Assert.Same(a, player.Queue[1]);

        player.RemoveFromQueue(player.Queue[2]);
        s.PumpUi(10);
        Assert.Equal(new[] { "first", "a", "b" }, player.Queue.Select(t => t.Title));
        Assert.Same(a, player.Queue[1]);
        Assert.Equal(1, player.CurrentQueueIndex);
    });

    [Fact]
    public void MovingOnInTheQueue_IsSaved_SoARestartContinuesThere() => WithEmptyQueue((s, player) =>
    {
        for (var i = 0; i < 4; i++) player.Queue.Add(Row("t" + i));
        player.CurrentQueueIndex = 0;
        Assert.Equal(0, SavedPosition(s, 0));

        player.CurrentQueueIndex = 2;
        Assert.Equal(2, SavedPosition(s, 2));
    });

    /// <summary>The saved position, once it is the expected one or three seconds have passed.</summary>
    private static int? SavedPosition(HeadlessSession s, int expected)
    {
        int? position = null;
        for (var i = 0; i < 30 && position != expected; i++)
        {
            s.WaitFor(Task.Delay(100));
            using var db = new AppDbContext();
            position = db.QueueItems.Where(q => q.IsCurrentTrack).Select(q => (int?)q.QueuePosition).FirstOrDefault();
        }
        return position;
    }

    [Fact]
    public void ATrackOnADriveThatIsNotConnected_StaysInTheQueue_ADeletedOneDoesNot() => WithEmptyQueue((s, player) =>
    {
        var file = Path.GetTempFileName();
        PlaylistTrackEntity Entity(string title, string path) => new()
        {
            Id = Guid.NewGuid(), TrackUniqueHash = "offline-" + title, Artist = "Artist", Title = title, ResolvedFilePath = path, Status = TrackStatus.Downloaded,
        };
        var rows = new[]
        {
            Entity("offline", Path.Combine(Path.GetTempPath(), "no-such-drive-" + Guid.NewGuid().ToString("N"), "offline.flac")),
            Entity("here", file),
            Entity("deleted", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".flac")),
        };
        try
        {
            using (var db = new AppDbContext())
            {
                db.PlaylistTracks.AddRange(rows);
                db.SaveChanges();
            }
            s.WaitFor(s.Provider.GetRequiredService<DatabaseService>().SaveQueueAsync(rows.Select((t, i) => (t.Id, i, i == 0)).ToList()));
            s.WaitFor((Task)typeof(PlayerViewModel).GetMethod("LoadQueueAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(player, null)!);
            s.PumpUi(10);

            Assert.Equal(new[] { "offline", "here" }, player.Queue.Select(t => t.Title));
            Assert.Equal(0, player.CurrentQueueIndex);
            Assert.Null(player.CurrentTrack); // nothing to open until the drive is back
        }
        finally
        {
            var ids = rows.Select(r => r.Id).ToList();
            using (var db = new AppDbContext()) db.PlaylistTracks.Where(t => ids.Contains(t.Id)).ExecuteDelete();
            File.Delete(file);
        }
    });
}

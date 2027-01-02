using System.Collections.Generic;
using System.Reflection;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Covers PlayerViewModel.PeekNextIndex/SchedulePreloadNext — the logic that decides which
/// track (if any) to hand the audio engine ahead of time for gapless/crossfade transitions.
/// Shuffle draws its next track ahead of time (so it can be preloaded and mixed into) and only
/// records shuffle history when that track actually starts.
/// </summary>
public class PlayerViewModelGaplessPreloadTests
{
    private static PlayerViewModel CreateSut(out Mock<IAudioPlayerService> playerService)
    {
        var sut = (PlayerViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PlayerViewModel));

        playerService = new Mock<IAudioPlayerService>();
        SetField(sut, "_playerService", playerService.Object);
        SetField(sut, "<Queue>k__BackingField", new System.Collections.ObjectModel.ObservableCollection<PlaylistTrackViewModel>());
        SetField(sut, "_shuffleHistory", new List<PlaylistTrackViewModel>());

        return sut;
    }

    // Real (empty) files: the player skips queued tracks whose file doesn't exist.
    private static readonly string TrackDir = System.IO.Directory.CreateTempSubdirectory("orbit-preload-tests").FullName;

    private static PlaylistTrackViewModel CreateTrack(string fileName, bool exists = true)
    {
        var path = System.IO.Path.Combine(TrackDir, fileName);
        if (exists) System.IO.File.WriteAllBytes(path, System.Array.Empty<byte>());
        return new(new PlaylistTrack
        {
            Artist = "Artist",
            Title = "Title",
            Status = TrackStatus.Downloaded,
            ResolvedFilePath = path
        });
    }

    [Fact]
    public void PeekNextIndex_SkipsTracksWhoseFileIsMissing()
    {
        // One missing file used to stop preloading (no transition) and then playback itself.
        var sut = CreateSut(out _);
        sut.Queue.Add(CreateTrack("a.mp3"));
        sut.Queue.Add(CreateTrack("gone.mp3", exists: false));
        sut.Queue.Add(CreateTrack("c.mp3"));
        SetField(sut, "_currentQueueIndex", 0);

        Assert.Equal(2, InvokePeekNextIndex(sut));
    }

    [Fact]
    public void PeekNextIndex_ReturnsNull_WhenOnlyMissingFilesRemain()
    {
        var sut = CreateSut(out _);
        sut.Queue.Add(CreateTrack("a.mp3"));
        sut.Queue.Add(CreateTrack("gone2.mp3", exists: false));
        SetField(sut, "_currentQueueIndex", 0);

        Assert.Null(InvokePeekNextIndex(sut));
    }

    private static PlayerViewModel PlayingFirstOf(out Mock<IAudioPlayerService> player, params PlaylistTrackViewModel[] tracks)
    {
        var sut = CreateSut(out player);
        foreach (var track in tracks) sut.Queue.Add(track);
        SetField(sut, "_currentQueueIndex", 0);
        SetField(sut, "_currentTrack", tracks[0]);
        InvokeSchedulePreloadNext(sut);
        player.Invocations.Clear();
        return sut;
    }

    private static void QueueEdited(PlayerViewModel sut) =>
        typeof(PlayerViewModel).GetMethod("ArmNextAfterQueueEdit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sut, null);

    private static void VerifyPrepared(Mock<IAudioPlayerService> player, PlaylistTrackViewModel track, Times times) =>
        player.Verify(p => p.PreloadNext(track.Model.ResolvedFilePath!, It.IsAny<double?>(), It.IsAny<SLSKDONET.Models.Timeline.TransitionModel?>(),
            It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<string?>()), times);

    [Fact]
    public void ATrackQueuedWhileTheLastOnePlays_IsPrepared_AndTheOneAfterItChangesNothing()
    {
        var sut = PlayingFirstOf(out var player, CreateTrack("late-a.mp3"));
        var second = CreateTrack("late-b.mp3");
        var third = CreateTrack("late-c.mp3");

        sut.Queue.Add(second);
        QueueEdited(sut);
        sut.Queue.Add(third);
        QueueEdited(sut);

        VerifyPrepared(player, second, Times.Once());
        VerifyPrepared(player, third, Times.Never());
    }

    [Fact]
    public void AQueueEditDuringAMix_LeavesTheMixAlone()
    {
        var sut = PlayingFirstOf(out var player, CreateTrack("mix-a.mp3"));
        player.Setup(p => p.IsCrossfading).Returns(true);
        sut.Queue.Add(CreateTrack("mix-b.mp3"));
        QueueEdited(sut);

        player.Verify(p => p.CancelPreload(), Times.Never());
        VerifyPrepared(player, sut.Queue[1], Times.Never());
    }

    [Theory]
    [InlineData(0.5, 200_000, 120.0, false)]
    [InlineData(0.598, 200_000, 120.0, true)] // less than a second to go: too late to line it up
    [InlineData(0.9, 200_000, 120.0, true)]
    [InlineData(0.9, 200_000, null, false)]
    [InlineData(0.9, 0, 120.0, false)]
    public void MixStartPassed_TellsWhenAQueuedTrackCameTooLate(double position, double lengthMs, double? start, bool expected) =>
        Assert.Equal(expected, PlayerViewModel.MixStartPassed(position, lengthMs, start));

    private static int? InvokePeekNextIndex(PlayerViewModel sut)
    {
        var method = typeof(PlayerViewModel).GetMethod("PeekNextIndex", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (int?)method.Invoke(sut, null);
    }

    private static void InvokeSchedulePreloadNext(PlayerViewModel sut)
    {
        var method = typeof(PlayerViewModel).GetMethod("SchedulePreloadNext", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(sut, null);
    }

    private static void SetField(object instance, string name, object? value)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new System.InvalidOperationException($"Field not found: {name}");
        field.SetValue(instance, value);
    }

    private static void SetProperty(object instance, string name, object? value)
    {
        var property = instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new System.InvalidOperationException($"Property not found: {name}");
        property.SetValue(instance, value);
    }

    [Fact]
    public void PeekNextIndex_ReturnsNextSequentialIndex_WhenNotShufflingOrRepeating()
    {
        var sut = CreateSut(out _);
        sut.Queue.Add(CreateTrack("a.mp3"));
        sut.Queue.Add(CreateTrack("b.mp3"));
        SetField(sut, "_currentQueueIndex", 0);

        Assert.Equal(1, InvokePeekNextIndex(sut));
    }

    [Fact]
    public void PeekNextIndex_ReturnsNull_AtEndOfQueueWithNoRepeat()
    {
        var sut = CreateSut(out _);
        sut.Queue.Add(CreateTrack("a.mp3"));
        SetField(sut, "_currentQueueIndex", 0);

        Assert.Null(InvokePeekNextIndex(sut));
    }

    [Fact]
    public void PeekNextIndex_WrapsToStart_WhenRepeatAll()
    {
        var sut = CreateSut(out _);
        sut.Queue.Add(CreateTrack("a.mp3"));
        sut.Queue.Add(CreateTrack("b.mp3"));
        SetField(sut, "_currentQueueIndex", 1);
        SetProperty(sut, nameof(PlayerViewModel.RepeatMode), RepeatMode.All);

        Assert.Equal(0, InvokePeekNextIndex(sut));
    }

    [Fact]
    public void PeekNextIndex_ReturnsSameIndex_WhenRepeatOne()
    {
        var sut = CreateSut(out _);
        sut.Queue.Add(CreateTrack("a.mp3"));
        sut.Queue.Add(CreateTrack("b.mp3"));
        SetField(sut, "_currentQueueIndex", 0);
        SetProperty(sut, nameof(PlayerViewModel.RepeatMode), RepeatMode.One);

        Assert.Equal(0, InvokePeekNextIndex(sut));
    }

    [Fact]
    public void PeekNextIndex_WhenShuffling_DrawsAnotherPlayableTrack_AndKeepsIt()
    {
        // Shuffle used to return no next track, so nothing was preloaded and Auto-Mix never mixed.
        var sut = CreateSut(out _);
        sut.Queue.Add(CreateTrack("s-a.mp3"));
        sut.Queue.Add(CreateTrack("s-gone.mp3", exists: false));
        sut.Queue.Add(CreateTrack("s-c.mp3"));
        sut.Queue.Add(CreateTrack("s-d.mp3"));
        SetField(sut, "_currentQueueIndex", 0);
        SetProperty(sut, nameof(PlayerViewModel.IsShuffling), true);

        var first = InvokePeekNextIndex(sut);

        Assert.Contains(first, new int?[] { 2, 3 });
        for (int i = 0; i < 20; i++) Assert.Equal(first, InvokePeekNextIndex(sut)); // the planned pair stays put
        Assert.Empty(GetField<List<PlaylistTrackViewModel>>(sut, "_shuffleHistory")); // peeking doesn't record anything
    }

    [Fact]
    public void PeekNextIndex_WhenShuffling_AvoidsRecentlyPlayedTracks()
    {
        var sut = CreateSut(out _);
        for (int i = 0; i < 4; i++) sut.Queue.Add(CreateTrack($"r-{i}.mp3"));
        SetField(sut, "_currentQueueIndex", 0);
        GetField<List<PlaylistTrackViewModel>>(sut, "_shuffleHistory").AddRange(new[] { sut.Queue[1], sut.Queue[2] });
        SetProperty(sut, nameof(PlayerViewModel.IsShuffling), true);

        Assert.Equal(3, InvokePeekNextIndex(sut));
    }

    [Fact]
    public void WhenTheShufflePickStarts_ItIsRecorded_AndANewPickIsDrawn()
    {
        var sut = CreateSut(out _);
        for (int i = 0; i < 3; i++) sut.Queue.Add(CreateTrack($"c-{i}.mp3"));
        SetField(sut, "_currentQueueIndex", 0);
        SetProperty(sut, nameof(PlayerViewModel.IsShuffling), true);
        var picked = InvokePeekNextIndex(sut)!.Value;

        SetField(sut, "_currentQueueIndex", picked);
        typeof(PlayerViewModel).GetMethod("ConsumeShufflePick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sut, new object[] { picked });

        Assert.Equal(new[] { sut.Queue[picked] }, GetField<List<PlaylistTrackViewModel>>(sut, "_shuffleHistory"));
        var next = InvokePeekNextIndex(sut);
        Assert.NotNull(next);
        Assert.NotEqual(picked, next);
    }

    [Fact]
    public void PeekNextIndex_ShuffleHistoryTracksByReference_WhenQueueIsEdited()
    {
        var sut = CreateSut(out _);
        var t0 = CreateTrack("q-0.mp3");
        var t1 = CreateTrack("q-1.mp3");
        var t2 = CreateTrack("q-2.mp3");
        sut.Queue.Add(t0);
        sut.Queue.Add(t1);
        sut.Queue.Add(t2);
        SetProperty(sut, nameof(PlayerViewModel.IsShuffling), true);

        // Record t1 in shuffle history, then insert a new track at index 0 so t1 shifts to index 2.
        typeof(PlayerViewModel).GetMethod("ConsumeShufflePick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sut, new object[] { 1 });
        var inserted = CreateTrack("q-new.mp3");
        sut.Queue.Insert(0, inserted);
        SetField(sut, "_currentQueueIndex", 0); // playing inserted
        // Only t0 (index 1), t1 (index 2, in history), t2 (index 3) remain; t1 must be skipped over unplayed tracks.
        for (int trial = 0; trial < 20; trial++)
        {
            SetField(sut, "_shuffleUpNext", null);
            var next = InvokePeekNextIndex(sut);
            Assert.NotNull(next);
            Assert.NotSame(t1, sut.Queue[next.Value]);
        }
    }

    [Fact]
    public void SchedulePreloadNext_WhenShuffling_PreloadsTheShufflePick()
    {
        var sut = CreateSut(out var playerService);
        sut.Queue.Add(CreateTrack("p-a.mp3"));
        sut.Queue.Add(CreateTrack("p-b.mp3"));
        SetField(sut, "_currentQueueIndex", 0);
        SetProperty(sut, nameof(PlayerViewModel.IsShuffling), true);

        InvokeSchedulePreloadNext(sut);

        var expected = sut.Queue[1].Model!.ResolvedFilePath;
        playerService.Verify(p => p.PreloadNext(expected, It.IsAny<double?>(), It.IsAny<SLSKDONET.Models.Timeline.TransitionModel?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<string?>()), Times.AtLeastOnce);
    }

    private static T GetField<T>(object instance, string name) =>
        (T)(instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new System.InvalidOperationException($"Field not found: {name}")).GetValue(instance)!;
}

using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>Broken files used to be skipped in silence: the player ran through the queue and just stopped.
/// Now one message says what was skipped, or that nothing could be played.</summary>
public sealed class PlayerUnplayableTrackTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("orbit-unplayable").FullName;
    private readonly Mock<IAudioPlayerService> _audio = new();
    private readonly Mock<INotificationService> _toasts = new();

    public void Dispose() => Directory.Delete(_dir, true);

    private PlayerViewModel Player(params string[] files)
    {
        var sut = (PlayerViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PlayerViewModel));
        Set(sut, "_playerService", _audio.Object);
        Set(sut, "_notificationService", _toasts.Object);
        var queue = new ObservableCollection<PlaylistTrackViewModel>();
        Set(sut, "<Queue>k__BackingField", queue);
        foreach (var name in files)
        {
            var path = Path.Combine(_dir, name + ".wav");
            if (!name.StartsWith("gone")) File.WriteAllText(path, "x");
            queue.Add(new(new PlaylistTrack { Artist = "A", Title = name, Status = TrackStatus.Downloaded, ResolvedFilePath = path }));
        }
        _audio.Setup(a => a.Play(It.Is<string>(p => p.Contains("bad")), It.IsAny<double?>(), It.IsAny<double?>())).Throws(new InvalidDataException("no header"));
        return sut;
    }

    private static void Set(object o, string name, object? value) =>
        o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(o, value);

    private static void PlayAt(PlayerViewModel sut, int index) =>
        typeof(PlayerViewModel).GetMethod("PlayTrackAtIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sut, new object[] { index });

    private void OneToast(string title, string text, NotificationType type)
    {
        _toasts.Verify(t => t.Show(title, It.Is<string>(m => m.Contains(text)), type, It.IsAny<TimeSpan?>(), It.IsAny<string?>()), Times.Once);
        _toasts.VerifyNoOtherCalls();
    }

    [Fact]
    public void BadFilesBeforeAGoodOne_AreNamedInOneWarning_AndTheGoodOnePlays()
    {
        var sut = Player("bad1", "bad2", "good");
        PlayAt(sut, 0);
        Assert.Equal("good", sut.TrackTitle);
        OneToast("Skipped 2 tracks", "bad1 and bad2", NotificationType.Warning);
    }

    [Fact]
    public void NothingPlayable_SaysSoOnce()
    {
        var sut = Player("bad1", "bad2", "bad3");
        PlayAt(sut, 0);
        Assert.False(sut.IsPlaying);
        OneToast("None of these 3 tracks could be played", "bad1 and 2 others", NotificationType.Error);
    }

    [Fact]
    public void MissingFile_SaysTheFileIsGone()
    {
        PlayAt(Player("gone"), 0);
        OneToast("Couldn't play this track", "no longer there", NotificationType.Error);
    }

    [Fact]
    public void AGoodTrack_SaysNothing()
    {
        PlayAt(Player("good"), 0);
        _toasts.VerifyNoOtherCalls();
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Models.Entertainment;
using SLSKDONET.Models.Musical;
using SLSKDONET.Services;
using SLSKDONET.Services.Entertainment;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

public sealed class PlayerViewModelTransportAndMixTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("orbit-transport-mix-tests").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort temp cleanup */ }
    }

    private PlaylistTrackViewModel CreateTrack(
        string hash,
        string key = "8A",
        double bpm = 128,
        double energy = 0.6,
        bool createFile = true)
    {
        var path = Path.Combine(_tempDir, $"{hash}.flac");
        if (createFile) File.WriteAllBytes(path, Array.Empty<byte>());
        return new PlaylistTrackViewModel(new PlaylistTrack
        {
            Id = Guid.NewGuid(),
            TrackUniqueHash = hash,
            Artist = $"Artist {hash}",
            Title = $"Title {hash}",
            MusicalKey = key,
            BPM = bpm,
            Energy = energy,
            CanonicalDuration = 180_000,
            Status = TrackStatus.Downloaded,
            ResolvedFilePath = path,
        });
    }

    private static PlayerViewModel CreateSut(
        out Mock<IAudioPlayerService> playerService,
        out FlowModeService flowService,
        params PlaylistTrackViewModel[] queue)
    {
        playerService = new Mock<IAudioPlayerService>();
        playerService.SetupProperty(p => p.CrossfadeEnabled, false);
        flowService = new FlowModeService(NullLogger<FlowModeService>.Instance);

        var sut = (PlayerViewModel)RuntimeHelpers.GetUninitializedObject(typeof(PlayerViewModel));
        SetField(sut, "_playerService", playerService.Object);
        SetField(sut, "_flowModeService", flowService);
        SetField(sut, "_flowModeState", new FlowModeState());
        SetField(sut, "_flowRecentlyPlayed", new LinkedList<string>());
        SetField(sut, "_shuffleHistory", new List<PlaylistTrackViewModel>());
        SetField(sut, "<Queue>k__BackingField", new ObservableCollection<PlaylistTrackViewModel>());
        SetField(sut, "<NextTrackCommand>k__BackingField",
            new RelayCommand(() => Invoke(sut, "PlayNextTrack"), () => (bool)Invoke(sut, "HasNextTrack")!));
        SetField(sut, "<PreviousTrackCommand>k__BackingField",
            new RelayCommand(() => Invoke(sut, "PlayPreviousTrack"), () => (bool)Invoke(sut, "HasPreviousTrack")!));
        SetField(sut, "<MixNowCommand>k__BackingField",
            new RelayCommand(() => Invoke(sut, "ExecuteMixNow"), () => sut.CanMixNow));

        foreach (var track in queue) sut.Queue.Add(track);
        return sut;
    }

    [Fact]
    public void TransportCommands_RaiseCanExecuteChanged_AsQueueIndexRepeatShuffleAndPositionChange()
    {
        var t0 = CreateTrack("t0");
        var t1 = CreateTrack("t1");
        var sut = CreateSut(out _, out _, t0, t1);

        int nextRaised = 0;
        int prevRaised = 0;
        sut.NextTrackCommand.CanExecuteChanged += (_, _) => nextRaised++;
        sut.PreviousTrackCommand.CanExecuteChanged += (_, _) => prevRaised++;

        // At index 0 with Position 0 and Repeat Off: Next enabled, Previous disabled.
        sut.CurrentQueueIndex = 0;
        sut.CurrentTrack = t0;
        Assert.True(sut.NextTrackCommand.CanExecute(null));
        Assert.False(sut.PreviousTrackCommand.CanExecute(null));
        Assert.True(nextRaised > 0);
        Assert.True(prevRaised > 0);

        // Moving past 5% on track 0 enables Previous (to restart the current track).
        int prevBeforeSeek = prevRaised;
        sut.Position = 0.10f;
        Assert.True(sut.PreviousTrackCommand.CanExecute(null));
        Assert.True(prevRaised > prevBeforeSeek);

        // At last index with Position 0 and Repeat Off: Next disabled, Previous enabled.
        sut.Position = 0f;
        sut.CurrentQueueIndex = 1;
        sut.CurrentTrack = t1;
        Assert.False(sut.NextTrackCommand.CanExecute(null));
        Assert.True(sut.PreviousTrackCommand.CanExecute(null));

        // Enabling shuffle on last index re-enables Next when queue has >1 track.
        sut.IsShuffling = true;
        Assert.True(sut.NextTrackCommand.CanExecute(null));

        // Disabling shuffle and enabling Repeat All keeps Next enabled.
        sut.IsShuffling = false;
        sut.RepeatMode = RepeatMode.All;
        Assert.True(sut.NextTrackCommand.CanExecute(null));
    }

    [Fact]
    public void StopAndLoadTrackCore_ClearActiveCrossfadeUiState()
    {
        var t0 = CreateTrack("stop0");
        var sut = CreateSut(out _, out _, t0);

        sut.IsCrossfading = true;
        sut.CrossfadeProgressPercent = 42.0;
        sut.ActiveCrossfadePresetName = "Rolling";

        Invoke(sut, "Stop");
        Assert.False(sut.IsCrossfading);
        Assert.Equal(0.0, sut.CrossfadeProgressPercent);
        Assert.Null(sut.ActiveCrossfadePresetName);

        sut.IsCrossfading = true;
        sut.CrossfadeProgressPercent = 75.0;
        sut.ActiveCrossfadePresetName = "Wave";

        Invoke(sut, "LoadTrackCore", t0.Model!.ResolvedFilePath, "T0", "A0", false, null, null);
        Assert.False(sut.IsCrossfading);
        Assert.Equal(0.0, sut.CrossfadeProgressPercent);
        Assert.Null(sut.ActiveCrossfadePresetName);
    }

    [Fact]
    public void UpNextLists_FollowSmartOrderWhenActive_AndRevertToQueueOrderWhenOff()
    {
        var current = CreateTrack("curr", "8A", 128, 0.50);
        var poor = CreateTrack("poor", "2A", 174, 0.95);
        var best = CreateTrack("best", "8A", 128, 0.52);

        var sut = CreateSut(out _, out var flow, current, poor, best);
        sut.CurrentQueueIndex = 0;
        sut.CurrentTrack = current;

        // Smart order off: linear queue order.
        Assert.Equal(new[] { poor, best }, sut.UpNextQueue);
        Assert.Equal(new[] { poor, best }, sut.UpNextPreview);

        // Smart order on: UpNext follows planned FlowPath.
        flow.Activate();
        SetField(sut, "_isFlowMode", true);
        sut.PlanFlowPath();

        Assert.Equal(best, sut.UpNextQueue[0]);
        Assert.Equal(best, sut.UpNextPreview[0]);

        // Smart order off again: back to linear queue order.
        flow.Deactivate();
        SetField(sut, "_isFlowMode", false);
        SetField(sut, "_flowModeState", flow.State);
        Assert.Equal(new[] { poor, best }, sut.UpNextQueue);
    }

    [Fact]
    public void ChangingFlowPresetOrEnergyNudge_RePreloadsNextDeck()
    {
        var current = CreateTrack("fp-curr", "8A", 128, 0.50);
        var keyed = CreateTrack("fp-keyed", "9A", 128, 0.95);
        var steady = CreateTrack("fp-steady", "4A", 200, 0.50);

        var sut = CreateSut(out var playerService, out var flow, current, keyed, steady);
        flow.Activate();
        SetField(sut, "_isFlowMode", true);
        sut.CurrentQueueIndex = 0;
        sut.CurrentTrack = current;
        sut.PlanFlowPath();

        sut.SelectedFlowPreset = FlowPresetOption.For(VibePreset.ClubBanger);
        playerService.Verify(p => p.PreloadNext(
            steady.Model!.ResolvedFilePath,
            It.IsAny<double?>(),
            It.IsAny<SLSKDONET.Models.Timeline.TransitionModel?>(),
            It.IsAny<double?>(),
            It.IsAny<double?>(),
            It.IsAny<double?>(),
            It.IsAny<string?>()), Times.Once);

        playerService.Invocations.Clear();
        sut.FlowEnergyNudgePercent = 50;
        playerService.Verify(p => p.PreloadNext(
            It.IsAny<string>(),
            It.IsAny<double?>(),
            It.IsAny<SLSKDONET.Models.Timeline.TransitionModel?>(),
            It.IsAny<double?>(),
            It.IsAny<double?>(),
            It.IsAny<double?>(),
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public void MixNowCommand_OnlyExecutesWhenCanMixNowIsTrue()
    {
        var t0 = CreateTrack("mn0");
        var t1 = CreateTrack("mn1");
        var sut = CreateSut(out var playerService, out _, t0, t1);
        playerService.Setup(p => p.TriggerMixNow(null)).Returns(true);

        // Mix off / not playing / nothing preloaded -> disabled.
        Assert.False(sut.CanMixNow);
        Assert.False(sut.MixNowCommand.CanExecute(null));

        sut.IsCrossfadeEnabled = true;
        sut.IsPlaying = true;
        SetField(sut, "_preloadedQueueIndex", 1);
        Invoke(sut, "RefreshTransportCanExecute");

        Assert.True(sut.CanMixNow);
        Assert.True(sut.MixNowCommand.CanExecute(null));
        sut.MixNowCommand.Execute(null);
        playerService.Verify(p => p.TriggerMixNow(null), Times.Once);

        // Already crossfading -> disabled again.
        sut.IsCrossfading = true;
        Assert.False(sut.CanMixNow);
        Assert.False(sut.MixNowCommand.CanExecute(null));
    }

    [Fact]
    public void UpcomingTransitionLabels_RespectMixSessionState()
    {
        var t0 = CreateTrack("lbl0");
        var sut = CreateSut(out _, out _, t0);

        sut.UpcomingTransitionPresetName = "Rolling";
        Assert.False(sut.ShowUpcomingTransitionLabel);
        Assert.Equal("Off (gapless)", sut.UpcomingMixSummary);

        sut.ApplySessionMixMode(true);
        Assert.True(sut.ShowUpcomingTransitionLabel);
        Assert.Equal("Rolling", sut.UpcomingMixSummary);

        sut.IsCrossfading = true;
        Assert.False(sut.ShowUpcomingTransitionLabel);
    }

    [Fact]
    public void TurningMixOff_ClearsPendingTransitionOnPreloadedDeck_AndKeepsSessionGapless()
    {
        var t0 = CreateTrack("gap0");
        var t1 = CreateTrack("gap1");
        var sut = CreateSut(out var playerService, out _, t0, t1);
        SetField(sut, "_preloadedQueueIndex", 1);

        sut.ApplySessionMixMode(true);
        Assert.True(sut.IsMixSessionActive);

        playerService.Invocations.Clear();
        sut.IsCrossfadeEnabled = false;
        Assert.False(sut.IsMixSessionActive);
        playerService.Verify(p => p.SetPendingTransitionForNext(
            t1.Model!.ResolvedFilePath, null, null, null, null, null, null), Times.Once);

        playerService.Invocations.Clear();
        sut.ApplySessionMixMode(false);
        Assert.False(sut.IsMixSessionActive);
        playerService.Verify(p => p.SetPendingTransitionForNext(
            t1.Model!.ResolvedFilePath, null, null, null, null, null, null), Times.Once);
    }

    /// <summary>
    /// Previous during a mix undoes it (the outgoing track goes back before the mix-out point). A
    /// second Previous right after that goes to the track before. Before this, it restarted the
    /// outgoing track from 0:00, which is what the user asked never to happen in a mix.
    /// </summary>
    [Fact]
    public void PreviousAgain_RightAfterUndoingAMix_GoesToTheTrackBefore_NotTo0_00()
    {
        var t0 = CreateTrack("pv0");
        var t1 = CreateTrack("pv1");
        var sut = CreateSut(out var playerService, out _, t0, t1);
        sut.CurrentQueueIndex = 1;
        sut.Position = 0.5f;
        playerService.Setup(p => p.ScheduledMixStartSeconds).Returns(100.0);
        playerService.Setup(p => p.ScheduledMixDurationSeconds).Returns(22.0);
        playerService.Setup(p => p.AbortMix(It.IsAny<double>())).Returns(true);

        sut.IsCrossfading = true;
        sut.PreviousTrackCommand.Execute(null);

        playerService.Verify(p => p.AbortMix(It.Is<double>(s => s < 100.0)), Times.Once);
        Assert.False(sut.IsCrossfading);

        try { sut.PreviousTrackCommand.Execute(null); }
        catch (Exception) { /* loading the track before needs the full player; only the choice is under test */ }

        playerService.VerifySet(p => p.Position = 0f, Times.Never());
        Assert.Equal(0, sut.CurrentQueueIndex);
    }

    [Fact]
    public void Previous_WithoutAMixJustUndone_StillRestartsTheTrack()
    {
        var t0 = CreateTrack("pr0");
        var t1 = CreateTrack("pr1");
        var sut = CreateSut(out var playerService, out _, t0, t1);
        sut.CurrentQueueIndex = 1;
        sut.Position = 0.5f;

        sut.PreviousTrackCommand.Execute(null);

        playerService.VerifySet(p => p.Position = 0f, Times.Once());
        Assert.Equal(1, sut.CurrentQueueIndex);
    }

    /// <summary>An engine whose Pause() toggles, like the real one.</summary>
    private static PlayerViewModel CreatePlaying(out Mock<IAudioPlayerService> engine, params PlaylistTrackViewModel[] queue)
    {
        var sut = CreateSut(out var mock, out _, queue);
        bool playing = true;
        mock.Setup(p => p.IsPlaying).Returns(() => playing);
        mock.Setup(p => p.Pause()).Callback(() => playing = !playing);
        mock.Setup(p => p.LoadedFilePath).Returns(queue[0].Model!.ResolvedFilePath);
        mock.Setup(p => p.Length).Returns(200_000);
        sut.CurrentQueueIndex = 0;
        sut.CurrentTrack = queue[0];
        sut.LengthMs = 200_000;
        sut.IsPlaying = true;
        engine = mock;
        return sut;
    }

    [Fact]
    public void ClickingInCueForge_PausesTheMix_AndNeverStartsIt()
    {
        var sut = CreatePlaying(out var engine, CreateTrack("cf0"), CreateTrack("cf1"));

        for (int click = 0; click < 3; click++)
        {
            sut.SuspendMixForCueEditing();
            Assert.False(engine.Object.IsPlaying);
            Assert.False(sut.IsPlaying);
        }
    }

    [Fact]
    public void InterruptedDuringAMix_ResumesBeforeThatMix()
    {
        var sut = CreatePlaying(out var engine, CreateTrack("im0"), CreateTrack("im1"));
        engine.Setup(p => p.ScheduledMixStartSeconds).Returns(100.0);
        engine.Setup(p => p.ScheduledMixDurationSeconds).Returns(40.0);
        sut.Position = 0.6f; // 2:00, halfway the mix
        sut.IsCrossfading = true;

        sut.MarkInterrupted();
        sut.SuspendMixForCueEditing();
        sut.MarkInterrupted(); // a second click doesn't move the return point

        var point = (PlaybackResumePoint)GetField(sut, "_resumePoint")!;
        Assert.True(point.WasPlaying);
        Assert.InRange(point.Fraction * 200, 60, 100 - PlayerViewModel.PreviousLeadInBars * 240.0 / 128 + 0.01);
    }

    [Theory]
    [InlineData(0.6, true)]   // resumed at 2:00, the edited mix starts at 1:40: go back
    [InlineData(0.4, false)]  // resumed at 1:20: the mix is still ahead
    public void AMixMovedBeforeTheResumePoint_IsPlayedFromItsStart(double resumedAt, bool goesBack)
    {
        var sut = CreatePlaying(out var engine, CreateTrack("mv0"), CreateTrack("mv1"));
        SetField(sut, "_resumedAtFraction", resumedAt);

        Invoke(sut, "GoBackBeforeMixAfterResume", 100.0, 40.0);
        engine.VerifySet(p => p.Position = It.Is<float>(f => f * 200 < 100), goesBack ? Times.Once() : Times.Never());

        Invoke(sut, "GoBackBeforeMixAfterResume", 100.0, 40.0); // only once per resume
        engine.VerifySet(p => p.Position = It.IsAny<float>(), goesBack ? Times.Once() : Times.Never());
    }

    [Fact]
    public void WhileCueForgeHasThePlayer_TheNextTrackIsNotArmed()
    {
        var sut = CreatePlaying(out var engine, CreateTrack("na0"), CreateTrack("na1"));
        sut.MarkInterrupted();
        Invoke(sut, "SchedulePreloadNext");
        engine.Verify(p => p.PreloadNext(It.IsAny<string>(), It.IsAny<double?>()), Times.Never());

        sut.ClearResumePoint();
        Invoke(sut, "SchedulePreloadNext");
        engine.Verify(p => p.PreloadNext(It.IsAny<string>(), It.IsAny<double?>()), Times.Once());
    }

    [Fact]
    public void TheResumeButton_Plays_AlsoWhenThePlaylistWasPaused()
    {
        var sut = CreatePlaying(out var engine, CreateTrack("rb0"));
        sut.SuspendMixForCueEditing();
        SetField(sut, "_resumePoint", new PlaybackResumePoint("C:/music/other.mp3", "Other", "Someone", 0.5, WasPlaying: false, null));

        sut.ResumeInterruptedCommand.Execute(null);

        Assert.True(engine.Object.IsPlaying);
        Assert.False(sut.HasResumePoint);
    }

    private static object? GetField(object instance, string name) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);

    private static void SetField(object instance, string name, object? value)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field not found: {name}");
        field.SetValue(instance, value);
    }

    private static object? Invoke(object instance, string name, params object?[] args)
    {
        var method = instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Method not found: {name}");
        return method.Invoke(instance, args);
    }
}

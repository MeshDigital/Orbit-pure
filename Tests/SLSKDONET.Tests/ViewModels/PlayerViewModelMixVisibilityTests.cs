using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services;
using SLSKDONET.Services.Repositories;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Covers the Mix-transition visibility PlayerViewModel gained this session: previously
/// AudioPlayerService computed crossfade/preset state entirely internally with nothing bindable
/// exposing it, and the player's own Queue (a separate set of PlaylistTrackViewModel instances
/// from the Library track list) never had ShowMixTransitionBadge/TransitionPresetLabel populated
/// at all — "what/how is playing" had no visibility during a Mix playlist session.
/// </summary>
public class PlayerViewModelMixVisibilityTests
{
    private static PlayerViewModel CreateSut(out Mock<IAudioPlayerService> playerService, out Mock<ITransitionRepository> transitionRepository)
    {
        var sut = (PlayerViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PlayerViewModel));

        playerService = new Mock<IAudioPlayerService>();
        transitionRepository = new Mock<ITransitionRepository>();
        SetField(sut, "_playerService", playerService.Object);
        SetField(sut, "_transitionRepository", transitionRepository.Object);
        SetField(sut, "<Queue>k__BackingField", new System.Collections.ObjectModel.ObservableCollection<PlaylistTrackViewModel>());

        return sut;
    }

    private static PlaylistTrackViewModel CreateTrack(Guid playlistId, string? filePath = null)
        => new(new PlaylistTrack
        {
            Id = Guid.NewGuid(),
            PlaylistId = playlistId,
            Artist = "Artist",
            Title = "Title",
            Status = TrackStatus.Downloaded,
            ResolvedFilePath = filePath!,
        });

    private static void SetField(object instance, string name, object? value)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field not found: {name}");
        field.SetValue(instance, value);
    }

    private static void SetProperty(object instance, string name, object? value)
    {
        var property = instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException($"Property not found: {name}");
        property.SetValue(instance, value);
    }

    private static Task InvokeUpdateQueueTransitionBadgesAsync(PlayerViewModel sut)
    {
        var method = typeof(PlayerViewModel).GetMethod("UpdateQueueTransitionBadgesAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("UpdateQueueTransitionBadgesAsync not found");
        return (Task)method.Invoke(sut, null)!;
    }

    private static void InvokeSchedulePreloadNext(PlayerViewModel sut)
    {
        var method = typeof(PlayerViewModel).GetMethod("SchedulePreloadNext", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(sut, null);
    }

    private static void Invoke(PlayerViewModel sut, string method) =>
        typeof(PlayerViewModel).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sut, null);

    /// <summary>UI uplift U3a: the player's mix timeline follows the engine's armed mix, counts down to it,
    /// runs on the engine's own progress (minus the Bluetooth delay) and goes away with it.</summary>
    [Fact]
    public void LiveMix_FollowsTheEngine_FromCountdownThroughTheMixToNothing()
    {
        var sut = CreateSut(out var engine, out _);
        var track = CreateTrack(Guid.NewGuid());
        track.Model.TrackUniqueHash = "a";
        SetField(sut, "_currentTrack", track);
        SetField(sut, "_mixOutgoingStructure", ((string?)"a", new SLSKDONET.Engine.Transitions.TrackStructure { Drop2 = 216 }));
        SetField(sut, "_mixIncomingStructure", ((string?)"other file", new SLSKDONET.Engine.Transitions.TrackStructure { Drop1 = 30 }));
        engine.SetupGet(p => p.OutputDelaySeconds).Returns(0.2);
        engine.SetupGet(p => p.LiveMix).Returns(new SLSKDONET.Services.Audio.LiveMixPlan
        {
            IncomingFilePath = "b", OutgoingStartSeconds = 200, IncomingStartSeconds = 30, DurationSeconds = 32,
            OutgoingSpeed = 1, IncomingSpeed = 1, OutgoingDuration = 400, IncomingDuration = 300, BeatSeconds = 0.5,
            Shape = new SLSKDONET.Services.Audio.MixShape(new[] { 1f, 0f }, new[] { 0f, 1f }, Array.Empty<SLSKDONET.Services.Audio.MixHandover>()),
        });
        SetField(sut, "_position", 0.45f);

        Invoke(sut, "RefreshLiveMix");

        Assert.Equal(200, sut.LiveMix!.SourceTrigger);
        var marker = Assert.Single(sut.LiveMix.Markers); // the other file's drop is not this mix's
        Assert.Equal("Drop out", marker.Label);
        Assert.Equal(16, marker.Seconds, 6);
        Assert.Equal(-20, sut.LiveMixPositionSeconds!.Value, 3);

        engine.SetupGet(p => p.IsCrossfading).Returns(true);
        engine.SetupGet(p => p.CrossfadeProgress).Returns(0.5);
        Invoke(sut, "UpdateLiveMixPosition");
        Assert.Equal(15.8, sut.LiveMixPositionSeconds!.Value, 6);

        engine.SetupGet(p => p.LiveMix).Returns((SLSKDONET.Services.Audio.LiveMixPlan?)null);
        Invoke(sut, "RefreshLiveMix");
        Assert.Null(sut.LiveMix);
        Assert.Null(sut.LiveMixPositionSeconds);
    }

    /// <summary>UI uplift U3b: the deck opens 8 bars ahead, counts bars, hands over title and colour at the
    /// bass swap, and goes back when the mix is called off.</summary>
    [Fact]
    public void Deck_OpensBeforeTheMix_HandsOverAtTheBassSwap_AndClosesWhenCancelled()
    {
        var playlist = Guid.NewGuid();
        var sut = CreateSut(out var engine, out _);
        var next = CreateTrack(playlist);
        sut.Queue.Add(CreateTrack(playlist));
        sut.Queue.Add(next);
        SetField(sut, "_currentTrack", sut.Queue[0]);
        SetField(sut, "_preloadedQueueIndex", (int?)1);
        engine.SetupGet(p => p.LiveMix).Returns(new SLSKDONET.Services.Audio.LiveMixPlan
        {
            IncomingFilePath = "b", PresetName = "Drop Handover", OutgoingStartSeconds = 200, DurationSeconds = 32,
            OutgoingSpeed = 1, IncomingSpeed = 1, OutgoingDuration = 400, IncomingDuration = 300, BeatSeconds = 0.5,
            Shape = new SLSKDONET.Services.Audio.MixShape(new[] { 1f, 0f }, new[] { 0f, 1f },
                new[] { new SLSKDONET.Services.Audio.MixHandover(0.75, "Bass swap") }),
        });

        SetField(sut, "_position", 0.45f); // 20 s = 10 bars ahead
        Invoke(sut, "RefreshLiveMix");
        Assert.False(sut.IsDeckMixOpen);

        SetField(sut, "_position", 0.47f); // 12 s = 6 bars ahead
        Invoke(sut, "UpdateLiveMixPosition");
        Assert.True(sut.IsDeckMixOpen);
        Assert.Same(next, sut.DeckNextTrack);
        Assert.True(sut.CanEditDeckMix);
        Assert.Equal("Drop Handover, 16 bars", sut.DeckMixTitle);
        Assert.Equal("starts in 6 bars · 120.0 BPM", sut.DeckMixStatus);
        Assert.False(sut.IsDeckOnIncomingTrack);

        engine.SetupGet(p => p.IsCrossfading).Returns(true);
        engine.SetupGet(p => p.CrossfadeProgress).Returns(0.25);
        Invoke(sut, "UpdateLiveMixPosition");
        Assert.Equal("bar 5 of 16 · Bass swap in 8 bars · 120.0 BPM", sut.DeckMixStatus);
        Assert.Equal(0.25, sut.DeckIncomingLevel, 6);
        Assert.False(sut.IsDeckOnIncomingTrack);

        engine.SetupGet(p => p.CrossfadeProgress).Returns(0.8);
        Invoke(sut, "UpdateLiveMixPosition");
        Assert.True(sut.IsDeckOnIncomingTrack);
        Assert.Equal("bar 13 of 16 · 120.0 BPM", sut.DeckMixStatus);
        Assert.False(sut.ShowDeckNext);

        engine.SetupGet(p => p.LiveMix).Returns((SLSKDONET.Services.Audio.LiveMixPlan?)null);
        Invoke(sut, "RefreshLiveMix");
        Assert.False(sut.IsDeckOnIncomingTrack);
        Assert.False(sut.IsDeckMixOpen);
        Assert.Equal(1, sut.DeckOutgoingLevel);
    }

    [Fact]
    public void DeckTakeover_WithoutASwap_IsWhereTheIncomingTrackGetsLouder()
    {
        var fade = new TransitionOverlayModel { WindowSeconds = 32, OutgoingGain = new[] { 1f, 0f }, IncomingGain = new[] { 0f, 1f } };
        Assert.InRange(fade.TakeoverSeconds, 16, 16.6);
        var cut = fade with { Markers = new[] { new OverlayMarker(4, "Cut"), new OverlayMarker(20, "Drop in") } };
        Assert.Equal(4, cut.TakeoverSeconds);
    }

    [Fact]
    public void DeckDrawing_ScalesTheTimeline_AndPlacesTheGhostWhereTheMixStarts()
    {
        var model = new TransitionOverlayModel { ProjectBpm = 120, WindowSeconds = 32, PreSeconds = 40, PostSeconds = 40, SourceTrigger = 200, OutgoingDuration = 400 };
        // 24 bars of 2 s = 48 s of the 112 s timeline fill the view.
        Assert.Equal(600 * 112 / 48.0, SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl.TimelineWidth(model, 600, 24), 6);
        Assert.Equal(600, SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl.TimelineWidth(model, 600, 0));
        Assert.Equal(0.5, SLSKDONET.Views.Avalonia.Controls.MixGhost.StartShare(model));
        Assert.Null(SLSKDONET.Views.Avalonia.Controls.MixGhost.StartShare(model with { OutgoingDuration = 0 }));
        Assert.Null(SLSKDONET.Views.Avalonia.Controls.MixGhost.StartShare(null));
    }

    [Fact]
    public void ArtTint_TakesTheVividColour_AndLeavesGreyCoversNeutral()
    {
        // Three near-black pixels and one red one (BGRA).
        byte[] cover = { 5, 5, 5, 255, 8, 8, 8, 255, 5, 5, 5, 255, 20, 30, 220, 255 };
        var color = SLSKDONET.Views.Avalonia.Controls.ArtTint.Dominant(cover, rgba: false)!.Value;
        Assert.Equal((220, 30, 20), (color.R, color.G, color.B));
        Assert.Equal(20, SLSKDONET.Views.Avalonia.Controls.ArtTint.Dominant(cover, rgba: true)!.Value.R);
        Assert.Null(SLSKDONET.Views.Avalonia.Controls.ArtTint.Dominant(new byte[] { 90, 92, 91, 255, 200, 200, 203, 255 }, rgba: false));
    }

    /// <summary>Live report: during a mix the incoming track had no waveform anywhere; the outgoing
    /// one stayed on screen until it had played out. The incoming lane shows the preloaded track
    /// with its own playhead while the crossfade runs, and goes when it ends.</summary>
    [Fact]
    public void CrossfadeStart_ShowsTheIncomingTrackAndItsPosition_CrossfadeEnd_HidesIt()
    {
        var playlistId = Guid.NewGuid();
        var sut = CreateSut(out var playerService, out _);
        var current = CreateTrack(playlistId);
        var incoming = new PlaylistTrackViewModel(new PlaylistTrack
        {
            Id = Guid.NewGuid(), PlaylistId = playlistId, Artist = "ShockOne", Title = "Ready To Go",
            Status = TrackStatus.Downloaded,
        });
        sut.Queue.Add(current);
        sut.Queue.Add(incoming);
        SetField(sut, "_currentQueueIndex", 0);
        SetField(sut, "_currentTrack", current);
        SetField(sut, "_preloadedQueueIndex", 1);
        playerService.SetupGet(p => p.IncomingPosition).Returns(0.12f);

        Assert.False(sut.IsIncomingTrackVisible);

        sut.IsCrossfading = true;
        typeof(PlayerViewModel).GetMethod("BeginIncomingTrackDisplay", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sut, null);

        Assert.Same(incoming, sut.IncomingTrack);
        Assert.Same(current, sut.CurrentTrack); // the engine keeps the outgoing track current until the mix ends
        Assert.True(sut.IsIncomingTrackVisible);
        Assert.Equal(0.12f, sut.IncomingPosition);
        Assert.Equal("Mixing in: ShockOne – Ready To Go", sut.IncomingTrackCaption);

        typeof(PlayerViewModel).GetMethod("ClearActiveCrossfadeUiState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sut, null);

        Assert.Null(sut.IncomingTrack);
        Assert.False(sut.IsIncomingTrackVisible);
        Assert.Equal(0f, sut.IncomingPosition);
    }

    [Fact]
    public async Task UpdateQueueTransitionBadgesAsync_ShowsBadgeOnEveryNonLastTrack_AndClearsOnLast()
    {
        var playlistId = Guid.NewGuid();
        var sut = CreateSut(out _, out var transitionRepository);
        var t1 = CreateTrack(playlistId);
        var t2 = CreateTrack(playlistId);
        var t3 = CreateTrack(playlistId);
        sut.Queue.Add(t1);
        sut.Queue.Add(t2);
        sut.Queue.Add(t3);

        transitionRepository.Setup(r => r.GetTransitionsForPlaylistAsync(playlistId))
            .ReturnsAsync(new List<PlaylistTrackTransition>());

        await InvokeUpdateQueueTransitionBadgesAsync(sut);

        Assert.True(t1.ShowMixTransitionBadge);
        Assert.Equal(t2.Id, t1.NextPlaylistTrackId);
        Assert.Equal("Auto · phrase-aligned", t1.TransitionPresetLabel);

        Assert.True(t2.ShowMixTransitionBadge);
        Assert.Equal(t3.Id, t2.NextPlaylistTrackId);

        Assert.False(t3.ShowMixTransitionBadge, "Last track in the queue has nothing to transition into.");
        Assert.Null(t3.NextPlaylistTrackId);
    }

    [Fact]
    public async Task UpdateQueueTransitionBadgesAsync_UsesSavedPresetName_WhenTransitionExists()
    {
        var playlistId = Guid.NewGuid();
        var sut = CreateSut(out _, out var transitionRepository);
        var t1 = CreateTrack(playlistId);
        var t2 = CreateTrack(playlistId);
        sut.Queue.Add(t1);
        sut.Queue.Add(t2);

        transitionRepository.Setup(r => r.GetTransitionsForPlaylistAsync(playlistId))
            .ReturnsAsync(new List<PlaylistTrackTransition>
            {
                new() { OutgoingPlaylistTrackId = t1.Id, IncomingPlaylistTrackId = t2.Id, PresetName = "Wave" }
            });

        await InvokeUpdateQueueTransitionBadgesAsync(sut);

        Assert.Equal("Yours · wave", t1.TransitionPresetLabel);
    }

    [Fact]
    public async Task SchedulePreloadNext_SetsUpcomingTransitionPresetName_WhenSavedTransitionExists()
    {
        var playlistId = Guid.NewGuid();
        var tempFile = System.IO.Path.GetTempFileName();
        try
        {
            var sut = CreateSut(out _, out var transitionRepository);
            var current = CreateTrack(playlistId, filePath: null);
            var next = CreateTrack(playlistId, filePath: tempFile);
            sut.Queue.Add(current);
            sut.Queue.Add(next);
            SetField(sut, "_currentQueueIndex", 0);
            SetField(sut, "_currentTrack", current);

            var saved = new PlaylistTrackTransition
            {
                OutgoingPlaylistTrackId = current.Id,
                IncomingPlaylistTrackId = next.Id,
                PresetName = "Melt",
            };
            transitionRepository.Setup(r => r.GetTransitionAsync(current.Id, next.Id)).ReturnsAsync(saved);

            InvokeSchedulePreloadNext(sut);
            // SchedulePreloadNext's saved-transition lookup (AttachSavedTransitionAsync) is a
            // fire-and-forget async call — give it a beat to complete against the fully in-memory
            // mock, matching the established pattern used elsewhere for fire-and-forget setters.
            // (SetPendingTransitionForNext itself is invoked via Dispatcher.UIThread.Post inside
            // that method and so isn't directly observable from a headless test host — this
            // asserts the half of the flow that is: UpcomingTransitionPresetName, which is set
            // synchronously in the same continuation specifically so it CAN be tested this way.)
            await Task.Delay(50);

            Assert.Equal("Melt", sut.UpcomingTransitionPresetName);
        }
        finally
        {
            System.IO.File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task TheNudgeButtons_MoveTheMix_AndKeepTheResultForThatPair()
    {
        var sut = CreateSut(out var player, out _);
        var store = new Mock<SLSKDONET.Services.Transitions.IMixNudgeStore>();
        var saved = new TaskCompletionSource<bool>();
        store.Setup(s => s.SaveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SLSKDONET.Services.Audio.MixNudge?>())).Returns(saved.Task);
        SetField(sut, "_mixNudges", store.Object);
        PlaylistTrackViewModel current = CreateTrack(Guid.NewGuid(), "a.wav"), next = CreateTrack(Guid.NewGuid(), "b.wav");
        (current.Model.TrackUniqueHash, next.Model.TrackUniqueHash) = ("out", "in");
        sut.Queue.Add(current);
        sut.Queue.Add(next);
        SetField(sut, "_currentTrack", current);

        Assert.False(sut.CanNudge);
        sut.NudgeNextForwardCommand.Execute(null); // no mix: nothing happens, nothing is saved

        var mix = new SLSKDONET.Services.Audio.LiveMixPlan { IncomingFilePath = "b.wav", Planned = (180, 12), Shape = null! };
        player.SetupGet(p => p.LiveMix).Returns(() => mix);
        player.Setup(p => p.NudgeMix(It.IsAny<double>())).Returns((double ms) => { mix = mix with { NudgeMilliseconds = mix.NudgeMilliseconds + ms }; return true; });
        Assert.True(sut.CanNudge);
        Assert.False(sut.HasNudge);
        for (int i = 0; i < 3; i++) sut.NudgeNextForwardCommand.Execute(null);
        Assert.Equal("+30 ms", sut.NudgeText);
        saved.SetResult(true);
        await Task.Delay(50);

        // The first press was being saved; of the two after it only the last counts.
        store.Verify(s => s.SaveAsync("out", "in", new SLSKDONET.Services.Audio.MixNudge(10, 180, 12)), Times.Once);
        store.Verify(s => s.SaveAsync("out", "in", new SLSKDONET.Services.Audio.MixNudge(30, 180, 12)), Times.Once);
        store.VerifyNoOtherCalls();

        sut.NudgeNextBackCommand.Execute(null);
        Assert.Equal("+20 ms", sut.NudgeText);
        sut.ResetNudgeCommand.Execute(null);
        Assert.Equal("0 ms", sut.NudgeText);
        await Task.Delay(50);
        store.Verify(s => s.SaveAsync("out", "in", new SLSKDONET.Services.Audio.MixNudge(0, 180, 12)), Times.Once);
    }

    [Fact]
    public void SchedulePreloadNext_ClearsUpcomingTransitionPresetName_Immediately()
    {
        // Regression guard: stale "via <preset>" visibility from whatever pair was previously
        // up next must not linger on screen while the new pair's saved-transition lookup (an
        // async DB round-trip) is still in flight.
        var sut = CreateSut(out _, out _);
        SetProperty(sut, nameof(PlayerViewModel.UpcomingTransitionPresetName), "Wave");

        InvokeSchedulePreloadNext(sut);

        Assert.Null(sut.UpcomingTransitionPresetName);
    }
}

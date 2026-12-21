using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Repositories;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>The transition editor's overlay view: alignment and tempo-correction maths, the blend
/// window for each Length, live recompute when the mix points / length / preset change, and the
/// drag-to-shift-B result (snapped, undoable).</summary>
public class TransitionOverlayTests
{
    private static TransitionOverlayModel Model(double outBpm = 174, double inBpm = 170, double source = 200, double target = 16,
        double window = 30, double context = 10, double inDownbeat = 0) =>
        TransitionOverlayModel.Build(outBpm, inBpm, source, target, window, context, 300, 300, inDownbeat, null, null, null);

    [Fact]
    public void Alignment_BothMixPointsMeetAtZero_AndBIsTempoCorrectedToTheProjectBpm()
    {
        var m = Model();

        Assert.Equal(174, m.ProjectBpm);                         // A sets the tempo
        Assert.Equal(1.0, m.OutgoingRate, 9);
        Assert.Equal(174.0 / 170.0, m.IncomingRate, 9);          // B plays 2.35 % faster

        Assert.Equal(200, m.OutgoingTrackTime(0), 9);            // mix-out point at shared 0…
        Assert.Equal(16, m.IncomingTrackTime(0), 9);             // …is where B comes in
        Assert.Equal(16 + 10 * 174.0 / 170.0, m.IncomingTrackTime(10), 9);
        Assert.Equal(190, m.OutgoingTrackTime(-10), 9);

        Assert.True(m.OutgoingSoundsAt(-10) && m.OutgoingSoundsAt(30));
        Assert.False(m.OutgoingSoundsAt(31));                    // A is gone after the window
        Assert.False(m.IncomingSoundsAt(-1));                    // B isn't in before the mix-out
        Assert.Equal((0.0, 30.0), m.Overlap);
        Assert.Equal(-10, m.StartTime, 9);
        Assert.Equal(40, m.EndTime, 9);
    }

    [Fact]
    public void GainOutsideTheWindow_IsFullForTheTrackThatPlays()
    {
        var m = TransitionOverlayModel.Build(128, 128, 100, 0, 30, 8, 300, 300, 0,
            new float[] { 1f, 0.5f, 0f }, new float[] { 0f, 0.5f, 1f }, null);
        Assert.Equal(1, m.OutgoingGainAt(-1), 6);
        Assert.Equal(0, m.OutgoingGainAt(31), 6);
        Assert.Equal(0.5, m.OutgoingGainAt(15), 6);
        Assert.Equal(0, m.IncomingGainAt(-1), 6);
        Assert.Equal(1, m.IncomingGainAt(31), 6);
        Assert.Equal(0.75, m.IncomingGainAt(22.5), 6);
    }

    [Fact]
    public void BarLabels_CountTheBlendFromOne()
    {
        Assert.Equal(1, TransitionOverlayModel.BarLabel(0));
        Assert.Equal(16, TransitionOverlayModel.BarLabel(15));
        Assert.Equal(-1, TransitionOverlayModel.BarLabel(-1));
    }

    [Theory]
    [InlineData(16, 0.03, 0.0)]
    [InlineData(16, 0.04, 0.0625)]
    [InlineData(16, 0.5, 0.5)]
    [InlineData(16, 0.55, 0.5625)]
    [InlineData(16, 1.2, 1.0)]
    [InlineData(16, -0.2, 0.0)]
    [InlineData(8, 0.19, 0.25)]
    public void SnapFaderShare_SnapsToTheWindowsBarLines(int bars, double share, double expected)
    {
        var m = Model(outBpm: 128, inBpm: 128, window: bars * 1.875); // 1 bar at 128 BPM = 1.875 s

        Assert.Equal(bars, m.WindowBars);
        Assert.Equal(expected, m.SnapFaderShare(share), 9);
    }

    [Fact]
    public void XMapping_CoversTheContextAndTheWindow()
    {
        var m = Model(window: 30, context: 10);                  // -10 … 40 s on 500 px
        Assert.Equal(0, TransitionOverlayControl.TimeToX(-10, m, 500), 6);
        Assert.Equal(100, TransitionOverlayControl.TimeToX(0, m, 500), 6);
        Assert.Equal(500, TransitionOverlayControl.TimeToX(40, m, 500), 6);
        Assert.Equal(0, TransitionOverlayControl.XToTime(100, m, 500), 6);
    }

    [Fact]
    public void DraggingB_SnapsTheMixInToBsOwnBars_OrBeatsWithShift()
    {
        // B at 128 BPM (bar 1.875 s) with its downbeat at 0.2 s, coming in at 30.2 s.
        var m = Model(outBpm: 128, inBpm: 128, target: 30.2, inDownbeat: 0.2);

        // Drag B one second to the right: its content moves later, so it comes in from earlier in B.
        Assert.Equal(28.325, m.ShiftedTargetTrigger(1.0), 6);                   // nearest bar of B
        Assert.Equal(29.2625, m.ShiftedTargetTrigger(1.0, snapToBar: false), 6); // nearest beat: 29.2 → 29.2625
        Assert.True(m.ShiftedTargetTrigger(1000) >= 0);                          // never before B's start

        // The drawn offset of the snapped ghost follows the tempo correction.
        var fast = Model(outBpm: 174, inBpm: 170, target: 40);
        Assert.Equal((40 - 38) / (174.0 / 170.0), fast.DrawOffsetFor(38), 9);
    }

    // ── Live in the editor ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public async Task OverlapWindow_FollowsTheLength(int bars)
    {
        var vm = await LoadedEditorAsync();
        vm.DurationBars = bars;

        var o = vm.Overlay!;
        Assert.Equal(bars * 4 * 60.0 / 128, o.WindowSeconds, 6);
        Assert.Equal(bars, o.WindowBars);
        Assert.Equal(o.WindowSeconds, o.Overlap.End, 6);
        Assert.Equal(vm.PreviewLeadInSeconds, o.PreSeconds, 6); // same layout as Preview
    }

    [Fact]
    public async Task Overlay_RecomputesLive_OnNudgesMixPointsAndPreset()
    {
        var vm = await LoadedEditorAsync();
        var before = vm.Overlay!;

        vm.NudgeForwardCommand.Execute().Subscribe();
        Assert.Equal(before.SourceTrigger + 60.0 / 128, vm.Overlay!.SourceTrigger, 6);

        vm.NudgeIncomingForwardCommand.Execute().Subscribe();
        Assert.Equal(before.TargetTrigger + 60.0 / 128, vm.Overlay!.TargetTrigger, 6);

        vm.SelectedPreset = "Fade";
        Assert.Empty(vm.Overlay!.Markers);
        vm.SelectedPreset = "Rolling";                           // hard bass swap halfway through
        var swap = Assert.Single(vm.Overlay!.Markers);
        Assert.Equal("Bass swap", swap.Label);
        Assert.Equal(vm.Overlay.WindowSeconds / 2, swap.Seconds, 6);
        Assert.NotEmpty(vm.Overlay.OutgoingGain);

        vm.SelectedPreset = "Drop Handover";                     // its bass swaps three quarters in, where it plays
        Assert.Equal(vm.Overlay!.WindowSeconds * 0.75, Assert.Single(vm.Overlay.Markers).Seconds, 6);

        vm.IncomingBpm = 132;                                    // tempo correction follows a BPM fix
        Assert.Equal(128.0 / 132.0, vm.Overlay!.IncomingRate, 9);
    }

    [Fact]
    public async Task OverlayDrag_WritesTheMixIn_AndIsUndoable()
    {
        var vm = await LoadedEditorAsync();
        double original = vm.TargetTriggerSeconds;

        vm.SetMixInFromOverlayCommand.Execute(original + 7.5).Subscribe();
        Assert.Equal(original + 7.5, vm.TargetTriggerSeconds, 6);
        Assert.Equal(original + 7.5, vm.Overlay!.TargetTrigger, 6);
        Assert.True(vm.CanUndoMixPoint);
        Assert.True(vm.IsDirty);

        vm.UndoMixPointCommand.Execute().Subscribe();
        Assert.Equal(original, vm.TargetTriggerSeconds, 6);
        Assert.False(vm.CanUndoMixPoint);
    }

    [Fact]
    public async Task ClickingACueChip_OutsideEditMode_SetsTheMixPoint_AndPlaysFromTheCue()
    {
        var preview = new Mock<ILibraryPreviewPlayer>();
        var cueRows = new List<CuePointEntity>
        {
            new() { TrackUniqueHash = "hash-B", TimestampInSeconds = 48, Type = CuePointType.Drop, Label = "[DROP 1]", SlotIndex = 2 },
        };
        var vm = await LoadedEditorAsync(preview.Object, cueRows);
        vm.MixCuesOnly = false;

        var drop = vm.IncomingCues.Single(c => c.Name == "[DROP 1]");
        vm.IncomingCueClickedCommand.Execute(drop.Timestamp).Subscribe();

        Assert.Equal(48, vm.TargetTriggerSeconds, 6);
        Assert.Same(drop, vm.IncomingEditor.Session.SelectedCue);
        preview.Verify(p => p.RequestPreview("C:/music/B.flac", It.IsAny<double?>(), 48), Times.Once);
        Assert.True(vm.CanUndoMixPoint);
    }

    [Fact]
    public async Task TempoCorrection_UsesTheLivePlaybackRateInOverlayRegionsAndPlayheadMapping()
    {
        var vm = await LoadedEditorAsync();
        vm.IncomingBpm = 132;

        double expectedRate = 128.0 / 132.0;
        Assert.Equal(expectedRate, vm.IncomingPlaybackRate, 9);
        Assert.Equal(expectedRate, vm.Overlay!.IncomingRate, 9);
        Assert.Equal(vm.TargetTriggerSeconds + vm.TransitionWindowSeconds * expectedRate,
            vm.IncomingRegionEndSeconds, 9);
        Assert.Equal(vm.TargetTriggerSeconds + 10 * expectedRate,
            MixTransitionViewModel.MapPreviewToIncoming(8 + 10, 8, vm.TargetTriggerSeconds, expectedRate)!.Value, 9);
        Assert.False(vm.HasTempoWarning);
    }

    [Fact]
    public async Task TempoCorrection_OutsideLiveRange_KeepsIncomingAudioNativeAndWarns()
    {
        var vm = await LoadedEditorAsync();
        vm.IncomingBpm = 160;

        Assert.Equal(1.0, vm.IncomingPlaybackRate, 9);
        Assert.Equal(1.0, vm.Overlay!.IncomingRate, 9);
        Assert.Equal(vm.TargetTriggerSeconds + vm.TransitionWindowSeconds, vm.IncomingRegionEndSeconds, 9);
        Assert.True(vm.HasTempoWarning);
        Assert.Contains("outside the ±6% sync range", vm.TempoSyncDisplay);
    }

    [Fact]
    public async Task FocusedCueView_HidesWorkstationCuesWithoutDeletingThem()
    {
        var cueRows = new List<CuePointEntity>
        {
            new() { TrackUniqueHash = "hash-B", TimestampInSeconds = 12, Type = CuePointType.MixIn, Label = "Mix-In", SlotIndex = -1 },
            new() { TrackUniqueHash = "hash-B", TimestampInSeconds = 48, Type = CuePointType.Drop, Label = "[DROP 1]", SlotIndex = 2 },
        };
        var vm = await LoadedEditorAsync(cueRows: cueRows);

        Assert.Equal(CueRole.MixIn, Assert.Single(vm.IncomingCues).Role);
        Assert.Equal(2, vm.IncomingEditor.Session.Cues.Count);

        vm.MixCuesOnly = false;
        Assert.Equal(2, vm.IncomingCues.Count());

        vm.MixCuesOnly = true;
        vm.IsCueEditMode = true;
        Assert.Equal(2, vm.IncomingCues.Count());

        vm.IsCueEditMode = false;
        Assert.Equal(CueRole.MixIn, Assert.Single(vm.IncomingCues).Role);
        Assert.Equal(2, vm.IncomingEditor.Session.Cues.Count);
    }

    [Fact]
    public async Task Attention_WarnsWhenADeckHasNoCues()
    {
        var vm = await LoadedEditorAsync();

        Assert.True(vm.HasAttention);
        Assert.True(vm.OutgoingNeedsAttention);
        Assert.True(vm.IncomingNeedsAttention);
        Assert.Contains("no cues", vm.AttentionMessage);
    }

    [Fact]
    public async Task Attention_ClearsWhenBothDecksHaveCues()
    {
        var cueRows = new List<CuePointEntity>
        {
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 12, Type = CuePointType.MixIn, Label = "Mix-In", SlotIndex = -1 },
            new() { TrackUniqueHash = "hash-B", TimestampInSeconds = 12, Type = CuePointType.MixIn, Label = "Mix-In", SlotIndex = -1 },
        };
        var vm = await LoadedEditorAsync(cueRows: cueRows);

        Assert.False(vm.HasAttention);
        Assert.False(vm.OutgoingNeedsAttention);
        Assert.False(vm.IncomingNeedsAttention);
        Assert.Equal(string.Empty, vm.AttentionMessage);
    }

    // ── Draggable fader-shape handles ────────────────────────────────────────────────

    [Fact]
    public async Task OverlayFaderShape_IsPresentForCueTimedTechniques_AndHasTheirPoints()
    {
        var vm = await LoadedEditorAsync();
        Assert.Null(vm.Overlay!.FaderShape);

        vm.SelectedPreset = "Drop Handover";
        var shape = vm.Overlay!.FaderShape;
        Assert.NotNull(shape);
        Assert.Equal(0.75, shape!.RiseEnd, 6);          // B reaches full level
        Assert.Equal(0.75, shape.BassSwap, 6);
        Assert.Equal(1.0, shape.OutgoingFadeStart, 6);  // A stays at full level to the end
        Assert.Equal(vm.Overlay.WindowSeconds * 0.75, Assert.Single(vm.Overlay.Markers).Seconds, 6);

        vm.SelectedPreset = "Drop Sync";
        vm.DurationBars = 32;
        Assert.StartsWith("16-bar run-up + 16-bar overlap", vm.OverlaySummary);
        vm.DurationBars = 48;
        Assert.StartsWith("32-bar run-up + 16-bar overlap", vm.OverlaySummary);

        vm.SelectedPreset = "Fade";
        Assert.Null(vm.Overlay!.FaderShape);
        Assert.StartsWith("48 bars", vm.OverlaySummary);
    }

    [Fact]
    public async Task DraggingFaderHandles_ChangesTheShapeAndCurves_AndEveryDragUndoes()
    {
        var vm = await LoadedEditorAsync();
        vm.SelectedPreset = "Drop Handover";
        double window = vm.Overlay!.WindowSeconds;

        // Bass swap: 12/16 -> 8/16 of the window.
        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.BassSwap, 0.5)).Subscribe();
        Assert.Equal(0.5, vm.LiveModel.EqDjShape!.BassSwap, 6);
        Assert.Equal(0.5, vm.Overlay!.FaderShape!.BassSwap, 6);
        Assert.Equal(window * 0.5, Assert.Single(vm.Overlay.Markers).Seconds, 6);
        Assert.True(vm.CanUndoMixPoint);
        Assert.True(vm.IsDirty);

        // B's full-level point: 12/16 -> 14/16.
        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.IncomingFullLevel, 0.875)).Subscribe();
        Assert.Equal(0.875, vm.LiveModel.EqDjShape!.RiseEnd, 6);
        Assert.Equal(0.875, vm.Overlay!.FaderShape!.RiseEnd, 6);

        // A's fade start: 16/16 -> 8/16. A now stays at full only up to halfway.
        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.OutgoingFadeStart, 0.5)).Subscribe();
        Assert.Equal(0.5, vm.LiveModel.EqDjShape!.OutgoingFadeStart, 6);
        Assert.Equal(1.0, vm.Overlay!.OutgoingGainAt(window * 0.25), 5);
        Assert.True(vm.Overlay.OutgoingGainAt(window * 0.75) < 1.0);

        // Each drag is its own undo step, in reverse order.
        vm.UndoMixPointCommand.Execute().Subscribe();
        Assert.Equal(1.0, vm.LiveModel.EqDjShape!.OutgoingFadeStart, 6);
        Assert.Equal(0.875, vm.LiveModel.EqDjShape!.RiseEnd, 6);
        vm.UndoMixPointCommand.Execute().Subscribe();
        Assert.Equal(0.75, vm.LiveModel.EqDjShape!.RiseEnd, 6);
        Assert.Equal(1.0, vm.LiveModel.EqDjShape!.OutgoingFadeStart, 6);
        Assert.Equal(0.5, vm.LiveModel.EqDjShape!.BassSwap, 6);
        vm.UndoMixPointCommand.Execute().Subscribe();
        Assert.Equal(0.75, vm.LiveModel.EqDjShape!.BassSwap, 6);
        Assert.Equal(0.75, vm.LiveModel.EqDjShape!.RiseEnd, 6);
        Assert.False(vm.CanUndoMixPoint);
    }

    [Fact]
    public async Task DraggingAHandleToWhereItAlreadyIs_DoesNotAddAnUndoStep()
    {
        var vm = await LoadedEditorAsync();
        vm.SelectedPreset = "Drop Handover";

        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.BassSwap, 0.75)).Subscribe();

        Assert.Equal(0.75, vm.LiveModel.EqDjShape!.BassSwap, 6);
        Assert.False(vm.CanUndoMixPoint);
    }

    [Fact]
    public async Task ChangingTechniqueOrBarLength_ClearsTheDraggedPoints()
    {
        var vm = await LoadedEditorAsync();
        vm.SelectedPreset = "Drop Handover";
        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.BassSwap, 0.5)).Subscribe();
        Assert.Equal(0.5, vm.LiveModel.EqDjShape!.BassSwap, 6);
        Assert.True(vm.CanUndoMixPoint);

        vm.DurationBars = 8;
        Assert.Equal(0.75, vm.LiveModel.EqDjShape!.BassSwap, 6); // back to the preset point
        Assert.Equal(0.75, vm.Overlay!.FaderShape!.BassSwap, 6);
        Assert.False(vm.CanUndoMixPoint); // the old drag cannot resurrect points for the old bar length

        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.BassSwap, 0.5)).Subscribe();
        vm.SelectedPreset = "Drop Sync";
        Assert.Equal(0.5, vm.LiveModel.EqDjShape!.BassSwap, 6); // Drop Sync's own midpoint, not the dropped override
        Assert.Equal(0.5, vm.LiveModel.EqDjShape!.RiseEnd, 6);
        Assert.False(vm.CanUndoMixPoint);
    }

    [Fact]
    public async Task SavingFaderOverrides_WritesThem_AndAFreshEditorLoadsTheDraggedShape()
    {
        PlaylistTrackTransition? saved = null;
        var repo = new Mock<ITransitionRepository>();
        repo.Setup(r => r.GetTransitionAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).ReturnsAsync(() => saved);
        repo.Setup(r => r.UpsertTransitionAsync(It.IsAny<PlaylistTrackTransition>()))
            .Callback<PlaylistTrackTransition>(t => saved = t).Returns(Task.CompletedTask);
        var vm = await LoadedEditorAsync(transitionRepository: repo.Object);
        vm.SelectedPreset = "Drop Handover";
        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.BassSwap, 0.5)).Subscribe();
        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.IncomingFullLevel, 0.875)).Subscribe();
        vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(OverlayFaderPoint.OutgoingFadeStart, 0.625)).Subscribe();

        await vm.SaveCommand.Execute().ToTask();

        Assert.NotNull(saved);
        Assert.Equal(0.5, saved!.DjFaderBassSwap);
        Assert.Equal(0.875, saved.DjFaderRiseEnd);
        Assert.Equal(0.625, saved.DjFaderOutgoingFadeStart);
        Assert.Null(saved.DjFaderRiseStart);          // only the dragged points became overrides
        Assert.Null(saved.DjFaderIncomingStartGain);
        Assert.True(vm.IsSavedAndClean);

        var reloaded = await LoadedEditorAsync(transitionRepository: repo.Object);
        Assert.True(reloaded.HasSavedTransition);
        Assert.False(reloaded.IsDirty);
        Assert.Equal(0.5, reloaded.LiveModel.EqDjShape!.BassSwap, 6);
        Assert.Equal(0.875, reloaded.LiveModel.EqDjShape!.RiseEnd, 6);
        Assert.Equal(0.625, reloaded.LiveModel.EqDjShape!.OutgoingFadeStart, 6);
        Assert.Equal(0.5, reloaded.LiveModel.EqDjShape!.RiseStart, 6);  // the un-dragged preset point
        Assert.Equal(0.875, reloaded.Overlay!.FaderShape!.RiseEnd, 6);
        Assert.Equal(reloaded.Overlay.WindowSeconds * 0.5, Assert.Single(reloaded.Overlay.Markers).Seconds, 6);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The transition editor shows where the app's player is whenever it plays A or B: before, its
    /// deck playheads sat on the mix points and the overlay had no playhead except during Preview
    /// ("every track at all times shows the indicator where in the waveform we are").
    /// </summary>
    [Fact]
    public async Task ThePlayersPosition_ShowsOnTheDecksAndTheOverlay_WhenItPlaysAOrB()
    {
        var vm = await LoadedEditorAsync();
        var o = vm.Overlay!;
        float pickA = vm.ProgressA;

        // A is playing, 4 s before its mix-out point.
        vm.ApplyNowPlaying(new NowPlayingSample("hash-A", (o.SourceTrigger - 4) / 300.0, 300, null, 0, true));
        Assert.Equal((o.SourceTrigger - 4) / 300.0, vm.ProgressA, 4);
        Assert.Equal(-4 / o.OutgoingRate, vm.OverlayPlayheadSeconds!.Value, 3);

        // After the mix B is the current track, 10 s past its mix-in point.
        vm.ApplyNowPlaying(new NowPlayingSample("hash-B", (o.TargetTrigger + 10) / 300.0, 300, null, 0, true));
        Assert.Equal((o.TargetTrigger + 10) / 300.0, vm.ProgressB, 4);
        Assert.Equal(10 / o.IncomingRate, vm.OverlayPlayheadSeconds!.Value, 3);

        // Some other track: the decks go back to showing the mix points, and the overlay has no playhead.
        vm.ApplyNowPlaying(new NowPlayingSample("hash-Z", 0.5, 300, null, 0, true));
        Assert.Equal(pickA, vm.ProgressA, 4);
        Assert.Null(vm.OverlayPlayheadSeconds);
    }

    [Fact]
    public void NowPlayingSample_FindsTheTrack_AsCurrentOrMixingIn()
    {
        var s = new NowPlayingSample("a", 0.25, 200, "b", 0.1, true);

        Assert.Equal(0.25, s.FractionOf("A"));          // hashes compare without case
        Assert.Equal(0.1, s.FractionOf("b"));
        Assert.Null(s.FractionOf("c"));
        Assert.Null(s.FractionOf(null));
        Assert.Equal(50, s.SecondsOf("a", 999)!.Value, 6); // the player's own length for the current track
        Assert.Equal(30, s.SecondsOf("b", 300)!.Value, 6); // the track's length for the one mixing in
    }

    private static async Task<MixTransitionViewModel> LoadedEditorAsync(ILibraryPreviewPlayer? preview = null, List<CuePointEntity>? cueRows = null, ITransitionRepository? transitionRepository = null)
    {
        var repo = new Mock<ITransitionRepository>();
        repo.Setup(r => r.GetTransitionAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).ReturnsAsync((PlaylistTrackTransition?)null);
        var library = new Mock<ILibraryService>();
        var cues = new Mock<ICuePointService>();
        cues.Setup(c => c.GetByTrackIdAsync(It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync((string hash, System.Threading.CancellationToken _) => (cueRows ?? new()).Where(r => r.TrackUniqueHash == hash).ToList());
        var vm = new MixTransitionViewModel(
            NullLogger<MixTransitionViewModel>.Instance,
            library.Object,
            new EventBusService(),
            null!,
            transitionRepository ?? repo.Object,
            new Mock<ITransitionPreviewPlayer>().Object,
            new Mock<ITrackRepository>().Object,
            cues.Object,
            new Mock<IServiceProvider>().Object,
            preview);
        var playlist = Guid.NewGuid();
        await vm.LoadPairAsync(playlist, Track(playlist, "A"), Track(playlist, "B"));
        return vm;
    }

    private static PlaylistTrack Track(Guid playlistId, string title) => new()
    {
        Id = Guid.NewGuid(),
        PlaylistId = playlistId,
        Title = title,
        Artist = "Artist",
        TrackUniqueHash = "hash-" + title,
        BPM = 128,
        CanonicalDuration = 300_000,
        ResolvedFilePath = "C:/music/" + title + ".flac",
    };
}

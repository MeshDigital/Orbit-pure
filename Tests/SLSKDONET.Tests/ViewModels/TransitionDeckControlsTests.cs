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
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Flow Builder transition editor deck controls: per-deck zoom, the draggable mix markers (snapped
/// to a cue or the beat), and the cue rail that lists every cue regardless of the waveform filter.
/// </summary>
public class TransitionDeckControlsTests
{
    [Fact]
    public void SnapMixPoint_KeepsAPointThatSitsOnACue()
    {
        var cues = new[] { new OrbitCue { Timestamp = 61.37, Name = "Break" } };
        Assert.Equal(61.37, MixTransitionViewModel.SnapMixPoint(61.37, cues, bpm: 174, gridOffset: 0.2, duration: 300));
    }

    [Fact]
    public void SnapMixPoint_OffACue_GoesToTheNearestBeatOfTheGrid()
    {
        // 120 BPM = 0.5 s beats from a downbeat at 0.1 s: (10.33 - 0.1) / 0.5 = 20.46 → beat 20 = 10.1 s.
        double snapped = MixTransitionViewModel.SnapMixPoint(10.33, Array.Empty<OrbitCue>(), bpm: 120, gridOffset: 0.1, duration: 300);
        Assert.Equal(10.1, snapped, 6);
    }

    [Fact]
    public void SnapMixPoint_WithoutTempo_LeavesThePoint_ButKeepsItInsideTheTrack()
    {
        Assert.Equal(42.123, MixTransitionViewModel.SnapMixPoint(42.123, Array.Empty<OrbitCue>(), bpm: 0, gridOffset: 0, duration: 300));
        Assert.Equal(300, MixTransitionViewModel.SnapMixPoint(312, Array.Empty<OrbitCue>(), bpm: 0, gridOffset: 0, duration: 300));
        Assert.Equal(0, MixTransitionViewModel.SnapMixPoint(-3, Array.Empty<OrbitCue>(), bpm: 0, gridOffset: 0, duration: 300));
    }

    [Fact]
    public async Task DeckZoom_IsPerDeck_AndTheSharedZoomSetsBoth()
    {
        var vm = await LoadedEditorAsync();

        vm.WaveformZoomLevel = 2;
        Assert.Equal(2, vm.OutgoingZoomLevel);
        Assert.Equal(2, vm.IncomingZoomLevel);

        vm.ZoomIncomingInCommand.Execute().Subscribe();
        Assert.Equal(2, vm.OutgoingZoomLevel);
        Assert.Equal(3, vm.IncomingZoomLevel, 6);

        vm.OutgoingZoomLevel = 99;
        Assert.Equal(16, vm.OutgoingZoomLevel);
        Assert.Equal(3, vm.IncomingZoomLevel, 6);
    }

    [Fact]
    public async Task CenterOnMixPoint_DropsAManualPan()
    {
        var vm = await LoadedEditorAsync();
        vm.OutgoingZoomLevel = 8;
        double centered = vm.OutgoingViewOffset;
        vm.OutgoingViewOffset = 0;
        Assert.Equal(0, vm.OutgoingViewOffset);

        vm.CenterOutgoingOnMixPointCommand.Execute().Subscribe();

        Assert.Equal(centered, vm.OutgoingViewOffset, 9);
    }

    [Fact]
    public async Task CueRail_ListsEveryCue_EvenWhileTheWaveformShowsMixCuesOnly()
    {
        var vm = await LoadedEditorAsync(cueRows: new()
        {
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 30, Type = CuePointType.MixOut, Label = "Mix-Out", SlotIndex = -1 },
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 90, Type = CuePointType.Breakdown, Label = "Break", SlotIndex = 2 },
        });

        Assert.True(vm.MixCuesOnly);
        Assert.Single(vm.OutgoingCues);
        Assert.Equal(new[] { "Mix-Out", "Break" }, vm.OutgoingCueRail.Select(c => c.Name));
        Assert.Equal(2, vm.OutgoingPickableCues.Count);
        Assert.Equal("Hot C", vm.OutgoingCueRail[1].KindDisplay);
        Assert.True(vm.OutgoingHasCues);
        Assert.False(vm.IncomingHasCues);
    }

    [Fact]
    public async Task CueRail_MixHere_PutsTheMixOutOnThatCue_HighlightsIt_AndIsUndoable()
    {
        var vm = await LoadedEditorAsync(cueRows: new()
        {
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 90, Type = CuePointType.Breakdown, Label = "Break", SlotIndex = 2 },
        });
        double before = vm.EffectiveSourceTriggerSeconds;
        var breakCue = vm.OutgoingCueRail.Single();

        breakCue.MixHereCommand.Execute().Subscribe();

        Assert.Equal(90, vm.EffectiveSourceTriggerSeconds, 6);
        Assert.True(breakCue.IsCurrentMixPoint);
        Assert.Same(breakCue.Cue, vm.OutgoingMixCue);

        vm.UndoMixPointCommand.Execute().Subscribe();
        Assert.Equal(before, vm.EffectiveSourceTriggerSeconds, 6);
        Assert.Equal(Math.Abs(before - 90) < 0.05, vm.OutgoingCueRail.Single().IsCurrentMixPoint);
    }

    [Fact]
    public async Task DraggingTheMixInMarker_SnapsToTheBeat_AndIsUndoable()
    {
        var vm = await LoadedEditorAsync();
        double before = vm.TargetTriggerSeconds;
        var session = vm.IncomingEditor.Session;
        double bpm = session.Bpm > 0 ? session.Bpm : vm.IncomingBpm;
        double beat = 60.0 / bpm;

        vm.SetMixInAtCommand.Execute(47.31).Subscribe();

        double beats = (vm.TargetTriggerSeconds - session.GridOffset) / beat;
        Assert.Equal(Math.Round(beats), beats, 6);
        Assert.True(Math.Abs(vm.TargetTriggerSeconds - 47.31) <= beat / 2 + 1e-9);
        Assert.Contains("on the beat", vm.StatusMessage);

        vm.UndoMixPointCommand.Execute().Subscribe();
        Assert.Equal(before, vm.TargetTriggerSeconds, 6);
    }

    [Fact]
    public async Task MovingTheCueOfTheMixOut_MovesTheMixPointAndTheOverlay_AndUndoBringsThemBack()
    {
        var vm = await LoadedEditorAsync(cueRows: new()
        {
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 90, Type = CuePointType.Breakdown, Label = "Break", SlotIndex = 2 },
        });
        vm.IsInCueForge = true;
        vm.OutgoingCueRail.Single().MixHereCommand.Execute().Subscribe();
        vm.NudgeSeconds = 0;
        Assert.Equal(0, vm.Overlay!.OutgoingCues.Single().Seconds, 6); // on the mix-out = the overlay's zero

        // As the waveform does it: the cue's own time changes, then the drop is reported.
        var session = vm.OutgoingEditor.Session;
        var cue = session.Cues.Single();
        cue.Timestamp = 105;
        session.CueUpdatedCommand.Execute(cue).Subscribe();

        Assert.NotEqual(90, cue.Timestamp);
        Assert.Equal(cue.Timestamp, vm.EffectiveSourceTriggerSeconds, 6);
        Assert.Equal(cue.Timestamp, vm.Overlay!.SourceTrigger, 6);
        Assert.Equal(0, vm.Overlay.OutgoingCues.Single().Seconds, 6);

        session.UndoCommand.Execute().Subscribe();
        Assert.Equal(90, vm.EffectiveSourceTriggerSeconds, 6);
        Assert.Equal(90, vm.Overlay!.SourceTrigger, 6);
    }

    [Fact]
    public async Task MovingAnotherCue_RedrawsTheOverlay_AndLeavesTheMixPoint()
    {
        var vm = await LoadedEditorAsync(cueRows: new()
        {
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 90, Type = CuePointType.Breakdown, Label = "Break", SlotIndex = 2 },
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 94, Type = CuePointType.Drop, Label = "Drop", SlotIndex = 3 },
        });
        vm.IsInCueForge = true;
        vm.OutgoingCueRail.First().MixHereCommand.Execute().Subscribe();
        double before = vm.Overlay!.OutgoingCues.Single(c => c.Label == "Drop").Seconds;

        var session = vm.OutgoingEditor.Session;
        var drop = session.Cues.Single(c => c.Name == "Drop");
        drop.Timestamp = 98;
        session.CueUpdatedCommand.Execute(drop).Subscribe();

        Assert.Equal(90, vm.EffectiveSourceTriggerSeconds, 6);
        Assert.True(vm.Overlay!.OutgoingCues.Single(c => c.Label == "Drop").Seconds > before + 3);
    }

    [Fact]
    public async Task InCueForge_EveryCueIsShownAndCanBeDragged_ElsewhereOnlyWhileEditing()
    {
        var vm = await LoadedEditorAsync();
        Assert.False(vm.CuesAreDraggable);
        Assert.True(vm.MixCuesOnly);

        vm.IsInCueForge = true;

        Assert.True(vm.CuesAreDraggable);
        Assert.False(vm.MixCuesOnly);
    }

    [Fact]
    public void Overlay_PlacesALoopFromStartToEnd_AndLeavesOutWhatIsNotHeard()
    {
        // A mixes out at 200 s, B comes in at 30 s, both at the project tempo.
        var overlay = TransitionOverlayModel.Build(128, 128, 200, 30, 30, 10, 300, 300, 0, null, null, null);
        var cues = new[]
        {
            new OrbitCue { Timestamp = 20, Name = "Intro" },
            new OrbitCue { Timestamp = 204, Name = "Loop", IsLoop = true, LoopEndSeconds = 212 },
            new OrbitCue { Timestamp = 200 + overlay.WindowSeconds + 5, Name = "After A stopped" },
        };

        var placed = overlay.PlaceCues(cues, outgoing: true);

        var loop = Assert.Single(placed);
        Assert.Equal("Loop", loop.Label);
        Assert.Equal(overlay.WindowSeconds >= 12 ? 12 : overlay.WindowSeconds, loop.EndSeconds!.Value, 3);
        Assert.Equal(4, loop.Seconds, 3);
        // The same cue in B, which starts at 30 s: only what comes after its mix-in is on the timeline.
        Assert.Empty(overlay.PlaceCues(new[] { new OrbitCue { Timestamp = 20, Name = "Intro" } }, outgoing: false));
    }

    [Fact]
    public async Task DroppingTheMixOutMarkerOnACue_PutsItExactlyThere()
    {
        var vm = await LoadedEditorAsync(cueRows: new()
        {
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 61.37, Type = CuePointType.Breakdown, Label = "Break", SlotIndex = 1 },
        });

        vm.SetMixOutAtCommand.Execute(61.37).Subscribe();

        Assert.Equal(61.37, vm.EffectiveSourceTriggerSeconds, 6);
        Assert.Contains("on Break", vm.StatusMessage);
    }

    [Fact]
    public async Task AfterTheCueListsAreRebuilt_TheHeaderPickersAreToldTheirCueAgain()
    {
        // A ComboBox clears its selection when its item list is replaced; the header showed
        // "between cues" while the mix-out sat on [OUT] (2026-11-28 test-drive).
        var vm = await LoadedEditorAsync(cueRows: new()
        {
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 90, Type = CuePointType.Breakdown, Label = "Break", SlotIndex = 2 },
        });
        vm.OutgoingCueRail.Single().MixHereCommand.Execute().Subscribe();
        var raised = new List<string>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");

        vm.MixCuesOnly = !vm.MixCuesOnly; // rebuilds the cue lists

        int listReplaced = raised.LastIndexOf(nameof(MixTransitionViewModel.OutgoingPickableCues));
        int pickerTold = raised.LastIndexOf(nameof(MixTransitionViewModel.OutgoingMixCue));
        Assert.True(listReplaced >= 0, "the picker list was rebuilt");
        Assert.True(pickerTold > listReplaced, "the selected cue is announced after the list is replaced");
        Assert.Equal("Break", vm.OutgoingMixCue?.Name);
    }

    [Fact]
    public async Task WhenThePickerClearsItself_ItIsToldNoCueThenTheRealCue_AndTheMixPointStays()
    {
        // Avalonia's binding skips a value identical to the last one it pushed, so after a ComboBox
        // cleared itself, re-announcing the same cue changed nothing (the header kept "between cues").
        var vm = await LoadedEditorAsync(cueRows: new()
        {
            new() { TrackUniqueHash = "hash-A", TimestampInSeconds = 90, Type = CuePointType.Breakdown, Label = "Break", SlotIndex = 2 },
        });
        vm.OutgoingCueRail.Single().MixHereCommand.Execute().Subscribe();
        var mixOut = vm.EffectiveSourceTriggerSeconds;
        var seen = new List<string?>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MixTransitionViewModel.OutgoingMixCue)) return;
            var cue = vm.OutgoingMixCue;
            seen.Add(cue?.Name);
            if (cue == null) vm.OutgoingMixCue = null; // the cleared ComboBox writing back mid-resync
        };

        vm.OutgoingMixCue = null; // the ComboBox clearing itself after its list was replaced

        Assert.Equal(new string?[] { null, "Break" }, seen);
        Assert.Equal(mixOut, vm.EffectiveSourceTriggerSeconds);
        Assert.Equal("Break", vm.OutgoingMixCue?.Name);
    }

    [Fact]
    public async Task ChoosingCustom_OpensTheCustomBlendSettings_WithoutALoop()
    {
        var vm = await LoadedEditorAsync();
        var custom = vm.TechniqueOptions.Single(o => o.Key == "Custom");

        vm.SelectedTechniqueOption = custom;

        Assert.True(vm.IsCustomMode);
        Assert.NotEqual(true, vm.CustomLoopEnabled);
        Assert.Equal("Custom", vm.SelectedTechniqueOption!.Key);
    }

    [Fact]
    public async Task UnsupportedLiveLoop_IsNotOfferedAsAChoice()
    {
        var vm = await LoadedEditorAsync();

        // The live bus cannot loop a deck yet; only the offline renderer can. Keep the legacy
        // mapping for existing saved rows, but do not offer a choice that silently becomes a fade.
        Assert.DoesNotContain(vm.TechniqueOptions, o => o.Key == "Loop");
        Assert.DoesNotContain(vm.TechniqueOptions, o => o.Label == "Loop");
    }

    [Fact]
    public async Task TheCueTimedTransitions_AreChoices_AndPickingOneSelectsIt()
    {
        var vm = await LoadedEditorAsync();

        foreach (var name in new[] { "Drop Handover", "Drop Sync", "Rolling", "Relaxed", "1-Bar Drop Swap" })
            Assert.Contains(vm.TechniqueOptions, o => o.Key == name && o.IsEnabled && !o.IsDivider);

        vm.SelectedTechniqueOption = vm.TechniqueOptions.Single(o => o.Key == "Drop Handover");

        Assert.Equal("Drop Handover", vm.SelectedPreset);
        Assert.Equal("Drop Handover", vm.SelectedTechniqueOption!.Key);
        Assert.Equal("Auto", vm.TechniqueOptions.Single(o => o.Key == "Auto").Label);
    }

    [Fact]
    public async Task Auto_NamesTheTransitionItPicked_InTheDropdownAndTheDescription()
    {
        var vm = await LoadedEditorAsync();
        // Two DnB tracks with drops and 16/8-bar countdowns: the planner picks Drop Handover.
        SetStructures(vm, Dnb(174), Dnb(174));

        vm.SelectedTechniqueOption = vm.TechniqueOptions.Single(o => o.Key == "Cut");
        vm.SelectedTechniqueOption = vm.TechniqueOptions.Single(o => o.Key == "Auto");

        Assert.Equal("Drop Handover", vm.SelectedPreset);
        Assert.Equal("Auto", vm.SelectedTechniqueOption!.Key);
        Assert.Equal("Auto · Drop Handover", vm.SelectedTechniqueOption.Label);
        Assert.StartsWith("Auto picked Drop Handover", vm.SelectedPresetDescription);
    }

    [Fact]
    public async Task Auto_EchoesOutLikePlayback_WhenTheTemposCantSync()
    {
        var vm = await LoadedEditorAsync();
        SetStructures(vm, Dnb(174), Dnb(128)); // 26 % apart: playback echoes out (PlaybackTransitionDecider)

        vm.SelectedTechniqueOption = vm.TechniqueOptions.Single(o => o.Key == "Cut");
        vm.SelectedTechniqueOption = vm.TechniqueOptions.Single(o => o.Key == "Auto");

        Assert.Equal("EchoOut", vm.SelectedPreset);
        Assert.Equal("Auto · Echo-out", vm.SelectedTechniqueOption!.Label);
        Assert.Equal(4, vm.DurationBars);
        Assert.Contains("tempos are too far apart", vm.TransitionPointReasoning);
    }

    [Fact]
    public async Task ADropSyncThatWaitsForTheVocal_ShowsAndKeepsThatShape_UntilTheDjChangesIt()
    {
        var vm = await LoadedEditorAsync();
        const double bar = 240.0 / 174, drop = 0.5 + 96 * bar;
        var singing = Dnb(174) with { VocalSections = new[] { new SLSKDONET.Engine.Analysis.VocalSection(drop - 4, drop + 17 * bar) } };
        void Pick(string key) => vm.SelectedTechniqueOption = vm.TechniqueOptions.Single(o => o.Key == key);

        SetStructures(vm, singing, Dnb(174));
        Pick("Drop Sync");

        Assert.Equal(40, vm.DurationBars); // 16 before the drops, 24 after
        Assert.Contains("holds until the vocal ends", vm.TransitionPointReasoning);
        var held = vm.LiveModel.EqDjShape!;
        Assert.Equal(16.0 / 40, held.BassSwap, 6);
        Assert.True(held.OutgoingFadeStart > 0.9);

        // A point the DJ drags stays when the same plan is made again; the others stay where they were.
        await vm.SetFaderPointFromOverlayCommand.Execute(new OverlayFaderDrag(
            OverlayFaderPoint.OutgoingFadeStart, 0.8)).ToTask();
        Replan(vm, "Drop Sync");
        Assert.Equal(0.8, vm.LiveModel.EqDjShape!.OutgoingFadeStart, 6);

        // Undone, the shape is the plan's again, so a plan without a vocal replaces it.
        await vm.UndoMixPointCommand.Execute().ToTask();
        Assert.Equal(held, vm.LiveModel.EqDjShape);
        SetStructures(vm, Dnb(174), Dnb(174));
        Replan(vm, "Drop Sync");
        Assert.Equal(32, vm.DurationBars);
        Assert.Equal(0.5, vm.LiveModel.EqDjShape!.OutgoingFadeStart, 6);
    }

    // ── One length for both tracks ────────────────────────────────────────

    private const double DnbBar = 240.0 / 174, DnbDrop1 = 0.5 + 32 * DnbBar, DnbDrop2 = 0.5 + 96 * DnbBar;

    private static async Task<MixTransitionViewModel> DropSyncAsync(double outBpm = 174, double inBpm = 174)
    {
        var vm = await LoadedEditorAsync();
        (vm.OutgoingBpm, vm.IncomingBpm) = (outBpm, inBpm);
        SetStructures(vm, Dnb(outBpm), Dnb(inBpm));
        vm.SelectedTechniqueOption = vm.TechniqueOptions.Single(o => o.Key == "Drop Sync");
        return vm;
    }

    private static void BassSwapsOnBothDrops(MixTransitionViewModel vm, double outDrop, double inDrop)
    {
        double swap = vm.LiveModel.EqDjShape!.BassSwap * vm.TransitionWindowSeconds;
        Assert.Equal(outDrop, vm.EffectiveSourceTriggerSeconds + swap, 1);
        Assert.Equal(inDrop, vm.TargetTriggerSeconds + swap * vm.IncomingPlaybackRate, 1);
    }

    [Theory]
    [InlineData(4, 8)]
    [InlineData(8, 16)]
    [InlineData(32, 48)]
    public async Task ChoosingTheLength_StartsBothTracksThatFarBeforeTheirDrops(int bars, int window)
    {
        var vm = await DropSyncAsync();
        Assert.True(vm.IsBars16);
        Assert.Equal("Before the drop", vm.LengthLabel);
        var before = (vm.EffectiveSourceTriggerSeconds, vm.TargetTriggerSeconds, vm.DurationBars);

        await vm.SelectBarsCommand.Execute(bars).ToTask();

        Assert.Equal(bars, vm.LengthBars);
        Assert.Equal(window, vm.DurationBars);
        Assert.Equal(DnbDrop2 - bars * DnbBar, vm.EffectiveSourceTriggerSeconds, 2);
        Assert.Equal(DnbDrop1 - bars * DnbBar, vm.TargetTriggerSeconds, 2);
        BassSwapsOnBothDrops(vm, DnbDrop2, DnbDrop1);

        await vm.UndoMixPointCommand.Execute().ToTask();
        Assert.Equal(before, (vm.EffectiveSourceTriggerSeconds, vm.TargetTriggerSeconds, vm.DurationBars));
        Assert.True(vm.IsBars16);
    }

    [Fact]
    public async Task ChoosingTheLength_LandsOnTheDrops_WhenTheTemposDiffer()
    {
        var vm = await DropSyncAsync(174, 170);
        vm.IsBars8 = true;
        BassSwapsOnBothDrops(vm, DnbDrop2, 0.5 + 32 * 240.0 / 170);
    }

    /// <summary>Reported 2026-12-29: both tracks on their 32-bar cue, Length at 32, and the bass swapped 16 bars before the drop.</summary>
    [Fact]
    public async Task PuttingBothTracksOnTheir32BarCue_IsALengthOf32_AndSwapsOnTheDrop()
    {
        var vm = await DropSyncAsync();
        await vm.SelectSourceCueCommand.Execute(DnbDrop2 - 32 * DnbBar).ToTask();
        Assert.Equal(16, vm.LengthBars); // one track alone doesn't decide it
        await vm.SelectTargetCueCommand.Execute(DnbDrop1 - 32 * DnbBar).ToTask();

        Assert.True(vm.IsBars32);
        BassSwapsOnBothDrops(vm, DnbDrop2, DnbDrop1);
        await vm.UndoMixPointCommand.Execute().ToTask();
        Assert.True(vm.IsBars16);
    }

    [Fact]
    public async Task AMixSavedWithTheOldMismatch_IsPutRight_ByChoosing32()
    {
        var vm = await DropSyncAsync();
        vm.SourceTriggerSeconds = DnbDrop2 - 32 * DnbBar;
        vm.TargetTriggerSeconds = DnbDrop1 - 32 * DnbBar;
        Assert.Equal(16, vm.LengthBars);
        vm.IsBars32 = true;
        Assert.Equal(48, vm.DurationBars);
        BassSwapsOnBothDrops(vm, DnbDrop2, DnbDrop1);
    }

    [Fact]
    public async Task ALengthThatDoesntFit_ChangesNothing_AndSaysWhy()
    {
        var vm = await DropSyncAsync();
        SetStructures(vm, Dnb(174), Dnb(174) with { Drop1 = 0.5 + 20 * DnbBar });
        Replan(vm, "Drop Sync");
        var before = (vm.EffectiveSourceTriggerSeconds, vm.TargetTriggerSeconds, vm.DurationBars);
        vm.IsBars32 = true;
        Assert.Equal(before, (vm.EffectiveSourceTriggerSeconds, vm.TargetTriggerSeconds, vm.DurationBars));
        Assert.False(vm.IsBars32);
        Assert.Contains("has only 20 bars before its drop", vm.StatusMessage);
    }

    [Fact]
    public async Task ABlendThatIsNotAboutADrop_KeepsItsStart()
    {
        var vm = await DropSyncAsync();
        vm.SelectedTechniqueOption = vm.TechniqueOptions.Single(o => o.Key == "Crossfade");
        (vm.SourceTriggerSeconds, vm.TargetTriggerSeconds) = (150, 3);
        vm.IsBars8 = true;
        Assert.Equal("Length", vm.LengthLabel);
        Assert.Equal((150, 3, 8), (vm.EffectiveSourceTriggerSeconds, vm.TargetTriggerSeconds, vm.DurationBars));
    }

    private static void Replan(MixTransitionViewModel vm, string preset) => typeof(MixTransitionViewModel)
        .GetMethod("ApplyStructurePlan", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .Invoke(vm, new object[] { preset });

    private static SLSKDONET.Engine.Transitions.TrackStructure Dnb(double bpm)
    {
        const double downbeat = 0.5;
        double bar = 240.0 / bpm, beat = 60.0 / bpm;
        return new()
        {
            DurationSeconds = 300, Bpm = bpm, FirstDownbeat = downbeat,
            Drop1 = downbeat + 32 * bar, Drop2 = downbeat + 96 * bar, OutroCue = 295, LastSound = 298, Energy = 0.8,
            Drop1Countdowns = new[] { 16, 8 }, Drop2Countdowns = new[] { 16, 8 },
            BeatGrid = Enumerable.Range(0, (int)(299 / beat)).Select(i => downbeat + i * beat).ToList(),
        };
    }

    private static void SetStructures(MixTransitionViewModel vm, SLSKDONET.Engine.Transitions.TrackStructure outgoing, SLSKDONET.Engine.Transitions.TrackStructure incoming)
    {
        var type = typeof(MixTransitionViewModel);
        type.GetField("_outStructure", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(vm, outgoing);
        type.GetField("_inStructure", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(vm, incoming);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void ATrackWithoutAStoredLength_GetsItFromItsAnalysis_AndAStoredLengthIsKept()
    {
        // A 0 s deck shows no mix region, cue markers or vocal bar.
        var structure = new SLSKDONET.Engine.Transitions.TrackStructure { DurationSeconds = 96 };
        var unknown = new PlaylistTrackViewModel(new PlaylistTrack { Title = "A", Artist = "B" });
        var known = new PlaylistTrackViewModel(new PlaylistTrack { Title = "A", Artist = "B", CanonicalDuration = 300_000 });
        Assert.Equal(0, unknown.WaveformData.DurationSeconds);

        MixTransitionViewModel.FillMissingLength(unknown, structure);
        MixTransitionViewModel.FillMissingLength(known, structure);

        Assert.Equal(96, unknown.WaveformData.DurationSeconds);
        Assert.Equal(300, known.WaveformData.DurationSeconds);
    }

    private static async Task<MixTransitionViewModel> LoadedEditorAsync(List<CuePointEntity>? cueRows = null)
    {
        var vm = Editor(new Mock<ILibraryService>().Object, cueRows);
        var playlist = Guid.NewGuid();
        await vm.LoadPairAsync(playlist, Track(playlist, "A"), Track(playlist, "B"));
        return vm;
    }

    /// <summary>The editor on mocks, with nothing loaded.</summary>
    internal static MixTransitionViewModel Editor(ILibraryService library, List<CuePointEntity>? cueRows = null)
    {
        var repo = new Mock<ITransitionRepository>();
        repo.Setup(r => r.GetTransitionAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).ReturnsAsync((PlaylistTrackTransition?)null);
        var cues = new Mock<ICuePointService>();
        cues.Setup(c => c.GetByTrackIdAsync(It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync((string hash, System.Threading.CancellationToken _) => (cueRows ?? new()).Where(r => r.TrackUniqueHash == hash).ToList());
        return new MixTransitionViewModel(
            NullLogger<MixTransitionViewModel>.Instance,
            library,
            new EventBusService(),
            null!,
            repo.Object,
            new Mock<ITransitionPreviewPlayer>().Object,
            new Mock<ITrackRepository>().Object,
            cues.Object,
            new Mock<IServiceProvider>().Object,
            new Mock<ILibraryPreviewPlayer>().Object);
    }

    internal static PlaylistTrack Track(Guid playlistId, string title) => new()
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

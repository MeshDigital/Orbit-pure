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
            repo.Object,
            new Mock<ITransitionPreviewPlayer>().Object,
            new Mock<ITrackRepository>().Object,
            cues.Object,
            new Mock<IServiceProvider>().Object,
            new Mock<ILibraryPreviewPlayer>().Object);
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

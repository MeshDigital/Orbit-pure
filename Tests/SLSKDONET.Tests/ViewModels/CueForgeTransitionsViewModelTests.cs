using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services.Timeline;
using SLSKDONET.Services.Transitions;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Transition connectors in Cue Forge's track list (#911 HC1): one per pair of neighbouring
/// playlist tracks, saying what playback will do, from the same decision playback makes.
/// </summary>
public class CueForgeTransitionsViewModelTests
{
    private static readonly Guid Playlist = Guid.NewGuid();

    private static CueBrowserItem Row(string hash, bool inPlaylist = true) => new()
    {
        GlobalId = hash, Title = hash, Artist = "A",
        PlaylistTrackId = inPlaylist ? Guid.NewGuid() : null, PlaylistId = Playlist,
        MusicalKey = "Am", Energy = 0.7, Bpm = 174,
    };

    private static PlaybackTransitionDecision Planned(PlannedTransitionKind kind, int bars, bool clash = false, string reason = "reason") =>
        new(PlaybackTransitionPath.Planned,
            TransitionPresetLibrary.Build(new TransitionPlan(kind, 0, 0, bars, 0, clash, reason).PresetName, null, bars),
            new TransitionPlan(kind, 0, 0, bars, 0, clash, reason).PresetName, 0, 0, 174, 174, ResolvedTransitionSource.Auto,
            new TransitionPlan(kind, 0, 0, bars, 0, clash, reason), null, null);

    [Fact]
    public void Describe_APlannedTransition_NamesItAndItsLength_WithThePlannersReason()
    {
        var (label, detail, saved) = CueForgeTransitionsViewModel.Describe(
            Planned(PlannedTransitionKind.DropHandover, 32, reason: "Drop Handover · exits cleanly on Drop 2 (32 bars in)"));

        Assert.Equal("Auto · Drop Handover · 32 bars", label);
        Assert.Equal("Drop Handover · exits cleanly on Drop 2 (32 bars in)", detail);
        Assert.False(saved);
    }

    /// <summary>CM3: a loop shifts what the track in the middle has left for the mix after it.</summary>
    [Theory]
    [InlineData(HoldLoopPlacement.Before, 50 + 32.0, 100 - 16.0)]
    [InlineData(HoldLoopPlacement.During, 50 + 32 + 24.0, 100.0)]
    public void MixChain_CountsTheLoop(HoldLoopPlacement where, double end, double start)
    {
        var model = TransitionPresetLibrary.Build("Drop Handover", null, 16);
        model.HoldLoop = new HoldLoopSettings(where, 8, 1);
        if (where == HoldLoopPlacement.During) model.HoldLoop = new HoldLoopSettings(where, 4, 3);
        var decision = new PlaybackTransitionDecision(PlaybackTransitionPath.Saved, model, "Drop Handover", 100, 50, 120, 120,
            ResolvedTransitionSource.Container, null, null, null);
        Assert.Equal(end, MixChain.EndInIncoming(decision)!.Value, 6);
        Assert.Equal(start, MixChain.StartInOutgoing(decision)!.Value, 6);
        Assert.EndsWith(where == HoldLoopPlacement.Before ? "loop +8 bars" : "loop +12 bars", CueForgeTransitionsViewModel.Describe(decision).Label);
    }

    [Fact]
    public void Describe_AVocalClash_IsInTheReason()
    {
        var (_, detail, _) = CueForgeTransitionsViewModel.Describe(Planned(PlannedTransitionKind.Relaxed, 16, clash: true, reason: "Relaxed · 16 bars"));
        Assert.EndsWith("vocals overlap", detail);
    }

    [Fact]
    public void Describe_ASavedTransition_KeepsItsOwnLength_NotTheAutoPlansRunUp()
    {
        var decision = Planned(PlannedTransitionKind.DropSync, 48);
        decision = decision with
        {
            Path = PlaybackTransitionPath.Saved, ResolvedSource = ResolvedTransitionSource.Container,
            Plan = decision.Plan! with { RunUpBars = 32 },
        };

        var (label, _, _) = CueForgeTransitionsViewModel.Describe(decision);

        Assert.Contains("48 bars", label);
        Assert.DoesNotContain("run-up", label);
    }

    [Fact]
    public void Describe_ALongDoubleDrop_ShowsTheRunUpNotTheCombined48BarWindow()
    {
        var decision = Planned(PlannedTransitionKind.DropSync, 48);
        decision = decision with { Plan = decision.Plan! with { RunUpBars = 32, Reason = "Drop Sync · both drops land together (32+16 bars)" } };

        var (label, detail, _) = CueForgeTransitionsViewModel.Describe(decision);

        Assert.Contains("32-bar run-up", label);
        Assert.DoesNotContain("48 bars", label);
        Assert.Contains("32+16 bars", detail);
    }

    [Theory]
    [InlineData(ResolvedTransitionSource.Container, "Yours · Drop Sync · 16 bars")]
    [InlineData(ResolvedTransitionSource.PairDefault, "Earlier mix · Drop Sync · 16 bars")]
    public void Describe_ASavedTransition_IsMarkedAsSaved(ResolvedTransitionSource source, string expected)
    {
        var decision = new PlaybackTransitionDecision(PlaybackTransitionPath.Saved,
            TransitionPresetLibrary.Build("Drop Sync", null, 16), "Drop Sync", 10, 20, 174, 174, source, null, null, null);

        var (label, _, saved) = CueForgeTransitionsViewModel.Describe(decision);

        Assert.Equal(expected, label);
        Assert.True(saved);
    }

    [Fact]
    public void Describe_TheEchoOutFallback_SaysWhy()
    {
        var unanalysed = new PlaybackTransitionDecision(PlaybackTransitionPath.EchoOutFallback,
            TransitionPresetLibrary.BuildUnreadyFallback(), "EchoOut", null, null, 174, 174, ResolvedTransitionSource.Auto, null, null, null);
        var tempoJump = unanalysed with { Plan = new TransitionPlan(PlannedTransitionKind.Relaxed, 0, 0, 16, 0, false, "r") };

        Assert.Equal("Auto · echo-out", CueForgeTransitionsViewModel.Describe(unanalysed).Label);
        Assert.Contains("isn't analysed", CueForgeTransitionsViewModel.Describe(unanalysed).Detail);
        Assert.Contains("tempos are too far apart", CueForgeTransitionsViewModel.Describe(tempoJump).Detail);
    }

    [Fact]
    public async Task Refresh_ConnectsEachTrackToTheNext_AndNotTheLast()
    {
        var rows = new List<CueBrowserItem> { Row("a"), Row("b"), Row("c") };
        var asked = new List<(string?, string?)>();
        var vm = new CueForgeTransitionsViewModel((o, i, _) =>
        {
            asked.Add((o.TrackHash, i.TrackHash));
            return Task.FromResult(Planned(PlannedTransitionKind.DropHandover, 16));
        }, null, null, NullLogger.Instance);

        await vm.RefreshAsync(Playlist, rows);

        Assert.Equal(new[] { ("a", "b"), ("b", "c") }, asked.Select(p => (p.Item1!, p.Item2!)));
        Assert.Equal("Auto · Drop Handover · 16 bars", rows[0].NextTransition!.Label);
        Assert.NotNull(rows[1].NextTransition);
        Assert.Null(rows[2].NextTransition);
        Assert.True(rows[0].HasConnector);
    }

    [Fact]
    public async Task Refresh_ATrackOutsideThePlaylist_GetsNoConnector()
    {
        var rows = new List<CueBrowserItem> { Row("a"), Row("b", inPlaylist: false) };
        var vm = new CueForgeTransitionsViewModel((_, _, _) => Task.FromResult(Planned(PlannedTransitionKind.Relaxed, 16)), null, null, NullLogger.Instance);

        await vm.RefreshAsync(Playlist, rows);

        Assert.Null(rows[0].NextTransition);
    }

    [Fact]
    public async Task Refresh_APlanThatFails_ShowsAnHonestConnector_NotNothing()
    {
        var rows = new List<CueBrowserItem> { Row("a"), Row("b") };
        var vm = new CueForgeTransitionsViewModel((_, _, _) => throw new InvalidOperationException("db gone"), null, null, NullLogger.Instance);

        await vm.RefreshAsync(Playlist, rows);

        Assert.Equal("Transition unknown", rows[0].NextTransition!.Label);
    }

    [Fact]
    public async Task Clear_AbandonsAPlanStillRunning()
    {
        var rows = new List<CueBrowserItem> { Row("a"), Row("b"), Row("c") };
        var gate = new TaskCompletionSource<PlaybackTransitionDecision>();
        var vm = new CueForgeTransitionsViewModel((_, _, _) => gate.Task, null, null, NullLogger.Instance);

        var running = vm.RefreshAsync(Playlist, rows);
        vm.Clear();
        gate.SetResult(Planned(PlannedTransitionKind.Relaxed, 16));
        await running;

        Assert.All(rows, r => Assert.Null(r.NextTransition));
    }

    [Fact]
    public async Task ASupersededRefresh_CannotBecomeNewestByStartingItsWorkerLater()
    {
        var oldRows = new List<CueBrowserItem> { Row("old-a"), Row("old-b") };
        var newRows = new List<CueBrowserItem> { Row("new-a"), Row("new-b") };
        var vm = new CueForgeTransitionsViewModel(
            (_, _, _) => Task.FromResult(Planned(PlannedTransitionKind.Relaxed, 16)), null, null, NullLogger.Instance);

        // Claim both requests on the calling thread, as the view model does, then start the OLD
        // worker last. It must remain stale instead of incrementing itself into "latest".
        var oldRequest = vm.BeginRefresh(Playlist, oldRows);
        var newRequest = vm.BeginRefresh(Playlist, newRows);
        await vm.RefreshAsync(oldRequest);
        await vm.RefreshAsync(newRequest);

        Assert.All(oldRows, r => Assert.Null(r.NextTransition));
        Assert.NotNull(newRows[0].NextTransition);
    }

    [Fact]
    public async Task BeginningANewRefresh_CancelsTheOldRequest()
    {
        var rows = new List<CueBrowserItem> { Row("a"), Row("b") };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new CueForgeTransitionsViewModel(async (_, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Planned(PlannedTransitionKind.Relaxed, 16);
        }, null, null, NullLogger.Instance);

        var request = vm.BeginRefresh(Playlist, rows);
        var running = vm.RefreshAsync(request);
        await started.Task;
        vm.BeginRefresh(Playlist, new List<CueBrowserItem> { Row("c"), Row("d") });
        await running;

        Assert.True(request.CancellationToken.IsCancellationRequested);
        Assert.All(rows, r => Assert.Null(r.NextTransition));
    }

    // ── Mix view (CM1) ────────────────────────────────────────────────────

    /// <summary>Four playlist rows with a real editor on mocks, and what the host was told.</summary>
    private static async Task<(CueForgeTransitionsViewModel Vm, List<CueBrowserItem> Rows, List<string> Opened)> MixViewAsync(int count = 4)
    {
        var rows = new[] { "A", "B", "C", "D" }.Take(count).Select(t => Row("hash-" + t)).ToList();
        var library = new Mock<ILibraryService>();
        library.Setup(l => l.LoadPlaylistTracksAsync(It.IsAny<Guid>())).ReturnsAsync(() => rows.Select(r =>
        {
            var track = TransitionDeckControlsTests.Track(Playlist, r.GlobalId[5..]);
            track.Id = r.PlaylistTrackId!.Value;
            return track;
        }).ToList());
        var opened = new List<string>();
        var vm = new CueForgeTransitionsViewModel((_, _, _) => Task.FromResult(Planned(PlannedTransitionKind.Relaxed, 16)),
            null, () => TransitionDeckControlsTests.Editor(library.Object), NullLogger.Instance)
        {
            PairOpened = (o, i) => opened.Add($"{o.GlobalId[5..]}{i.GlobalId[5..]}"),
        };
        await vm.RefreshAsync(Playlist, rows);
        return (vm, rows, opened);
    }

    [Theory]
    [InlineData("hash-B", "BC", "Transition 2 of 3")]
    [InlineData("hash-D", "CD", "Transition 3 of 3")] // the last track has only a transition into it
    [InlineData("not-in-the-list", "AB", "Transition 1 of 3")]
    public async Task MixView_OpensAtTheOpenTracksTransition(string openTrack, string pair, string position)
    {
        var (vm, _, opened) = await MixViewAsync();

        await vm.OpenAroundAsync(openTrack);

        Assert.True(vm.IsMixView);
        Assert.False(vm.IsCuesView);
        Assert.Equal(pair, opened.Single());
        Assert.Equal(position, vm.PairPosition);
        Assert.True(vm.Inspector!.HasLoadedPair);
        Assert.True(vm.Inspector.CuesAreDraggable);
    }

    [Fact]
    public async Task MixView_StepsThroughTheTransitions_AndStopsAtBothEnds()
    {
        var (vm, _, opened) = await MixViewAsync();
        await vm.OpenAroundAsync("hash-A");
        Assert.False(vm.CanGoPrevious);

        await vm.NextTransitionCommand.Execute();
        await vm.NextTransitionCommand.Execute();
        Assert.False(vm.CanGoNext);
        await vm.PreviousTransitionCommand.Execute();

        Assert.Equal(new[] { "AB", "BC", "CD", "BC" }, opened);
    }

    [Fact]
    public async Task MixView_WithoutTwoTracks_SaysWhy_InsteadOfAnEmptyEditor()
    {
        var (one, _, _) = await MixViewAsync(1);
        await one.OpenAroundAsync("hash-A");
        Assert.True(one.IsMixView);
        Assert.True(one.HasNoPair);
        Assert.Contains("needs two", one.EmptyText);

        var (none, _, _) = await MixViewAsync();
        none.Clear(); // a library list: its tracks have no transitions
        await none.OpenAroundAsync("hash-A");
        Assert.True(none.HasNoPair);
        Assert.Contains("Pick a playlist", none.EmptyText);
    }

    [Fact]
    public async Task MixView_LeavingAnUnsavedPair_AsksOnce_AndComingBackToItKeepsTheChanges()
    {
        var (vm, _, _) = await MixViewAsync();
        var asked = new List<string>();
        vm.AskToSave = pair => { asked.Add(pair); return Task.FromResult(false); };
        await vm.OpenAroundAsync("hash-A");
        vm.Inspector!.SetMixInAtCommand.Execute(60).Subscribe();
        Assert.True(vm.Inspector.IsDirty);
        double changed = vm.Inspector.TargetTriggerSeconds;

        await vm.ShowCuesAsync();
        Assert.True(vm.IsCuesView);
        await vm.OpenAroundAsync("hash-A");
        Assert.Equal(changed, vm.Inspector.TargetTriggerSeconds);
        Assert.Empty(asked);

        await vm.NextTransitionCommand.Execute();
        Assert.Equal(new[] { "hash-A → hash-B" }, asked);
        Assert.Equal("Transition 2 of 3", vm.PairPosition);
    }

    [Fact]
    public async Task MixView_StaysOnTheCues_WhenTheirSaveFails()
    {
        var (vm, _, opened) = await MixViewAsync();
        vm.BeforeOpen = () => Task.FromResult(false);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await vm.OpenAroundAsync("hash-A");

        Assert.False(vm.IsMixView);
        Assert.Empty(opened);
        Assert.Contains(nameof(vm.IsCuesView), raised); // the pressed switch goes back
    }

    [Fact]
    public void AFilteredList_HidesTheConnectors()
    {
        var row = Row("a");
        row.NextTransition = new CueTransitionConnector("Auto · Relaxed · 16 bars", "", false, ReactiveUI.ReactiveCommand.Create(() => { }));

        row.ConnectorsShown = false;

        Assert.False(row.HasConnector);
    }

    [Fact]
    public void HidingConnectorsOnARowWithoutOne_RaisesNoNotification()
    {
        var row = Row("a");
        int changed = 0;
        row.PropertyChanged += (_, _) => changed++;

        row.ConnectorsShown = false;

        Assert.Equal(0, changed);
    }

    [Fact]
    public void ToPair_ReadsTheSameFieldsAsThePlayersQueue()
    {
        var row = Row("a");
        var pair = CueForgeTransitionsViewModel.ToPair(row);

        Assert.Equal(row.PlaylistTrackId, pair.ItemId);
        Assert.Equal(Playlist, pair.PlaylistId);
        Assert.Equal("a", pair.TrackHash);
        Assert.Equal(SLSKDONET.Utils.KeyConverter.ToCamelot("Am"), pair.CamelotKey);
        Assert.Equal(0.7, pair.Energy);
        Assert.Equal(174, pair.FileBpm);
    }
}

using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Library;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>The Analysis page's tabs and its To do list.</summary>
[Collection(NonParallelCollection.Name)]
public class AnalysisPageTabsTests : IDisposable
{
    private readonly EventBusService _bus = new();
    private readonly AnalysisPageViewModel _vm;

    public AnalysisPageTabsTests()
    {
        _vm = new AnalysisPageViewModel(_bus, new LifecycleProjectionService(new Mock<ILibraryService>().Object));
        _vm.OptionalModelsRecommendationProvider = () => null; // whatever is installed here must not add a row
        _vm.RefreshOptionalModelsBanner();

        Add(new AnalysisTrackItem("a1", "Disclosure", "Latch", bpm: 122.0, musicalKey: "4A",
            analysisData: new AnalysisData { Mechanics = new() { Bpm = 122.0, KeyScale = "4A" } }));
        Add(new AnalysisTrackItem("n1", "Bicep", "Glue"));
        Add(new AnalysisTrackItem("n2", "Bonobo", "Kiara"));
        Add(new AnalysisTrackItem("n3", "Caribou", "Odessa"));
    }

    private void Add(AnalysisTrackItem track)
    {
        _vm.HookTrack(track);
        _vm.LibraryTracks.Add(track);
    }

    public void Dispose()
    {
        _vm.Dispose();
        _bus.Dispose();
    }

    [Fact]
    public void Opens_on_Insights_and_a_checked_chip_selects_its_tab()
    {
        Assert.Equal(AnalysisTab.Insights, _vm.ActiveTab);

        _vm.IsToDoTab = true;
        Assert.Equal(AnalysisTab.ToDo, _vm.ActiveTab);
        Assert.False(_vm.IsInsightsTab);

        // The chip that lost its check reports false: that must not move the page anywhere.
        _vm.IsInsightsTab = false;
        Assert.Equal(AnalysisTab.ToDo, _vm.ActiveTab);
    }

    [Fact]
    public void ShowTab_switches_tab()
    {
        _vm.ShowTabCommand.Execute(AnalysisTab.Queue).Subscribe();
        Assert.True(_vm.IsQueueTab);

        _vm.ShowTabCommand.Execute(AnalysisTab.Insights).Subscribe();
        Assert.True(_vm.IsInsightsTab);
    }

    [Fact]
    public void To_do_counts_the_unanalysed_tracks_that_are_not_queued()
    {
        Assert.Equal(3, _vm.UnqueuedUnanalysedCount);
        Assert.True(_vm.ShowAnalyseToDo);
        Assert.Equal("3 tracks have no analysis yet", _vm.AnalyseToDoText);
        // The sample analysed track carries only BPM and key, so it also counts as incomplete.
        Assert.True(_vm.ShowIncompleteToDo);
        Assert.Equal(2, _vm.ToDoCount);

        _vm.AddToQueue(_vm.LibraryTracks.Single(t => t.TrackId == "n1"));
        Assert.Equal(2, _vm.UnqueuedUnanalysedCount);
    }

    /// <summary>"Start analysis" was greyed out with an empty queue, also while tracks still needed it.</summary>
    [Fact]
    public async Task Start_analysis_with_an_empty_queue_takes_the_unanalysed_tracks()
    {
        Assert.Empty(_vm.AnalysisQueue);
        Assert.True(_vm.CanStartAnalysis);

        await _vm.StartAnalysisCommand.Execute();

        Assert.Equal(new[] { "n1", "n2", "n3" }, _vm.AnalysisQueue.Select(t => t.TrackId).OrderBy(id => id));
        Assert.True(_vm.IsProcessing);
        Assert.False(_vm.CanStartAnalysis);
    }

    [Fact]
    public async Task Analyse_queues_every_unanalysed_track_even_outside_the_search_and_starts()
    {
        _vm.SearchText = "Bicep";
        var requested = new System.Collections.Generic.List<string>();
        using var sub = _bus.GetEvent<TrackAnalysisRequestedEvent>().Subscribe(e => requested.Add(e.TrackGlobalId));

        await _vm.AnalyseUnanalysedAsync();

        Assert.Equal(new[] { "n1", "n2", "n3" }, _vm.AnalysisQueue.Select(t => t.TrackId).OrderBy(id => id));
        Assert.Equal(new[] { "n1", "n2", "n3" }, requested.OrderBy(id => id));
        Assert.True(_vm.IsProcessing);
        Assert.False(_vm.ShowAnalyseToDo);
        Assert.Equal(1, _vm.ToDoCount); // only the incomplete one is left
        Assert.True(_vm.IsAnyWorkRunning);
    }

    [Fact]
    public void Nothing_to_do_without_unanalysed_tracks_or_known_problems()
    {
        _vm.LibraryTracks.Clear();

        Assert.False(_vm.HasToDo);
        Assert.False(_vm.HasFileProblems);
        Assert.False(_vm.HasBackgroundJobs);
    }
}

using System;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Test-drive finding (2026-11-28): the Transitions page opened with the first playlist shown as
/// chosen but not loaded ("Choose a playlist…" under a chosen playlist), and picking that same
/// playlist again did nothing.
/// </summary>
public sealed class FlowBuilderPlaylistPickTests
{
    private static PlaylistJob Job(string title) => new() { Id = Guid.NewGuid(), SourceTitle = title };

    [Fact]
    public void FirstVisit_WithNothingRemembered_SelectsNothing_InsteadOfTheFirstPlaylist()
    {
        var a = Job("A");
        Assert.Null(FlowBuilderViewModel.ChooseInitialPlaylist(new[] { a, Job("B") }, persistedId: null, current: null));
    }

    [Fact]
    public void TheRememberedPlaylist_IsReopened()
    {
        var a = Job("A");
        var b = Job("B");
        Assert.Same(b, FlowBuilderViewModel.ChooseInitialPlaylist(new[] { a, b }, b.Id.ToString(), current: null));
    }

    [Fact]
    public void TheOpenPlaylist_StaysOpen_WhenTheListRefreshes_AndIsDroppedWhenItIsGone()
    {
        var a = Job("A");
        var refreshedA = new PlaylistJob { Id = a.Id, SourceTitle = "A" };
        Assert.Same(refreshedA, FlowBuilderViewModel.ChooseInitialPlaylist(new[] { refreshedA }, null, current: a));
        Assert.Null(FlowBuilderViewModel.ChooseInitialPlaylist(new[] { Job("B") }, null, current: a));
    }

    [Fact]
    public void PickingTheSelectedPlaylist_LoadsIt_WhenItNeverLoaded()
    {
        var a = Job("A");
        Assert.True(FlowBuilderViewModel.ShouldLoadOnPick(a, selected: a, loadedId: null));
        Assert.False(FlowBuilderViewModel.ShouldLoadOnPick(a, selected: a, loadedId: a.Id)); // already showing it
        Assert.True(FlowBuilderViewModel.ShouldLoadOnPick(Job("B"), selected: a, loadedId: a.Id));
        Assert.False(FlowBuilderViewModel.ShouldLoadOnPick(null, selected: a, loadedId: a.Id));
    }
}

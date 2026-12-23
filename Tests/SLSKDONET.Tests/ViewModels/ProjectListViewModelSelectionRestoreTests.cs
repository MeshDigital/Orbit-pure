using System;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.ViewModels.Library;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

public class ProjectListViewModelSelectionRestoreTests
{
    [Fact]
    public void ReloadedProjectWithSameId_ReplacesStaleSelectedInstance()
    {
        var selected = CreatePlaylist("Selected");
        var reloaded = CreatePlaylist("Selected reloaded", selected.Id);
        var other = CreatePlaylist("Other");

        var restored = ProjectListViewModel.FindRestoredSelection(
            new[] { other, reloaded }, selected, CreateAllTracks());

        Assert.Same(reloaded, restored);
        Assert.NotSame(selected, restored);
    }

    [Fact]
    public void AllTracksSelection_SurvivesProjectReload()
    {
        var previousAllTracks = CreateAllTracks();
        var currentAllTracks = CreateAllTracks();

        var restored = ProjectListViewModel.FindRestoredSelection(
            new[] { CreatePlaylist("Playlist") }, previousAllTracks, currentAllTracks);

        Assert.Same(currentAllTracks, restored);
    }

    [Fact]
    public void DeletedSelection_FallsBackToFirstAvailableProject()
    {
        var deleted = CreatePlaylist("Deleted");
        var first = CreatePlaylist("First");
        var second = CreatePlaylist("Second");

        var restored = ProjectListViewModel.FindRestoredSelection(
            new[] { first, second }, deleted, CreateAllTracks());

        Assert.Same(first, restored);
    }

    [Fact]
    public void NoCurrentSelection_OpensAllTracksByDefault()
    {
        // It used to open the first playlist, jumping away from All tracks (already loaded at
        // startup) on the first Library visit.
        var allTracks = CreateAllTracks();

        var restored = ProjectListViewModel.FindRestoredSelection(
            new[] { CreatePlaylist("First"), CreatePlaylist("Second") }, null, allTracks);

        Assert.Same(allTracks, restored);
    }

    [Fact]
    public void NoCurrentSelection_FollowsTheStartViewSetting()
    {
        var older = CreatePlaylist("Older", createdAt: new DateTime(2026, 1, 1));
        var newest = CreatePlaylist("Newest", createdAt: new DateTime(2026, 12, 20));
        var allTracks = CreateAllTracks();
        var projects = new[] { older, newest }; // sidebar order isn't age order

        Assert.Same(newest, ProjectListViewModel.FindRestoredSelection(projects, null, allTracks, LibraryStartView.NewestPlaylist));
        Assert.Same(older, ProjectListViewModel.FindRestoredSelection(projects, null, allTracks, LibraryStartView.LastOpened, older.Id));
        Assert.Same(allTracks, ProjectListViewModel.FindRestoredSelection(projects, null, allTracks, LibraryStartView.AllTracks, older.Id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")] // All tracks was open
    [InlineData("5b2f5a4e-0000-0000-0000-000000000001")] // that playlist was deleted since
    public void LastOpened_WithoutAnExistingPlaylist_OpensAllTracks(string? lastOpened)
    {
        var allTracks = CreateAllTracks();
        var chosen = ProjectListViewModel.ChooseStartView(
            new[] { CreatePlaylist("Other") }, allTracks, LibraryStartView.LastOpened,
            lastOpened is null ? null : Guid.Parse(lastOpened));

        Assert.Same(allTracks, chosen);
    }

    [Fact]
    public void NewestPlaylist_WithNoPlaylists_OpensAllTracks()
    {
        var allTracks = CreateAllTracks();
        Assert.Same(allTracks, ProjectListViewModel.ChooseStartView(Array.Empty<PlaylistJob>(), allTracks, LibraryStartView.NewestPlaylist, null));
    }

    private static PlaylistJob CreatePlaylist(string title, Guid? id = null, DateTime? createdAt = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        CreatedAt = createdAt ?? DateTime.UtcNow,
        SourceTitle = title,
        SourceType = "Test"
    };

    private static PlaylistJob CreateAllTracks() => new()
    {
        Id = Guid.Empty,
        SourceTitle = "All Tracks",
        SourceType = "Global Library"
    };
}

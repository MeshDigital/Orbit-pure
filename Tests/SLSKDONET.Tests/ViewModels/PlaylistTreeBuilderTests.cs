using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Library;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Every library reload makes new playlist objects. The sidebar tree used to get all-new nodes for
/// them, so it dropped and rebuilt every row (about a second of UI work per reload while analysis
/// re-filed tracks). Kept nodes mean an unchanged sidebar changes nothing.
/// </summary>
public sealed class PlaylistTreeBuilderTests
{
    private static readonly Guid FolderId = Guid.NewGuid();
    private static readonly Guid[] PlaylistIds = { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

    /// <summary>What one load from the database gives: new objects with the same ids.</summary>
    private static (List<PlaylistFolder> Folders, List<LibraryPlaylistCardViewModel> Cards) Load(params int[] order)
    {
        var folders = new List<PlaylistFolder> { new() { Id = FolderId, Name = "Sets" } };
        var cards = order.Select(i => new LibraryPlaylistCardViewModel(new PlaylistJob
        {
            Id = PlaylistIds[i],
            SourceTitle = $"Playlist {i}",
            SourceType = "Manual",
            FolderId = i == 2 ? FolderId : null,
        })).ToList();
        return (folders, cards);
    }

    private static List<NotifyCollectionChangedAction> Watch(ObservableCollection<PlaylistTreeNodeViewModel> list)
    {
        var changes = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => changes.Add(e.Action);
        return changes;
    }

    [Fact]
    public void Dividers_StandWhereTheyWerePut_AndKeepTheirRowOverAReload()
    {
        var builder = new PlaylistTreeBuilder();
        var roots = new ObservableCollection<PlaylistTreeNodeViewModel>();
        PlaylistJob Line(string name, int order, Guid? folder = null, Guid? id = null) => new()
            { Id = id ?? Guid.NewGuid(), SourceTitle = name, SourceType = PlaylistJob.DividerSourceType, ManualSortOrder = order, FolderId = folder };
        var (folders, cards) = Load(0, 1, 2);
        (cards[0].Model.ManualSortOrder, cards[1].Model.ManualSortOrder, cards[2].Model.ManualSortOrder) = (0, 2, 4);
        var house = Line("House", 1);
        builder.Rebuild(folders, cards, roots, new[] { Line("", 5, FolderId), house });

        Assert.Equal(new[] { "Sets", "Playlist 0", "House", "Playlist 1" }, roots.Select(n => n.DisplayName));
        Assert.Equal(new[] { "Playlist 2", "" }, ((PlaylistTreeFolderNodeViewModel)roots[0]).ChildNodes.Select(n => n.DisplayName));

        var row = roots[2];
        (folders, cards) = Load(0, 1, 2);
        (cards[0].Model.ManualSortOrder, cards[1].Model.ManualSortOrder, cards[2].Model.ManualSortOrder) = (0, 2, 4);
        builder.Rebuild(folders, cards, roots, new[] { Line("Techno", 1, id: house.Id) });
        Assert.Same(row, roots[2]);
        Assert.Equal("Techno", row.DisplayName);
    }

    [Fact]
    public void Reload_KeepsEveryNode_AndChangesNoCollection()
    {
        var builder = new PlaylistTreeBuilder();
        var roots = new ObservableCollection<PlaylistTreeNodeViewModel>();
        var (folders, cards) = Load(0, 1, 2);
        builder.Rebuild(folders, cards, roots);

        var before = roots.ToList();
        var folder = Assert.IsType<PlaylistTreeFolderNodeViewModel>(roots[0]);
        var inFolder = Assert.IsType<PlaylistTreeCardNodeViewModel>(Assert.Single(folder.ChildNodes));
        var rootChanges = Watch(roots);
        var folderChanges = new List<NotifyCollectionChangedAction>();
        folder.ChildNodes.CollectionChanged += (_, e) => folderChanges.Add(e.Action);
        var raised = new List<string?>();
        ((PlaylistTreeCardNodeViewModel)roots[1]).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        var (newFolders, newCards) = Load(0, 1, 2);
        builder.Rebuild(newFolders, newCards, roots);

        Assert.Equal(before, roots.ToList());
        Assert.Empty(rootChanges);
        Assert.Empty(folderChanges);
        Assert.Same(inFolder, Assert.Single(folder.ChildNodes));

        // The kept nodes now show the new objects.
        Assert.Same(newFolders[0], folder.Folder);
        Assert.Same(newCards[0], ((PlaylistTreeCardNodeViewModel)roots[1]).Card);
        Assert.Same(newCards[2], inFolder.Card);
        Assert.Contains(nameof(PlaylistTreeCardNodeViewModel.Card), raised);
    }

    [Fact]
    public void Reload_WithANewOrder_MovesTheSameNodes()
    {
        var builder = new PlaylistTreeBuilder();
        var roots = new ObservableCollection<PlaylistTreeNodeViewModel>();
        var (folders, cards) = Load(0, 1, 2);
        builder.Rebuild(folders, cards, roots);
        var first = (PlaylistTreeCardNodeViewModel)roots[1];
        var second = (PlaylistTreeCardNodeViewModel)roots[2];

        var (newFolders, newCards) = Load(1, 0, 2);
        builder.Rebuild(newFolders, newCards, roots);

        Assert.Same(second, roots[1]);
        Assert.Same(first, roots[2]);
        Assert.Equal(PlaylistIds[1], second.Card.Id);
    }

    [Fact]
    public void Reload_AddsAndRemovesOnlyWhatChanged_AndMatchesAFreshBuild()
    {
        var builder = new PlaylistTreeBuilder();
        var roots = new ObservableCollection<PlaylistTreeNodeViewModel>();
        var (folders, cards) = Load(0, 1, 2);
        builder.Rebuild(folders, cards, roots);
        var kept = roots[1];

        // Playlist 1 removed; the folder playlist moves to the root.
        var (newFolders, newCards) = Load(0, 2);
        newCards[1].Model.FolderId = null;
        builder.Rebuild(newFolders, newCards, roots);

        var fresh = new ObservableCollection<PlaylistTreeNodeViewModel>();
        new PlaylistTreeBuilder().Rebuild(newFolders, newCards, fresh);

        Assert.Same(kept, roots[1]);
        Assert.Equal(Shape(fresh), Shape(roots));
        Assert.Empty(((PlaylistTreeFolderNodeViewModel)roots[0]).ChildNodes);
    }

    [Fact]
    public void TheSamePlaylistTwice_GetsTwoNodes()
    {
        var builder = new PlaylistTreeBuilder();
        var roots = new ObservableCollection<PlaylistTreeNodeViewModel>();
        var (folders, cards) = Load(0, 0);

        builder.Rebuild(folders, cards, roots);

        Assert.Equal(3, roots.Count);
        Assert.NotSame(roots[1], roots[2]);
    }

    private static string Shape(IEnumerable<PlaylistTreeNodeViewModel> nodes) =>
        string.Join(",", nodes.Select(n => n is PlaylistTreeFolderNodeViewModel f
            ? $"{f.DisplayName}[{Shape(f.ChildNodes)}]"
            : n.DisplayName));
}

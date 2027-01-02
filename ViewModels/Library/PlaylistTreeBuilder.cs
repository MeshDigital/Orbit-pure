using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using SLSKDONET.Models;

namespace SLSKDONET.ViewModels.Library;

/// <summary>
/// Builds the playlist sidebar tree from the folders and the (filtered) playlist cards, keeping the
/// node objects of playlists and folders that were already there.
///
/// Every library reload makes new playlist and card objects. Building new nodes for them made the
/// sidebar drop and rebuild every row — each row a template with a right-click menu of ~25 items —
/// which cost the UI thread about a second per reload while analysis was re-filing tracks. Kept
/// nodes get the new card or folder swapped in, and the visible collections are changed only
/// where the order or membership really changed.
/// </summary>
internal sealed class PlaylistTreeBuilder
{
    private Dictionary<Guid, PlaylistTreeFolderNodeViewModel> _folders = new();
    private Dictionary<Guid, PlaylistTreeCardNodeViewModel> _cards = new();
    private Dictionary<Guid, PlaylistTreeDividerNodeViewModel> _dividers = new();

    public void Rebuild(
        IEnumerable<PlaylistFolder> folders,
        IEnumerable<LibraryPlaylistCardViewModel> cards,
        ObservableCollection<PlaylistTreeNodeViewModel> roots,
        IReadOnlyList<PlaylistJob>? dividers = null)
    {
        var folderList = folders.ToList();

        var folderNodes = new Dictionary<Guid, PlaylistTreeFolderNodeViewModel>();
        foreach (var folder in folderList)
        {
            if (folderNodes.ContainsKey(folder.Id)) continue;
            if (_folders.TryGetValue(folder.Id, out var node)) node.Folder = folder;
            else node = new PlaylistTreeFolderNodeViewModel(folder);
            folderNodes[folder.Id] = node;
        }

        // Children: sub-folders in folder order, then playlists in card order with the lines between them.
        var children = folderNodes.Keys.ToDictionary(id => id, _ => new List<PlaylistTreeNodeViewModel>());
        var placed = new HashSet<Guid>();
        foreach (var folder in folderList)
        {
            if (!placed.Add(folder.Id)) continue;
            if (folder.ParentFolderId is { } parentId && children.TryGetValue(parentId, out var siblings))
                siblings.Add(folderNodes[folder.Id]);
        }

        var cardNodes = new Dictionary<Guid, PlaylistTreeCardNodeViewModel>();
        var dividerNodes = new Dictionary<Guid, PlaylistTreeDividerNodeViewModel>();
        var rootCards = new List<PlaylistTreeNodeViewModel>();
        foreach (var (card, divider) in WithDividers(cards, c => c.Model.ManualSortOrder, dividers ?? Array.Empty<PlaylistJob>()))
        {
            if (card is null)
            {
                if (_dividers.TryGetValue(divider!.Id, out var line)) line.Update(divider);
                else line = new PlaylistTreeDividerNodeViewModel(divider);
                if (!dividerNodes.TryAdd(divider.Id, line)) continue;
                Place(divider.FolderId, line);
                continue;
            }

            PlaylistTreeCardNodeViewModel node;
            if (cardNodes.ContainsKey(card.Id))
            {
                // The same playlist twice must never share one node: a tree can't show one item twice.
                node = new PlaylistTreeCardNodeViewModel(card);
            }
            else
            {
                if (_cards.TryGetValue(card.Id, out var kept)) { node = kept; node.Card = card; }
                else node = new PlaylistTreeCardNodeViewModel(card);
                cardNodes[card.Id] = node;
            }

            Place(card.Model.FolderId, node);
        }

        void Place(Guid? folder, PlaylistTreeNodeViewModel node)
        {
            if (folder is { } folderId && children.TryGetValue(folderId, out var inFolder)) inFolder.Add(node);
            else rootCards.Add(node);
        }

        foreach (var (id, node) in folderNodes)
            SyncTo(node.ChildNodes, children[id]);

        var newRoots = new List<PlaylistTreeNodeViewModel>();
        newRoots.AddRange(folderList
            .Where(f => f.ParentFolderId == null)
            .DistinctBy(f => f.Id)
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => (PlaylistTreeNodeViewModel)folderNodes[f.Id]));
        newRoots.AddRange(rootCards);
        SyncTo(roots, newRoots);

        _folders = folderNodes;
        _cards = cardNodes;
        _dividers = dividerNodes;
    }

    /// <summary>
    /// The playlists in the order they are in, with each line before the first playlist that comes after it.
    /// Playlists keep their own order: a playlist that was just added sits at the top without a number yet.
    /// </summary>
    internal static IEnumerable<(T? Playlist, PlaylistJob? Divider)> WithDividers<T>(
        IEnumerable<T> playlists, Func<T, int> order, IEnumerable<PlaylistJob> dividers) where T : class
    {
        var lines = new Queue<PlaylistJob>(dividers.OrderBy(d => d.ManualSortOrder));
        foreach (var playlist in playlists)
        {
            while (lines.TryPeek(out var line) && line.ManualSortOrder < order(playlist)) yield return (null, lines.Dequeue());
            yield return (playlist, null);
        }
        while (lines.TryDequeue(out var rest)) yield return (null, rest);
    }

    /// <summary>
    /// Makes <paramref name="target"/> hold <paramref name="desired"/> in order, by moving, inserting
    /// and removing items: a list that did not change raises no change at all.
    /// </summary>
    internal static void SyncTo<T>(ObservableCollection<T> target, IReadOnlyList<T> desired) where T : class
    {
        for (var i = 0; i < desired.Count; i++)
        {
            var want = desired[i];
            if (i < target.Count && ReferenceEquals(target[i], want)) continue;

            var at = -1;
            for (var j = i + 1; j < target.Count; j++)
            {
                if (ReferenceEquals(target[j], want)) { at = j; break; }
            }

            if (at >= 0) target.Move(at, i);
            else target.Insert(i, want);
        }

        while (target.Count > desired.Count)
            target.RemoveAt(target.Count - 1);
    }
}

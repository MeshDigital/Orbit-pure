using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;
using SLSKDONET.Services.Rekordbox;

namespace SLSKDONET.ViewModels.Library;

/// <summary>
/// Lines between playlists in the sidebar. A line has a place, a folder and a drag like a playlist, but it is kept
/// out of <see cref="AllProjects"/>: everything that picks, counts or plays playlists reads that list.
/// </summary>
public partial class ProjectListViewModel
{
    private List<PlaylistJob> _dividers = new();

    public ICommand AddDividerCommand { get; }
    public ICommand RenameDividerCommand { get; }
    public ICommand RemoveDividerCommand { get; }

    internal static bool IsDivider(PlaylistJob job) => job.SourceType == PlaylistJob.DividerSourceType;

    /// <summary>Everything in the sidebar's one order, across all folders.</summary>
    internal List<PlaylistJob> PlaylistsAndDividers() =>
        PlaylistTreeBuilder.WithDividers(AllProjects, p => p.ManualSortOrder, _dividers).Select(x => x.Playlist ?? x.Divider!).ToList();

    /// <summary>A folder with everything in it, as the sidebar shows it without a search: subfolders first, then playlists and lines.</summary>
    internal async Task<RekordboxListNode> ReadFolderAsync(PlaylistFolder folder)
    {
        var (folders, lists) = (AllFolders.ToList(), PlaylistsAndDividers());
        return await Read(folder, new HashSet<Guid>());

        async Task<RekordboxListNode> Read(PlaylistFolder parent, HashSet<Guid> seen)
        {
            var nodes = new List<RekordboxListNode>();
            if (seen.Add(parent.Id)) // a folder inside itself would never end
                foreach (var sub in folders.Where(f => f.ParentFolderId == parent.Id)) nodes.Add(await Read(sub, seen));
            foreach (var list in lists.Where(l => l.FolderId == parent.Id))
                nodes.Add(IsDivider(list) ? RekordboxListNode.Divider(list.SourceTitle)
                    : RekordboxListNode.Playlist(list.SourceTitle, await _libraryService.LoadPlaylistTracksAsync(list.Id)));
            return RekordboxListNode.Folder(parent.Name, nodes);
        }
    }

    /// <param name="below">The playlist or line the new line comes under.</param>
    private async Task ExecuteAddDividerAsync(PlaylistTreeNodeViewModel? below)
    {
        var target = below switch
        {
            PlaylistTreeCardNodeViewModel card => card.Card.Model,
            PlaylistTreeDividerNodeViewModel line => line.Divider,
            _ => null,
        };
        if (target is null) return;
        var name = await _dialogService.ShowPromptAsync("Add divider", "Name on the line (optional), such as a genre or a set:");
        if (name is null) return;

        var divider = new PlaylistJob
        {
            Id = Guid.NewGuid(),
            SourceTitle = name.Trim(),
            SourceType = PlaylistJob.DividerSourceType,
            FolderId = target.FolderId,
            ManualSortOrder = int.MaxValue, // last, until it gets its place below
        };
        try
        {
            await _libraryService.SavePlaylistDividerAsync(divider);
            _dividers.Add(divider);
            await ReorderPlaylistAsync(divider.Id, target.Id, insertAfter: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add a divider");
            _notificationService.Show("Add divider", $"The divider couldn't be added: {ex.Message}", Views.NotificationType.Error);
        }
    }

    private async Task ExecuteRenameDividerAsync(PlaylistTreeDividerNodeViewModel? node)
    {
        if (node is null) return;
        var divider = node.Divider;
        var name = await _dialogService.ShowPromptAsync("Rename divider", "Name on the line (leave empty for a plain line):", divider.SourceTitle);
        if (name is null || name.Trim() == divider.SourceTitle) return;
        var old = divider.SourceTitle;
        try
        {
            divider.SourceTitle = name.Trim();
            await _libraryService.SavePlaylistDividerAsync(divider);
        }
        catch (Exception ex)
        {
            divider.SourceTitle = old;
            _logger.LogError(ex, "Failed to rename divider {Id}", divider.Id);
            _notificationService.Show("Rename divider", $"The new name couldn't be saved: {ex.Message}", Views.NotificationType.Error);
        }
        ScheduleRebuildTree();
    }

    private async Task ExecuteRemoveDividerAsync(PlaylistTreeDividerNodeViewModel? node)
    {
        if (node is null) return;
        try
        {
            await _libraryService.DeletePlaylistDividerAsync(node.Divider.Id);
            _dividers.RemoveAll(d => d.Id == node.Divider.Id);
            ScheduleRebuildTree();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove divider {Id}", node.Divider.Id);
            _notificationService.Show("Remove divider", $"The divider couldn't be removed: {ex.Message}", Views.NotificationType.Error);
        }
    }
}

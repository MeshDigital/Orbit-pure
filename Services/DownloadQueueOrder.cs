using System;
using System.Collections.Generic;
using SLSKDONET.Models;

namespace SLSKDONET.Services;

/// <summary>
/// The order in which waiting downloads are started. One definition for the engine (which picks the
/// first) and the Download Center (which lists them), so the queue on screen is the queue that runs.
/// </summary>
public sealed class DownloadQueueOrder : IComparer<PlaylistTrack>
{
    public static readonly DownloadQueueOrder Instance = new();

    public int Compare(PlaylistTrack? x, PlaylistTrack? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return 1;
        if (y is null) return -1;

        // 0. Pinned by "first in line" / "Move to top of queue": ahead of every playlist
        var order = (y.AddedAt == DownloadManager.PinnedToTop).CompareTo(x.AddedAt == DownloadManager.PinnedToTop);
        if (order != 0) return order;
        // 1. Playlist tier (0=Critical … 3=Low)
        order = x.JobPriority.CompareTo(y.JobPriority);
        if (order != 0) return order;
        // 2. The playlist order set by dragging, within a tier
        order = x.JobManualSortOrder.CompareTo(y.JobManualSortOrder);
        if (order != 0) return order;
        // 3. Track priority (0=VIP, 1=Std, 10=BG)
        order = x.Priority.CompareTo(y.Priority);
        // 4. First in, first out
        return order != 0 ? order : x.AddedAt.CompareTo(y.AddedAt);
    }
}

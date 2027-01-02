using System;
using SLSKDONET.Views;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json; // Phase 2A: Checkpoint serialization
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Serilog.Context;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.InputParsers;
using SLSKDONET.Services.AutoDownload;
using SLSKDONET.Utils;
using SLSKDONET.Services.Models;
using SLSKDONET.Services.Downloads;
using SLSKDONET.Data.Analysis;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Services.Repositories; // [NEW] Namespace
using SLSKDONET.Services.IO; // Added explicit using
using SLSKDONET.Events;

namespace SLSKDONET.Services;

/// <summary>Auto-download / auto-upgrade event handlers — extracted from DownloadManager (#307).</summary>
public partial class DownloadManager
{
    private void OnAutoDownloadTrack(AutoDownloadTrackEvent e)
    {
        _logger.LogInformation("Auto-Download triggered for {TrackId}", e.TrackGlobalId);
        DownloadContext? ctx;
        lock (_collectionLock) ctx = _downloads.FirstOrDefault(d => d.GlobalId == e.TrackGlobalId);
        if (ctx == null) return;

        if (!string.IsNullOrWhiteSpace(e.CorrelationId))
        {
            ctx.CorrelationId = e.CorrelationId!;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                ctx.Model.Priority = 0;
                await _databaseService.UpdatePlaylistTrackPriorityAsync(ctx.Model.Id, 0);
                await UpdateStateAsync(ctx, PlaylistTrackState.Pending);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to reprioritize download-queued track {TrackId}", ctx.Model.Id);
            }
        });
    }

    private void OnAutoDownloadUpgrade(AutoDownloadUpgradeEvent e)
    {
        _logger.LogInformation("Auto-Upgrade triggered for {TrackId}", e.TrackGlobalId);
        DownloadContext? ctx;
        lock (_collectionLock) ctx = _downloads.FirstOrDefault(d => d.GlobalId == e.TrackGlobalId);
        if (ctx == null) return;

        if (!string.IsNullOrWhiteSpace(e.CorrelationId))
        {
            ctx.CorrelationId = e.CorrelationId!;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // LF6 (#348): keep the original file intact on disk until the upgraded copy finishes
                // and is verified in staging, then QualityUpgradeService swaps it in place, trashes
                // the old file to .orbit-trash/, and shifts cues/beatgrid by the measured decoder offset.
                if (!string.IsNullOrEmpty(ctx.Model.ResolvedFilePath) && File.Exists(ctx.Model.ResolvedFilePath))
                {
                    ctx.UpgradeSourcePath = ctx.Model.ResolvedFilePath;
                    ctx.OverrideCandidate = e.BestMatch; // the better copy that was found, not just any
                    ctx.OverrideIsHandPicked = false;
                }

                ctx.Model.Bitrate = null;
                ctx.Model.SpectralHash = null;
                ctx.Model.IsTrustworthy = null;

                ctx.Model.Priority = 0;
                await _databaseService.UpdatePlaylistTrackPriorityAsync(ctx.Model.Id, 0);

                await UpdateStateAsync(ctx, PlaylistTrackState.Pending);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process auto-upgrade for track {TrackId}", ctx.Model.Id);
            }
        });
    }

    /// <summary>
    /// Queues a fresh copy for tracks whose damaged or missing file was just taken out of the
    /// library. Tracks that are in a playlist reuse that row; the rest get a project of their own,
    /// because only project tracks can be downloaded.
    /// </summary>
    public async Task<int> RedownloadAsync(IReadOnlyList<CorruptFileScanEntry> entries)
    {
        var wanted = entries.Select(e => e.Hash).ToHashSet(StringComparer.Ordinal);
        var rows = (await _libraryService.GetAllPlaylistTracksAsync())
            .Where(t => t.TrackUniqueHash is { } hash && wanted.Contains(hash))
            .GroupBy(t => t.TrackUniqueHash, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        if (rows.Count > 0)
        {
            foreach (var row in rows)
            {
                CancelTrack(row.TrackUniqueHash); // a finished download of this session would be skipped
                row.Priority = 0;
                row.Status = TrackStatus.Missing;
                row.ResolvedFilePath = string.Empty;
                row.IsClearedFromDownloadCenter = false;
            }
            await _libraryService.SavePlaylistTracksAsync(rows);
            await Task.Delay(100); // let the cancellations land, as Force Redownload does
            await QueueTracksAsync(rows);
        }

        var inPlaylist = rows.Select(r => r.TrackUniqueHash).ToHashSet(StringComparer.Ordinal);
        var libraryOnly = entries
            .Where(e => !inPlaylist.Contains(e.Hash) && !string.IsNullOrWhiteSpace(e.Artist) && !string.IsNullOrWhiteSpace(e.Title))
            .ToList();
        if (libraryOnly.Count == 0) return rows.Count;

        var job = new PlaylistJob
        {
            Id = Guid.NewGuid(),
            SourceTitle = $"Replacements {DateTime.Now:yyyy-MM-dd HH:mm}",
            SourceType = "Replacement",
            DestinationFolder = string.Empty,
            CreatedAt = DateTime.UtcNow,
            DateUpdated = DateTime.UtcNow,
        };
        foreach (var e in libraryOnly)
            job.OriginalTracks.Add(new Track { Artist = e.Artist, Title = e.Title });
        var result = await QueueProject(job, userInitiated: true);
        return rows.Count + result.QueuedForDownload;
    }

    private void OnUpgradeAvailable(UpgradeAvailableEvent e)
    {
        // For now just log, could trigger a notification in future
        _logger.LogInformation("Upgrade Available (Manual Approval Needed): {TrackId} - {BestMatch}",
            e.TrackGlobalId, e.BestMatch.Filename);
    }
}

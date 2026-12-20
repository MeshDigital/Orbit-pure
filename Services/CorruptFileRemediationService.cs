using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services.Library.Files;
using SLSKDONET.Services.Library.Maintenance;

namespace SLSKDONET.Services;

/// <summary>Contract for corrupt/missing-file remediation (see <see cref="CorruptFileRemediationService"/>).</summary>
public interface ICorruptFileRemediationService
{
    Task<RemediationResult> RemediateAsync(
        IReadOnlyList<CorruptFileScanEntry> entries,
        IProgress<(int Done, int Total, string CurrentFile)>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Applies remediation actions to corrupt or missing library files.
/// For each affected track:
///   - Moves the file to the Recycle Bin (ORBIT's trash folder where there is none)
///   - Keeps the LibraryEntryEntity row (rating, liked, colour, play count, comments, hand-set
///     BPM/key/energy, date added) and marks it not on disk and not analysed; the finished
///     download updates that same row (same track ID) with the new file
///   - Resets PlaylistTrackEntity → Missing so the download queue re-acquires it
///   - Clears LocalFilePath on TrackEntity
///   - Deletes AudioAnalysisEntity + AudioFeaturesEntity — this also wipes the waveform blob,
///     energy curve, beatgrid, and every other cached analysis artifact stored on that row
///     (re-generated after re-download), so a stale waveform/BPM/cue display can't linger
///   - Queues the track for download again
///   - Publishes LibraryEntryDeletedEvent per track so any open view (Analysis page, Cue Forge,
///     Workstation) still holding that track's data in memory can react and clear it too, instead
///     of silently continuing to show a waveform/analysis that no longer matches what's in the DB
/// </summary>
public sealed class CorruptFileRemediationService : ICorruptFileRemediationService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IEventBus _eventBus;
    private readonly ILogger<CorruptFileRemediationService> _logger;
    private readonly IFileRecycler _recycler;
    private readonly AppConfig _config;
    private readonly Func<IReadOnlyList<CorruptFileScanEntry>, Task<int>> _redownload;

    /// <param name="redownload">Queues the fixed tracks for download; returns how many were queued.</param>
    public CorruptFileRemediationService(
        IDbContextFactory<AppDbContext> dbFactory,
        IEventBus eventBus,
        ILogger<CorruptFileRemediationService> logger,
        IFileRecycler recycler,
        AppConfig config,
        Func<IReadOnlyList<CorruptFileScanEntry>, Task<int>> redownload)
    {
        _dbFactory = dbFactory;
        _eventBus = eventBus;
        _logger = logger;
        _recycler = recycler;
        _config = config;
        _redownload = redownload;
    }

    private void MoveToTrash(string path)
    {
        if (_recycler.IsAvailable)
            _recycler.MoveToRecycleBin(path);
        else
            OrbitTrash.TrashFile(path, string.IsNullOrWhiteSpace(_config.DownloadDirectory)
                ? Path.GetDirectoryName(path)!
                : _config.DownloadDirectory);
    }

    /// <summary>
    /// Remediates the supplied entries. Returns a summary of what was done.
    /// </summary>
    public async Task<RemediationResult> RemediateAsync(
        IReadOnlyList<CorruptFileScanEntry> entries,
        IProgress<(int Done, int Total, string CurrentFile)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        int filesDeleted = 0, libEntriesReset = 0, playlistTracksReset = 0, analysisCleaned = 0;
        var errors = new List<string>();
        var @fixed = new List<CorruptFileScanEntry>();

        // Hop off the calling thread immediately — this method is invoked both from UI-bound
        // ReactiveCommands and, since today, automatically right after an integrity scan finds
        // fatal issues. Without this, the synchronous File.Exists/File.Delete calls below execute
        // directly on whatever thread called us (the UI thread, for the common case), and every
        // ConfigureAwait(false) further down only prevents *resuming* back onto that thread after
        // an await — it does nothing for work that runs before the first await is ever reached.
        await Task.Yield();

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((i + 1, entries.Count, Path.GetFileName(entry.FilePath)));

            try
            {
                // A file nobody could check isn't known to be damaged.
                if (entry.Status is CorruptionStatus.Unknown or CorruptionStatus.Clean)
                    throw new InvalidOperationException("not known to be damaged; the file was kept.");

                // 1 — Move the file to the Recycle Bin (only if it actually exists)
                if (!entry.IsMissing && File.Exists(entry.FilePath))
                {
                    MoveToTrash(entry.FilePath);
                    filesDeleted++;
                    _logger.LogInformation("[Remediation] Moved damaged file to the trash: {File}", entry.FilePath);
                }

                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

                // 2 — Reset PlaylistTrack rows → Missing so the download queue re-acquires them
                var playlistTracks = await db.PlaylistTracks
                    .Where(t => t.TrackUniqueHash == entry.Hash)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);

                foreach (var pt in playlistTracks)
                {
                    pt.Status            = TrackStatus.Missing;
                    pt.ResolvedFilePath  = string.Empty;   // NOT NULL column — use empty string like ReconcilePhysicalFilesAsync
                    pt.AvailabilityState = TrackAvailabilityState.Ghost;
                    playlistTracksReset++;
                }

                // Save the PlaylistTrack reset before touching AudioFeatures/LibraryEntries below.
                // Previously all six steps shared one SaveChangesAsync call — once the AudioFeatures
                // row got loaded into the same context (step 6) and then removed, EF's relationship
                // fixup (PlaylistTrack -> AudioFeatures via TrackUniqueHash, configured IsRequired(false))
                // nulled out the already-tracked PlaylistTrack rows' TrackUniqueHash, violating its
                // NOT NULL constraint and failing remediation every time for the affected track.
                if (playlistTracks.Count > 0)
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                // 3 — Keep the LibraryEntryEntity: it holds what the user set by hand (rating, liked,
                // colour, play count, comments, manual BPM/key/energy, date added). Deleting it lost all
                // of that, because the finished download only re-creates the row from the download's
                // own metadata. Mark it not on disk and not analysed instead; the download's upsert
                // (LibraryService.SaveOrUpdateLibraryEntryAsync) finds it by track ID and fills in the
                // new file. ExecuteUpdateAsync bypasses change tracking, like the deletes below.
                var libReset = await db.LibraryEntries
                    .Where(e => e.UniqueHash == entry.Hash)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(e => e.AvailabilityState, TrackAvailabilityState.Ghost)
                        .SetProperty(e => e.AnalysisStatus, AnalysisStatus.None), cancellationToken).ConfigureAwait(false);
                if (libReset > 0) libEntriesReset++;

                // 4 — Clear LocalFilePath on TrackEntity
                await db.Tracks
                    .Where(t => t.GlobalId == entry.Hash)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(t => t.LocalFilePath, (string?)null)
                        .SetProperty(t => t.IsLocalFile, false), cancellationToken).ConfigureAwait(false);

                // 5 — Remove AudioAnalysisEntity (regenerated after re-download + re-analysis)
                var analysisDeleted = await db.AudioAnalysis
                    .Where(a => a.TrackUniqueHash == entry.Hash)
                    .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                if (analysisDeleted > 0) analysisCleaned++;

                // 6 — Remove AudioFeaturesEntity (waveform blob, energy curve, beatgrid, cues data,
                // and every other cached analysis artifact for this track lives on this row — this
                // delete is what actually clears the waveform, not a separate step)
                await db.AudioFeatures
                    .Where(f => f.TrackUniqueHash == entry.Hash)
                    .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

                // 7 — Tell any open view still holding this track's analysis (the Analysis page) to drop
                // it, so a stale waveform/BPM/cue display can't linger after the rows above are gone.
                _eventBus.Publish(new LibraryEntryDeletedEvent(entry.Hash));
                @fixed.Add(entry);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var msg = $"{entry.Artist} — {entry.Title}: {ex.Message}";
                errors.Add(msg);
                _logger.LogError(ex, "[Remediation] Failed for {Hash}", entry.Hash);
            }
        }

        int queued = 0;
        if (@fixed.Count > 0)
        {
            try
            {
                queued = await _redownload(@fixed).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Remediation] Could not queue {Count} track(s) for download", @fixed.Count);
                errors.Add($"Could not queue the downloads: {ex.Message}");
            }
        }

        _logger.LogInformation(
            "[Remediation] Complete — FilesDeleted:{FD} LibEntriesReset:{LE} PlaylistTracksReset:{PT} AnalysisCleaned:{AC}",
            filesDeleted, libEntriesReset, playlistTracksReset, analysisCleaned);

        return new RemediationResult(
            Processed:            entries.Count,
            FilesDeleted:         filesDeleted,
            LibEntriesReset:      libEntriesReset,
            PlaylistTracksReset:  playlistTracksReset,
            AnalysisCleaned:      analysisCleaned,
            Errors:               errors,
            Queued:               queued);
    }
}

public record RemediationResult(
    int Processed,
    int FilesDeleted,
    int LibEntriesReset,
    int PlaylistTracksReset,
    int AnalysisCleaned,
    IReadOnlyList<string> Errors,
    int Queued = 0)
{
    public bool HasErrors => Errors.Count > 0;
    public string Summary =>
        $"{SLSKDONET.Utils.CountFormat.Of(FilesDeleted, "damaged file", "damaged files")} moved to the trash, {SLSKDONET.Utils.CountFormat.Of(Queued, "track")} queued for download" +
        (HasErrors ? $" · {SLSKDONET.Utils.CountFormat.Of(Errors.Count, "problem")}: {Errors[0]}" : string.Empty);
}

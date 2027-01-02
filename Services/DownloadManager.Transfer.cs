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

/// <summary>
/// Peer file transfer execution, hedge failover, progress/completion callbacks, and post-download verification (#307).
/// </summary>
public partial class DownloadManager
{
    internal TimeSpan SamePeerRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    private async Task<bool> DownloadFileAsync(DownloadContext ctx, Track bestMatch, CancellationToken ct)
    {
        await UpdateStateAsync(ctx, PlaylistTrackState.Downloading);
        _peerReliability.RecordDownloadStarted(bestMatch.Username);

        static string FormatBytes(long value) => SLSKDONET.Utils.NumFormat.Size(value);

        _eventBus.Publish(new Events.TrackDetailedStatusEvent(
            ctx.GlobalId,
            $"Transfer started | user:{bestMatch.Username} | file:{bestMatch.Filename} | bitrate:{bestMatch.Bitrate}kbps | format:{bestMatch.Format ?? "unknown"}",
            false,
            ctx.CorrelationId));

        ctx.Model.Bitrate = bestMatch.Bitrate;
        if (!string.IsNullOrWhiteSpace(bestMatch.Filename))
        {
            var extension = Path.GetExtension(bestMatch.Filename);
            if (!string.IsNullOrWhiteSpace(extension))
            {
                ctx.Model.Format = extension.TrimStart('.').ToLowerInvariant();
            }
        }
        ctx.Model.QualityDetails = $"{bestMatch.Bitrate}kbps|{bestMatch.BitDepth ?? 0}bit|{bestMatch.SampleRate ?? 0}Hz";
        ctx.Model.DiscoveryReason = ResolveDiscoveryReason(
            ctx.Model.SourceProvenance,
            bestMatch.MatchReason,
            bestMatch.ScoreBreakdown);

        PrimePipelineSearchForNextTrack(ctx.GlobalId);

        // Phase 3B: Track current peer for Health Monitor blacklisting
        ctx.CurrentUsername = bestMatch.Username;

        // Issue #233: registration happens only after the peer gate is acquired (see below),
        // so a track that is merely queued for a busy peer is never in the active registry.

        // Phase 0.3: Reset Health Metrics for new attempt
        ctx.StallCount = 0;
        ctx.CurrentSpeed = 0;

        var finalPath = ResolveFinalPath(ctx, bestMatch);
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        // Set early so UI can probe the path (will look for .part), but never to a file this download didn't
        // write: the next attempt would take it for the finished download.
        if (!File.Exists(finalPath) && !File.Exists(ctx.Model.ResolvedFilePath))
            ctx.Model.ResolvedFilePath = finalPath;

        // LF3 (#345): download the .part into the hidden staging folder, then commit to the final
        // path after verification — the library tree never sees a half-written file.
        var downloadDir = DownloadDirectory ?? "Downloads";
        var partPath = DownloadStagingPath.GetPartPath(downloadDir, ctx.Model.TrackUniqueHash ?? ctx.GlobalId);
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        ctx.PartFilePath = partPath; // the one real .part path, for every cleanup path (#328)
        long startPosition = 0;

        // STEP 1: Check if final file already exists and is complete
        if (File.Exists(finalPath) && !string.Equals(finalPath, ctx.Model.ReplaceFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var existingFileInfo = new FileInfo(finalPath);
            if (existingFileInfo.Length == bestMatch.Size)
            {
                _logger.LogInformation("File already exists and is complete: {Path}", finalPath);
                ctx.Model.ResolvedFilePath = finalPath;
                ctx.Model.ReplaceFilePath = null;
                ctx.Model.DownloadEvenIfOwned = false;
                ctx.Progress = 100;
                await UpdateStateAsync(ctx, PlaylistTrackState.Completed, wasAlreadyPresent: true);
                return true;
            }
            else
            {
                // Unfinished downloads live in staging, so this is another copy the user has. It stays
                // until the new one has arrived.
                _logger.LogWarning("A different file is already at {Path} (expected {Expected} bytes, got {Actual}). Keeping it until the download is done.",
                    finalPath, bestMatch.Size, existingFileInfo.Length);
            }
        }

        // STEP 2: Check for existing .part file to resume — only if it provably came from THIS source (#328).
        // The name template often doesn't include the peer, so another peer's partial file can sit at this
        // exact path; continuing it would glue two different recordings together.
        if (File.Exists(partPath))
        {
            var journalState = await _crashJournal.GetDownloadStateAsync(ctx.GlobalId);
            var decision = Downloads.PartFileGuard.DecideResume(
                journalState?.SoulseekUsername, journalState?.SoulseekFilename, journalState?.ExpectedSize ?? 0,
                journalState?.BytesDownloaded ?? 0, bestMatch.Username ?? string.Empty, bestMatch.Filename ?? string.Empty, bestMatch.Size ?? 0);
            if (!decision.Resume)
            {
                _logger.LogWarning("Not resuming the partial file for {Track}: {Reason}. Deleting it and starting from 0.",
                    ctx.Model.Title, decision.Reason);
                File.Delete(partPath);
            }
        }

        if (File.Exists(partPath))
        {
            var diskBytes = new FileInfo(partPath).Length;

            // Phase 3A: Atomic Handshake - Trust Journal, Truncate Disk
            var confirmedBytes = await _crashJournal.GetConfirmedBytesAsync(ctx.GlobalId);
            long expectedSize = bestMatch.Size ?? 0;

            // Fix: Ghost File Race Condition Check
            // If file is fully downloaded on disk but journal says 99% (crash during finalization),
            // TRUST THE DISK. Do not truncate. Verification step will validate integrity.
            if (expectedSize > 0 && diskBytes >= expectedSize)
            {
                startPosition = diskBytes;
                _logger.LogInformation("ðŸ‘» Ghost File Detected: Disk ({Disk}) >= Expected ({Expected}). Skipping truncation despite Journal ({Journal}).",
                    diskBytes, expectedSize, confirmedBytes);
            }
            else if (confirmedBytes > 0 && diskBytes > confirmedBytes)
            {
                // Case 1: Disk has more data than journal (unconfirmed tail)
                // Truncate to confirmed bytes to ensure no corrupt/torn data is kept
                _logger.LogWarning("âš ï¸ Atomic Resume: Truncating {Diff} bytes of unconfirmed data for {Track}",
                    diskBytes - confirmedBytes, ctx.Model.Title);

                await using (var fs = new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    fs.SetLength(confirmedBytes);
                    await fs.FlushAsync();
                }
                startPosition = confirmedBytes;
            }
            else
            {
                // Case 2: Disk <= Journal, or no Journal entry (clean shutdown/new)
                // Resume from what we physically have
                startPosition = diskBytes;
            }

            ctx.IsResuming = true;
            ctx.BytesReceived = startPosition;

            _logger.LogInformation("Resuming download from byte {Position} for {Track} (Journal Confirmed: {Confirmed})",
                startPosition, ctx.Model.Title, confirmedBytes);

            _eventBus.Publish(new Events.TrackDetailedStatusEvent(
                ctx.GlobalId,
                $"Resuming transfer | user:{bestMatch.Username} | file:{bestMatch.Filename} | offset:{FormatBytes(startPosition)}",
                false,
                ctx.CorrelationId));
        }
        else
        {
            ctx.IsResuming = false;
            ctx.BytesReceived = 0;
        }

        // STEP 3: Set total bytes for progress tracking
        ctx.TotalBytes = bestMatch.Size ?? 0;  // Handle nullable size

        // Phase 2A: CHECKPOINT LOGGING - Log before download starts
        var checkpointState = new DownloadCheckpointState
        {
            TrackGlobalId = ctx.GlobalId,
            Artist = ctx.Model.Artist,
            Title = ctx.Model.Title,
            SoulseekUsername = bestMatch.Username!,
            SoulseekFilename = bestMatch.Filename!,
            ExpectedSize = bestMatch.Size ?? 0,
            PartFilePath = partPath,
            FinalPath = finalPath,
            BytesDownloaded = startPosition, // Start with existing progress if resuming
            Bitrate = bestMatch.Bitrate,
            SampleRate = bestMatch.SampleRate,
            Format = bestMatch.Format,
            Length = bestMatch.Length,
        };

        var checkpoint = new RecoveryCheckpoint
        {
            Id = ctx.GlobalId, // CRITICAL: Use TrackGlobalId to prevent duplicates on retry
            OperationType = OperationType.Download,
            TargetPath = finalPath,
            StateJson = JsonSerializer.Serialize(checkpointState),
            Priority = 10 // High priority - active user download
        };

        string? checkpointId = await _crashJournal.LogCheckpointAsync(checkpoint);
        _logger.LogDebug("âœ… Download checkpoint logged: {Id} - {Artist} - {Title}",
            checkpointId, ctx.Model.Artist, ctx.Model.Title);

        // Phase 2A: PERIODIC HEARTBEAT with stall detection
        var heartbeatIntervalSeconds = Math.Max(1, Math.Min(5, _config.StallTimeoutSeconds));
        var stallThresholdTicks = Math.Max(1, (int)Math.Ceiling(_config.StallTimeoutSeconds / (double)heartbeatIntervalSeconds));
        var throughputFloorBytesPerSecond = Math.Max(1, _config.MinThroughputFloorKbps) * 1024.0;

        using var heartbeatTimer = new PeriodicTimer(TimeSpan.FromSeconds(heartbeatIntervalSeconds));
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var stallMonitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        int stallCount = 0;
        long lastHeartbeatBytes = startPosition;
        long lastThroughputBytes = startPosition;
        bool stalledByMonitor = false;
        bool journalWarned = false;
        DateTime? queuedSince = null;
        var searchedWhileWaiting = false;
        var leftForAFreeCopy = false;
        var leaveReason = $"Left the queue of {bestMatch.Username}: another peer can send this file now.";
        ctx.SwitchSourceRequested = false;

        var heartbeatTask = Task.Run(async () =>
        {
            try
            {
                while (await heartbeatTimer.WaitForNextTickAsync(heartbeatCts.Token))
                {
                    // Phase 3A: Finalization Guard - Stop heartbeat immediately if completion logic started
                    if (ctx.IsFinalizing) return;

                    var currentBytes = ctx.BytesReceived; // Thread-safe Interlocked read

                    // STALL DETECTION: throughput below floor for configured timeout window.
                    // CRITICAL: Skip stall detection entirely when the download is QUEUED.
                    // Queued = we are waiting in the peer's upload queue. Zero throughput is
                    // 100% expected and correct. The SoulseekAdapter decides when to leave the queue
                    // (RemoteQueueWatch). Do NOT abort here.
                    if (ctx.State == PlaylistTrackState.Queued)
                    {
                        // Reset stall counter so there is no accumulated stall debt when
                        // the peer eventually starts transferring.
                        stallCount = 0;
                        lastThroughputBytes = currentBytes;

                        // Plan S9: waiting does nothing with an active place, so give it to the next track.
                        queuedSince ??= DateTime.UtcNow;
                        if (DateTime.UtcNow - queuedSince.Value >= GivePlaceBackAfter && ctx.Place?.GiveBack() == true)
                        {
                            _logger.LogInformation("Waiting at {Peer} for {Title}: gave the active place to the next track.", bestMatch.Username, ctx.Model.Title);
                            OnPropertyChanged(nameof(ActiveWorkerSlots));
                            OnPropertyChanged(nameof(WaitingForPeerCount));
                        }

                        if (ctx.SwitchSourceRequested && !leftForAFreeCopy)
                        {
                            ctx.SwitchSourceRequested = false;
                            leaveReason = $"Left the queue of {bestMatch.Username}: you asked for another source.";
                            leftForAFreeCopy = true;
                            stallMonitorCts.Cancel();
                        }

                        // Plan S10: after a long wait, search once more, keeping our place meanwhile.
                        // Leave only for a copy that can start at once.
                        if (!searchedWhileWaiting && DateTime.UtcNow - queuedSince.Value >= SearchAgainWhileWaitingAfter)
                        {
                            searchedWhileWaiting = true;
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    var skip = ctx.SnapshotBlacklistedUsers();
                                    if (!string.IsNullOrEmpty(bestMatch.Username)) skip.Add(bestMatch.Username);
                                    var found = await _discoveryService.FindBestMatchAsync(ctx.Model, heartbeatCts.Token, skip, ctx.CorrelationId);
                                    if (found.BestMatch is { } other && PeerAvailability.CanStartNow(other) && ctx.State == PlaylistTrackState.Queued)
                                    {
                                        _logger.LogInformation("Leaving the queue of {Peer} for {Title}: {Other} can send it now.", bestMatch.Username, ctx.Model.Title, other.Username);
                                        ctx.Alternatives.Insert(0, other);
                                        ctx.AlternativesFoundAt = DateTime.UtcNow;
                                        leftForAFreeCopy = true;
                                        stallMonitorCts.Cancel();
                                    }
                                    else
                                    {
                                        _logger.LogInformation("Searched again while waiting at {Peer} for {Title}: nothing that can start now; keeping our place.", bestMatch.Username, ctx.Model.Title);
                                    }
                                }
                                catch (OperationCanceledException) when (heartbeatCts.IsCancellationRequested)
                                {
                                    // intentional: the wait ended meanwhile, so there is nothing to switch.
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Searching again while waiting failed for {Title}; keeping our place.", ctx.Model.Title);
                                }
                            });
                        }
                    }
                    else
                    {
                        queuedSince = null;
                        var bytesDelta = currentBytes - lastThroughputBytes;
                        var minimumBytesExpected = throughputFloorBytesPerSecond * heartbeatIntervalSeconds;

                        if (bytesDelta < minimumBytesExpected)
                        {
                            stallCount++;
                            if (stallCount >= stallThresholdTicks && !stalledByMonitor)
                            {
                                var currentKbps = bytesDelta > 0
                                    ? (bytesDelta / 1024.0) / heartbeatIntervalSeconds
                                    : 0;

                                _logger.LogWarning("⚠️ Download stalled for >{StallTimeout}s: {Artist} - {Title} ({Current}/{Total} bytes, {Kbps:0.0} KB/s)",
                                    _config.StallTimeoutSeconds,
                                    ctx.Model.Artist, ctx.Model.Title, currentBytes, checkpointState.ExpectedSize, currentKbps);

                                ctx.Model.StalledReason = $"Throughput below {_config.MinThroughputFloorKbps} KB/s for {_config.StallTimeoutSeconds}s";
                                stalledByMonitor = true;
                                stallMonitorCts.Cancel();
                                return;
                            }
                        }
                        else
                        {
                            stallCount = 0; // Reset on progress
                        }

                        lastThroughputBytes = currentBytes;
                    }

                    // PERFORMANCE: Only update if progress > 1KB to reduce SQLite overhead
                    if (currentBytes > 0 && currentBytes > lastHeartbeatBytes + 1024 && checkpointId != null)
                    {
                        checkpointState.BytesDownloaded = currentBytes;

                        // Backlog C8: the checkpoint write shares this loop with stall detection.
                        // A journal failure (e.g. SQLITE_BUSY) used to escape to the outer catch,
                        // which ended the loop — silently switching stall detection off for the
                        // rest of the download. Contain it; the next tick retries.
                        try
                        {
                            // SSD OPTIMIZATION: Skip if no meaningful progress (built into UpdateHeartbeatAsync)
                            await _crashJournal.UpdateHeartbeatAsync(
                                checkpointId,
                                JsonSerializer.Serialize(checkpointState), // Serialize in heartbeat thread
                                lastHeartbeatBytes,
                                currentBytes);
                            lastHeartbeatBytes = currentBytes;
                        }
                        catch (Exception journalEx) when (journalEx is not OperationCanceledException)
                        {
                            if (!journalWarned)
                            {
                                journalWarned = true;
                                _logger.LogWarning(journalEx, "Crash-journal heartbeat write failed for {GlobalId}; stall detection continues", ctx.GlobalId);
                            }
                        }

                        _logger.LogTrace("Heartbeat: {Current}/{Total} bytes ({Percent}%)",
                            currentBytes, checkpointState.ExpectedSize,
                            (currentBytes * 100.0 / checkpointState.ExpectedSize));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on download completion or cancellation
                _logger.LogDebug("Heartbeat cancelled for {GlobalId}", ctx.GlobalId);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Heartbeat error for {GlobalId}. reason={Reason} correlationId={CorrelationId}",
                    ctx.GlobalId,
                    ex.Message,
                    ctx.CorrelationId ?? "-");
            }
        }, heartbeatCts.Token);

        try
        {
            // STEP 4: Progress tracking with 100ms throttling
        var lastNotificationTime = DateTime.MinValue;
        var lastDetailedProgressTime = DateTime.MinValue;
        var totalFileSize = bestMatch.Size ?? 1;  // Avoid division by zero
        var progress = new Progress<double>(p =>
        {
            ctx.Progress = p * 100;
            ctx.BytesReceived = (long)((bestMatch.Size ?? 0) * p);

            // Throttle to 2 updates/sec (500ms) to prevent UI stuttering under heavy load
            if ((DateTime.Now - lastNotificationTime).TotalMilliseconds > 500)
            {
                _eventBus.Publish(new TrackProgressChangedEvent(
                    ctx.GlobalId,
                    ctx.Progress,
                    ctx.BytesReceived,
                    ctx.TotalBytes,
                    ctx.CorrelationId
                ));

                lastNotificationTime = DateTime.Now;
            }

            if ((DateTime.Now - lastDetailedProgressTime).TotalSeconds >= 3)
            {
                var speedBytesPerSecond = Math.Max(0, (long)ctx.CurrentSpeed);
                _eventBus.Publish(new Events.TrackDetailedStatusEvent(
                    ctx.GlobalId,
                    $"↔ Transfer progress | user:{bestMatch.Username} | file:{bestMatch.Filename} | speed:{FormatBytes(speedBytesPerSecond)}/s | received:{FormatBytes(ctx.BytesReceived)} | total:{FormatBytes(ctx.TotalBytes)}",
                    false,
                    ctx.CorrelationId));
                lastDetailedProgressTime = DateTime.Now;
            }
        });

        // STEP 5: Download to .part file with resume support
        // Epic 4.1: Acquire per-peer gate before opening the TCP connection.
        // If a different track is already transferring from this same peer, we wait here
        // rather than open a second simultaneous connection (which often causes queue rejection).
        var peerGate = GetOrCreatePeerGate(bestMatch.Username!);
        await peerGate.WaitAsync(ct);

        // Issue #233: only the track that actually holds the peer gate is registered, keyed by
        // (peer, remote path) so a second track from the same peer can't steal its progress.
        if (!string.IsNullOrEmpty(bestMatch.Username) && !string.IsNullOrEmpty(bestMatch.Filename))
        {
            var key = new ActiveTransferRegistry.TransferKey(bestMatch.Username!, bestMatch.Filename!);
            ctx.ActiveTransferKey = key;
            _activeTransfers.Register(key, ctx);
        }

        bool success = false;
        // We already found and vetted this peer — a single dropped/cancelled transfer doesn't mean
        // they're bad, it's often just a transient hiccup. Give the SAME peer a couple of immediate
        // shots before falling back to a full fresh search for a different one (which costs a real
        // search window, not just a couple of seconds).
        const int maxSameUserAttempts = 3;
        try
        {
            for (var attempt = 1; attempt <= maxSameUserAttempts; attempt++)
            {
                try
                {
                    // Recompute the resume offset from disk before each attempt. A prior attempt
                    // in this same-peer retry loop can fail mid-transfer after already writing
                    // bytes past the offset we started with; reusing that stale offset here would
                    // reopen the .part file in Append mode (positioned at the new, larger EOF) but
                    // tell the transfer client to resume from the old, smaller offset — which
                    // requires a backward Seek that an Append-mode stream cannot perform, and
                    // throws (uncatchable from here — surfaces as an unobserved task exception).
                    startPosition = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                    ctx.BytesReceived = startPosition;
                    if (ctx.ActiveTransferKey is { } activeKey) // also 0: reset a failed attempt's count
                        _activeTransfers.Seed(activeKey, startPosition);

                    success = await _soulseek.DownloadAsync(
                        bestMatch.Username!,
                        bestMatch.Filename!,
                        partPath,          // Download to .part file
                        bestMatch.Size,
                        progress,
                        lifecycleUpdate: update =>
                        {
                            switch (update.Phase)
                            {
                                case TransferLifecyclePhase.RemoteQueued:
                                    ctx.QueuedAtPeerSince ??= DateTime.UtcNow;
                                    _ = UpdateStateAsync(ctx, PlaylistTrackState.Queued, update.Detail ?? "Queued remotely by peer");
                                    _eventBus.Publish(new Events.TrackDetailedStatusEvent(
                                        ctx.GlobalId,
                                        $"⏳ Remote queue: {bestMatch.Username} is holding the transfer in queue.",
                                        false,
                                        ctx.CorrelationId));
                                    break;
                                case TransferLifecyclePhase.QueuePositionUpdate:
                                    // The peer told us a new place — push it to the UI.
                                    ctx.CurrentQueuePosition = update.QueuePosition ?? ctx.CurrentQueuePosition;
                                    _logger.LogDebug("📋 Queue position update: {Artist} - {Title} → #{Position} (peer: {Peer})",
                                        ctx.Model.Artist, ctx.Model.Title, ctx.CurrentQueuePosition, bestMatch.Username);
                                    _eventBus.Publish(new TrackQueuePositionUpdatedEvent(
                                        ctx.GlobalId, ctx.CurrentQueuePosition, bestMatch.Username ?? ""));
                                    break;
                                case TransferLifecyclePhase.Transferring:
                                    ctx.CurrentQueuePosition = 0; // We're no longer in queue
                                    ctx.QueuedAtPeerSince = null;
                                    // The peer started: never turn it away, take a place (an extra one if all are busy).
                                    if (ctx.Place?.TakeBackEvenIfFull() == true)
                                    {
                                        _logger.LogInformation("{Peer} started sending {Title}; took an active place back ({Extra} extra running).",
                                            bestMatch.Username, ctx.Model.Title, _places.Extra);
                                        OnPropertyChanged(nameof(ActiveWorkerSlots));
                                        OnPropertyChanged(nameof(WaitingForPeerCount));
                                    }
                                    _ = UpdateStateAsync(ctx, PlaylistTrackState.Downloading, update.Detail);
                                    break;
                            }
                        },
                        ct: stallMonitorCts.Token,
                        startOffset: startPosition,     // Resume from existing bytes
                        // Only the episode's final attempt reports to peer-reliability scoring —
                        // a single flaky/transient failure shouldn't dock a peer 3x just because
                        // this loop gives them a few quick same-peer shots before moving on.
                        suppressCompletionEventOnFailure: attempt < maxSameUserAttempts
                    );
                }
                catch (OperationCanceledException) when (leftForAFreeCopy)
                {
                    // Not the peer's fault: the next source (put first in Alternatives) can start at once.
                    throw new Services.Downloads.PeerQueueAbandonedException(leaveReason);
                }
                catch (OperationCanceledException) when (stalledByMonitor)
                {
                    // A real stall (no throughput for the configured timeout) is a different,
                    // already-handled scenario (see the Stall-detection retry path) — don't retry
                    // it here as if it were a quick same-peer hiccup.
                    throw new TimeoutException($"Local stall monitor triggered ({_config.StallTimeoutSeconds}s with no throughput). Dropping peer.");
                }

                if (success || attempt == maxSameUserAttempts)
                {
                    break;
                }

                _auditLogger.Log(ctx.GlobalId, $"Transfer attempt {attempt}/{maxSameUserAttempts} failed from {bestMatch.Username} — retrying the same peer immediately.", isError: true);
                if (SamePeerRetryDelay > TimeSpan.Zero)
                    await Task.Delay(SamePeerRetryDelay, ct);
            }
        }
        finally
        {
            peerGate.Release();
        }

        if (success)
        {
            // STEP 6: Atomic Rename - Only if download completed successfully
            string? setAside = null; // the user's file that was at finalPath, now in OrbitTrash
            try
            {
                // Brief pause to ensure all file handles are released
                await Task.Delay(100, ct);

                // Verify .part file exists and has correct size
                if (!File.Exists(partPath))
                {
                    throw new FileNotFoundException($"Part file disappeared: {partPath}");
                }

                var finalPartSize = new FileInfo(partPath).Length;
                // Fix: Allow file to be slightly larger (metadata padding)
                // We rely on VerifyAudioFormatAsync later for actual integrity
                if (finalPartSize < bestMatch.Size)
                {
                    throw new InvalidDataException(
                        $"Downloaded file truncated. Expected {bestMatch.Size}, got {finalPartSize}");
                }

                // LF6 (#348): when this download is an in-place quality upgrade, swap the staged file
                // into the old file's folder, trash the old file to .orbit-trash/, and shift cues/beatgrid
                // by the measured decoder offset.
                if (!string.IsNullOrEmpty(ctx.UpgradeSourcePath)
                    && File.Exists(ctx.UpgradeSourcePath)
                    && _qualityUpgradeService is not null)
                {
                    var realExt = Path.GetExtension(finalPath);
                    var stagedWithExt = string.IsNullOrEmpty(realExt)
                        ? partPath
                        : Path.ChangeExtension(partPath, realExt);
                    if (!string.Equals(stagedWithExt, partPath, StringComparison.OrdinalIgnoreCase))
                    {
                        var stageMoveOk = await _fileWriteService.MoveAtomicAsync(partPath, stagedWithExt);
                        if (!stageMoveOk)
                            throw new IOException($"Failed to stage upgraded file with extension {realExt}: {partPath}");
                    }

                    var upgradeResult = await _qualityUpgradeService.ReplaceWithOffsetEstimationAsync(
                        ctx.Model.TrackUniqueHash ?? ctx.GlobalId,
                        stagedWithExt,
                        ctx.UpgradeSourcePath,
                        downloadDir,
                        allowProtectedOverride: false,
                        ct);

                    finalPath = upgradeResult.NewPath;
                    ctx.Model.ResolvedFilePath = upgradeResult.NewPath;
                    ctx.UpgradeSourcePath = null;
                    _logger.LogInformation(
                        "LF6 quality upgrade complete: {NewPath} (trashed {TrashedOld}, offset {OffsetMs:0.0} ms)",
                        upgradeResult.NewPath, upgradeResult.TrashedOldPath, upgradeResult.MeasuredOffsetSeconds * 1000.0);
                }
                else
                {
                    // MoveAtomicAsync overwrites, so the file that is there goes to the trash first.
                    if (File.Exists(finalPath))
                        setAside = Library.Files.OrbitTrash.TrashFile(finalPath, downloadDir);

                    // ATOMIC OPERATION: Use SafeWrite to move .part to .mp3
                    var moveSuccess = await _fileWriteService.MoveAtomicAsync(partPath, finalPath);

                    if (!moveSuccess)
                    {
                         // If move failed (e.g. disk full during copy phase), throw execution to trigger retry/fail logic
                         throw new IOException($"Failed to atomically move file from {partPath} to {finalPath}");
                    }

                    _logger.LogInformation("Atomic move complete: {Part} â†’ {Final}",
                        Path.GetFileName(partPath), Path.GetFileName(finalPath));

                    var committedPath = finalPath;
                    finalPath = await AdoptEmbeddedNamesAsync(ctx, bestMatch, finalPath);
                    // Filed under another name after all: the old file's place is free again.
                    if (ctx.Model.ReplaceFilePath == null && !string.Equals(finalPath, committedPath, StringComparison.OrdinalIgnoreCase))
                        PutBack(ref setAside);
                }

                _eventBus.Publish(new Events.TrackDetailedStatusEvent(
                    ctx.GlobalId,
                    $"Transfer finalized | user:{bestMatch.Username} | file:{Path.GetFileName(finalPath)} | total:{FormatBytes(finalPartSize)}",
                    false,
                    ctx.CorrelationId));

                // Strict mode uses the dedicated verifier; legacy mode keeps the lightweight helper checks.
                try
                {
                    _logger.LogDebug("Verifying downloaded file: {Path}", finalPath);

                    if (_config.EnableAutoDownloadStrictMode)
                    {
                        var verification = await _prefetchVerifier.VerifyDownloadAsync(ctx.Model, bestMatch, finalPath, ct);
                        if (verification != VerificationResult.Success && verification != VerificationResult.Disabled)
                        {
                            _logger.LogWarning("Strict verification failed for {Path}: {Result}", finalPath, verification);
                            _auditLogger.Log(ctx.GlobalId, $"Validation failure: Strict verification failed: {verification}", isError: true);
                            _prefetchVerifier.CleanupStagingFile(finalPath);
                            PutBack(ref setAside);
                            await UpdateStateAsync(ctx, PlaylistTrackState.Failed, DownloadFailureReason.FileVerificationFailed);
                            if (checkpointId != null) await _crashJournal.CompleteCheckpointAsync(checkpointId);
                            return false;
                        }
                    }
                    else
                    {
                        var isValidAudio = await SLSKDONET.Services.IO.FileVerificationHelper.VerifyAudioFormatAsync(finalPath);
                        if (!isValidAudio)
                        {
                            _logger.LogWarning("Downloaded file failed audio format verification: {Path}", finalPath);
                            _auditLogger.Log(ctx.GlobalId, $"Validation failure: Downloaded file failed audio format verification: {finalPath}", isError: true);
                            File.Delete(finalPath);
                            PutBack(ref setAside);
                            await UpdateStateAsync(ctx, PlaylistTrackState.Failed, DownloadFailureReason.FileVerificationFailed);
                            if (checkpointId != null) await _crashJournal.CompleteCheckpointAsync(checkpointId);
                            return false;
                        }

                        var isValidSize = await SLSKDONET.Services.IO.FileVerificationHelper.VerifyFileSizeAsync(finalPath, 10 * 1024);
                        if (!isValidSize)
                        {
                            _logger.LogWarning("Downloaded file too small (< 10KB): {Path}", finalPath);
                            _auditLogger.Log(ctx.GlobalId, $"Validation failure: Downloaded file too small (< 10KB): {finalPath}", isError: true);
                            File.Delete(finalPath);
                            PutBack(ref setAside);
                            await UpdateStateAsync(ctx, PlaylistTrackState.Failed, DownloadFailureReason.FileVerificationFailed);
                            if (checkpointId != null) await _crashJournal.CompleteCheckpointAsync(checkpointId);
                            return false;
                        }
                    }

                    _logger.LogInformation("✅ File verification passed: {Path}", finalPath);
                    _auditLogger.Log(ctx.GlobalId, $"File verification passed: {finalPath}");
                }
                catch (Exception verifyEx)
                {
                    _logger.LogError(verifyEx, "File verification error for {Path}", finalPath);
                    _auditLogger.Log(ctx.GlobalId, $"File verification error for {finalPath}: {verifyEx.Message}", isError: true);

                    try { File.Delete(finalPath); } catch (IOException ex) { _logger.LogDebug(ex, "Best-effort failed-download file cleanup failed for {Path}", finalPath); }
                    PutBack(ref setAside);

                    await UpdateStateAsync(ctx, PlaylistTrackState.Failed, DownloadFailureReason.FileVerificationFailed);
                    if (checkpointId != null) await _crashJournal.CompleteCheckpointAsync(checkpointId);
                    return false;
                }

                TrashReplacedFile(ctx, finalPath, downloadDir, setAside);
                setAside = null; // the new copy is good; the old one stays in the trash

                ctx.Model.ChosenPeerFallbackMessage = null;
                ctx.Model.DownloadEvenIfOwned = false;
                ctx.Model.ResolvedFilePath = finalPath;
                ctx.Progress = 100;
                ctx.BytesReceived = bestMatch.Size ?? 0;  // Handle nullable size
                await UpdateStateAsync(ctx, PlaylistTrackState.Completed);

                // Phase 2A: Complete checkpoint on success
                if (checkpointId != null)
                {
                    // Phase 3A: Sentinel Flag - Prevent heartbeat from re-creating checkpoint
                    ctx.IsFinalizing = true;

                    await _crashJournal.CompleteCheckpointAsync(checkpointId);
                    _logger.LogDebug("✅ Download checkpoint completed: {Id}", checkpointId);
                }

                // CRITICAL: Create LibraryEntry for global index (enables All Tracks view + cross-project deduplication)
                var libraryEntry = new LibraryEntry
                {
                    UniqueHash = ctx.Model.TrackUniqueHash ?? string.Empty,
                    Artist = ctx.Model.Artist,
                    Title = ctx.Model.Title,
                    Album = ctx.Model.Album ?? "Unknown",
                    FilePath = finalPath,
                    Format = Path.GetExtension(finalPath).TrimStart('.'),
                    Bitrate = bestMatch.Bitrate,
                    // Carry over Spotify metadata from the PlaylistTrack so artwork/BPM/key are available immediately
                    SpotifyTrackId = ctx.Model.SpotifyTrackId,
                    SpotifyAlbumId = ctx.Model.SpotifyAlbumId,
                    SpotifyArtistId = ctx.Model.SpotifyArtistId,
                    AlbumArtUrl = ctx.Model.AlbumArtUrl,
                    ArtistImageUrl = ctx.Model.ArtistImageUrl,
                    Genres = ctx.Model.Genres,
                    Popularity = ctx.Model.Popularity,
                    BPM = ctx.Model.BPM,
                    MusicalKey = ctx.Model.MusicalKey,
                    CanonicalDuration = ctx.Model.CanonicalDuration,
                    ReleaseDate = ctx.Model.ReleaseDate,
                };

                // Issue #235/#239: hash the audio payload (ignores tags). Failure is non-fatal.
                if (_contentHasher is not null)
                {
                    var contentHash = await _contentHasher.ComputeAsync(finalPath, ct).ConfigureAwait(false);
                    if (contentHash is not null)
                    {
                        libraryEntry.AudioContentHash = contentHash.Value;

                        // Already in library by content hash? Link to the existing entry instead of
                        // creating a silent second one. The downloaded file is kept on disk.
                        var duplicate = await _databaseService
                            .FindLibraryEntryByContentHashAsync(contentHash.Value)
                            .ConfigureAwait(false);
                        // Only when the existing file is really there: re-downloading a track whose
                        // file was deleted/moved must replace it, not link to the missing path.
                        if (duplicate != null &&
                            !string.Equals(duplicate.UniqueHash, ctx.Model.TrackUniqueHash, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(duplicate.FilePath) && File.Exists(duplicate.FilePath))
                        {
                            ctx.Model.TrackUniqueHash = duplicate.UniqueHash;
                            ctx.Model.ResolvedFilePath = duplicate.FilePath;
                            await _libraryService.UpdatePlaylistTrackAsync(ctx.Model).ConfigureAwait(false);
                            // Neutral row status — not IsFlagged, which marks a fake/high-risk file.
                            _eventBus.Publish(new Events.TrackDetailedStatusEvent(
                                ctx.GlobalId, $"Already in library — same audio as {duplicate.FilePath}", false, ctx.CorrelationId));
                            _eventBus.Publish(new NotificationEvent(
                                "Already in library",
                                $"'{ctx.Model.Artist} – {ctx.Model.Title}' is a duplicate of '{duplicate.Artist} – {duplicate.Title}'.",
                                NotificationType.Information));
                            _auditLogger.Log(ctx.GlobalId,
                                $"• Duplicate: same audio as {duplicate.FilePath} (kept {finalPath})", isError: false);
                            return true;
                        }
                    }
                }

                await _libraryService.SaveOrUpdateLibraryEntryAsync(libraryEntry);
                _logger.LogInformation("📚 Added to library: {Artist} - {Title}", ctx.Model.Artist, ctx.Model.Title);
                _auditLogger.Log(ctx.GlobalId, $"Added to library: {ctx.Model.Artist} - {ctx.Model.Title} | Format: {libraryEntry.Format} | Bitrate: {libraryEntry.Bitrate}kbps");
                return true;
            }
            catch (Exception renameEx)
            {
                _logger.LogError(renameEx, "Failed to perform atomic rename for {Track}", ctx.Model.Title);
                _auditLogger.Log(ctx.GlobalId, $"Failed to perform atomic rename: {renameEx.Message}", isError: true);
                PutBack(ref setAside);
                await UpdateStateAsync(ctx, PlaylistTrackState.Failed,
                    DownloadFailureReason.AtomicRenameFailed);
                if (checkpointId != null) await _crashJournal.CompleteCheckpointAsync(checkpointId);
                return false;
            }
        }
        else
        {
            if (ctx.IsChosenSourceAttempt)
            {
                _auditLogger.Log(ctx.GlobalId, $"Chosen user {bestMatch.Username} did not complete transfer; falling back to network search.", isError: true);
                return false;
            }

            // A peer-side transfer failure (disconnected, cancelled, network hiccup) went straight
            // to a terminal Failed with zero retry — unlike every other failure path in this file
            // (a search miss gets MaxSearchAttempts in-session retries, a stall blacklists the peer
            // and requeues), a single flaky peer permanently doomed a track that a fresh search for
            // a different peer would very plausibly have fixed. Applies the same retry-budget
            // pattern used for search misses: blacklist this peer, back-of-queue retry, terminal
            // Failed only once that budget is exhausted.
            if (!string.IsNullOrEmpty(bestMatch.Username))
            {
                ctx.BlacklistUser(bestMatch.Username);
            }

            if (await TryNextSourceAsync(ctx, $"transfer from {bestMatch.Username} failed"))
            {
                _auditLogger.Log(ctx.GlobalId, $"Transfer failed from user {bestMatch.Username}; trying the next saved source.", isError: true);
                return false;
            }

            ctx.Model.SearchRetryCount++;

            if (ctx.Model.SearchRetryCount < _config.MaxSearchAttempts)
            {
                _auditLogger.Log(ctx.GlobalId, $"Transfer failed from user {bestMatch.Username} after {maxSameUserAttempts} same-peer attempts. Retrying with a different peer (#{ctx.Model.SearchRetryCount}/{_config.MaxSearchAttempts}).", isError: true);

                ctx.Model.Priority = 20; // Low-priority lane for retries, same convention as a search-miss retry
                ctx.NextRetryTime = DateTime.UtcNow.AddSeconds(15); // Minimum gap, same as a stall retry

                await UpdateStateAsync(ctx, PlaylistTrackState.Pending,
                    $"Transfer failed from {bestMatch.Username} — retrying with a different peer (#{ctx.Model.SearchRetryCount}/{_config.MaxSearchAttempts})");
            }
            else
            {
                _auditLogger.Log(ctx.GlobalId, $"Download failed: Transfer failed from user {bestMatch.Username}. Exhausted {_config.MaxSearchAttempts} retries.", isError: true);
                await UpdateStateAsync(ctx, PlaylistTrackState.Failed,
                    DownloadFailureReason.TransferFailed);
                if (checkpointId != null) await _crashJournal.CompleteCheckpointAsync(checkpointId);
            }

            return false;
        }
    }

    finally
    {
        // Issue #233: remove the exact transfer that held the gate.
        if (ctx.ActiveTransferKey is { } key)
            _activeTransfers.Remove(key);
        else if (!string.IsNullOrEmpty(bestMatch.Username) && !string.IsNullOrEmpty(bestMatch.Filename))
            _activeTransfers.Remove(new ActiveTransferRegistry.TransferKey(bestMatch.Username!, bestMatch.Filename!));

        // Phase 2A: CRITICAL CLEANUP - Stop heartbeat timer
        heartbeatCts.Cancel(); // Signal heartbeat to stop
        heartbeatTimer.Dispose();

        try
        {
            await heartbeatTask; // Wait for heartbeat task to complete
        }
        catch (OperationCanceledException)
        {
            // intentional: expected when the heartbeat timer is cancelled after transfer exit.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error waiting for heartbeat task cleanup");
        }
    }
}

    private async Task<bool> TryRunHedgeFailoverAsync(DownloadContext ctx, CancellationToken ct, string reason)
    {
        if (!_config.EnableHedgedDownloadFailover || ctx.HedgeAttempted || ctx.HedgeMatch == null)
        {
            return false;
        }

        var hedgeMatch = ctx.HedgeMatch;
        if (string.IsNullOrWhiteSpace(hedgeMatch.Username) || string.IsNullOrWhiteSpace(hedgeMatch.Filename))
        {
            return false;
        }

        ctx.HedgeAttempted = true;

        if (!string.IsNullOrEmpty(ctx.CurrentUsername))
        {
            ctx.BlacklistUser(ctx.CurrentUsername);
        }

        _logger.LogWarning("Hedge failover for {Title}: switching to runner-up peer {User}. reason={Reason} correlationId={CorrelationId}",
            ctx.Model.Title,
            hedgeMatch.Username,
            reason,
            ctx.CorrelationId ?? "-");

        _eventBus.Publish(new Events.TrackDetailedStatusEvent(
            ctx.GlobalId,
            $"Switching to runner-up peer {hedgeMatch.Username} ({reason}).",
            false,
            ctx.CorrelationId));

        try
        {
            return await DownloadFileAsync(ctx, hedgeMatch, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Hedge failover attempt failed for {Title}. reason={Reason} correlationId={CorrelationId}",
                ctx.Model.Title,
                ex.Message,
                ctx.CorrelationId ?? "-");
            return false;
        }
    }

    private void OnDownloadProgressChanged(object? sender, DownloadProgressEventArgs e)
    {
        // Find context by username via the O(1) active-transfer index (kept in sync alongside
        // DownloadFileAsync's own username tracking — see the "Opt-P1" comments where it's
        // populated/cleared) instead of a locked linear scan of every download on every progress
        // packet. Guard the State check since the index and _downloads can theoretically be
        // observed a moment out of sync across threads (e.g. entry not yet removed post-completion).
        // Issue #233: key by (peer, remote path) so a queued second track never receives a
        // transferring first track's packets.
        var key = new ActiveTransferRegistry.TransferKey(e.Username, e.Filename);
        if (!_activeTransfers.TryGet(key, out var found) || found is null ||
            found.State != PlaylistTrackState.Downloading)
        {
            return;
        }
        var ctx = found;

        ctx.Progress = e.Progress * 100;
        ctx.BytesReceived = e.BytesReceived;
        ctx.TotalBytes = e.TotalBytes;

        var delta = _activeTransfers.RecordBytes(key, e.BytesReceived);
        if (delta > 0)
        {
            _peerReliability.RecordProgress(e.Username, delta);
        }

            // Phase 9: Stall Detection
            var now = DateTime.Now;
            if (ctx.LastSpeedUpdate.HasValue)
            {
                var timeDelta = (now - ctx.LastSpeedUpdate.Value).TotalSeconds;
                if (timeDelta > 0)
                {
                    ctx.CurrentSpeed = (long)(delta / timeDelta);
                    const long stallThreshold = 15 * 1024; // 15 KB/s
                    if (ctx.CurrentSpeed < stallThreshold)
                    {
                        if (!ctx.StallStartTime.HasValue)
                        {
                            ctx.StallStartTime = now;
                        }
                        else if ((now - ctx.StallStartTime.Value).TotalSeconds > 15 && !ctx.IsStalled)
                        {
                            ctx.IsStalled = true;
                            _eventBus.Publish(new Events.TrackDetailedStatusEvent(
                                ctx.GlobalId,
                                $"Transfer stalled from {e.Username} (< 15 KB/s)",
                                false,
                                ctx.CorrelationId));
                            _logger.LogWarning("🚧 Track stalled: {Title} from {User}, triggering hedge", ctx.Model.Title, e.Username);
                            // Trigger hedge failover
                            _ = Task.Run(async () =>
                            {
                                try { await TryRunHedgeFailoverAsync(ctx, _globalCts.Token, "stalled"); }
                                catch (OperationCanceledException)
                                {
                                    // intentional: download queue shutdown cancels pending hedge failover.
                                }
                                catch (Exception ex) { _logger.LogError(ex, "Hedge failover failed for track {Title}", ctx.Model.Title); }
                            });
                        }
                    }
                    else
                    {
                        // Reset stall state if speed recovered
                        ctx.StallStartTime = null;
                        ctx.IsStalled = false;
                    }
                }
            }
            ctx.LastSpeedUpdate = now;
    }

    private void OnDownloadCompleted(object? sender, DownloadCompletedEventArgs e)
    {
        _logger.LogDebug("Adapter download completed event: {File} ({Success})", e.Filename, e.Success);
        _activeTransfers.Remove(new ActiveTransferRegistry.TransferKey(e.Username, e.Filename));

        if (e.Success)
        {
            _peerReliability.RecordDownloadCompleted(e.Username);
            return;
        }

        // A cancel or leaving a queue was our choice, not the peer's failure. Counting them ranked peers
        // last for good, and a health-monitor stall was counted twice (its own record, then the cancel).
        if (e.EndedByUs)
            return;

        var isStall = !string.IsNullOrWhiteSpace(e.Error) &&
                      (e.Error.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
                       e.Error.Contains("stalled", StringComparison.OrdinalIgnoreCase));
        _peerReliability.RecordDownloadFailed(e.Username, stalled: isStall);
    }

    /// <summary>
    /// Where a download is filed: the naming template applied to the track's names and the chosen
    /// file (Phase 2.5), or Inbox/ in Inbox mode (LF3, #345).
    /// </summary>
    /// <summary>Returns a file that was set aside for a download that then failed to its own place.</summary>
    private void PutBack(ref string? trashedPath)
    {
        if (trashedPath == null) return;
        try
        {
            _logger.LogInformation("Put the existing file back: {Path}", Library.Files.OrbitTrash.Restore(trashedPath));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not put a file back; it is still at {Path}", trashedPath);
            _eventBus.Publish(new NotificationEvent("Your old file is in ORBIT's trash",
                $"The download failed and the old file could not be put back. It is at {trashedPath}", NotificationType.Error));
        }
        trashedPath = null;
    }

    /// <summary>After a checked download: trashes the file a retry replaces, and says where the old file went.</summary>
    private void TrashReplacedFile(DownloadContext ctx, string newPath, string downloadDir, string? setAside)
    {
        var old = ctx.Model.ReplaceFilePath;
        ctx.Model.ReplaceFilePath = null;
        try
        {
            if (File.Exists(old) && !string.Equals(Path.GetFullPath(old), Path.GetFullPath(newPath), StringComparison.OrdinalIgnoreCase))
                setAside = Library.Files.OrbitTrash.TrashFile(old, downloadDir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not move the replaced file to the trash; it stays at {Path}", old);
        }

        if (setAside == null) return;
        _logger.LogInformation("Replaced a file with {New}; the old one is at {Trashed}", newPath, setAside);
        _eventBus.Publish(new NotificationEvent("Old file kept",
            $"'{ctx.Model.Artist} – {ctx.Model.Title}' was replaced. The old file is at {setAside}", NotificationType.Information));
    }

    private string ResolveFinalPath(DownloadContext ctx, Track bestMatch)
    {
        var namingTrack = new Track
        {
            Artist = ctx.Model.Artist,
            Title = ctx.Model.Title,
            Album = ctx.Model.Album,
            Bitrate = bestMatch.Bitrate,
            BPM = ctx.Model.BPM,
            MusicalKey = ctx.Model.MusicalKey,
            Energy = ctx.Model.Energy,
            Filename = bestMatch.Filename, // For {filename} variable
            Username = bestMatch.Username, // For {user} variable
            Length = ctx.Model.CanonicalDuration // For {length} variable
        };
        var templatePath = _pathProvider.GetTrackPath(namingTrack);
        return _config.DownloadCommitMode == "Inbox"
            ? Path.Combine(DownloadDirectory ?? "Downloads", "Inbox", Path.GetFileName(templatePath))
            : templatePath;
    }

    /// <summary>
    /// #861: a file picked from Search was named from the peer's folders and filename, which are a
    /// guess. When the downloaded file has its own artist and title tags, those name the track and
    /// the file is moved to the path the template gives for them. Without readable tags, or when the
    /// new path is taken, the file stays where it is under the guessed names.
    /// </summary>
    private async Task<string> AdoptEmbeddedNamesAsync(DownloadContext ctx, Track bestMatch, string path)
    {
        if (!ctx.Model.NamesFromFilePath)
            return path;

        SLSKDONET.Services.Audio.AudioFileFacts facts;
        try
        {
            facts = SLSKDONET.Services.Audio.AudioTagReader.Read(path);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "No readable tags in {File}; keeping the names from the search result", Path.GetFileName(path));
            return path;
        }

        var artist = facts.Artist?.Trim();
        var title = facts.Title?.Trim();
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            return path;

        var album = string.IsNullOrWhiteSpace(facts.Album) ? ctx.Model.Album : facts.Album.Trim();
        if (artist == ctx.Model.Artist && title == ctx.Model.Title && album == ctx.Model.Album)
            return path;

        _logger.LogInformation("Naming {Guess} by its tags: {Artist} - {Title}", $"{ctx.Model.Artist} - {ctx.Model.Title}", artist, title);
        ctx.Model.Artist = artist;
        ctx.Model.Title = title;
        ctx.Model.Album = album;

        var newPath = ResolveFinalPath(ctx, bestMatch);
        if (string.Equals(newPath, path, StringComparison.OrdinalIgnoreCase))
            return path;
        if (File.Exists(newPath))
        {
            _logger.LogWarning("Keeping {File}: {Taken} already exists", Path.GetFileName(path), newPath);
            return path;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
        if (!await _fileWriteService.MoveAtomicAsync(path, newPath))
        {
            _logger.LogWarning("Could not rename {File} to {NewFile}; it keeps its first name", path, newPath);
            return path;
        }

        ctx.Model.ResolvedFilePath = newPath;
        return newPath;
    }

}

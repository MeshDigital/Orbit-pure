using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services.AudioAnalysis;

namespace SLSKDONET.Services;

/// <summary>
/// Manages the audio analysis job queue and coordinates with the event bus.
/// Provides stealth mode (low-CPU) scheduling and publishes status events for
/// the Glass Box architecture (transparent queue visibility in the UI).
///
/// Parallelism is controlled via <see cref="AppConfig.MaxConcurrentAnalyses"/>:
///   0 = auto (CPU and memory budget, capped to avoid native/DSP oversubscription)
///   1 = sequential (safe for low-RAM machines)
///  >1 = explicit parallelism cap
/// </summary>
public class AnalysisQueueService : IDisposable
{
    /// <summary>
    /// In stealth mode every analysis job yields to the OS for this duration
    /// before being dispatched, keeping the UI thread free for interaction.
    /// </summary>
    private static readonly TimeSpan StealthModeThrottleDelay = TimeSpan.FromMilliseconds(250);

    private readonly IEventBus _eventBus;
    private readonly ILogger<AnalysisQueueService> _logger;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IAudioAnalysisService? _audioAnalysisService;
    private readonly AnalyzeTrackStructureJob? _analyzeTrackStructureJob;
    private readonly AudioCorruptionScannerService? _corruptionScanner;
    private readonly AppConfig? _config;
    private readonly IDisposable _requestSubscription;
    private readonly IDisposable? _ingestionCompletedSubscription;
    private readonly SemaphoreSlim _parallelismGate;
    private readonly SemaphoreSlim _dispatchSignal = new(0);
    private readonly CancellationTokenSource _dispatchCts = new();
    private readonly Task _dispatchLoopTask;
    private readonly ConcurrentDictionary<string, byte> _activeTrackHashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _scheduledTrackHashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingIndexWaiters = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<TrackAnalysisRequestedEvent> _highPriorityQueue = new();
    private readonly ConcurrentQueue<TrackAnalysisRequestedEvent> _normalPriorityQueue = new();

    internal TimeSpan IndexRetryTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Test hook: raised with the track hash once a request found no file and is about to wait for
    /// <see cref="FileIngestionCompletedEvent"/>. Lets tests index the track at exactly that point
    /// instead of guessing with a sleep.
    /// </summary>
    internal Action<string>? WaitingForIndexForTest { get; set; }

    private bool _isStealthMode;
    private int _queuedCount;
    private int _processedCount;
    private string? _currentTrackHash;

    public bool IsStealthMode => _isStealthMode;

    /// <summary>Maximum number of concurrent analysis jobs.</summary>
    public int MaxWorkers { get; }

    private int _hardwareBlockReported;

    /// <summary>Highest percent published per track, so a step that reports late can never move it backwards.</summary>
    private readonly ConcurrentDictionary<string, int> _lastPercent = new(StringComparer.Ordinal);

    /// <summary>Requests queued or running right now. Background maintenance (the loudness
    /// backfill) waits while this is above zero so it never competes with a real analysis run.</summary>
    public int PendingCount => Math.Max(0, Volatile.Read(ref _queuedCount));

    public AnalysisQueueService(
        IEventBus eventBus,
        ILogger<AnalysisQueueService> logger,
        IDbContextFactory<AppDbContext> dbFactory,
        IAudioAnalysisService? audioAnalysisService = null,
        AnalyzeTrackStructureJob? analyzeTrackStructureJob = null,
        AudioCorruptionScannerService? corruptionScanner = null,
        AppConfig? config = null)
    {
        _eventBus = eventBus;
        _logger = logger;
        _dbFactory = dbFactory;
        _audioAnalysisService = audioAnalysisService;
        _analyzeTrackStructureJob = analyzeTrackStructureJob;
        _corruptionScanner = corruptionScanner;
        _config = config;

        int requested = config?.MaxConcurrentAnalyses ?? 0;
        MaxWorkers = requested > 0
            ? requested
            : GetAutomaticWorkerCount(Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

        _parallelismGate = new SemaphoreSlim(MaxWorkers, MaxWorkers);

        _requestSubscription = _eventBus
            .GetEvent<TrackAnalysisRequestedEvent>()
            .Subscribe(OnAnalysisRequested);

        _ingestionCompletedSubscription = _eventBus
            .GetEvent<FileIngestionCompletedEvent>()
            ?.Subscribe(OnFileIngestionCompleted);

        _dispatchLoopTask = Task.Run(() => RunDispatchLoopAsync(_dispatchCts.Token));

        _logger.LogInformation(
            "AnalysisQueue initialised: MaxWorkers={W} (requested={R})",
            MaxWorkers, requested);
    }

    internal static int GetAutomaticWorkerCount(int logicalCores, long totalMemoryBytes)
    {
        const int maxAutomaticWorkers = 8;
        const long reservedSystemBytes = 4L * 1024 * 1024 * 1024;
        const long estimatedBytesPerWorker = 768L * 1024 * 1024;

        // Each worker can hold a whole-track stereo PCM buffer, mono/resampled copies, mel
        // tensors and an FFmpeg process. Reserve memory for the UI/OS and avoid creating more
        // native work than the machine can sustain; an explicit config value remains an override.
        int cpuWorkers = Math.Max(1, logicalCores / 2);
        long availableBytes = Math.Max(0, totalMemoryBytes - reservedSystemBytes);
        int memoryWorkers = (int)Math.Max(1, availableBytes / estimatedBytesPerWorker);
        return Math.Max(1, Math.Min(maxAutomaticWorkers, Math.Min(cpuWorkers, memoryWorkers)));
    }

    /// <summary>
    /// Enables or disables stealth mode (reduced CPU usage for background analysis).
    /// Publishes a status event so the UI reflects the new mode immediately.
    /// </summary>
    public void SetStealthMode(bool enabled)
    {
        _isStealthMode = enabled;
        var mode = enabled ? "Stealth (Low CPU)" : "Standard";
        _logger.LogInformation("Analysis queue performance mode set to: {Mode}", mode);

        PublishStatus(mode);
    }

    private void OnFileIngestionCompleted(FileIngestionCompletedEvent evt)
    {
        if (!string.IsNullOrWhiteSpace(evt.TrackUniqueHash) &&
            _pendingIndexWaiters.TryRemove(evt.TrackUniqueHash, out var waiter))
        {
            waiter.TrySetResult(evt.FilePath);
        }
    }

    private void OnAnalysisRequested(TrackAnalysisRequestedEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.TrackGlobalId))
        {
            _logger.LogWarning("Ignoring analysis request with empty track hash.");
            return;
        }

        var hardware = Platform.HardwareCapabilities.Current.VerdictFor(Platform.HardwareFeature.TrackAnalysis);
        if (!hardware.IsAllowed)
        {
            var message = hardware.Reason ?? "This PC is below ORBIT's minimum for analysis.";
            // Show one explanatory toast per session, but complete every request as failed so a
            // calling view (including Cue Forge) can always leave its pending state and offer retry.
            if (Interlocked.Exchange(ref _hardwareBlockReported, 1) == 0)
            {
                _logger.LogWarning("Track analysis is switched off on this machine: {Reason}", hardware.Reason);
                _eventBus.Publish(new ToastRequestedEvent("Track analysis is off on this PC",
                    message, Views.NotificationType.Warning, TimeSpan.FromSeconds(8)));
            }
            _eventBus.Publish(new TrackAnalysisFailedEvent(evt.TrackGlobalId, message));
            _eventBus.Publish(new TrackAnalysisCompletedEvent(evt.TrackGlobalId, false, message));
            return;
        }

        if (!_scheduledTrackHashes.TryAdd(evt.TrackGlobalId, 0))
        {
            _logger.LogDebug("Suppressing duplicate analysis request for track {TrackGlobalId}", evt.TrackGlobalId);
            PublishStatus(_isStealthMode ? "Stealth (Low CPU)" : "Standard");
            return;
        }

        _logger.LogDebug("Analysis requested for track {TrackGlobalId} at tier {Tier}",
            evt.TrackGlobalId, evt.Tier);

        Interlocked.Increment(ref _queuedCount);
        EnqueueRequest(evt);
        PublishStatus(_isStealthMode ? "Stealth (Low CPU)" : "Standard");
    }

    private void EnqueueRequest(TrackAnalysisRequestedEvent evt)
    {
        if (evt.IsHighPriority)
        {
            _highPriorityQueue.Enqueue(evt);
        }
        else
        {
            _normalPriorityQueue.Enqueue(evt);
        }

        _dispatchSignal.Release();
    }

    private async Task RunDispatchLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _dispatchSignal.WaitAsync(cancellationToken).ConfigureAwait(false);

                if (!TryDequeueNext(out var evt) || evt is null)
                {
                    continue;
                }

                await _parallelismGate.WaitAsync(cancellationToken).ConfigureAwait(false);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await DispatchAnalysisJobAsync(evt).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Unhandled error dispatching analysis job for {TrackGlobalId}", evt.TrackGlobalId);
                    }
                    finally
                    {
                        _parallelismGate.Release();
                    }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Dispatch loop failed");
            }
        }
    }

    private bool TryDequeueNext(out TrackAnalysisRequestedEvent? evt)
    {
        if (_highPriorityQueue.TryDequeue(out var high))
        {
            evt = high;
            return true;
        }

        if (_normalPriorityQueue.TryDequeue(out var normal))
        {
            evt = normal;
            return true;
        }

        evt = null;
        return false;
    }

    /// <summary>
    /// Dispatches an analysis job, inserting a stealth-mode throttle delay when enabled
    /// so CPU-intensive work does not starve the UI scheduler.
    /// The queue dispatcher ensures high-priority requests are processed first.
    /// </summary>
    private async Task DispatchAnalysisJobAsync(TrackAnalysisRequestedEvent evt)
    {
        var completedOrFailed = false;
        try
        {
            if (_isStealthMode)
            {
                // Yield for the configured delay so the UI thread stays responsive.
                await Task.Delay(StealthModeThrottleDelay).ConfigureAwait(false);
            }

            var filePath = await ResolveTrackFilePathWithRetryAsync(evt.TrackGlobalId, evt.FilePath).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                // Deliberately non-destructive: a single File.Exists() miss during ordinary
                // analysis can be transient (a NAS/cloud-synced library path not yet mounted, a
                // file mid-move) and previously triggered full remediation here — deleting the
                // LibraryEntry row and wiping analysis data on every false negative. Detection
                // stays; the actual delete/reset now only happens through the explicit "Scan
                // Library Integrity" flow, where a human confirms it after seeing the full list.
                var message = $"Track file not found for analysis: {evt.TrackGlobalId}";
                _logger.LogWarning("{Message}", message);
                PublishProgress(evt.TrackGlobalId, "File not found", 100);
                _eventBus.Publish(new TrackAnalysisFailedEvent(evt.TrackGlobalId, message));
                _eventBus.Publish(new TrackAnalysisCompletedEvent(evt.TrackGlobalId, false, message));
                _eventBus.Publish(new ToastRequestedEvent(
                    "Analysis skipped — file not found",
                    "Could not find the audio file to analyse. Check that the track is still in your library.",
                    Views.NotificationType.Warning,
                    TimeSpan.FromSeconds(6)));
                completedOrFailed = true;
                return;
            }

            if (_audioAnalysisService is null || _analyzeTrackStructureJob is null)
            {
                const string message = "Analysis services unavailable";
                _logger.LogWarning("Analysis services are not available; completing request for {TrackGlobalId} in no-op mode.", evt.TrackGlobalId);
                Interlocked.Increment(ref _processedCount);
                PublishProgress(evt.TrackGlobalId, message, 100);
                _eventBus.Publish(new TrackAnalysisFailedEvent(evt.TrackGlobalId, message));
                _eventBus.Publish(new TrackAnalysisCompletedEvent(evt.TrackGlobalId, false, message));
                completedOrFailed = true;
                PublishStatus(_isStealthMode ? "Stealth (Low CPU)" : "Standard");
                return;
            }

            // Corruption pre-check: fast FFmpeg probe + TagLib + NAudio frame scan.
            // Fatal = block analysis entirely. Warning = log and continue.
            var (fileStatus, fileDetails) = (Data.Entities.CorruptionStatus.Unknown, (string?)null);
            if (_corruptionScanner is not null)
            {
                PublishProgress(evt.TrackGlobalId, "Checking file integrity…", 5);
                var (corruptionStatus, corruptionDetails) = await _corruptionScanner
                    .ScanAsync(filePath, CancellationToken.None).ConfigureAwait(false);
                (fileStatus, fileDetails) = (corruptionStatus, corruptionDetails);

                if (corruptionStatus == Data.Entities.CorruptionStatus.Fatal)
                {
                    // Non-destructive here too — see the File.Exists branch above for why. A
                    // single probe misreading a file (e.g. embedded album art/padding read as
                    // decode errors) used to delete the file from disk on the spot; now it just
                    // blocks analysis and leaves the file for "Scan Library Integrity" to review.
                    var msg = $"Corrupt file detected during analysis: {corruptionDetails}";
                    _logger.LogWarning("[AnalysisQueue] {Hash} — {Msg}", evt.TrackGlobalId, msg);
                    PublishProgress(evt.TrackGlobalId, "File corrupt", 100);
                    await SaveFileStatusAsync(evt.TrackGlobalId, fileStatus, fileDetails).ConfigureAwait(false);
                    await UpdateTrackAnalysisStatusAsync(evt.TrackGlobalId, AnalysisStatus.Failed, msg).ConfigureAwait(false);
                    _eventBus.Publish(new TrackAnalysisFailedEvent(evt.TrackGlobalId, msg));
                    _eventBus.Publish(new TrackAnalysisCompletedEvent(evt.TrackGlobalId, false, msg));
                    completedOrFailed = true;
                    return;
                }

                if (corruptionStatus == Data.Entities.CorruptionStatus.Warning)
                {
                    _logger.LogWarning("[AnalysisQueue] {Hash} — integrity warning (continuing): {Details}",
                        evt.TrackGlobalId, corruptionDetails);
                }
            }

            _activeTrackHashes.TryAdd(evt.TrackGlobalId, 0);
            _currentTrackHash = evt.TrackGlobalId;
            await UpdateTrackAnalysisStatusAsync(evt.TrackGlobalId, AnalysisStatus.Processing, null).ConfigureAwait(false);
            _eventBus.Publish(new TrackAnalysisStartedEvent(evt.TrackGlobalId, Path.GetFileName(filePath)));
            PublishProgress(evt.TrackGlobalId, "Analyzing audio", 20);

            var analysis = await _audioAnalysisService
                .AnalyzeFileAsync(
                    filePath,
                    evt.TrackGlobalId,
                    progress: new CallbackProgress((percent, step) =>
                        PublishProgress(evt.TrackGlobalId, step, MapAnalyzePercent(percent))),
                    engines: evt.Engines,
                    audioEngine: AnalysisAudioEngineExtensions.ParseAudioEngine(_config?.AnalysisAudioEngine),
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);

            if (analysis is null)
            {
                var message = $"Audio analysis returned no result for {Path.GetFileName(filePath)}";
                _logger.LogWarning("{Message}", message);
                PublishProgress(evt.TrackGlobalId, "Analysis returned no result", 100);
                await UpdateTrackAnalysisStatusAsync(evt.TrackGlobalId, AnalysisStatus.Failed, message).ConfigureAwait(false);
                _eventBus.Publish(new TrackAnalysisFailedEvent(evt.TrackGlobalId, message));
                _eventBus.Publish(new TrackAnalysisCompletedEvent(evt.TrackGlobalId, false, message));
                completedOrFailed = true;
                return;
            }

            // Structure and cue rows are separate outputs. Structure-only runs must not create
            // cues; Cues-only runs remap existing signals without incrementing StructuralVersion.
            if (evt.Engines.Has(AnalysisEngine.Structure))
            {
                PublishProgress(evt.TrackGlobalId, "Computing structure", 90);
                await _analyzeTrackStructureJob.ExecuteAsync(
                    evt.TrackGlobalId,
                    generateCues: evt.Engines.Has(AnalysisEngine.Cues)).ConfigureAwait(false);
            }
            else if (evt.Engines.Has(AnalysisEngine.Cues))
            {
                PublishProgress(evt.TrackGlobalId, "Generating cue points", 90);
                var outcome = await _analyzeTrackStructureJob.RegenerateCuesOnlyAsync(evt.TrackGlobalId).ConfigureAwait(false);
                if (outcome is not (CueRegenerationOutcome.Regenerated or CueRegenerationOutcome.Locked))
                    throw new InvalidOperationException(
                        "Cue generation produced no cue points. Ensure BPM, duration and structure are available, then retry.");
            }
            // After the analysis, which writes the same row.
            await SaveFileStatusAsync(evt.TrackGlobalId, fileStatus, fileDetails).ConfigureAwait(false);
            await UpdateTrackAnalysisStatusAsync(evt.TrackGlobalId, AnalysisStatus.Completed, null).ConfigureAwait(false);
            _eventBus.Publish(new TrackAnalysisUpdatedEvent(evt.TrackGlobalId, DateTime.UtcNow, analysis.Id));

            Interlocked.Increment(ref _processedCount);
            PublishProgress(evt.TrackGlobalId, "Completed", 100);
            PublishStatus(_isStealthMode ? "Stealth (Low CPU)" : "Standard");
            _eventBus.Publish(new TrackAnalysisCompletedEvent(evt.TrackGlobalId, true));
            completedOrFailed = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Analysis job failed for {TrackGlobalId}", evt.TrackGlobalId);
            PublishProgress(evt.TrackGlobalId, "Analysis failed", 100);
            await UpdateTrackAnalysisStatusAsync(evt.TrackGlobalId, AnalysisStatus.Failed, ex.Message).ConfigureAwait(false);
            _eventBus.Publish(new TrackAnalysisFailedEvent(evt.TrackGlobalId, ex.Message));
            _eventBus.Publish(new TrackAnalysisCompletedEvent(evt.TrackGlobalId, false, ex.Message));
            completedOrFailed = true;
        }
        finally
        {
            if (completedOrFailed)
            {
                var remaining = Interlocked.Decrement(ref _queuedCount);
                if (remaining < 0)
                {
                    Interlocked.Exchange(ref _queuedCount, 0);
                }
            }

            _activeTrackHashes.TryRemove(evt.TrackGlobalId, out _);
            _scheduledTrackHashes.TryRemove(evt.TrackGlobalId, out _);
            _lastPercent.TryRemove(evt.TrackGlobalId, out _);
            _currentTrackHash = _activeTrackHashes.Keys.FirstOrDefault()
                ?? _scheduledTrackHashes.Keys.FirstOrDefault();
            PublishStatus(_isStealthMode ? "Stealth (Low CPU)" : "Standard");
        }
    }

    /// <summary>Remembers the integrity check, so the Analysis page can list damaged files without a separate scan.</summary>
    private async Task<string?> ResolveTrackFilePathWithRetryAsync(string trackHash, string? fallbackPath)
    {
        var resolved = await ResolveTrackFilePathAsync(trackHash, fallbackPath).ConfigureAwait(false);
        if (resolved != null) return resolved;

        var waiter = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingIndexWaiters[trackHash] = waiter;
        try
        {
            // Re-check after registering the waiter so an ingestion event that landed right before
            // registration cannot leave us waiting until IndexRetryTimeout.
            resolved = await ResolveTrackFilePathAsync(trackHash, fallbackPath).ConfigureAwait(false);
            if (resolved != null) return resolved;

            string? ingestedPath = null;
            try
            {
                WaitingForIndexForTest?.Invoke(trackHash);
                ingestedPath = await waiter.Task.WaitAsync(IndexRetryTimeout, _dispatchCts.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // intentional: retry window elapsed without FileIngestionCompletedEvent; proceed to one final DB check below.
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            return await ResolveTrackFilePathAsync(trackHash, ingestedPath ?? fallbackPath).ConfigureAwait(false);
        }
        finally
        {
            _pendingIndexWaiters.TryRemove(trackHash, out _);
        }
    }

    private async Task<string?> ResolveTrackFilePathAsync(string trackHash, string? fallbackPath)
    {
        await using var db = await _dbFactory.CreateDbContextAsync().ConfigureAwait(false);

        var filePath = await db.PlaylistTracks
            .AsNoTracking()
            .Where(t => t.TrackUniqueHash == trackHash)
            .Select(t => t.ResolvedFilePath)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            return filePath;

        filePath = await db.LibraryEntries
            .AsNoTracking()
            .Where(t => t.UniqueHash == trackHash)
            .Select(t => t.FilePath)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            return filePath;

        return !string.IsNullOrWhiteSpace(fallbackPath) && File.Exists(fallbackPath)
            ? fallbackPath
            : null;
    }

    private Task SaveFileStatusAsync(string trackGlobalId, Data.Entities.CorruptionStatus status, string? details) =>
        status == Data.Entities.CorruptionStatus.Unknown
            ? Task.CompletedTask
            : LibraryCorruptionScanService.SaveResultAsync(_dbFactory, _logger, trackGlobalId, status, details, CancellationToken.None);

    private async Task UpdateTrackAnalysisStatusAsync(string trackGlobalId, AnalysisStatus status, string? error)
    {
        await using var db = await _dbFactory.CreateDbContextAsync().ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);

        var playlistRows = await db.PlaylistTracks
            .Where(t => t.TrackUniqueHash == trackGlobalId)
            .ToListAsync()
            .ConfigureAwait(false);
        foreach (var row in playlistRows)
        {
            row.AnalysisStatus = status;
            row.QualityDetails = string.IsNullOrWhiteSpace(error) ? null : error;
            if (status == AnalysisStatus.Completed)
            {
                row.IsEnriched = true;
                row.AvailabilityState = TrackAvailabilityState.Ready;
            }
        }

        var libraryRows = await db.LibraryEntries
            .Where(t => t.UniqueHash == trackGlobalId)
            .ToListAsync()
            .ConfigureAwait(false);
        foreach (var row in libraryRows)
        {
            row.AnalysisStatus = status;
            row.QualityDetails = string.IsNullOrWhiteSpace(error) ? null : error;
            if (status == AnalysisStatus.Completed)
            {
                row.IsEnriched = true;
                row.AvailabilityState = TrackAvailabilityState.Ready;
            }
        }

        var masterTracks = await db.Tracks
            .Where(t => t.GlobalId == trackGlobalId)
            .ToListAsync()
            .ConfigureAwait(false);
        foreach (var row in masterTracks)
        {
            if (status == AnalysisStatus.Completed)
            {
                row.AvailabilityState = TrackAvailabilityState.Ready;
            }
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await tx.CommitAsync().ConfigureAwait(false);
    }

    private void PublishProgress(string trackGlobalId, string step, int percent)
    {
        // Never move backwards for the same track: a native step can report late after the next
        // one has already begun (e.g. Essentia finishing while the queue moves to structure).
        var monotonic = _lastPercent.AddOrUpdate(
            trackGlobalId,
            Math.Clamp(percent, 0, 100),
            (_, previous) => Math.Max(previous, Math.Clamp(percent, 0, 100)));

        var stage = AnalysisStages.Describe(step);
        _eventBus.Publish(new AnalysisProgressEvent(
            trackGlobalId,
            step,
            monotonic,
            StageIndex: stage.Index,
            StageCount: stage.Count));
    }

    /// <summary>Squeezes the pipeline's own 0–100 progress into the 20–84 band the queue reserves for the audio pass.</summary>
    private static int MapAnalyzePercent(int percent) =>
        20 + (int)(Math.Clamp(percent, 0, 100) * 0.64);

    /// <summary>
    /// Runs the pipeline's progress callback inline (not via <see cref="Progress{T}"/>'s captured
    /// context) so per-stage reports arrive in order and never after completion.
    /// </summary>
    private sealed class CallbackProgress : IProgress<(int Percent, string Step)>
    {
        private readonly Action<int, string> _callback;
        public CallbackProgress(Action<int, string> callback) => _callback = callback;
        public void Report((int Percent, string Step) value) => _callback(value.Percent, value.Step);
    }

    private void PublishStatus(string performanceMode)
    {
        _eventBus.Publish(new AnalysisQueueStatusChangedEvent(
            QueuedCount: Math.Max(0, Volatile.Read(ref _queuedCount)),
            ProcessedCount: Math.Max(0, Volatile.Read(ref _processedCount)),
            CurrentTrackHash: _currentTrackHash,
            IsPaused: false,
            PerformanceMode: performanceMode,
            MaxConcurrency: MaxWorkers));
    }

    public void Dispose()
    {
        _requestSubscription.Dispose();
        _ingestionCompletedSubscription?.Dispose();
        foreach (var pair in _pendingIndexWaiters)
        {
            if (_pendingIndexWaiters.TryRemove(pair.Key, out var waiter))
                waiter.TrySetCanceled();
        }
        _dispatchCts.Cancel();
        try
        {
            // Bounded wait instead of an unconditional block — this runs during app shutdown
            // (DI singleton disposal), potentially on the UI thread; a dispatch loop that's slow
            // to observe cancellation shouldn't be able to hang the whole app close indefinitely.
            _dispatchLoopTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
            // intentional: shutdown cancellation stops the dispatch loop.
        }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException)
        {
            // intentional: shutdown cancellation wrapped by Task.Wait.
        }
        _dispatchCts.Dispose();
        _dispatchSignal.Dispose();
        _parallelismGate.Dispose();
    }
}

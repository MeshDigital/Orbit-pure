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
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;
using SLSKDONET.Services.Audio.Separation;

namespace SLSKDONET.Services.AudioAnalysis;

public sealed record QuickVocalScanProgress(
    bool IsRunning,
    bool IsPaused,
    int ScannedCount,
    int TotalPendingCount,
    string? CurrentTrackLabel);

public interface IQuickVocalScanService
{
    bool IsAvailable { get; }
    bool IsRunning { get; }
    bool IsPaused { get; }
    int ScannedCount { get; }
    int TotalPendingCount { get; }

    event Action<QuickVocalScanProgress>? ProgressChanged;

    /// <summary>Starts scanning un-scanned library tracks in the background (no-op if already running).</summary>
    void Start();

    /// <summary>Pauses between tracks without losing progress.</summary>
    void Pause();

    /// <summary>Resumes a paused scan.</summary>
    void Resume();

    /// <summary>Cancels and awaits completion of the background scan.</summary>
    Task StopAsync();

    /// <summary>Runs the quick vocal scan for a single track hash (also used by tests and calibration).</summary>
    Task<VocalActivity.QuickVocalScanResult?> ScanTrackAsync(string trackHash, CancellationToken ct = default);
}

/// <summary>
/// V3 Library quick vocal scan (#674): optional, pausable background job that runs every 3rd 7.8 s
/// Demucs chunk per un-scanned library track (~1/4 the cost of a full pass) to estimate vocal share,
/// class (Vocal / Some vocals / Instrumental), and "vocals only in intro".
/// </summary>
public sealed class QuickVocalScanService : IQuickVocalScanService, IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly DemucsOnnxSeparator _separator;
    private readonly IEventBus _eventBus;
    private readonly ILogger<QuickVocalScanService> _logger;

    private readonly object _gate = new();
    private readonly ManualResetEventSlim _pauseGate = new(initialState: true);
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private int _disposed;

    public bool IsAvailable => _separator.IsAvailable;
    public bool IsRunning { get; private set; }
    public bool IsPaused => !_pauseGate.IsSet;
    public int ScannedCount { get; private set; }
    public int TotalPendingCount { get; private set; }

    public event Action<QuickVocalScanProgress>? ProgressChanged;

    public QuickVocalScanService(
        IDbContextFactory<AppDbContext> dbFactory,
        DemucsOnnxSeparator separator,
        IEventBus eventBus,
        ILogger<QuickVocalScanService> logger)
    {
        _dbFactory = dbFactory;
        _separator = separator;
        _eventBus = eventBus;
        _logger = logger;
    }

    public void Start()
    {
        if (!IsAvailable)
        {
            _logger.LogInformation("[QuickVocalScan] Stem separation unavailable; quick scan not started.");
            return;
        }

        lock (_gate)
        {
            if (IsRunning)
            {
                _pauseGate.Set();
                return;
            }
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            _pauseGate.Set();
            IsRunning = true;
            ScannedCount = 0;
            TotalPendingCount = 0;
            var token = _cts.Token;
            _workerTask = Task.Run(() => RunLoopAsync(token), token);
        }
        Notify(null);
    }

    public void Pause()
    {
        _pauseGate.Reset();
        Notify(null);
    }

    public void Resume()
    {
        _pauseGate.Set();
        Notify(null);
    }

    public async Task StopAsync()
    {
        Task? task;
        lock (_gate)
        {
            _cts?.Cancel();
            _pauseGate.Set();
            task = _workerTask;
        }
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { _logger.LogDebug("[QuickVocalScan] Background scan cancelled by StopAsync."); }
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            List<(string Hash, string Label)> pending;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
            {
                var scannedHashes = await db.AudioFeatures.AsNoTracking()
                    .Where(f => f.VocalQuickScanned || f.VocalSectionsJson != null)
                    .Select(f => f.TrackUniqueHash)
                    .ToListAsync(ct).ConfigureAwait(false);
                var scannedSet = new HashSet<string>(scannedHashes, StringComparer.Ordinal);

                var entries = await db.LibraryEntries.AsNoTracking()
                    .Where(e => e.FilePath != null && e.FilePath != "")
                    .Select(e => new { e.UniqueHash, e.Artist, e.Title })
                    .ToListAsync(ct).ConfigureAwait(false);

                pending = entries
                    .Where(e => !string.IsNullOrWhiteSpace(e.UniqueHash) && !scannedSet.Contains(e.UniqueHash))
                    .DistinctBy(e => e.UniqueHash)
                    .Select(e => (e.UniqueHash, $"{e.Artist} - {e.Title}"))
                    .ToList();
            }

            TotalPendingCount = pending.Count;
            Notify(null);

            foreach (var (hash, label) in pending)
            {
                ct.ThrowIfCancellationRequested();
                // Wait while paused without busy-looping.
                while (!_pauseGate.IsSet)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }

                Notify(label);
                try
                {
                    await ScanTrackAsync(hash, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[QuickVocalScan] Failed on {Hash}; continuing.", hash);
                }

                ScannedCount++;
                Notify(label);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[QuickVocalScan] Stopped after {Count}/{Total} tracks.", ScannedCount, TotalPendingCount);
        }
        finally
        {
            lock (_gate)
            {
                IsRunning = false;
            }
            Notify(null);
        }
    }

    public async Task<VocalActivity.QuickVocalScanResult?> ScanTrackAsync(string trackHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trackHash) || !IsAvailable) return null;

        string? filePath;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var entry = await db.LibraryEntries.AsNoTracking()
                .FirstOrDefaultAsync(e => e.UniqueHash == trackHash, ct).ConfigureAwait(false);
            filePath = entry?.FilePath;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                var pt = await db.PlaylistTracks.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.TrackUniqueHash == trackHash && t.ResolvedFilePath != null && t.ResolvedFilePath != "", ct)
                    .ConfigureAwait(false);
                filePath = pt?.ResolvedFilePath;
            }
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var (chunks, durationSec, totalChunks) = await _separator
            .SeparateVocalsStridedAsync(filePath, VocalActivity.QuickScanChunkStride, ct)
            .ConfigureAwait(false);

        var frameChunks = new List<(double StartSeconds, IReadOnlyList<double> VocalDb, IReadOnlyList<double> MixDb)>(chunks.Count);
        foreach (var c in chunks)
        {
            var vDb = VocalActivity.FrameDb(c.VocalStereo, channels: 2, DemucsOnnxSeparator.ModelSampleRate, VocalActivity.FrameSeconds);
            var mDb = VocalActivity.FrameDb(c.MixStereo, channels: 2, DemucsOnnxSeparator.ModelSampleRate, VocalActivity.FrameSeconds);
            frameChunks.Add((c.StartSeconds, vDb, mDb));
        }

        var result = VocalActivity.FromStridedChunks(frameChunks, durationSec, totalChunks);

        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var features = await db.AudioFeatures.FirstOrDefaultAsync(f => f.TrackUniqueHash == trackHash, ct).ConfigureAwait(false);
            if (features is null)
            {
                features = new AudioFeaturesEntity { TrackUniqueHash = trackHash, TrackDuration = (float)durationSec };
                db.AudioFeatures.Add(features);
            }
            VocalActivity.ApplyQuickScan(result, features);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        _eventBus.Publish(new TrackMetadataUpdatedEvent(trackHash));
        return result;
    }

    private void Notify(string? currentLabel) =>
        ProgressChanged?.Invoke(new QuickVocalScanProgress(IsRunning, IsPaused, ScannedCount, TotalPendingCount, currentLabel));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts?.Cancel();
        _cts?.Dispose();
        _pauseGate.Dispose();
    }
}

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
using SLSKDONET.Models;
using SLSKDONET.Views;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>What one run of <see cref="GridHitRepairService"/> did.</summary>
public sealed record GridHitRepairResult(int Checked, int Moved, int Unclear, int CuesMoved, int Unreadable, int FilesMissing);

/// <summary>A track's sound as the player plays it. May renew what the stored waveform shows on <paramref name="features"/>.</summary>
public delegate Task<(float[] Mono, int SampleRate)> PlayerSoundDecoder(string filePath, AudioFeaturesEntity features, CancellationToken ct);

/// <summary>
/// One-time pass that puts the grids stored before <see cref="GridHitAligner"/> existed on the real hits. It has to
/// listen to the files, so like <see cref="HalfBeatGridRepairService"/> (which goes first) it reads one at a time at
/// low priority, waits while tracks are being analysed and goes on where it stopped after a restart. Grids and cues
/// the user made, Rekordbox's grids and locked cue sets are never changed; automatic cues move along with their beat.
/// </summary>
public sealed class GridHitRepairService
{
    private const string PassName = "grid-hits-v1";
    private const double MaxDurationSeconds = 20 * 60; // whole mixes: too much audio in memory, and no single grid
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(5), Poll = TimeSpan.FromSeconds(20);

    private readonly ILogger<GridHitRepairService> _logger;
    private readonly DatabaseService _database;
    private readonly IEventBus _eventBus;
    private readonly PlayerSoundDecoder _decode;
    private readonly Func<bool> _mustWait;

    public GridHitRepairService(ILogger<GridHitRepairService> logger, DatabaseService database, IEventBus eventBus,
        AudioIngestionPipeline ingestion, WaveformExtractionService waveform, HalfBeatGridRepairService halfBeat, AnalysisQueueService? analysisQueue = null)
        : this(logger, database, eventBus, (path, features, ct) => DecodeAsync(ingestion, waveform, path, features, ct),
            () => halfBeat.IsRunning || analysisQueue?.PendingCount > 0)
    {
    }

    internal GridHitRepairService(ILogger<GridHitRepairService> logger, DatabaseService database, IEventBus eventBus,
        PlayerSoundDecoder decode, Func<bool> mustWait) =>
        (_logger, _database, _eventBus, _decode, _mustWait) = (logger, database, eventBus, decode, mustWait);

    /// <summary>Where the backup, the progress and the "done" marker live. Overridable in tests (never the real AppData).</summary>
    internal string DataDirectory { get; set; } = Path.Combine(OrbitPaths.RoamingRoot, "ORBIT", "Backups");

    private string MarkerPath => Path.Combine(DataDirectory, $"{PassName}.done");
    private string ProgressPath => Path.Combine(DataDirectory, $"{PassName}.progress");

    /// <summary>Starts the pass in the background if it hasn't finished yet. Never throws.</summary>
    public void StartIfPending(CancellationToken ct = default)
    {
        if (File.Exists(MarkerPath)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StartDelay, ct).ConfigureAwait(false);
                await RunAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // intentional: app shutdown stops the pass; it goes on from the progress file next launch.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[GridHits] Pass failed; it will go on at the next launch.");
            }
        }, ct);
    }

    public async Task<GridHitRepairResult> RunAsync(CancellationToken ct = default)
    {
        if (File.Exists(MarkerPath)) return new GridHitRepairResult(0, 0, 0, 0, 0, 0);
        await WaitAsync(ct).ConfigureAwait(false);

        Directory.CreateDirectory(DataDirectory);
        var done = File.Exists(ProgressPath) ? (await File.ReadAllLinesAsync(ProgressPath, ct).ConfigureAwait(false)).ToHashSet() : new HashSet<string>();
        List<(string Hash, string Path)> todo;
        using (var db = new AppDbContext())
        {
            // Rekordbox's and the user's grids are only listened to: Sync then knows how far off they are.
            var hashes = (await db.AudioFeatures.AsNoTracking()
                .Where(f => f.Bpm > 0 && f.BeatGridJson.Length > 2 && !f.IsVariableTempo && f.GridHitMs == null && f.TrackDuration < MaxDurationSeconds)
                .Select(f => f.TrackUniqueHash).ToListAsync(ct).ConfigureAwait(false)).Where(h => !done.Contains(h)).ToHashSet();
            todo = (await db.LibraryEntries.AsNoTracking().Where(e => e.FilePath != null && e.FilePath != "")
                .Select(e => new { e.UniqueHash, e.FilePath }).ToListAsync(ct).ConfigureAwait(false))
                .Where(e => hashes.Remove(e.UniqueHash)).Select(e => (e.UniqueHash, e.FilePath!)).ToList();
        }
        if (todo.Count > 0) _logger.LogInformation("[GridHits] Checking the grids of {Count} tracks against their drums", todo.Count);

        int looked = 0, moved = 0, unclear = 0, cues = 0, unreadable = 0, missing = 0;
        foreach (var (hash, path) in todo)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path)) { missing++; continue; }
            await WaitAsync(ct).ConfigureAwait(false);

            var drawn = new AudioFeaturesEntity { TrackUniqueHash = hash };
            float[] mono; int rate;
            try { (mono, rate) = await _decode(path, drawn, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[GridHits] Could not read {File}; its grid is left as it is", Path.GetFileName(path));
                unreadable++;
                Done(hash);
                continue;
            }

            // Read after decoding, which takes a moment: the grid may have been edited or analysed meanwhile.
            var features = await _database.GetAudioFeaturesByHashAsync(hash).ConfigureAwait(false);
            if (features is null) { Done(hash); continue; }
            var before = BeatGridFitter.ParseTicks(features.BeatGridJson);
            var outcome = GridHitAligner.Correct(features, mono, rate);
            looked++;
            if (outcome == GridHitOutcome.Unclear) unclear++;

            bool redrawn = drawn.WaveformBlob is { Length: > 0 } && features.WaveformBlob is { Length: > 0 };
            if (redrawn) (features.WaveformBlob, features.WaveformBlobSampleCount) = (drawn.WaveformBlob, drawn.WaveformBlobSampleCount);
            if (outcome == GridHitOutcome.Moved || redrawn) await BackupOnceAsync().ConfigureAwait(false);
            if (outcome is GridHitOutcome.Moved or GridHitOutcome.Kept || redrawn) await _database.UpdateAudioFeaturesAsync(features).ConfigureAwait(false);
            if (outcome == GridHitOutcome.Moved)
            {
                moved++;
                cues += await MoveAutoCuesAsync(hash, before, BeatGridFitter.ParseTicks(features.BeatGridJson), ct).ConfigureAwait(false);
                await _database.ReindexPhraseBarsFromSecondsAsync(hash, features.Bpm, features.DownbeatOffsetSeconds, ct).ConfigureAwait(false);
            }
            Done(hash);
            if (looked % 250 == 0) _logger.LogInformation("[GridHits] {Looked} listened to, {Moved} moved", looked, moved);
        }

        var result = new GridHitRepairResult(looked, moved, unclear, cues, unreadable, missing);
        _logger.LogInformation("[GridHits] Done: {Result}", result);
        if (missing == 0) File.WriteAllText(MarkerPath, $"{DateTime.UtcNow:O}\n{result}\n");

        if (moved > 0)
            _eventBus.Publish(new ToastRequestedEvent(
                "Beat grids moved onto the beat",
                $"{moved} grids sat a little beside the drums and are now on them, so double drops hit together. Automatic cues moved along; your own cues and grids, and Rekordbox's, haven't changed.",
                NotificationType.Success, TimeSpan.FromSeconds(12)));
        return result;
    }

    /// <summary>Automatic cues that sat on a beat stay on that beat. Regenerating them could choose other places.</summary>
    private static async Task<int> MoveAutoCuesAsync(string hash, double[] before, double[] after, CancellationToken ct)
    {
        using var db = new AppDbContext();
        if (await db.CueSetProtections.AnyAsync(p => p.TrackUniqueHash == hash && p.IsLocked, ct).ConfigureAwait(false)) return 0;
        var cues = await db.CuePoints.Where(c => c.TrackUniqueHash == hash && c.IsAutoGenerated).ToListAsync(ct).ConfigureAwait(false);
        int moved = 0;
        foreach (var cue in cues)
        {
            if (Moved(cue.TimestampInSeconds) is not { } start) continue;
            if (cue.IsLoop && Moved(cue.LoopEndSeconds) is { } end) cue.LoopEndSeconds = end;
            cue.TimestampInSeconds = start;
            moved++;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return moved;

        double? Moved(double seconds)
        {
            if (Nearest(before, seconds) is var old && Math.Abs(old - seconds) > 0.012) return null;
            return Nearest(after, seconds);
        }
    }

    private static double Nearest(double[] beats, double seconds)
    {
        int i = Array.BinarySearch(beats, seconds);
        if (i >= 0) return beats[i];
        i = ~i;
        return i == 0 ? beats[0] : i == beats.Length || seconds - beats[i - 1] < beats[i] - seconds ? beats[i - 1] : beats[i];
    }

    private async Task WaitAsync(CancellationToken ct)
    {
        while (_mustWait()) await Task.Delay(Poll, ct).ConfigureAwait(false);
    }

    private void Done(string hash) => File.AppendAllText(ProgressPath, hash + "\n");

    private async Task BackupOnceAsync()
    {
        if (Directory.EnumerateFiles(DataDirectory, $"library.db.bak-{PassName}-*").Any()) return;
        string target = Path.Combine(DataDirectory, $"library.db.bak-{PassName}-{DateTime.Now:yyyyMMdd-HHmmss}");
        await SqliteBackupHelper.BackupWithRetryAsync(OrbitPaths.LibraryDbPath, target).ConfigureAwait(false);
        _logger.LogInformation("[GridHits] Backup before the first change: {Backup}", target);
    }

    private static async Task<(float[] Mono, int SampleRate)> DecodeAsync(AudioIngestionPipeline ingestion, WaveformExtractionService waveform,
        string path, AudioFeaturesEntity features, CancellationToken ct)
    {
        // Streaming leaves no temp file behind; only files the player times differently from FFmpeg need the other way.
        if (!AudioIngestionPipeline.PlayerDecodesItself(path)) return await HalfBeatGridRepairService.DecodeAsync(ingestion, path, ct).ConfigureAwait(false);
        string wav = await ingestion.DecodeToTempWavAsync(new TrackAudioSource(path), ct).ConfigureAwait(false);
        try
        {
            // The stored waveform was drawn with FFmpeg's timing: draw it again, or it would sit beside the grid.
            await waveform.ExtractAsync(wav, features, ct).ConfigureAwait(false);
            var (samples, rate, channels) = AudioIngestionPipeline.ReadPcmFloat(wav);
            var mono = new float[samples.Length / channels];
            for (int i = 0; i < mono.Length; i++)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++) sum += samples[i * channels + c];
                mono[i] = sum / channels;
            }
            return (mono, rate);
        }
        finally
        {
            File.Delete(wav);
        }
    }
}

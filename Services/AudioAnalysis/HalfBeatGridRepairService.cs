using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services.Rekordbox;
using SLSKDONET.Views;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>What one run of <see cref="HalfBeatGridRepairService"/> did.</summary>
public sealed record HalfBeatRepairResult(int Checked, int FromRekordbox, int Moved, int Unsure, int CuesRefreshed, int Unreadable, int FilesMissing);

/// <summary>Decodes a file to mono samples. Throws when it can't be read.</summary>
public delegate Task<(float[] Mono, int SampleRate)> MonoDecoder(string filePath, CancellationToken ct);

/// <summary>
/// One-time pass over the grids stored before <see cref="HalfBeatGridCorrector"/> existed (accuracy plan AC3).
/// It has to listen to the files, so it reads one at a time at low priority, waits while tracks are being
/// analysed, and picks up where it stopped after a restart. Grids and cues the user made are never changed;
/// automatic cues follow a corrected grid unless the cue set is locked. A backup is made before the first change.
/// Tracks whose file is away (a drive that isn't connected) are tried again at the next start.
/// </summary>
public sealed class HalfBeatGridRepairService
{
    private const string PassName = "half-beat-grids-v1";
    private const double MaxDurationSeconds = 20 * 60; // whole mixes: too much audio in memory, and no single grid
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(4), Poll = TimeSpan.FromSeconds(20);

    private readonly ILogger<HalfBeatGridRepairService> _logger;
    private readonly DatabaseService _database;
    private readonly IRekordboxPssiService _rekordbox;
    private readonly IEventBus _eventBus;
    private readonly MonoDecoder _decode;
    private readonly Func<string, CancellationToken, Task<CueRegenerationOutcome>> _regenerateCues;
    private readonly Func<bool> _mustWait;

    public HalfBeatGridRepairService(ILogger<HalfBeatGridRepairService> logger, DatabaseService database, IRekordboxPssiService rekordbox,
        IEventBus eventBus, AudioIngestionPipeline ingestion, AnalyzeTrackStructureJob cueJob, PhraseSourceRepairService phraseRepair,
        AnalysisQueueService? analysisQueue = null)
        : this(logger, database, rekordbox, eventBus, (path, ct) => DecodeAsync(ingestion, path, ct), cueJob.RegenerateCuesOnlyAsync,
            // New cues need the repaired phrases, so that pass goes first.
            () => !phraseRepair.IsDone || analysisQueue?.PendingCount > 0)
    {
    }

    internal HalfBeatGridRepairService(ILogger<HalfBeatGridRepairService> logger, DatabaseService database, IRekordboxPssiService rekordbox,
        IEventBus eventBus, MonoDecoder decode, Func<string, CancellationToken, Task<CueRegenerationOutcome>> regenerateCues, Func<bool> mustWait)
    {
        (_logger, _database, _rekordbox, _eventBus) = (logger, database, rekordbox, eventBus);
        (_decode, _regenerateCues, _mustWait) = (decode, regenerateCues, mustWait);
    }

    /// <summary>Where the backup, the progress and the "done" marker live. Overridable in tests (never the real AppData).</summary>
    internal string DataDirectory { get; set; } = Path.Combine(OrbitPaths.RoamingRoot, "ORBIT", "Backups");

    private string MarkerPath => Path.Combine(DataDirectory, $"{PassName}.done");
    private string ProgressPath => Path.Combine(DataDirectory, $"{PassName}.progress");

    /// <summary>Started this session and not finished: passes that build on these grids wait for it.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Starts the pass in the background if it hasn't finished yet. Never throws.</summary>
    public void StartIfPending(CancellationToken ct = default)
    {
        if (File.Exists(MarkerPath)) return;
        IsRunning = true;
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
                _logger.LogError(ex, "[HalfBeatRepair] Pass failed; it will go on at the next launch.");
            }
            finally
            {
                IsRunning = false;
            }
        }, ct);
    }

    public async Task<HalfBeatRepairResult> RunAsync(CancellationToken ct = default)
    {
        var nothing = new HalfBeatRepairResult(0, 0, 0, 0, 0, 0, 0);
        if (File.Exists(MarkerPath)) return nothing;
        await WaitAsync(ct).ConfigureAwait(false);

        Directory.CreateDirectory(DataDirectory);
        var done = File.Exists(ProgressPath) ? (await File.ReadAllLinesAsync(ProgressPath, ct).ConfigureAwait(false)).ToHashSet() : new HashSet<string>();
        List<(string Hash, string Path)> todo;
        using (var db = new AppDbContext())
        {
            var hashes = (await db.AudioFeatures.AsNoTracking()
                .Where(f => f.Bpm > 0 && f.BeatGridJson.Length > 2 && !f.GridVerified && !f.IsVariableTempo
                            && f.GridSource != GridWriteRules.SourceUser && f.GridSource != GridWriteRules.SourceRekordbox
                            && f.TrackDuration < MaxDurationSeconds)
                .Select(f => f.TrackUniqueHash).ToListAsync(ct).ConfigureAwait(false)).Where(h => !done.Contains(h)).ToHashSet();
            todo = (await db.LibraryEntries.AsNoTracking().Where(e => e.FilePath != null && e.FilePath != "")
                .Select(e => new { e.UniqueHash, e.FilePath }).ToListAsync(ct).ConfigureAwait(false))
                .Where(e => hashes.Remove(e.UniqueHash)).Select(e => (e.UniqueHash, e.FilePath!)).ToList();
        }
        if (todo.Count > 0) _logger.LogInformation("[HalfBeatRepair] Checking the grids of {Count} tracks", todo.Count);

        int looked = 0, adopted = 0, moved = 0, unsure = 0, cues = 0, unreadable = 0, missing = 0;
        foreach (var (hash, path) in todo)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path)) { missing++; continue; }

            var features = await _database.GetAudioFeaturesByHashAsync(hash).ConfigureAwait(false);
            var theirs = features is null ? null : await _rekordbox.GetBeatGridAsync(path, ct).ConfigureAwait(false);
            if (features is null || !HalfBeatGridCorrector.NeedsAudio(features, theirs)) { Done(hash); continue; }

            await WaitAsync(ct).ConfigureAwait(false);
            float[] mono; int rate;
            try { (mono, rate) = await _decode(path, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[HalfBeatRepair] Could not read {File}; its grid is left as it is", Path.GetFileName(path));
                unreadable++;
                Done(hash);
                continue;
            }

            // Read again: decoding takes a moment, and the grid may have been edited or analysed meanwhile.
            features = await _database.GetAudioFeaturesByHashAsync(hash).ConfigureAwait(false);
            var outcome = features is null ? HalfBeatOutcome.NotChecked : HalfBeatGridCorrector.Correct(features, theirs, mono, rate);
            looked++;
            if (outcome is HalfBeatOutcome.TookRekordbox or HalfBeatOutcome.Moved or HalfBeatOutcome.Unsure)
            {
                await BackupOnceAsync().ConfigureAwait(false);
                await _database.UpdateAudioFeaturesAsync(features!).ConfigureAwait(false);
                if (outcome == HalfBeatOutcome.TookRekordbox) adopted++;
                else if (outcome == HalfBeatOutcome.Moved) moved++;
                else unsure++;
                if (outcome != HalfBeatOutcome.Unsure && await HasAutoCuesAsync(hash, ct).ConfigureAwait(false)
                    && await _regenerateCues(hash, ct).ConfigureAwait(false) == CueRegenerationOutcome.Regenerated) cues++;
            }
            Done(hash);
            if (looked % 250 == 0) _logger.LogInformation("[HalfBeatRepair] {Looked} listened to, {Changed} corrected", looked, adopted + moved);
        }

        var result = new HalfBeatRepairResult(looked, adopted, moved, unsure, cues, unreadable, missing);
        _logger.LogInformation("[HalfBeatRepair] Done: {Result}", result);
        if (missing == 0) File.WriteAllText(MarkerPath, $"{DateTime.UtcNow:O}\n{result}\n");

        if (adopted + moved > 0)
            _eventBus.Publish(new ToastRequestedEvent(
                "Beat grids corrected",
                $"{adopted + moved} grids were half a beat off and are now on the beat. Automatic cues moved along; your own cues and grids haven't changed."
                + (unsure > 0 ? $" {unsure} more are marked for review." : ""),
                NotificationType.Success, TimeSpan.FromSeconds(12)));
        return result;
    }

    private async Task WaitAsync(CancellationToken ct)
    {
        while (_mustWait()) await Task.Delay(Poll, ct).ConfigureAwait(false);
    }

    private void Done(string hash) => File.AppendAllText(ProgressPath, hash + "\n");

    private static async Task<bool> HasAutoCuesAsync(string hash, CancellationToken ct)
    {
        using var db = new AppDbContext();
        return await db.CuePoints.AsNoTracking().AnyAsync(c => c.TrackUniqueHash == hash && c.IsAutoGenerated, ct).ConfigureAwait(false);
    }

    private async Task BackupOnceAsync()
    {
        if (Directory.EnumerateFiles(DataDirectory, $"library.db.bak-{PassName}-*").Any()) return;
        string target = Path.Combine(DataDirectory, $"library.db.bak-{PassName}-{DateTime.Now:yyyyMMdd-HHmmss}");
        await SqliteBackupHelper.BackupWithRetryAsync(OrbitPaths.LibraryDbPath, target).ConfigureAwait(false);
        _logger.LogInformation("[HalfBeatRepair] Backup before the first change: {Backup}", target);
    }

    internal static async Task<(float[] Mono, int SampleRate)> DecodeAsync(AudioIngestionPipeline ingestion, string path, CancellationToken ct)
    {
        var mono = new List<float>(AudioIngestionPipeline.TargetSampleRate * 300);
        float sum = 0;
        int channel = 0; // a chunk may end between the channels of one frame
        await ingestion.DecodePcmStreamAsync(path, chunk =>
        {
            foreach (var sample in chunk)
            {
                sum += sample;
                if (++channel < AudioIngestionPipeline.TargetChannels) continue;
                mono.Add(sum / AudioIngestionPipeline.TargetChannels);
                (sum, channel) = (0, 0);
            }
        }, ct).ConfigureAwait(false);
        return (mono.ToArray(), AudioIngestionPipeline.TargetSampleRate);
    }
}

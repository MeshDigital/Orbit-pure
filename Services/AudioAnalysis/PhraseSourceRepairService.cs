using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;
using SLSKDONET.Services.Rekordbox;
using SLSKDONET.Views;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>What <see cref="PhraseSourceRepairService"/> did.</summary>
public sealed record PhraseSourceRepairResult(int Relabelled, int FromRekordbox, int FromStoredImport, int WithoutImport);

/// <summary>
/// One-time repair of phrases stored under Rekordbox's name (accuracy plan AC1). Until 2026-12-28
/// <see cref="PhraseBarMigrationService"/> gave ORBIT's own rule-based rows the source of the legacy
/// JSON column, so on tracks with a Rekordbox import the wrong rows were trusted for cue placement and
/// the real import was never read again. This gives those rows their own name back ("Heuristic") and
/// stores Rekordbox's phrases beside them: read again from Rekordbox's analysis files, because imports
/// made before #907 were laid out on ORBIT's beat grid, or else from the stored import.
/// The user's own phrases, and all cues, are left alone. Runs once, after a backup.
/// </summary>
public sealed class PhraseSourceRepairService
{
    private const string PassName = "phrase-source-v1";
    private const string Rekordbox = "RekordboxPSSI";
    private const string Heuristic = "Heuristic";
    private const double PastEndToleranceSeconds = 5.0; // as PhraseSourceResolver.Sanitize
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(150); // after the bar migration has started

    private readonly ILogger<PhraseSourceRepairService> _logger;
    private readonly IRekordboxPssiService _rekordbox;
    private readonly IEventBus _eventBus;

    public PhraseSourceRepairService(ILogger<PhraseSourceRepairService> logger, IRekordboxPssiService rekordbox, IEventBus eventBus)
    {
        _logger = logger;
        _rekordbox = rekordbox;
        _eventBus = eventBus;
    }

    /// <summary>Where the backup and the "done" marker live. Overridable in tests (never the real AppData).</summary>
    internal string DataDirectory { get; set; } = Path.Combine(OrbitPaths.RoamingRoot, "ORBIT", "Backups");

    private string MarkerPath => Path.Combine(DataDirectory, $"{PassName}.done");

    /// <summary>Whether the pass has run on this library.</summary>
    public bool IsDone => File.Exists(MarkerPath);

    /// <summary>Starts the pass in the background if it hasn't run yet. Never throws.</summary>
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
                // intentional: app shutdown cancels the one-off pass; no marker is written, so it retries next launch.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[PhraseSourceRepair] Pass failed; it will retry on next launch.");
            }
        }, ct);
    }

    public async Task<PhraseSourceRepairResult> RunAsync(CancellationToken ct = default)
    {
        var nothing = new PhraseSourceRepairResult(0, 0, 0, 0);
        if (File.Exists(MarkerPath)) return nothing;

        List<string> hashes;
        using (var db = new AppDbContext())
        {
            var imported = await db.AudioFeatures.AsNoTracking()
                .Where(f => f.PhraseSegmentsSource == Rekordbox).Select(f => f.TrackUniqueHash).ToListAsync(ct).ConfigureAwait(false);
            var stored = await db.TrackPhrases.AsNoTracking()
                .Where(p => p.Source == Rekordbox).Select(p => p.TrackUniqueHash).Distinct().ToListAsync(ct).ConfigureAwait(false);
            hashes = imported.Union(stored).ToList();
        }
        if (hashes.Count == 0) { WriteMarker("no Rekordbox phrases"); return nothing; }

        string backup = await BackupLibraryAsync().ConfigureAwait(false);
        _logger.LogInformation("[PhraseSourceRepair] Checking the phrases of {Count} tracks (backup: {Backup})", hashes.Count, backup);

        int relabelled = 0, fresh = 0, fromStored = 0, without = 0;
        foreach (var hash in hashes)
        {
            ct.ThrowIfCancellationRequested();
            using var db = new AppDbContext();
            var features = await db.AudioFeatures.AsNoTracking().FirstOrDefaultAsync(f => f.TrackUniqueHash == hash, ct).ConfigureAwait(false);
            bool analysed = features is { Bpm: > 0 };

            var path = !analysed ? null : await db.LibraryEntries.AsNoTracking()
                .Where(e => e.UniqueHash == hash).Select(e => e.FilePath).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            var import = string.IsNullOrWhiteSpace(path) ? null
                : await _rekordbox.AnalyzeAsync(path, features!.Bpm, Downbeat(features), ParseGrid(features.BeatGridJson), ct).ConfigureAwait(false);
            bool isFresh = analysed && Fits(import, features!.TrackDuration);
            if (!isFresh)
            {
                import = analysed && string.Equals(features!.PhraseSegmentsSource, Rekordbox, StringComparison.OrdinalIgnoreCase)
                    ? PhraseBarMigrationService.ParsePhraseSegments(features.PhraseSegmentsJson)
                    : null;
                if (import is not null && !Fits(import, features!.TrackDuration)) import = null;
            }

            // Read last: Rekordbox's files take a moment, and an analysis may have written meanwhile.
            var rows = await db.TrackPhrases.Where(p => p.TrackUniqueHash == hash && p.Source == Rekordbox).ToListAsync(ct).ConfigureAwait(false);
            var mislabelled = rows.Where(IsRuleBased).ToList();
            foreach (var row in mislabelled) row.Source = Heuristic;
            if (mislabelled.Count > 0) relabelled++;

            if (import is not null)
            {
                db.TrackPhrases.RemoveRange(rows.Except(mislabelled));
                db.TrackPhrases.AddRange(PhraseSourceResolver.ToTrackPhrases(hash, import, Rekordbox, features!.Bpm, Downbeat(features)));
                if (isFresh) fresh++; else fromStored++;
            }
            else without++;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var result = new PhraseSourceRepairResult(relabelled, fresh, fromStored, without);
        string summary = $"{relabelled} tracks relabelled; Rekordbox phrases read again for {fresh}, restored from the stored import for {fromStored}, none usable for {without}";
        _logger.LogInformation("[PhraseSourceRepair] Done: {Summary}", summary);
        WriteMarker(summary);

        if (relabelled > 0)
            _eventBus.Publish(new ToastRequestedEvent(
                "Phrases repaired",
                $"{relabelled} tracks used ORBIT's own old phrases as if they came from Rekordbox. Your cues haven't changed; generate them again on a track to use the repaired phrases.",
                NotificationType.Success, TimeSpan.FromSeconds(12)));
        return result;
    }

    /// <summary>Only ORBIT's own structural analysis stores a section embedding; an import never has one.</summary>
    internal static bool IsRuleBased(TrackPhraseEntity phrase) => !string.IsNullOrWhiteSpace(phrase.SectionEmbeddingJson);

    // A phrase that starts after the music ends belongs to another file or an older, wrong grid.
    private static bool Fits(IReadOnlyList<PhraseSegment>? segments, double duration) =>
        segments is { Count: >= 2 } && (duration <= 0 || segments.All(s => s.Start <= duration + PastEndToleranceSeconds));

    private static double Downbeat(AudioFeaturesEntity f) => f.DownbeatOffsetSeconds > 0 ? f.DownbeatOffsetSeconds : 0.0;

    private List<double>? ParseGrid(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]") return null;
        try { return JsonSerializer.Deserialize<List<double>>(json); }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "[PhraseSourceRepair] Unreadable beat grid; Rekordbox's own or a constant tempo is used");
            return null;
        }
    }

    private async Task<string> BackupLibraryAsync()
    {
        Directory.CreateDirectory(DataDirectory);
        string target = Path.Combine(DataDirectory, $"library.db.bak-{PassName}-{DateTime.Now:yyyyMMdd-HHmmss}");
        await SqliteBackupHelper.BackupWithRetryAsync(OrbitPaths.LibraryDbPath, target).ConfigureAwait(false);
        return target;
    }

    private void WriteMarker(string summary)
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(MarkerPath, $"{DateTime.UtcNow:O}\n{summary}\n");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PhraseSourceRepair] Could not write marker {Path}", MarkerPath);
        }
    }
}

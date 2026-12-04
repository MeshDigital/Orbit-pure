using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Models.Stem;
using SLSKDONET.Services.Audio.Separation;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>
/// On-demand vocal-activity detection (#285). The Essentia <c>voice_instrumental</c> head was never
/// viable (instrumental EDM scores as voice — see the issue's evaluation), so the vocal span, density
/// and class are instead derived from the RMS of the Demucs <em>vocal stem</em>, the accurate signal.
///
/// Cost is one stem separation per track, so this is only run when the DJ asks for it — "Check
/// clashes" in the Sets page — and <see cref="CachedStemSeparator"/> makes repeat runs instant.
/// A missing model, a missing file, or a track with no analysis row is logged and left untouched:
/// the vocal fields stay null, so every consumer keeps treating the data as unknown, which is honest.
/// </summary>
public interface IVocalActivityService
{
    /// <summary>True when the stem separator (Demucs) is available, so on-demand detection can run.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Ensures the vocal span/density are written for each given track hash that hasn't been measured,
    /// separating stems on demand (cache-through). Never throws; per-track failures are logged and skipped.
    /// </summary>
    Task EnsureVocalDataAsync(IReadOnlyCollection<string> hashes, CancellationToken ct = default);
}

public sealed class VocalActivityService : IVocalActivityService, IDisposable
{
    /// <summary>RMS window for the vocal curve, in seconds.</summary>
    public const double WindowSeconds = 0.5;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly CachedStemSeparator _separator;
    private readonly ILogger<VocalActivityService> _logger;

    /// <summary>Upper bound on concurrent stem separations (#304); separation is GPU/CPU-heavy.</summary>
    private const int MaxConcurrentSeparations = 2;

    /// <summary>
    /// One stem separation peaks at 5–7 GB RAM (#690). On PCs with 16 GB RAM or less (allowing slack
    /// up to 18 GB for reporting variance), serialize separations to 1 at a time to avoid OOM.
    /// </summary>
    internal const long LowMemoryConcurrencyThresholdBytes = 18L * Platform.HardwareProfile.GB;

    internal static int ResolveConcurrency(long totalMemoryBytes) =>
        totalMemoryBytes > 0 && totalMemoryBytes <= LowMemoryConcurrencyThresholdBytes
            ? 1
            : MaxConcurrentSeparations;

    /// <summary>
    /// How long one track may take; a stuck separation must not block the whole set (#304). Grows with the track:
    /// a fixed 5 minutes cut off long tracks on a slower processor.
    /// </summary>
    internal Func<double, TimeSpan> TimeoutFor { get; set; } = trackSeconds => TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(Math.Max(0, trackSeconds) * 2);

    private readonly SemaphoreSlim _separationGate;
    private readonly IEventBus _eventBus;
    private int _disposed;

    internal int MaxConcurrency { get; }

    public VocalActivityService(
        IDbContextFactory<AppDbContext> dbFactory,
        CachedStemSeparator separator,
        ILogger<VocalActivityService> logger,
        IEventBus eventBus,
        int? maxConcurrentSeparations = null)
    {
        _dbFactory = dbFactory;
        _separator = separator;
        _logger = logger;
        _eventBus = eventBus;
        MaxConcurrency = Math.Max(1, maxConcurrentSeparations ?? ResolveConcurrency(Platform.HardwareCapabilities.Current.TotalMemoryBytes));
        _separationGate = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _separationGate.Dispose();
    }

    public bool IsAvailable => _separator.IsAvailable;

    public async Task EnsureVocalDataAsync(IReadOnlyCollection<string> hashes, CancellationToken ct = default)
    {
        if (!IsAvailable)
        {
            _logger.LogInformation(
                "[VocalActivity] Stem separation isn't available (Demucs model missing or switched off); vocal detection skipped.");
            return;
        }

        var unique = hashes
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // #304: run detections with bounded concurrency instead of one-at-a-time, so a set with
        // several un-measured tracks doesn't serialize for minutes.
        var tasks = unique.Select(hash => ProcessOneAsync(hash, ct)).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task ProcessOneAsync(string hash, CancellationToken ct)
    {
        await _separationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            _eventBus.Publish(new TrackDetailedStatusEvent(hash, "Measuring vocals (stem separation)…"));
            try
            {
                await DetectAsync(hash, ct).ConfigureAwait(false);
                _eventBus.Publish(new TrackDetailedStatusEvent(hash, "Vocal analysis complete"));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _eventBus.Publish(new TrackDetailedStatusEvent(hash, "Vocal analysis failed", IsError: true));
                _logger.LogWarning(ex, "[VocalActivity] Couldn't detect vocals for {Hash}; vocal fields left unset.", hash);
            }
        }
        finally
        {
            _separationGate.Release();
        }
    }

    private async Task DetectAsync(string hash, CancellationToken ct)
    {
        string? path;
        double trackSeconds;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var features = await db.AudioFeatures.AsNoTracking()
                .FirstOrDefaultAsync(f => f.TrackUniqueHash == hash, ct).ConfigureAwait(false);
            if (features is null)
            {
                _logger.LogInformation("[VocalActivity] No audio features row for {Hash}; skipping.", hash);
                return;
            }
            if (VocalActivity.IsMeasured(features))
                return; // already measured (an instrumental has an empty section list)
            trackSeconds = features.TrackDuration;
            path = await ResolvePathAsync(db, hash, ct).ConfigureAwait(false);
        }

        if (path is null)
        {
            _logger.LogInformation("[VocalActivity] No local audio file for {Hash}; vocal fields left unset.", hash);
            return;
        }

        var outputDir = Path.Combine(Path.GetTempPath(), "orbit_vocal", Guid.NewGuid().ToString("N"));
        try
        {
            Dictionary<StemType, string> stems;
            try
            {
                // #304: cap a single separation so a stuck model run can't block the whole set.
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeoutFor(trackSeconds));
                stems = await _separator.SeparateVocalsAsync(path, outputDir, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The time limit, not the user: this track failed. As a cancellation it ended the whole Prep for Mix run.
                throw new TimeoutException($"Separating the vocals took longer than {TimeoutFor(trackSeconds).TotalMinutes:0} minutes.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex, "[VocalActivity] Stem separation failed for {Hash}; vocal fields left unset.", hash);
                return;
            }

            if (!stems.TryGetValue(StemType.Vocals, out var vocalPath) || !File.Exists(vocalPath))
            {
                _logger.LogInformation("[VocalActivity] Separation produced no vocal stem for {Hash}; vocal fields left unset.", hash);
                return;
            }

            // #672: the vocal stem compared with the mix, frame by frame (see VocalActivity.FromStemAndMix).
            var (vocalDb, mixDb) = await Task.Run(() => (ReadFrameDb(vocalPath, ct), ReadFrameDb(path, ct)), ct).ConfigureAwait(false);
            if (vocalDb.Length == 0 || mixDb.Length == 0)
            {
                _logger.LogInformation("[VocalActivity] The vocal stem or the track for {Hash} decoded empty; vocal fields left unset.", hash);
                return;
            }
            var result = VocalActivity.FromStemAndMix(vocalDb, mixDb);

            await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
            {
                var row = await db.AudioFeatures.FirstOrDefaultAsync(f => f.TrackUniqueHash == hash, ct).ConfigureAwait(false);
                if (row is null) return;
                VocalActivity.Apply(result, row);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "[VocalActivity] {Hash}: density {Density:0.00} → {Type}, {Sections} section(s), span {Start:F1}s–{End:F1}s.",
                hash, result.Density, result.Type, result.Sections?.Count ?? 0, result.StartSeconds, result.EndSeconds);
        }
        finally
        {
            TryDeleteDirectory(outputDir);
        }
    }

    /// <summary>Best-effort removal of the per-run separation output so "Check clashes" doesn't fill the temp drive.</summary>
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // intentional: a locked temp file (AV scanner, open handle) must not fail detection; the OS temp cleaner reaps it.
        }
        catch (UnauthorizedAccessException)
        {
            // intentional: same — temp cleanup must never break the user's clash check.
        }
    }

    /// <summary>The first on-disk path for a hash, in the analysis queue's preference order, or null.</summary>
    private static async Task<string?> ResolvePathAsync(AppDbContext db, string hash, CancellationToken ct)
    {
        var lib = await db.LibraryEntries.AsNoTracking()
            .Where(e => e.UniqueHash == hash && e.FilePath != "")
            .Select(e => e.FilePath)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(lib) && File.Exists(lib)) return lib;

        var track = await db.Tracks.AsNoTracking()
            .Where(t => t.GlobalId == hash && t.LocalFilePath != null && t.LocalFilePath != "")
            .Select(t => t.LocalFilePath)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(track) && File.Exists(track)) return track;

        var playlist = await db.PlaylistTracks.AsNoTracking()
            .Where(t => t.TrackUniqueHash == hash && t.ResolvedFilePath != null && t.ResolvedFilePath != "")
            .Select(t => t.ResolvedFilePath)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(playlist) && File.Exists(playlist)) return playlist;

        return null;
    }

    /// <summary>Energy per <see cref="VocalActivity.FrameSeconds"/> frame of a whole file, in dB (stem WAV or the original track).</summary>
    internal static double[] ReadFrameDb(string path, CancellationToken ct)
    {
        using var reader = SLSKDONET.Services.Audio.PlayableAudio.Open(path, out _);
        var buffer = new float[reader.Length / sizeof(float)];
        int read = reader.Read(buffer, 0, buffer.Length);
        return VocalActivity.FrameDb(buffer[..read], reader.WaveFormat.Channels, reader.WaveFormat.SampleRate, VocalActivity.FrameSeconds, ct);
    }

    /// <summary>
    /// Reads an isolated vocal stem into one RMS value per <paramref name="windowSeconds"/> window,
    /// streaming window-at-a-time so a long stem is never loaded as one full allocation (#303).
    /// </summary>
    internal static float[] ReadStemRms(string vocalPath, double windowSeconds, CancellationToken ct)
    {
        using var reader = new AudioFileReader(vocalPath);
        var rate = reader.WaveFormat.SampleRate;
        var channels = reader.WaveFormat.Channels;
        var windowFrames = Math.Max(1, (int)Math.Round(rate * windowSeconds));
        var windowSamples = windowFrames * channels;

        var rms = new List<float>();
        var buffer = new float[windowSamples];
        int read;
        while ((read = reader.Read(buffer, 0, windowSamples)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var frames = read / channels;
            double sumSquares = 0.0;
            for (var f = 0; f < frames; f++)
            {
                float sample = 0f;
                for (var c = 0; c < channels; c++)
                    sample += buffer[f * channels + c];
                sample /= channels;
                sumSquares += (double)sample * sample;
            }
            rms.Add(frames > 0 ? (float)Math.Sqrt(sumSquares / frames) : 0f);
        }

        return rms.ToArray();
    }
}

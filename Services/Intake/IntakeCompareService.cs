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
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.AudioAnalysis;

namespace SLSKDONET.Services.Intake;

/// <summary>One side of an Intake comparison: the copy in the library, or the incoming file.</summary>
public sealed record IntakeCompareSide(
    string Path, bool Exists, string Format, int BitrateKbps, int SampleRate, int BitsPerSample,
    long SizeBytes, int DurationSeconds, double? CutoffHz, string? SpectralVerdict);

/// <summary>
/// Your copy vs the incoming file (#653): the facts that decide a swap, what the library copy
/// carries (playlists, cues) and the measured offset between the two, so A/B listening can stay
/// on the same musical moment.
/// </summary>
public sealed record IntakeComparison(
    IntakeCompareSide Existing, IntakeCompareSide Incoming,
    IReadOnlyList<string> Playlists, int CueCount, double OffsetSeconds);

public interface IIntakeCompareService
{
    /// <summary>Null when the item has no library match (nothing to compare with).</summary>
    Task<IntakeComparison?> CompareAsync(string itemId, CancellationToken ct = default);
}

/// <summary>
/// Builds an <see cref="IntakeComparison"/> from what the scan stored about the incoming file and a
/// fresh read of the library copy (sample rate and the spectral cutoff aren't stored for library
/// tracks). The offset is measured the way <c>QualityUpgradeService</c> measures it before a swap
/// shifts the cues, so what you hear in A/B is what Replace will line up.
/// </summary>
public sealed class IntakeCompareService : IIntakeCompareService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IAudioIntegrityService? _integrity;
    private readonly IAudioDecoder? _decoder;
    private readonly ILogger<IntakeCompareService> _logger;
    private readonly Func<string, AudioFileFacts> _readFacts;

    public IntakeCompareService(IDbContextFactory<AppDbContext> dbFactory, ILogger<IntakeCompareService> logger,
        IAudioIntegrityService? integrity = null, IAudioDecoder? decoder = null)
        : this(dbFactory, logger, integrity, decoder, AudioTagReader.Read) { }

    internal IntakeCompareService(IDbContextFactory<AppDbContext> dbFactory, ILogger<IntakeCompareService> logger,
        IAudioIntegrityService? integrity, IAudioDecoder? decoder, Func<string, AudioFileFacts> readFacts)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _integrity = integrity;
        _decoder = decoder;
        _readFacts = readFacts;
    }

    public async Task<IntakeComparison?> CompareAsync(string itemId, CancellationToken ct = default)
    {
        IntakeItemEntity? item;
        string? libraryPath;
        string libraryFormat;
        int libraryBitrate, libraryDuration;
        List<string> playlists;
        int cues;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            item = await db.IntakeItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct).ConfigureAwait(false);
            if (item?.MatchedTrackHash is not { Length: > 0 } hash) return null;
            var entry = await db.LibraryEntries.AsNoTracking().FirstOrDefaultAsync(e => e.UniqueHash == hash, ct).ConfigureAwait(false);
            libraryPath = entry?.FilePath ?? item.MatchedFilePath;
            libraryFormat = entry?.Format ?? item.MatchedFormat ?? string.Empty;
            libraryBitrate = entry?.Bitrate ?? item.MatchedBitrate ?? 0;
            libraryDuration = entry?.DurationSeconds ?? 0;

            playlists = await (from pt in db.PlaylistTracks.AsNoTracking()
                               join p in db.Projects.AsNoTracking() on pt.PlaylistId equals p.Id
                               where pt.TrackUniqueHash == hash && !p.IsDeleted
                               select p.SourceTitle)
                .Distinct().OrderBy(t => t).ToListAsync(ct).ConfigureAwait(false);
            cues = await db.CuePoints.AsNoTracking().CountAsync(c => c.TrackUniqueHash == hash, ct).ConfigureAwait(false);
        }
        if (string.IsNullOrEmpty(libraryPath)) return null;

        var incoming = new IntakeCompareSide(
            item.SourcePath, File.Exists(item.SourcePath), IntakeClassifier.Format(item.Extension),
            item.BitrateKbps, item.SampleRate, item.BitsPerSample, item.SizeBytes, item.DurationSeconds,
            item.SpectralCutoffHz, item.SpectralVerdict);
        var existing = await ReadSideAsync(libraryPath, libraryFormat, libraryBitrate, libraryDuration, ct).ConfigureAwait(false);
        double offset = existing.Exists && incoming.Exists ? MeasureOffsetSeconds(libraryPath, item.SourcePath, ct) : 0;
        return new IntakeComparison(existing, incoming, playlists, cues, offset);
    }

    private async Task<IntakeCompareSide> ReadSideAsync(string path, string format, int bitrate, int duration, CancellationToken ct)
    {
        if (!File.Exists(path))
            return new IntakeCompareSide(path, false, format, bitrate, 0, 0, 0, duration, null, null);

        int sampleRate = 0, bits = 0;
        try
        {
            var facts = _readFacts(path);
            sampleRate = facts.SampleRate;
            bits = facts.BitsPerSample;
            if (facts.BitrateKbps > 0) bitrate = facts.BitrateKbps;
            if (facts.Duration.TotalSeconds > 0) duration = (int)Math.Round(facts.Duration.TotalSeconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation("Intake compare: can't read tags of {Path}: {Message}", path, ex.Message);
        }

        double? cutoff = null;
        string? verdict = null;
        if (_integrity != null && IntakeFileInspector.WantsSpectralCheck(System.IO.Path.GetExtension(path), bitrate))
        {
            try
            {
                var spectral = await _integrity.AnalyseAsync(path, ct).ConfigureAwait(false);
                cutoff = spectral.SpectralCutoffHz > 0 ? spectral.SpectralCutoffHz : null;
                verdict = spectral.Verdict.ToString();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Intake compare: spectral check failed for {Path}", path);
            }
        }

        var ext = System.IO.Path.GetExtension(path);
        return new IntakeCompareSide(path, true, string.IsNullOrEmpty(format) ? IntakeClassifier.Format(ext) : format.ToLowerInvariant(),
            bitrate, sampleRate, bits, new FileInfo(path).Length, duration, cutoff, verdict);
    }

    /// <summary>Seconds the incoming file's audio is late vs the library copy (decoder padding);
    /// 0 when it can't be measured.</summary>
    private double MeasureOffsetSeconds(string existingPath, string incomingPath, CancellationToken ct)
    {
        if (_decoder == null) return 0;
        try
        {
            const int rate = 16000;
            var (a, ra) = _decoder.DecodeMonoSamples(existingPath, maxSeconds: 2, targetSampleRate: rate, ct);
            var (b, rb) = _decoder.DecodeMonoSamples(incomingPath, maxSeconds: 2, targetSampleRate: rate, ct);
            if (a.Length == 0 || b.Length == 0 || ra != rb || ra <= 0) return 0;
            return DecoderOffsetEstimator.EstimateOffsetMs(a, b, ra, maxSearchMs: 100,
                windowSamples: Math.Min(ra * 2, Math.Min(a.Length, b.Length))) / 1000.0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Intake compare: measuring the offset between {A} and {B} failed", existingPath, incomingPath);
            return 0;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;
using SLSKDONET.Services.Enrichment;
using SLSKDONET.Services.InputParsers;

namespace SLSKDONET.Services.ImportProviders;

/// <summary>
/// Import provider for CSV files. The file is validated first (<see cref="CsvInputSource.Inspect"/>):
/// a file ORBIT can't read sensibly is refused with an explanation instead of filling the preview
/// with empty rows.
/// </summary>
public class CsvImportProvider : IStreamingImportProvider
{
    private readonly ILogger<CsvImportProvider> _logger;
    private readonly CsvInputSource _csvInputSource;
    private readonly ISpotifyMetadataService _metadataService;
    private readonly IAlbumTracklistLookup? _albumTracklistLookup;

    public string Name => "CSV";
    public string IconGlyph => "file";

    public CsvImportProvider(
        ILogger<CsvImportProvider> logger,
        CsvInputSource csvInputSource,
        ISpotifyMetadataService metadataService,
        IAlbumTracklistLookup? albumTracklistLookup = null)
    {
        _logger = logger;
        _csvInputSource = csvInputSource;
        _metadataService = metadataService;
        _albumTracklistLookup = albumTracklistLookup;
    }

    public bool CanHandle(string input)
    {
        return !string.IsNullOrWhiteSpace(input) &&
               (input.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
                File.Exists(input));
    }

    public async Task<ImportResult> ImportAsync(string filePath)
    {
        try
        {
            var inspection = Inspect(filePath);
            if (!inspection.IsValid)
            {
                return new ImportResult
                {
                    Success = false,
                    ErrorMessage = string.Join(" ", inspection.Errors)
                };
            }

            if (!inspection.IsAlbumList)
            {
                return await Task.FromResult(new ImportResult
                {
                    Success = true,
                    SourceTitle = SourceTitleFor(filePath, inspection),
                    Tracks = inspection.Tracks
                });
            }

            var expanded = new List<SearchQuery>();
            foreach (var row in inspection.Tracks)
            {
                var (queries, _) = await ExpandAlbumRowAsync(row).ConfigureAwait(false);
                expanded.AddRange(queries);
            }

            return new ImportResult
            {
                Success = true,
                SourceTitle = SourceTitleFor(filePath, inspection),
                Tracks = expanded
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to import from CSV: {FilePath}", filePath);
            return new ImportResult
            {
                Success = false,
                ErrorMessage = ex is FileNotFoundException ? $"File not found: {filePath}" : $"CSV import failed: {ex.Message}"
            };
        }
    }

    public async IAsyncEnumerable<ImportBatchResult> ImportStreamAsync(string input)
    {
        CsvInspection inspection;
        try
        {
            inspection = Inspect(input);
        }
        catch (FileNotFoundException)
        {
            throw new ImportSourceException($"File not found: {input}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ImportSourceException($"Couldn't open the file: {ex.Message}", inner: ex);
        }

        if (!inspection.IsValid)
            throw new ImportSourceException(string.Join(" ", inspection.Errors));

        var sourceTitle = SourceTitleFor(input, inspection);
        var notice = inspection.Summary;

        if (!inspection.IsAlbumList)
        {
            await Task.CompletedTask;
            const int batchSize = 50;
            var total = inspection.Tracks.Count;
            for (int i = 0; i < total; i += batchSize)
            {
                yield return new ImportBatchResult
                {
                    Tracks = inspection.Tracks.Skip(i).Take(batchSize).ToList(),
                    SourceTitle = sourceTitle,
                    TotalEstimated = total,
                    Notice = i == 0 ? notice : null
                };
            }
            yield break;
        }

        int expandedAlbums = 0, expandedTracks = 0, notFoundAlbums = 0, unavailableAlbums = 0;
        var albumRows = inspection.Tracks;
        for (int i = 0; i < albumRows.Count; i++)
        {
            var (queries, status) = await ExpandAlbumRowAsync(albumRows[i]).ConfigureAwait(false);
            switch (status)
            {
                case AlbumLookupStatus.Found:
                    expandedAlbums++;
                    expandedTracks += queries.Count;
                    break;
                case AlbumLookupStatus.Unavailable:
                    unavailableAlbums++;
                    break;
                default:
                    notFoundAlbums++;
                    break;
            }

            var isFirst = i == 0;
            var isLast = i == albumRows.Count - 1;
            var batchNotice = isLast
                ? BuildAlbumNotice(inspection, albumRows.Count, expandedAlbums, expandedTracks, notFoundAlbums, unavailableAlbums)
                : (isFirst ? notice : null);

            yield return new ImportBatchResult
            {
                Tracks = queries,
                SourceTitle = sourceTitle,
                TotalEstimated = 0,
                Notice = batchNotice
            };
        }
    }

    private async Task<(List<SearchQuery> Queries, AlbumLookupStatus Status)> ExpandAlbumRowAsync(
        SearchQuery albumRow,
        CancellationToken ct = default)
    {
        var albumName = albumRow.Album ?? string.Empty;
        AlbumTracklistResult result;
        if (_albumTracklistLookup == null)
        {
            result = new AlbumTracklistResult(AlbumLookupStatus.Unavailable, Error: "MusicBrainz lookup unavailable");
        }
        else
        {
            try
            {
                result = await _albumTracklistLookup.LookupAlbumTracksAsync(albumRow.Artist, albumName, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Album lookup failed for {Artist} - {Album}", albumRow.Artist, albumName);
                result = new AlbumTracklistResult(AlbumLookupStatus.Unavailable, Error: ex.Message);
            }
        }

        if (result.Status == AlbumLookupStatus.Found && result.Tracks is { Count: > 0 } tracks)
        {
            var queries = tracks.Select(t => new SearchQuery
            {
                Title = t.Title,
                Artist = t.Artist,
                Album = t.Album,
                Length = t.LengthSeconds,
                ISRC = t.Isrc,
                IsEnriched = false
            }).ToList();
            return (queries, AlbumLookupStatus.Found);
        }

        var message = result.Status == AlbumLookupStatus.Unavailable
            ? "Couldn't reach MusicBrainz to look up this album's tracks."
            : "No track list found on MusicBrainz for this album.";

        var unresolved = new SearchQuery
        {
            Title = null,
            Artist = albumRow.Artist,
            Album = albumRow.Album,
            UnresolvedAlbumMessage = message,
            IsEnriched = false
        };
        return (new List<SearchQuery> { unresolved }, result.Status);
    }

    private static string BuildAlbumNotice(
        CsvInspection inspection,
        int totalAlbums,
        int expandedAlbums,
        int expandedTracks,
        int notFoundAlbums,
        int unavailableAlbums)
    {
        var parts = new List<string> { inspection.Summary };
        if (expandedAlbums > 0)
        {
            parts.Add($"Expanded {expandedAlbums} of {totalAlbums} {(totalAlbums == 1 ? "album" : "albums")} ({expandedTracks} {(expandedTracks == 1 ? "track" : "tracks")}).");
        }
        if (notFoundAlbums > 0)
        {
            parts.Add($"{notFoundAlbums} {(notFoundAlbums == 1 ? "album had" : "albums had")} no MusicBrainz track list — use Search this album.");
        }
        if (unavailableAlbums > 0)
        {
            parts.Add(expandedAlbums == 0
                ? "Couldn't reach MusicBrainz for album track lists — use Search this album on any row."
                : $"{unavailableAlbums} {(unavailableAlbums == 1 ? "album" : "albums")} couldn't reach MusicBrainz — use Search this album.");
        }
        return string.Join(" ", parts);
    }

    private CsvInspection Inspect(string filePath)
    {
        _logger.LogInformation("Importing from CSV: {FilePath}", filePath);
        var inspection = _csvInputSource.Inspect(filePath);
        _logger.LogInformation(
            "CSV {File}: delimiter '{Delimiter}', columns [{Headers}] mapped as {Mapping}; {Count} track(s), {Errors} error(s), {Warnings} warning(s)",
            Path.GetFileName(filePath), inspection.Delimiter == '\t' ? "tab" : inspection.Delimiter.ToString(),
            string.Join(", ", inspection.Headers),
            string.Join(", ", inspection.Mapping.Select(m => $"{m.Key}={m.Value}")),
            inspection.Tracks.Count, inspection.Errors.Count, inspection.Warnings.Count);
        foreach (var error in inspection.Errors) _logger.LogWarning("CSV refused: {Error}", error);
        return inspection;
    }

    private static string SourceTitleFor(string filePath, CsvInspection inspection)
    {
        if (!string.IsNullOrWhiteSpace(inspection.PlaylistName)) return inspection.PlaylistName!;
        var fileName = Path.GetFileNameWithoutExtension(filePath);
        return string.IsNullOrWhiteSpace(fileName) ? "CSV Import" : fileName;
    }
}

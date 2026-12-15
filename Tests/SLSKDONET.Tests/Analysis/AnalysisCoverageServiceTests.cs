using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.AudioAnalysis;
using Xunit;

namespace SLSKDONET.Tests.Analysis;

public sealed class AnalysisCoverageServiceTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(), $"orbit-coverage-{Guid.NewGuid():N}");
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly Factory _factory;

    public AnalysisCoverageServiceTests()
    {
        Directory.CreateDirectory(_tempDirectory);
        // Real SQLite: the query only fetches parts of the large columns, which EF must translate.
        _connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=False");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        using (var db = new AppDbContext(_options)) db.Database.EnsureCreated();
        _factory = new Factory(_options);
    }

    [Fact]
    public async Task LibraryCoverage_RequiresAvailableStateAndAnExistingAudioFile()
    {
        var present = CreateAudioFile();
        var alsoPresent = CreateAudioFile();
        await using (var db = new AppDbContext(_options))
        {
            db.LibraryEntries.AddRange(
                new LibraryEntryEntity
                {
                    UniqueHash = "present", FilePath = present,
                    AvailabilityState = TrackAvailabilityState.Ready,
                },
                new LibraryEntryEntity
                {
                    UniqueHash = "missing-file", FilePath = Path.Combine(_tempDirectory, "missing.flac"),
                    AvailabilityState = TrackAvailabilityState.Ready,
                },
                new LibraryEntryEntity
                {
                    UniqueHash = "ghost", FilePath = present,
                    AvailabilityState = TrackAvailabilityState.Ghost,
                },
                new LibraryEntryEntity
                {
                    UniqueHash = "local", FilePath = alsoPresent,
                    AvailabilityState = TrackAvailabilityState.LocalUnanalyzed,
                });
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        var coverage = await service.GetLibraryCoverageAsync();

        Assert.Equal(2, coverage.TotalTracks);
        Assert.Equal(
            new[] { "local", "present" },
            coverage.Tracks.Select(t => t.TrackHash).OrderBy(h => h).ToArray());
    }

    [Fact]
    public async Task PlaylistCoverage_UsesItsOwnRowsAndVerifiesTheirResolvedPaths()
    {
        var playlistId = Guid.NewGuid();
        var otherPlaylistId = Guid.NewGuid();
        var present = CreateAudioFile();
        await using (var db = new AppDbContext(_options))
        {
            db.PlaylistTracks.AddRange(
                new PlaylistTrackEntity
                {
                    PlaylistId = playlistId, TrackUniqueHash = "selected",
                    Status = TrackStatus.Missing, AvailabilityState = TrackAvailabilityState.Ready,
                    ResolvedFilePath = present,
                },
                new PlaylistTrackEntity
                {
                    PlaylistId = playlistId, TrackUniqueHash = "stale-path",
                    Status = TrackStatus.Downloaded, AvailabilityState = TrackAvailabilityState.Ready,
                    ResolvedFilePath = Path.Combine(_tempDirectory, "deleted.flac"),
                },
                new PlaylistTrackEntity
                {
                    PlaylistId = playlistId, TrackUniqueHash = "not-offline",
                    Status = TrackStatus.Missing, AvailabilityState = TrackAvailabilityState.Ghost,
                    ResolvedFilePath = present,
                },
                new PlaylistTrackEntity
                {
                    PlaylistId = otherPlaylistId, TrackUniqueHash = "other-playlist",
                    Status = TrackStatus.Downloaded, AvailabilityState = TrackAvailabilityState.Ready,
                    ResolvedFilePath = present,
                });
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        var coverage = await service.GetPlaylistCoverageAsync(playlistId, "Selected");

        var track = Assert.Single(coverage.Tracks);
        Assert.Equal("selected", track.TrackHash);
        Assert.Equal("Selected", coverage.PlaylistName);
    }

    public void Dispose()
    {
        _connection.Dispose();
        try { Directory.Delete(_tempDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Coverage_NeverQueriesOnTheCallersThread()
    {
        // The page refreshes this from the UI thread after finished tracks; SQLite's async calls run
        // synchronously, so the whole library scan used to freeze the app while analysing.
        // A dedicated thread, so a pool thread can't happen to have the same id.
        var service = CreateService();
        var caller = 0;
        var queries = new int[2];
        var thread = new Thread(() =>
        {
            caller = Environment.CurrentManagedThreadId;
            service.GetLibraryCoverageAsync().GetAwaiter().GetResult();
            queries[0] = _factory.QueryThreadId;
            service.GetPlaylistCoverageAsync(Guid.NewGuid()).GetAwaiter().GetResult();
            queries[1] = _factory.QueryThreadId;
        });
        thread.Start();
        thread.Join();

        Assert.DoesNotContain(caller, queries);
    }

    [Fact]
    public async Task Coverage_OfStoredRows_MatchesAnalysingTheFullRow()
    {
        var longJson = "[" + string.Join(",", Enumerable.Repeat("0.5", 500)) + "]";
        var rows = new[]
        {
            new AudioFeaturesEntity { TrackUniqueHash = "empty" },
            new AudioFeaturesEntity
            {
                TrackUniqueHash = "complete", WaveformBlob = new byte[5000], LoudnessLUFS = -8, Bpm = 174,
                AnalysisVersion = WaveformExtractionService.CurrentWaveformVersion,
                BeatGridJson = longJson, CamelotKey = "8A", GenreDistributionJson = "{\"Drum & Bass\":0.9}",
                StructuralVersion = 1, CuePointsJson = longJson, Fingerprint = "abc",
            },
            new AudioFeaturesEntity { TrackUniqueHash = "old-waveform", WaveformBlob = new byte[8], AnalysisVersion = "old" },
            new AudioFeaturesEntity { TrackUniqueHash = "empty-blobs", WaveformBlob = Array.Empty<byte>(), EmbeddingBlob = Array.Empty<byte>(), CuePointsJson = "[]" },
            new AudioFeaturesEntity { TrackUniqueHash = "embedding-only", EmbeddingBlob = new byte[1280] },
            new AudioFeaturesEntity { TrackUniqueHash = "mood-tag", MoodTag = "Dark", MoodConfidence = 0.6f, Key = "A", KeyConfidence = 0.7f },
            new AudioFeaturesEntity { TrackUniqueHash = "drop", DropTimeSeconds = 60, Bpm = 128 },
            new AudioFeaturesEntity { TrackUniqueHash = "phrases", PhraseSegmentsSource = "dsp", BeatGridJson = "[0.1]", Bpm = 128 },
        };
        await using (var db = new AppDbContext(_options))
        {
            db.AudioFeatures.AddRange(rows);
            db.LibraryEntries.AddRange(rows.Select(r => new LibraryEntryEntity
            {
                UniqueHash = r.TrackUniqueHash, FilePath = CreateAudioFile(), AvailabilityState = TrackAvailabilityState.Ready,
            }));
            await db.SaveChangesAsync();
        }

        var coverage = await CreateService().GetLibraryCoverageAsync();

        Assert.Equal(rows.Length, coverage.TotalTracks);
        foreach (var row in rows)
        {
            var expected = AnalysisCoverageAnalyzer.Analyze(row, AnalysisCoverageService.CoverageMask, cuePointCount: 0);
            var actual = coverage.ForTrack(row.TrackUniqueHash.ToUpperInvariant());
            Assert.Equal((row.TrackUniqueHash, expected.Present, expected.Outdated),
                (row.TrackUniqueHash, actual!.Present, actual.Outdated));
        }
        Assert.Null(coverage.ForTrack("unknown"));
    }

    private AnalysisCoverageService CreateService() =>
        new(_factory, NullLogger<AnalysisCoverageService>.Instance);

    private string CreateAudioFile()
    {
        var path = Path.Combine(_tempDirectory, $"{Guid.NewGuid():N}.flac");
        File.WriteAllText(path, "test audio placeholder");
        return path;
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public int QueryThreadId { get; private set; }

        public Factory(DbContextOptions<AppDbContext> options) => _options = options;

        public AppDbContext CreateDbContext() => new(_options);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            QueryThreadId = Environment.CurrentManagedThreadId;
            return Task.FromResult(CreateDbContext());
        }
    }
}

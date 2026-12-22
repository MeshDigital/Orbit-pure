using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Services;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// Unit coverage for the room-roster reliability badge lookups added for chat integration:
/// <see cref="PeerReliabilityService.TryGetReliabilityScore"/> and
/// <see cref="PeerReliabilityService.GetReliabilityScores"/> must distinguish peers you've actually
/// downloaded from (badged) from search-only or unknown peers (left unbadged), and do it from the
/// in-memory cache so a large room costs no per-row SQLite queries.
/// </summary>
public class PeerReliabilityServiceTests
{
    private static DatabaseService CreateDatabaseService()
    {
        var schemaMigrator = new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance);
        var trackRepository = new TrackRepository(NullLogger<TrackRepository>.Instance);
        var fileWrite = new Mock<IFileWriteService>();
        return new DatabaseService(
            NullLogger<DatabaseService>.Instance,
            schemaMigrator,
            trackRepository,
            fileWrite.Object);
    }

    [Fact]
    public void TryGetReliabilityScore_UnknownPeer_ReturnsNull()
    {
        var sut = new PeerReliabilityService(CreateDatabaseService());

        Assert.Null(sut.TryGetReliabilityScore("never-seen"));
        Assert.Null(sut.TryGetReliabilityScore(null));
        Assert.Null(sut.TryGetReliabilityScore(string.Empty));
    }

    [Fact]
    public void TryGetReliabilityScore_SearchOnlyPeer_ReturnsNull()
    {
        var sut = new PeerReliabilityService(CreateDatabaseService());

        sut.RecordSearchCandidate("search-only-peer");

        // Surfaced only as a search candidate — no download attempt yet — so it must stay unbadged.
        Assert.Null(sut.TryGetReliabilityScore("search-only-peer"));
    }

    [Fact]
    public void TryGetReliabilityScore_PeerWithDownloadAttempt_ReturnsScore()
    {
        var sut = new PeerReliabilityService(CreateDatabaseService());

        sut.RecordDownloadStarted("active-peer");
        sut.RecordDownloadCompleted("active-peer");

        var score = sut.TryGetReliabilityScore("active-peer");

        Assert.NotNull(score);
        Assert.InRange(score!.Value, 0.05, 0.99);
    }

    [Fact]
    public void GetReliabilityScores_ReturnsOnlyPeersWithHistory()
    {
        var sut = new PeerReliabilityService(CreateDatabaseService());

        sut.RecordDownloadStarted("known-a");
        sut.RecordSearchCandidate("search-only");
        // "unknown-b" is never seen at all.

        var scores = sut.GetReliabilityScores(new[] { "known-a", "search-only", "unknown-b" });

        Assert.True(scores.ContainsKey("known-a"));
        Assert.False(scores.ContainsKey("search-only"));
        Assert.False(scores.ContainsKey("unknown-b"));
        Assert.Single(scores);
    }

    private static string NewPeer() => "peer-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void RequestsThatNeverFinished_DoNotRankAPeerLast()
    {
        // Cancels and queues ORBIT left count as requests, not as the peer's failures.
        var sut = new PeerReliabilityService(CreateDatabaseService());
        var peer = NewPeer();
        for (var i = 0; i < 6; i++)
            sut.RecordDownloadStarted(peer);

        Assert.True(sut.GetReliabilityScore(peer) >= 0.45);
    }

    [Fact]
    public void FiveOwnFailures_RankAPeerLast_UntilTheHistoryFades()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var sut = new PeerReliabilityService(CreateDatabaseService(), null, () => now);
        var peer = NewPeer();
        for (var i = 0; i < 5; i++)
        {
            sut.RecordDownloadStarted(peer);
            sut.RecordDownloadFailed(peer, stalled: false);
        }

        Assert.Equal(0.05, sut.GetReliabilityScore(peer), 3); // 0.01, clamped to the floor

        now += PeerReliabilityService.HistoryHalfLife - TimeSpan.FromHours(1);
        Assert.Equal(5, sut.GetSnapshot(peer)!.Value.DownloadFailures);

        now += TimeSpan.FromHours(2);
        Assert.True(sut.GetReliabilityScore(peer) > 0.05);
        Assert.Equal(2, sut.GetSnapshot(peer)!.Value.DownloadFailures);
        Assert.Equal(5, sut.GetSnapshot(peer)!.Value.DownloadStarts);
    }

    [Fact]
    public void HistoryFadesByWholeHalfLives_SoReadingOftenDoesNotWearItDown()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var sut = new PeerReliabilityService(CreateDatabaseService(), null, () => now);
        var peer = NewPeer();
        for (var i = 0; i < 8; i++)
            sut.RecordDownloadCompleted(peer);

        for (var day = 0; day < 13; day++)
        {
            now += TimeSpan.FromDays(1);
            sut.GetReliabilityScore(peer);
        }
        Assert.Equal(8, sut.GetSnapshot(peer)!.Value.DownloadCompletions);

        now += TimeSpan.FromDays(2 * 14 + 1); // past three half-lives in all
        sut.GetReliabilityScore(peer);
        Assert.Equal(1, sut.GetSnapshot(peer)!.Value.DownloadCompletions);
    }

    [Fact]
    public void Constructor_WhenDatabaseLoadFails_LogsWarningInsteadOfSwallowing()
    {
        var messages = new List<(LogLevel Level, string Message, Exception? Exception)>();
        var logger = new RecordingLogger<PeerReliabilityService>(messages);

        var sut = new PeerReliabilityService(null!, logger);

        Assert.Null(sut.TryGetReliabilityScore("any-peer"));
        Assert.Contains(messages, m =>
            m.Level == LogLevel.Warning &&
            m.Message.Contains("peer reliability history", StringComparison.OrdinalIgnoreCase) &&
            m.Exception is not null);
    }

    private sealed class RecordingLogger<T>(List<(LogLevel Level, string Message, Exception? Exception)> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            sink.Add((logLevel, formatter(state, exception), exception));
        }
    }
}

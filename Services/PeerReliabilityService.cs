using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Data.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SLSKDONET.Services;

public sealed class PeerReliabilityService
{
    /// <summary>
    /// How long it takes a peer's history to count half as much. Without fading, 5 attempts without a
    /// completion ranked a peer last for good, even when the cause was ours, months ago.
    /// </summary>
    public static readonly TimeSpan HistoryHalfLife = TimeSpan.FromDays(14);

    private readonly ConcurrentDictionary<string, PeerStats> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly DatabaseService _databaseService;
    private readonly ILogger<PeerReliabilityService> _logger;
    private readonly Func<DateTime> _utcNow;

    public PeerReliabilityService(DatabaseService databaseService, ILogger<PeerReliabilityService>? logger = null)
        : this(databaseService, logger, null)
    {
    }

    internal PeerReliabilityService(DatabaseService databaseService, ILogger<PeerReliabilityService>? logger, Func<DateTime>? utcNow)
    {
        _databaseService = databaseService;
        _logger = logger ?? NullLogger<PeerReliabilityService>.Instance;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        LoadFromDatabase();
    }

    public void RecordSearchCandidate(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) return;
        var peer = GetOrCreate(username);
        Interlocked.Increment(ref peer.SearchCandidates);
        Interlocked.Exchange(ref peer.LastSeenTicks, DateTime.UtcNow.Ticks);
        // Fire-and-forget: SaveToDatabase does a synchronous EF Core upsert, which would
        // otherwise throttle this call's hot path (e.g. once per Soulseek search result,
        // 50-200 per search) on DB latency.
        _ = Task.Run(() => SaveToDatabase(username));
    }

    public void RecordDownloadStarted(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) return;
        var peer = GetOrCreate(username);
        Interlocked.Increment(ref peer.DownloadStarts);
        Interlocked.Exchange(ref peer.LastSeenTicks, DateTime.UtcNow.Ticks);
        // Fire-and-forget: SaveToDatabase does a synchronous EF Core upsert, which would
        // otherwise throttle this call's hot path (e.g. once per Soulseek search result,
        // 50-200 per search) on DB latency.
        _ = Task.Run(() => SaveToDatabase(username));
    }

    public void RecordProgress(string? username, long bytesDelta)
    {
        if (string.IsNullOrWhiteSpace(username) || bytesDelta <= 0) return;
        var peer = GetOrCreate(username);
        Interlocked.Add(ref peer.BytesTransferred, bytesDelta);
        Interlocked.Exchange(ref peer.LastSeenTicks, DateTime.UtcNow.Ticks);
        // Save less frequently for progress
    }

    public void RecordDownloadCompleted(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) return;
        var peer = GetOrCreate(username);
        Interlocked.Increment(ref peer.DownloadCompletions);
        Interlocked.Exchange(ref peer.LastSeenTicks, DateTime.UtcNow.Ticks);
        // Fire-and-forget: SaveToDatabase does a synchronous EF Core upsert, which would
        // otherwise throttle this call's hot path (e.g. once per Soulseek search result,
        // 50-200 per search) on DB latency.
        _ = Task.Run(() => SaveToDatabase(username));
    }

    public void RecordDownloadFailed(string? username, bool stalled)
    {
        if (string.IsNullOrWhiteSpace(username)) return;
        var peer = GetOrCreate(username);
        Interlocked.Increment(ref peer.DownloadFailures);
        if (stalled)
        {
            Interlocked.Increment(ref peer.StallFailures);
        }
        Interlocked.Exchange(ref peer.LastSeenTicks, DateTime.UtcNow.Ticks);
        // Fire-and-forget: SaveToDatabase does a synchronous EF Core upsert, which would
        // otherwise throttle this call's hot path (e.g. once per Soulseek search result,
        // 50-200 per search) on DB latency.
        _ = Task.Run(() => SaveToDatabase(username));
    }

    public double GetReliabilityScore(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) return 0.50;
        if (!_peers.TryGetValue(username, out var peer)) return 0.50;

        AgeIfDue(peer);
        var completions = Interlocked.Read(ref peer.DownloadCompletions);
        var failures = Interlocked.Read(ref peer.DownloadFailures);
        var stalls = Interlocked.Read(ref peer.StallFailures);
        var bytes = Interlocked.Read(ref peer.BytesTransferred);

        // Judged on finished attempts only. A request counted as a start even when we cancelled it or
        // left the queue, so those dragged the rate down without the peer doing anything wrong.
        var finished = completions + failures;
        var completionRate = Math.Clamp((double)completions / Math.Max(1, finished), 0.0, 1.0);
        var stallRate = failures > 0 ? Math.Clamp((double)stalls / failures, 0.0, 1.0) : 0.0;

        var completedCount = Math.Max(1, completions);
        var avgCompletionBytes = (double)bytes / completedCount;
        var throughputFactor = Math.Clamp(avgCompletionBytes / (10 * 1024 * 1024), 0.0, 1.0);

        var score = 0.20 + (completionRate * 0.55) + ((1.0 - stallRate) * 0.15) + (throughputFactor * 0.10);

        if (finished < 3)
        {
            score = Math.Max(score, 0.45);
        }

        // Phase 9: De-prioritize bad peers: 5 of their own failures and nothing completed. History
        // fades (HistoryHalfLife), so this lifts again unless they keep failing.
        if (failures >= 5 && completions == 0)
        {
            score = 0.01;
        }

        return Math.Clamp(score, 0.05, 0.99);
    }

    /// <summary>
    /// Reliability score for a peer that has recorded at least one download attempt, or null for
    /// unknown / never-downloaded peers. Unlike <see cref="GetReliabilityScore"/> (which returns the
    /// neutral 0.50 for unknowns), this lets room rosters leave such members unbadged instead of
    /// showing a meaningless score for everyone.
    /// </summary>
    public double? TryGetReliabilityScore(string? username)
    {
        if (string.IsNullOrWhiteSpace(username) || !_peers.TryGetValue(username, out var peer))
            return null;

        // "Recorded history" == at least one download attempt (mirrors the user-facing "downloads"
        // count). Peers surfaced only as search candidates are deliberately left unbadged.
        if (Interlocked.Read(ref peer.DownloadStarts) <= 0)
            return null;

        return GetReliabilityScore(username);
    }

    /// <summary>
    /// Batch reliability lookup over a room roster. Reads the in-memory <see cref="_peers"/> cache
    /// (hydrated once at startup), so a 300-member room costs one dictionary pass with zero DB
    /// round-trips — never a per-row SQLite query. Only peers with recorded history are returned.
    /// </summary>
    public IReadOnlyDictionary<string, double> GetReliabilityScores(IEnumerable<string> usernames)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var username in usernames)
        {
            var score = TryGetReliabilityScore(username);
            if (score is double value)
                result[username] = value;
        }
        return result;
    }

    public PeerGlobalSnapshot GetGlobalSnapshot()
    {
        var totalStarts = _peers.Values.Sum(p => Interlocked.Read(ref p.DownloadStarts));
        var totalCompletions = _peers.Values.Sum(p => Interlocked.Read(ref p.DownloadCompletions));
        var totalFailures = _peers.Values.Sum(p => Interlocked.Read(ref p.DownloadFailures));
        var totalStalls = _peers.Values.Sum(p => Interlocked.Read(ref p.StallFailures));

        var completionRatio = totalStarts > 0 ? (double)totalCompletions / totalStarts : 1.0;
        var stallRatio = totalFailures > 0 ? (double)totalStalls / totalFailures : 0.0;

        return new PeerGlobalSnapshot(
            PeersTracked: _peers.Count,
            TotalStarts: totalStarts,
            TotalCompletions: totalCompletions,
            TotalFailures: totalFailures,
            TotalStalls: totalStalls,
            CompletionRatio: Math.Clamp(completionRatio, 0.0, 1.0),
            StallRatio: Math.Clamp(stallRatio, 0.0, 1.0));
    }

    /// <summary>Per-peer aggregate stats, for the Users/Contacts page and per-user profile Overview tab.</summary>
    public PeerUserSnapshot? GetSnapshot(string? username)
    {
        if (string.IsNullOrWhiteSpace(username) || !_peers.TryGetValue(username, out var peer))
            return null;

        AgeIfDue(peer);
        return new PeerUserSnapshot(
            username,
            Interlocked.Read(ref peer.SearchCandidates),
            Interlocked.Read(ref peer.DownloadStarts),
            Interlocked.Read(ref peer.DownloadCompletions),
            Interlocked.Read(ref peer.DownloadFailures),
            Interlocked.Read(ref peer.StallFailures),
            Interlocked.Read(ref peer.BytesTransferred),
            new DateTime(Interlocked.Read(ref peer.LastSeenTicks), DateTimeKind.Utc));
    }

    /// <summary>Every username this service has ever tracked stats for — the row source for the Users/Contacts page.</summary>
    public IReadOnlyList<string> GetKnownUsernames() => _peers.Keys.ToList();

    // Unbounded, this dictionary grows forever over a long session (a single search can surface
    // 50-200 distinct usernames). Cap it and evict the least-recently-seen peers in a batch once
    // the cap is exceeded, rather than growing forever.
    private const int MaxTrackedPeers = 2000;
    private const int EvictionBatchSize = 200;

    private PeerStats GetOrCreate(string username)
    {
        if (_peers.TryGetValue(username, out var existing))
        {
            AgeIfDue(existing);
            return existing;
        }

        var nowTicks = _utcNow().Ticks;
        var created = _peers.GetOrAdd(username, _ => new PeerStats { AgedAtTicks = nowTicks });

        if (_peers.Count > MaxTrackedPeers)
        {
            EvictLeastRecentlySeenPeers();
        }

        return created;
    }

    private void EvictLeastRecentlySeenPeers()
    {
        try
        {
            var oldest = _peers
                .OrderBy(kv => Interlocked.Read(ref kv.Value.LastSeenTicks))
                .Take(EvictionBatchSize)
                .Select(kv => kv.Key)
                .ToList();

            foreach (var key in oldest)
            {
                _peers.TryRemove(key, out _);
            }
        }
        catch (Exception ex)
        {
            // intentional: best-effort cleanup — never let eviction itself become a new failure mode.
            _logger.LogDebug(ex, "Peer reliability eviction failed");
        }
    }

    private void LoadFromDatabase()
    {
        try
        {
            var entities = _databaseService.GetPeerReliabilityStats();
            foreach (var entity in entities)
            {
                var stats = new PeerStats
                {
                    SearchCandidates = entity.SearchCandidates,
                    DownloadStarts = entity.DownloadStarts,
                    DownloadCompletions = entity.DownloadCompletions,
                    DownloadFailures = entity.DownloadFailures,
                    StallFailures = entity.StallFailures,
                    BytesTransferred = entity.BytesTransferred,
                    LastSeenTicks = entity.LastSeenTicks,
                    // 0: saved before history faded; it starts fading from now.
                    AgedAtTicks = entity.CountsAgedAtTicks > 0 ? entity.CountsAgedAtTicks : _utcNow().Ticks
                };
                AgeIfDue(stats);
                _peers[entity.Username] = stats;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load peer reliability history from database");
        }
    }

    private void SaveToDatabase(string username)
    {
        try
        {
            var stats = _peers[username];
            var entity = new PeerReliabilityEntity
            {
                Username = username,
                SearchCandidates = stats.SearchCandidates,
                DownloadStarts = stats.DownloadStarts,
                DownloadCompletions = stats.DownloadCompletions,
                DownloadFailures = stats.DownloadFailures,
                StallFailures = stats.StallFailures,
                BytesTransferred = stats.BytesTransferred,
                LastSeenTicks = stats.LastSeenTicks,
                CountsAgedAtTicks = Interlocked.Read(ref stats.AgedAtTicks),
                LastUpdated = DateTime.UtcNow
            };
            _databaseService.UpsertPeerReliability(entity);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save peer reliability stats for {Username}", username);
        }
    }

    /// <summary>
    /// Halves the completions, failures, stalls and bytes once for every <see cref="HistoryHalfLife"/>
    /// passed since they were last halved. Whole half-lives only, so the counts stay whole numbers and
    /// reading often doesn't wear them down. Search sightings and download requests are counts shown
    /// to the user, so they are kept.
    /// </summary>
    private void AgeIfDue(PeerStats peer)
    {
        var now = _utcNow().Ticks;
        if (now - Interlocked.Read(ref peer.AgedAtTicks) < HistoryHalfLife.Ticks)
            return;

        lock (peer)
        {
            var halfLives = (now - peer.AgedAtTicks) / HistoryHalfLife.Ticks;
            if (halfLives <= 0)
                return;

            var shift = (int)Math.Min(halfLives, 62);
            Interlocked.Exchange(ref peer.DownloadCompletions, peer.DownloadCompletions >> shift);
            Interlocked.Exchange(ref peer.DownloadFailures, peer.DownloadFailures >> shift);
            Interlocked.Exchange(ref peer.StallFailures, peer.StallFailures >> shift);
            Interlocked.Exchange(ref peer.BytesTransferred, peer.BytesTransferred >> shift);
            Interlocked.Exchange(ref peer.AgedAtTicks, peer.AgedAtTicks + halfLives * HistoryHalfLife.Ticks);
        }
    }

    private sealed class PeerStats
    {
        public long AgedAtTicks;
        public long SearchCandidates;
        public long DownloadStarts;
        public long DownloadCompletions;
        public long DownloadFailures;
        public long StallFailures;
        public long BytesTransferred;
        public long LastSeenTicks;
    }
}

public readonly record struct PeerGlobalSnapshot(
    int PeersTracked,
    long TotalStarts,
    long TotalCompletions,
    long TotalFailures,
    long TotalStalls,
    double CompletionRatio,
    double StallRatio);

public readonly record struct PeerUserSnapshot(
    string Username,
    long SearchCandidates,
    long DownloadStarts,
    long DownloadCompletions,
    long DownloadFailures,
    long StallFailures,
    long BytesTransferred,
    DateTime LastSeenUtc);

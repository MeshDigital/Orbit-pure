using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Network;
using SLSKDONET.Services.Ranking;

namespace SearchBenchmark;

internal sealed record WantedTrack(string Artist, string Title, int? Seconds = null);
internal sealed record RecordedFile(string Name, long Size, int Bitrate, int SampleRate, int Seconds);
internal sealed record RecordedReply(double After, string Peer, int Queue, bool FreeSlot, int Speed, RecordedFile[] Files);
internal sealed record Recording(int Track, string Query, string State, RecordedReply[] Replies);

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // The server bans fast searchers. 24 in 240 s ran without trouble for 380 searches on 2026-12-21.
    private static readonly TimeSpan BetweenSearches = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LongestSearch = TimeSpan.FromSeconds(15);

    private static async Task<int> Main(string[] args)
    {
        if (args is ["record", var recordTracks, var output])
            return await RecordAsync(Load(recordTracks), output);
        if (args is ["replay", var replayTracks, var input])
            return await ReplayAsync(Load(replayTracks), input);

        Console.Error.WriteLine("Usage: record <tracks.json> <replies.jsonl> | replay <tracks.json> <replies.jsonl>");
        return 2;
    }

    private static WantedTrack[] Load(string path)
        => JsonSerializer.Deserialize<WantedTrack[]>(File.ReadAllText(path), Json) ?? [];

    // ───────────── record ─────────────

    /// <summary>One unfiltered search per track with a throwaway login. Continues a recording that stopped.</summary>
    private static async Task<int> RecordAsync(WantedTrack[] tracks, string output)
    {
        var done = File.Exists(output) ? ReadRecordings(output).Select(r => r.Track).ToHashSet() : [];
        using var stop = new CancellationTokenSource(); // before the client: disposing that raises Disconnected
        using var client = new Soulseek.SoulseekClient(AppConfig.SoulseekMinorVersion,
            new Soulseek.SoulseekClientOptions(enableListener: false, enableDistributedNetwork: false));
        client.GlobalMessageReceived += (_, message) =>
        {
            Console.WriteLine($"Server: {message}");
            if (Regex.IsMatch(message, "ban|too many|flood", RegexOptions.IgnoreCase)) stop.Cancel();
        };
        client.Disconnected += (_, e) =>
        {
            Console.WriteLine($"Disconnected: {e.Message}");
            stop.Cancel();
        };
        try
        {
            await client.ConnectAsync("b" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
                Convert.ToHexString(RandomNumberGenerator.GetBytes(12)));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not log in: {ex.Message} Wait a while before trying again.");
            return 1;
        }

        try
        {
            for (var i = 0; i < tracks.Length; i++)
            {
                if (done.Contains(i)) continue;
                var query = Regex.Replace($"{tracks[i].Artist} {tracks[i].Title}", @"[^\w\s\-\.']|\s-\s", " ")
                    + " -mp3 -aac -m4a -ogg -opus -wma";
                var replies = new ConcurrentQueue<RecordedReply>();
                var clock = Stopwatch.StartNew();
                var options = new Soulseek.SearchOptions(searchTimeout: 6000, responseLimit: 1000, fileLimit: 20000, filterResponses: false);
                // Every reply restarts the library's timeout, so a popular track would go on for minutes.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                limit.CancelAfter(LongestSearch);
                var state = "Limit";
                try
                {
                    var search = await client.SearchAsync(Soulseek.SearchQuery.FromText(query), reply => replies.Enqueue(new RecordedReply(
                        Math.Round(clock.Elapsed.TotalSeconds, 2),
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reply.Username)))[..8], // only "the same peer" matters
                        reply.QueueLength, reply.HasFreeUploadSlot, reply.UploadSpeed,
                        [.. reply.Files.Select(f => new RecordedFile(f.Filename, f.Size, f.BitRate ?? 0, f.SampleRate ?? 0, f.Length ?? 0))])),
                        options: options, cancellationToken: limit.Token);
                    state = search.State.ToString();
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    // intentional: enough replies; keep what arrived.
                }

                await File.AppendAllTextAsync(output,
                    JsonSerializer.Serialize(new Recording(i, query, state, [.. replies]), Json) + "\n", stop.Token);
                Console.WriteLine($"{i + 1}/{tracks.Length}  {replies.Count} replies");
                var wait = BetweenSearches - clock.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Stopped by the server. Run the same command again later to continue.");
            return 1;
        }

        return 0;
    }

    private static IEnumerable<Recording> ReadRecordings(string path)
        => File.ReadLines(path).Select(line => JsonSerializer.Deserialize<Recording>(line, Json)!);

    // ───────────── replay ─────────────

    /// <summary>What ORBIT would pick from the recorded replies, with a free slot ignoring the queue limit and without.</summary>
    private static async Task<int> ReplayAsync(WantedTrack[] tracks, string input)
    {
        var recordings = ReadRecordings(input).ToList();
        foreach (var freeSlotIgnoresQueue in new[] { false, true })
        {
            var config = new AppConfig { FreeSlotIgnoresQueueLimit = freeSlotIgnoresQueue, MaxSearchVariations = 1 };
            SearchQualityProfiles.Apply(config, SearchQualityProfileKind.Strict);
            var (found, wrong) = (0, new List<string>());
            foreach (var recording in recordings)
            {
                var wanted = tracks[recording.Track];
                if (await PickAsync(config, wanted, recording) is not { } pick) continue;
                found++;
                if (!HasTheTitle(pick, wanted)) wrong.Add($"{wanted.Artist} - {wanted.Title}  =>  {pick.Filename}");
            }

            Console.WriteLine($"Free slot ignores the queue limit: {freeSlotIgnoresQueue,-5}  picked {found}/{recordings.Count}, to check by eye: {wrong.Count}");
            foreach (var line in wrong) Console.WriteLine($"    {line}");
        }

        return 0;
    }

    /// <summary>The real filter, ranking, matcher and final choice of DownloadDiscoveryService, without a network.</summary>
    private static async Task<Track?> PickAsync(AppConfig config, WantedTrack wanted, Recording recording)
    {
        var accepted = Accepted(config, recording).ToList();
        var adapter = new Mock<ISoulseekAdapter>();
        adapter.Setup(a => a.StreamResultsAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<(int? Min, int? Max)>(),
                It.IsAny<DownloadMode>(), It.IsAny<SearchExecutionProfile?>(), It.IsAny<CancellationToken>(), It.IsAny<SearchScopeKind>()))
            .Returns(() => accepted.ToAsyncEnumerable());
        var bus = new EventBusService();
        var orchestrator = new SearchOrchestrationService(NullLogger<SearchOrchestrationService>.Instance, adapter.Object,
            new SearchQueryNormalizer(), new SearchNormalizationService(NullLogger<SearchNormalizationService>.Instance),
            Mock.Of<ISafetyFilterService>(), config,
            new ProtocolHardeningService(NullLogger<ProtocolHardeningService>.Instance, config, bus),
            Mock.Of<ILibraryService>(), bus,
            new EngineDiagnosticsService(Mock.Of<IDbContextFactory<AppDbContext>>(), bus, NullLogger<EngineDiagnosticsService>.Instance));

        var track = new PlaylistTrack { Artist = wanted.Artist, Title = wanted.Title, CanonicalDuration = wanted.Seconds * 1000 };
        var matcher = new SearchResultMatcher(NullLogger<SearchResultMatcher>.Instance, config);
        var options = SearchResultMatcher.MatchOptions.StrictLossless(config.SearchLengthToleranceSeconds);
        var matches = new List<Track>();
        await foreach (var candidate in orchestrator.SearchAsync(track, $"{wanted.Artist} - {wanted.Title}",
            string.Join(',', config.PreferredFormats!), config.PreferredMinBitrate, 0, isAlbumSearch: false))
        {
            if (matcher.CalculateMatchResult(track, candidate, options).Score >= 70) matches.Add(candidate);
        }

        return matches.OrderBy(t => t, new TieredTrackComparer(SearchPolicy.QualityFirst(), new Track())).FirstOrDefault();
    }

    private static IEnumerable<Track> Accepted(AppConfig config, Recording recording)
    {
        var formats = config.PreferredFormats!.ToHashSet();
        var count = 0;
        foreach (var reply in recording.Replies)
        {
            if (count >= config.SearchFileLimit) yield break; // the library ends the search here
            if (!PeerAvailability.IsWithinQueueLimit(reply.FreeSlot, reply.Queue, config.MaxPeerQueueLength, config.FreeSlotIgnoresQueueLimit))
                continue;

            foreach (var recorded in reply.Files)
            {
                var file = new Soulseek.File(1, recorded.Name, recorded.Size, "",
                    [new Soulseek.FileAttribute(Soulseek.FileAttributeType.BitRate, recorded.Bitrate),
                     new Soulseek.FileAttribute(Soulseek.FileAttributeType.SampleRate, recorded.SampleRate),
                     new Soulseek.FileAttribute(Soulseek.FileAttributeType.Length, recorded.Seconds)]);
                if (!SearchFilterPolicy.EvaluateFile(file, formats, (config.PreferredMinBitrate, null), config.PreferredMaxSampleRate, []).IsAccepted)
                    continue;

                count++;
                yield return SoulseekAdapter.ParseTrackFromFile(file, new Soulseek.SearchResponse(
                    reply.Peer, 1, reply.FreeSlot, reply.Speed, reply.Queue, [file]));
            }
        }
    }

    /// <summary>A rough check, so a person only has to look at the doubtful picks.</summary>
    private static bool HasTheTitle(Track pick, WantedTrack wanted)
    {
        static string[] Words(string text) => [.. Regex.Matches(text.ToLowerInvariant().Replace("'", ""), @"\w+").Select(m => m.Value)];
        var file = Words((pick.Filename ?? "").Split('\\', '/').Last().Replace('_', ' '));
        return Words(wanted.Title).All(file.Contains);
    }
}

using System.Diagnostics;
using System.IO;
using System.Reactive.Subjects;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using Soulseek;
using System.Linq;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Open.Nat;

namespace SLSKDONET.Services;


/// <summary>
/// Soulseek search execution, streaming results, peer search, and track token parsing (#307).
/// </summary>
public partial class SoulseekAdapter
{
    private async Task<int> SearchCoreAsync(
        string query,
        IEnumerable<string>? formatFilter,
        (int? Min, int? Max) bitrateFilter,
        DownloadMode mode,
        Action<IEnumerable<Track>> onTracksFound,
        SearchExecutionProfile? executionProfile,
        Action<SearchLimitExceededException>? onLimitExceeded,
        CancellationToken ct,
        Soulseek.SearchScope? scope = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            _logger.LogDebug("Search skipped because query was empty.");
            return 0;
        }

        // Correctness-first: serialize outbound searches until per-query callback isolation exists.
        // Every exit must release the slot: leaving early when the client wasn't ready used to keep it,
        // which blocked all later searches.
        await WaitForSearchTurnAsync(executionProfile?.Interactive == true, ct);
        try
        {
            return await SearchInSlotAsync(query, formatFilter, bitrateFilter, mode, onTracksFound,
                executionProfile, onLimitExceeded, ct, scope);
        }
        finally
        {
            _outboundSearchSlot.Release();
        }
    }

    private async Task<int> SearchInSlotAsync(
        string query,
        IEnumerable<string>? formatFilter,
        (int? Min, int? Max) bitrateFilter,
        DownloadMode mode,
        Action<IEnumerable<Track>> onTracksFound,
        SearchExecutionProfile? executionProfile,
        Action<SearchLimitExceededException>? onLimitExceeded,
        CancellationToken ct,
        Soulseek.SearchScope? scope)
    {
        using var searchLifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var effectiveCt = searchLifetimeCts.Token;

        var client = await WaitForReadyClientAsync(effectiveCt);
        if (client == null)
        {
            _logger.LogInformation("Search skipped for query {SearchQuery} because Soulseek client is not ready.", query);
            return 0;
        }

        var resultCount = 0;
        var totalFilesReceived = 0;
        var tally = new SearchReplyTally();
        var filteredByDedup = 0;
        var pendingCallbacks = 0;
        var searchDispatchCompleted = 0;
        // The terminal search state comes from the library's own callback.
        var finalSearchState = Soulseek.SearchStates.None;
        var callbackDrainTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hardCapTriggered = 0;
        var formatSet = formatFilter?.Select(f => f.ToLowerInvariant()).ToHashSet() ?? new HashSet<string>();
        var hardResultCap = Math.Max(1000, _config.SearchHardResultCap);
        var hardFileCap = Math.Max(0, _config.SearchHardFileCap);
        var excludedPhraseSet = new ReadOnlyCollection<string>(_excludedPhrases.Keys.ToList());
        // Beta 2026: Result fingerprinting — deduplicate by (FileName + FileSize + Duration) within one search.
        // Reduces noise by up to 70% on popular tracks shared by many peers. The value is how many files
        // are ahead of us at the peer we kept.
        var seenThisSearch = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var searchSent = false;
        var sentAt = 0L;

        // Every way out of a sent search reports what peers answered, exactly once.
        void ReportReplies()
        {
            if (!searchSent) return;
            searchSent = false;
            var replies = tally.Summarize();
            _healthService.RecordSearchFiltering(
                replies.RejectedByFormat,
                replies.RejectedByBitrate,
                replies.RejectedBySampleRate,
                replies.RejectedByQueue,
                Volatile.Read(ref filteredByDedup),
                replies.RejectedByPhrase);
            foreach (var reason in tally.RejectionReasons)
            {
                _logger.LogDebug("[FILTER] {Count} rejected ({Reason}) for {SearchQuery}, e.g. {Files}",
                    tally.Rejected(reason), reason, query, string.Join(" | ", tally.Samples(reason)));
            }
            executionProfile?.Replied?.Invoke(replies);

            // One peer being away, or a search ended before anyone could answer, says nothing about Soulseek.
            var hadTime = Stopwatch.GetElapsedTime(sentAt) >= TimeSpan.FromSeconds(4);
            if (executionProfile?.IsSilenceCheck != true && scope?.Type != Soulseek.SearchScopeType.User
                && (replies.PeersAnswered > 0 || hadTime))
            {
                OnSearchAnswered(query, replies.PeersAnswered);
            }
        }

        try
        {
            var minBitrateStr = bitrateFilter.Min?.ToString() ?? "0";
            var maxBitrateStr = (bitrateFilter.Max == null || bitrateFilter.Max == 0) ? "∞" : bitrateFilter.Max.ToString()!;

            // Golden Rule: Rate Limiting (configurable global delay, default 200ms)
            while (true)
            {
                var tokenCapacity = Math.Max(1, _config.SearchTokenBucketCapacity);
                var tokenRefillMs = SearchLoadSheddingPolicy.PaceMs(_config, SearchSilence.Status);
                var waitMs = 0;

                await _rateLimitLock.WaitAsync(effectiveCt);
                try
                {
                    RefillSearchTokens(tokenCapacity, tokenRefillMs);
                    if (_searchBucketTokens >= 1d)
                    {
                        _searchBucketTokens -= 1d;
                        break;
                    }

                    waitMs = MillisecondsUntilNextToken(tokenRefillMs);
                    _logger.LogDebug(
                        "Search token bucket empty. Waiting {WaitMs}ms before dispatch (capacity={Capacity}, refill={RefillMs}ms).",
                        waitMs,
                        tokenCapacity,
                        tokenRefillMs);
                }

                finally
                {
                    _rateLimitLock.Release();
                }

                await Task.Delay(waitMs, effectiveCt);
            }

            executionProfile?.Dispatched?.Invoke();
            _logger.LogInformation("Search started for query {SearchQuery} with mode {SearchMode}, format filter {FormatFilter}, bitrate range {MinBitrate}-{MaxBitrate}",
                query, mode, formatFilter == null ? "NONE" : string.Join(", ", formatFilter), minBitrateStr, maxBitrateStr);

            // NEW Phase 12.2: Proactive Network Safety - Prevent sending banned phrases
            var lowerQuery = query.ToLowerInvariant();
            if (_excludedPhrases.Count > 0)
            {
                 foreach (var phrase in _excludedPhrases.Keys)
                 {
                     if (lowerQuery.Contains(phrase))
                     {
                         _logger.LogWarning("🚨 [NETWORK SAFETY] Aborting search to prevent soft-ban: Query '{Query}' contains banned phrase '{Phrase}'", query, phrase);
                         _healthService.RecordExcludedPhraseQueryBlock();
                         return 0;
                     }
                 }
            }
            
            var searchQuery = Soulseek.SearchQuery.FromText(query);
            var responseLimit = executionProfile?.EffectiveResponseLimit ?? Math.Max(20, _config.SearchResponseLimit);
            var fileLimit = executionProfile?.EffectiveFileLimit ?? Math.Max(20, _config.SearchFileLimit);
            if (executionProfile != null)
            {
                _eventBus.Publish(new SearchPressureStatusEvent(
                    executionProfile.PressureLevel.ToString(),
                    Math.Max(20, responseLimit),
                    Math.Max(20, fileLimit),
                    Math.Max(1, executionProfile.EffectiveVariationCap),
                    Math.Max(0, executionProfile.AdditionalThrottleDelayMs)));
            }
            var maxPeerQueueLength = Math.Max(0, _config.MaxPeerQueueLength);
            SearchFilterDecision EvaluateFile(Soulseek.File file) => SearchFilterPolicy.EvaluateFile(
                file,
                formatSet,
                bitrateFilter,
                _config.PreferredMaxSampleRate,
                excludedPhraseSet);
            var options = new SearchOptions(
                searchTimeout: Math.Max(5000, _config.SearchTimeout),
                responseLimit: Math.Max(20, responseLimit),
                filterResponses: true,
                minimumResponseFileCount: 1,
                // The library drops replies on queue length before responseFilter runs and can't take a
                // free slot into account, so its own limit stays off and the rule is applied below.
                maximumPeerQueueLength: int.MaxValue,
                fileLimit: Math.Max(20, fileLimit),
                removeSingleCharacterSearchTerms: true,
                // The first of our code to see a reply, and the only place that sees all of it.
                responseFilter: response =>
                {
                    var withinLimit = PeerAvailability.IsWithinQueueLimit(
                        response.HasFreeUploadSlot, response.QueueLength, maxPeerQueueLength, _config.FreeSlotIgnoresQueueLimit);
                    tally.Record(response, withinLimit, EvaluateFile);
                    return withinLimit;
                },
                fileFilter: file => EvaluateFile(file).IsAccepted,
                stateChanged: args => finalSearchState = args.Search.State
            );

            // The SearchAsync method in the library (or wrapper) seems to handle the waiting internally 
            // based on the stack trace showing SearchToCallbackAsync waiting.
            // So we just await the search initialization/execution.
            void TrySignalCallbackDrain()
            {
                if (Volatile.Read(ref searchDispatchCompleted) == 1 && Volatile.Read(ref pendingCallbacks) == 0)
                {
                    callbackDrainTcs.TrySetResult();
                }
            }

            searchSent = true;
            sentAt = Stopwatch.GetTimestamp();
            // Every reply restarts the library's idle timer, so a popular query could run for a minute
            // (#870: a 43 s first search). The right file arrived within 2.5 s for every track found in
            // the 2026-12-21 test, so automatic searches end at LongestAutomaticSearch. A search the
            // user is watching runs until the network goes quiet.
            if (executionProfile?.Interactive != true)
                searchLifetimeCts.CancelAfter(LongestAutomaticSearch);
            await TrackNetworkCallAsync("Search", query, () => client.SearchAsync(
                searchQuery,
                (response) =>
                {
                    Interlocked.Increment(ref pendingCallbacks);

                    _logger.LogDebug("Received response from {User} with {Count} files", response.Username, response.Files.Count());

                    try
                    {
                        var foundTracksInResponse = new List<Track>();
                        var filesAhead = PeerAvailability.FilesAhead(response.HasFreeUploadSlot, response.QueueLength);

                        // Process each search response
                        foreach (var file in response.Files)
                        {
                            var currentFileCount = Interlocked.Increment(ref totalFilesReceived);
                            if (hardFileCap > 0 && currentFileCount > hardFileCap)
                            {
                                if (Interlocked.CompareExchange(ref hardCapTriggered, 1, 0) == 0)
                                {
                                    var reason = $"Hard file cap reached ({hardFileCap}) for query '{query}'";
                                    _logger.LogWarning("{Reason}", reason);
                                    onLimitExceeded?.Invoke(new SearchLimitExceededException(reason, hardResultCap, hardFileCap));
                                    searchLifetimeCts.Cancel();
                                }

                                return;
                            }

                            var extension = Path.GetExtension(file.Filename)?.TrimStart('.').ToLowerInvariant();
                            var lengthAttr = file.Attributes?.FirstOrDefault(a => a.Type == Soulseek.FileAttributeType.Length);
                            var rawDurationSeconds = lengthAttr?.Value ?? 0;

                            // Beta 2026: Fingerprint dedup with peer-awareness.
                            // Keep duplicates only when they come from a peer with fewer files ahead of us.
                            var fpKey = _resultFingerprinter.Create(file.Filename, file.Size, rawDurationSeconds);
                            var isDedupReplacement = false;
                            if (seenThisSearch.TryGetValue(fpKey, out var existingQueue))
                            {
                                if (filesAhead < existingQueue)
                                {
                                    seenThisSearch[fpKey] = filesAhead;
                                    isDedupReplacement = true;
                                }
                                else
                                {
                                    Interlocked.Increment(ref filteredByDedup);
                                    continue;
                                }
                            }
                            else
                            {
                                seenThisSearch.TryAdd(fpKey, filesAhead);
                            }

                            // Memory Optimization: Only allocate Track object for files that survive the filters
                            // Use the helper method to parse metadata correctly
                            var track = ParseTrackFromFile(file, response);
                            track.Metadata ??= new Dictionary<string, object>();
                            track.Metadata["IsDedup"] = isDedupReplacement;

                            var acceptedCount = Interlocked.Increment(ref resultCount);
                            if (acceptedCount > hardResultCap)
                            {
                                if (Interlocked.CompareExchange(ref hardCapTriggered, 1, 0) == 0)
                                {
                                    var reason = $"Hard result cap reached ({hardResultCap}) for query '{query}'";
                                    _logger.LogWarning("{Reason}", reason);
                                    onLimitExceeded?.Invoke(new SearchLimitExceededException(reason, hardResultCap, hardFileCap));
                                    searchLifetimeCts.Cancel();
                                }

                                return;
                            }

                            if (acceptedCount <= 3) // Log first 3 matches
                            {
                                _logger.LogInformation("[ACCEPT] Track passed filters: {Artist} - {Title} ({Bitrate} kbps, {Ext})", track.Artist, track.Title, track.Bitrate, extension);
                            }

                            foundTracksInResponse.Add(track);
                        }
                        
                        if (foundTracksInResponse.Any())
                        {
                            PublishTracksInBatches(onTracksFound, foundTracksInResponse, 50);
                        }
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref pendingCallbacks) == 0)
                        {
                            TrySignalCallbackDrain();
                        }
                    }
                },
                scope: scope ?? Soulseek.SearchScope.Network,
                options: options,
                cancellationToken: effectiveCt
            ));

            Volatile.Write(ref searchDispatchCompleted, 1);
            TrySignalCallbackDrain();

            if (Volatile.Read(ref pendingCallbacks) > 0)
            {
                using var callbackDrainTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveCt);
                callbackDrainTimeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await callbackDrainTcs.Task.WaitAsync(callbackDrainTimeoutCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Search callback drain timed out for query {SearchQuery}; returning with {Pending} callback(s) still pending.",
                        query,
                        Volatile.Read(ref pendingCallbacks));
                }
            }

            var finalResultCount = Volatile.Read(ref resultCount);
            var finalTotalFilesReceived = Volatile.Read(ref totalFilesReceived);
            var replies = tally.Summarize();

            finalResultCount = Math.Min(finalResultCount, hardResultCap);
            if (hardFileCap > 0)
            {
                finalTotalFilesReceived = Math.Min(finalTotalFilesReceived, hardFileCap);
            }

            _logger.LogInformation(
                "Search completed ({State}): {ResultCount} results; {PeersAnswered} peers answered with {FilesOffered} files and {LockedFiles} locked " +
                "(rejected: {FormatFiltered} format, {BitrateFiltered} bitrate, {SampleRateFiltered} sample-rate, " +
                "{PhraseFiltered} phrase, {QueueFiltered} queue; {DedupFiltered} duplicates)",
                finalSearchState, finalResultCount, replies.PeersAnswered, replies.FilesOffered, replies.LockedFiles,
                replies.RejectedByFormat, replies.RejectedByBitrate, replies.RejectedBySampleRate,
                replies.RejectedByPhrase, replies.RejectedByQueue, Volatile.Read(ref filteredByDedup));

            // Record search results for health diagnostics
            _healthService.RecordSearch(query, finalTotalFilesReceived, finalResultCount, true);
            
            return finalResultCount;
        }
        catch (OperationCanceledException)
        {
             if (!ct.IsCancellationRequested)
                 _logger.LogInformation("Search for {SearchQuery} ended after {Seconds:0} s, the longest automatic search; keeping {Count} results.",
                     query, LongestAutomaticSearch.TotalSeconds, Volatile.Read(ref resultCount));
             else
                 _logger.LogInformation("Search cancelled for query {SearchQuery}", query);
             // The caller found what it needed: that is a success, and only the failures used to be counted.
             if (Volatile.Read(ref resultCount) > 0)
                 _healthService.RecordSearch(query, Volatile.Read(ref totalFilesReceived), Volatile.Read(ref resultCount), true);
             return Volatile.Read(ref resultCount); // Return whatever we found before cancellation
        }
        catch (Exception ex)
        {
             // Check if we are shutting down or disconnected
             var state = _client?.State;
             if (ct.IsCancellationRequested ||
                 state.HasValue &&
                 (state.Value.HasFlag(SoulseekClientStates.Disconnected) || state.Value.HasFlag(SoulseekClientStates.Disconnecting)))
             {
                 _logger.LogWarning("Search aborted for query {SearchQuery} due to connection shutdown: {Message}", query, ex.Message);
                 _healthService.RecordSearch(query, totalFilesReceived, resultCount, false, "Connection shutdown");
                 return resultCount; 
             }
             
             _logger.LogError(ex, "Search failed for query {SearchQuery} with mode {SearchMode}", query, mode);
             _healthService.RecordSearch(query, totalFilesReceived, resultCount, false, ex.Message);
             // Re-throw if it's not a shutdown scenario? 
             // Actually, returning 0 or partial results is safer than crashing the flow if the search fails.
             // But let's stick to previous logic: throw if it's a real error.
             throw; 
        }
        finally
        {
            ReportReplies();
        }
    }

    /// <summary>How long an automatic search may run in total, however often replies restart the idle timer.</summary>
    internal TimeSpan LongestAutomaticSearch { get; set; } = TimeSpan.FromSeconds(20);

    private async Task<SoulseekClient?> WaitForReadyClientAsync(CancellationToken ct)
    {
        int initWait = 0;
        const int maxInitWait = 10;
        while (_client == null && initWait < maxInitWait)
        {
            _logger.LogDebug("Waiting for Soulseek client initialization (attempt {Attempt}/{Max})", initWait + 1, maxInitWait);
            await Task.Delay(200, ct);
            initWait++;
        }

        var client = _client;
        if (client == null)
            return null;

        if (client.State.HasFlag(SoulseekClientStates.Disconnecting) || client.State.HasFlag(SoulseekClientStates.Disconnected))
            return null;

        int waitRetries = 0;
        const int retryDelayMs = 500;
        var maxWaitRetries = Math.Max(20, GetEffectiveConnectTimeout(_config.ConnectTimeout) / retryDelayMs);
        var waitStartUtc = DateTime.UtcNow;
        var nextProgressLogAtSeconds = 2 + Random.Shared.Next(0, 2);

        while (!client.State.HasFlag(SoulseekClientStates.LoggedIn) && waitRetries < maxWaitRetries)
        {
            await Task.Delay(retryDelayMs, ct);
            waitRetries++;

            var elapsedSeconds = (int)(DateTime.UtcNow - waitStartUtc).TotalSeconds;
            if (elapsedSeconds >= nextProgressLogAtSeconds)
            {
                _logger.LogDebug(
                    "Waiting for Soulseek login... (State: {State}, Elapsed: {Elapsed}s, Attempt {Attempt}/{Max})",
                    client.State,
                    elapsedSeconds,
                    waitRetries,
                    maxWaitRetries);
                nextProgressLogAtSeconds += 2 + Random.Shared.Next(0, 2);
            }

            client = _client;
            if (client == null)
                return null;
            if (client.State.HasFlag(SoulseekClientStates.Disconnecting) || client.State.HasFlag(SoulseekClientStates.Disconnected))
                return null;
        }

        if (!client.State.HasFlag(SoulseekClientStates.LoggedIn))
        {
            _logger.LogInformation("Soulseek not logged in yet after readiness wait (State: {State})", client.State);
            return null;
        }

        return client;
    }

    public async IAsyncEnumerable<Track> StreamResultsAsync(
        string query,
        IEnumerable<string>? formatFilter,
        (int? Min, int? Max) bitrateFilter,
        DownloadMode mode,
        SearchExecutionProfile? executionProfile = null,
        [EnumeratorCancellation] CancellationToken ct = default,
        SearchScopeKind scopeKind = SearchScopeKind.Network)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<Track>();
        var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? streamFailure = null;
        SearchLimitExceededException? capException = null;

        // Run the existing search logic in a background task
        // We use the existing SearchAsync but redirect its "onTracksFound" callback to write to the channel
        var searchTask = Task.Run(async () =>
        {
            try
            {
                await SearchCoreAsync(query, formatFilter, bitrateFilter, mode, (tracks) =>
                {
                    foreach (var track in tracks)
                    {
                        channel.Writer.TryWrite(track);
                    }
                }, executionProfile,
                onLimitExceeded: ex =>
                {
                    capException = ex;
                    searchCts.Cancel();
                },
                searchCts.Token,
                scope: scopeKind == SearchScopeKind.Wishlist ? Soulseek.SearchScope.Wishlist : null);
            }
            catch (OperationCanceledException) when (capException != null)
            {
                // intentional: search stream was cancelled internally because capException tripped; rethrown below.
            }
            catch (OperationCanceledException)
            {
                // intentional: caller cancelled the search normally.
            }
            catch (Exception ex)
            {
                streamFailure = ex;
                if (ct.IsCancellationRequested || !(_client?.State.HasFlag(SoulseekClientStates.LoggedIn) ?? false))
                {
                    _logger.LogWarning("Background stream search stopped: {Message}", ex.Message);
                }
                else
                {
                    _logger.LogWarning(ex, "Error in background streaming search for {Query}", query);
                }
            }
            finally
            {
                channel.Writer.Complete(streamFailure ?? capException);
            }
        }, ct); // Use outer CT for Task scheduling.

        // Yield results from the channel
        try
        {
            while (await channel.Reader.WaitToReadAsync(ct))
            {
                while (channel.Reader.TryRead(out var track))
                {
                    yield return track;
                }
            }
        }
        finally
        {
            // A caller that has what it needs, or ran out of time, ends the search as well. It used to
            // run on until its timeout, holding the only outbound slot. Waiting for the end also means
            // SearchExecutionProfile.Replied has been called by the time the caller moves on.
            searchCts.Cancel();
            try
            {
                await searchTask;
            }
            catch (OperationCanceledException)
            {
                // intentional: cancelled before the task started.
            }
        }

        if (streamFailure != null)
            throw streamFailure;

        if (capException != null)
            throw capException;
    }

    public async Task<List<Track>> SearchUserForTrackAsync(
        string username,
        string query,
        IEnumerable<string>? formatFilter,
        (int? Min, int? Max) bitrateFilter,
        int timeoutMs,
        CancellationToken ct = default)
    {
        var results = new List<Track>();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(query))
        {
            return results;
        }

        using var budget = new SearchTimeBudget(TimeSpan.FromMilliseconds(Math.Max(500, timeoutMs)), ct);

        try
        {
            await SearchCoreAsync(
                query,
                formatFilter,
                bitrateFilter,
                DownloadMode.Normal,
                onTracksFound: tracks => results.AddRange(tracks),
                executionProfile: SearchLoadSheddingPolicy.Compute(_config, activeSearchCount: 0) with { Dispatched = budget.Resume },
                onLimitExceeded: null,
                budget.Token,
                scope: Soulseek.SearchScope.User(new[] { username }));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // intentional: targeted timeout when the known-good peer no longer has the file or is slow.
        }

        return results;
    }

    internal static Track ParseTrackFromFile(Soulseek.File file, Soulseek.SearchResponse response)
    {
        // Extract bitrate and length from file attributes
        var bitrateAttr = file.Attributes?.FirstOrDefault(a => a.Type == FileAttributeType.BitRate);
        var bitrate = bitrateAttr?.Value ?? 0;
        var lengthAttr = file.Attributes?.FirstOrDefault(a => a.Type == FileAttributeType.Length);
        var length = lengthAttr?.Value ?? 0;

        // If bitrate is not reported by peer, infer it from File Size and Length
        if (bitrate <= 0 && length > 0 && file.Size > 0)
        {
            // Inferred bitrate: (Size in bytes * 8 bits/byte) / (Length in seconds * 1000)
            bitrate = (int)((file.Size * 8) / (length * 1000));
        }
        
        var sampleRateAttr = file.Attributes?.FirstOrDefault(a => a.Type == FileAttributeType.SampleRate);
        var sampleRate = sampleRateAttr?.Value;
        
        var bitDepthAttr = file.Attributes?.FirstOrDefault(a => a.Type == FileAttributeType.BitDepth);
        var bitDepth = bitDepthAttr?.Value;

        var pathSegments = SplitPath(file.Filename);
        var (artist, title, album) = ParsePathMetadata(file.Filename);

        var track = new Track
        {
            Artist = artist,
            Title = title,
            Album = album,
            PathSegments = pathSegments, // Phase 1.1: Context for the Brain
            Filename = file.Filename,
            Directory = Path.GetDirectoryName(file.Filename),
            Username = response.Username,
            Format = Path.GetExtension(file.Filename)?.TrimStart('.').ToLowerInvariant(),
            Bitrate = bitrate,
            SampleRate = sampleRate,
            BitDepth = bitDepth,
            Size = file.Size,
            Length = length,
            SoulseekFile = file,

            HasFreeUploadSlot = response.HasFreeUploadSlot,
            QueueLength = response.QueueLength,
            UploadSpeed = response.UploadSpeed
        };

        return track;
    }

    private static List<string> SplitPath(string path) => path
        .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(segment => segment.Trim())
        .Where(segment => !string.IsNullOrWhiteSpace(segment))
        .ToList();

    /// <summary>
    /// Artist, title and album read from a result's remote path (#861). A filename that says
    /// "Artist - Title" names the track itself, so it is trusted over the folders above it, which
    /// are often genre, label or "shared" folders. The folder two levels up is the artist only when
    /// the filename doesn't name one. Version text ("(Extended Mix)", "(VIP)") stays in the title.
    /// </summary>
    internal static (string Artist, string Title, string Album) ParsePathMetadata(string path)
    {
        var pathSegments = SplitPath(path);
        // Soulseek paths use '\', which Path only treats as a separator on Windows: take the last
        // segment ourselves so macOS and Linux read the same filename.
        var rawFilename = Path.GetFileNameWithoutExtension(pathSegments.Count > 0 ? pathSegments[^1] : path);

        // "Artist_Album_NN_Title" with spaces inside the fields (#869): underscores separate the
        // fields here, they don't stand for spaces.
        if (rawFilename.Contains(' ') && UnderscoreFields.Match(rawFilename) is { Success: true } fields)
        {
            var fieldArtist = CleanTrackToken(fields.Groups["artist"].Value);
            var fieldTitle = CleanTitleToken(fields.Groups["title"].Value);
            if (fieldArtist.Length > 0 && fieldTitle.Length > 0)
                return (fieldArtist, fieldTitle, CleanTitleToken(fields.Groups["album"].Value));
        }

        // Scene release names (#869): "NNN-artist-title-group", underscores for spaces. Only the
        // exact four-field shape counts; a hyphen inside a field would make the split a guess.
        if (!rawFilename.Contains(' ') && SceneFields.Match(rawFilename) is { Success: true } scene)
        {
            var sceneArtist = scene.Groups["artist"].Value.Replace('_', ' ').Trim();
            var sceneTitle = CleanTitleToken(scene.Groups["title"].Value.Replace('_', ' '));
            if (sceneArtist.Length > 0 && sceneTitle.Length > 0)
            {
                var sceneAlbum = pathSegments.Count >= 2 ? CleanTrackToken(pathSegments[^2]) : string.Empty;
                return (sceneArtist, sceneTitle, sceneAlbum);
            }
        }

        // Scene-style names use underscores for spaces: "01_artist_-_title".
        var spaced = rawFilename.Contains(' ') ? rawFilename : rawFilename.Replace('_', ' ');
        var titleSource = CleanTitleToken(spaced);

        string artist = "Unknown Artist";
        string title = titleSource;
        string album = string.Empty;

        if (pathSegments.Count >= 2)
        {
            var parentAlbum = CleanTrackToken(pathSegments[^2]);
            if (IsLikelyMetadataSegment(parentAlbum))
                album = parentAlbum;
        }

        if (pathSegments.Count >= 3)
        {
            var parentArtist = CleanTrackToken(pathSegments[^3]);
            if (IsLikelyMetadataSegment(parentArtist))
                artist = parentArtist;
        }

        // Only split on an explicit artist-title delimiter.
        var filenameParts = ArtistTitleDelimiter.Split(titleSource);
        if (filenameParts.Length >= 2)
        {
            var filenameArtist = CleanTrackToken(filenameParts[0]);
            // "Artist - Album - Title": the middle part is the album when the folder says so (#869).
            // Without that, a third part belongs to the title ("Title - Original Mix").
            var titleStart = filenameParts.Length >= 3 && album.Length > 0
                && string.Equals(CleanTrackToken(filenameParts[1]), album, StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            var filenameTitle = CleanTitleToken(string.Join(" - ", filenameParts.Skip(titleStart)));
            if (!string.IsNullOrWhiteSpace(filenameTitle))
            {
                if (!string.IsNullOrWhiteSpace(filenameArtist))
                    artist = filenameArtist;
                title = filenameTitle;
            }
        }

        if (string.IsNullOrWhiteSpace(title))
            title = rawFilename;

        if (string.IsNullOrWhiteSpace(album) && pathSegments.Count >= 2 && !IsShareRoot(pathSegments[^2]))
            album = CleanTrackToken(pathSegments[^2]);

        return (artist, title, album);
    }

    // A match timeout measures wall-clock time, so on a busy computer it fires on ordinary file names,
    // and an exception here loses every file of that peer's reply (or a whole browse) without a word
    // in the log. NonBacktracking is linear: no timeout needed.
    private const RegexOptions PathPatternOptions = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private static readonly Regex ArtistTitleDelimiter = new(@"\s[-–—]\s", PathPatternOptions, Regex.InfiniteMatchTimeout);

    private static readonly Regex LeadingTrackNumber = new(@"^(?:\d{1,3}|0\d{3})[\s\-_.]+", PathPatternOptions, Regex.InfiniteMatchTimeout);

    private static readonly Regex BracketGroup = new(@"\[[^\]]*\]|\([^\)]*\)", PathPatternOptions, Regex.InfiniteMatchTimeout);

    private static readonly Regex RepeatedWhitespace = new(@"\s{2,}", PathPatternOptions, Regex.InfiniteMatchTimeout);

    // Track number, artist, title, then the release group's short tag ("tt", "sour", "DNBC").
    private static readonly Regex SceneFields = new(
        @"^\d{2,3}-(?<artist>[^-\s]+)-(?<title>[^-\s]+)-[A-Za-z0-9]{2,8}$",
        PathPatternOptions, Regex.InfiniteMatchTimeout);

    private static readonly Regex UnderscoreFields = new(
        @"^(?<artist>[^_]+)_(?<album>[^_]+)_\d{1,3}_(?<title>[^_]+)$",
        PathPatternOptions, Regex.InfiniteMatchTimeout);

    // Bracket groups that say nothing about which version a track is: format, bitrate, bit depth,
    // sample rate, year, or a website. "(Extended Mix)", "(VIP)", "(feat. X)" don't match.
    private static readonly Regex NoiseBracketGroup = new(
        @"\s*[\[(]\s*(?:flac|mp3|wav|aiff?|alac|m4a|aac|ogg|opus|wma|lossless|hi-?res|hq|web|vinyl|cdq?|digital(?:\s+media)?|free(?:\s+download)?|"
        + @"\d{1,4}\s*(?:k|kbps|kbit)?|\d{2}\s*-?\s*bits?(?:\s*[/ ,-]?\s*\d{2,3}(?:[.,]\d)?\s*k?hz)?|\d{2,3}(?:[.,]\d)?\s*k?hz|"
        + @"(?:www\.)?[\w-]+\.(?:com|net|org|ru|info|to|cc|me|co\.uk))\s*[\])]",
        PathPatternOptions | RegexOptions.IgnoreCase, Regex.InfiniteMatchTimeout);

    /// <summary>Like <see cref="CleanTrackToken"/>, but keeps version text in brackets.</summary>
    private static string CleanTitleToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var cleaned = LeadingTrackNumber.Replace(value, string.Empty);
        cleaned = NoiseBracketGroup.Replace(cleaned, " ");
        cleaned = RepeatedWhitespace.Replace(cleaned, " ");
        return cleaned.Trim();
    }

    private static string CleanTrackToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var cleaned = LeadingTrackNumber.Replace(value, string.Empty);
        cleaned = BracketGroup.Replace(cleaned, " ");
        cleaned = RepeatedWhitespace.Replace(cleaned, " ");
        return cleaned.Trim();
    }

    // A peer's share root ("@@jjfqp") names the share, never the artist or the album (#869).
    private static bool IsShareRoot(string segment) => segment.TrimStart().StartsWith("@@", StringComparison.Ordinal);

    private static bool IsLikelyMetadataSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
            return false;

        var normalized = segment.Trim();
        if (NonMetadataPathTokens.Contains(normalized) || IsShareRoot(normalized))
            return false;

        return normalized.Length >= 2;
    }

    // Delegates to ShareIndexService — the single source of truth for share-folder resolution
    // (Library Sources + the legacy SharedFolderPath/DownloadDirectory extras), so the count
    // announced to the server always matches what the serving pipeline actually indexes.
    private string[] ResolveShareFolders() => _shareIndex.ResolveShareFolders();

}

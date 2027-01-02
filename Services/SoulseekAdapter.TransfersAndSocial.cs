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
/// Soulseek file transfers, user shares, presence/watch, direct messages, and chat rooms (#307).
/// </summary>
public partial class SoulseekAdapter
{
    public async Task<bool> DownloadAsync(
        string username,
        string filename,
        string outputPath,
        long? size = null,
        IProgress<double>? progress = null,
        Action<TransferLifecycleUpdate>? lifecycleUpdate = null,
        CancellationToken ct = default,
        long startOffset = 0,  // Phase 2.5: Add resume support
        bool suppressCompletionEventOnFailure = false)
    {
        if (this._client == null)
        {
            throw new InvalidOperationException("Not connected to Soulseek");
        }

        try
        {
            this._logger.LogInformation("Downloading {Filename} from {Username} to {OutputPath} (offset: {Offset})", 
                filename, username, outputPath, startOffset);
            
            // Check if already cancelled
            ct.ThrowIfCancellationRequested();

            var directory = Path.GetDirectoryName(outputPath);
            if (directory != null)
                System.IO.Directory.CreateDirectory(directory);

            // Track state for timeout logic
            // Bytes arrive through progressUpdated and state changes through stateChanged; both feed
            // this tracker (#866). It reports to the caller at most 4x a second.
            var tracker = new Services.Downloads.DownloadProgressTracker(
                startOffset,
                size,
                (bytes, fraction) =>
                {
                    progress?.Report(fraction);
                    DownloadProgressChanged?.Invoke(this, new DownloadProgressEventArgs(
                        filename, username, fraction, bytes, size!.Value));
                },
                TimeSpan.FromMilliseconds(250));
            bool isQueued = false;
            bool transferStartedOrQueued = false;
            TransferLifecyclePhase? lastPhase = null;
            var connectFailFastSeconds = Math.Clamp(_config.PeerConnectFailFastSeconds, 5, 30);
            var stallTimeoutSeconds = Math.Clamp(_config.TransferStallTimeoutSeconds, 15, 180);

            var queueWatch = RemoteQueueWatchFactory(TimeSpan.FromMinutes(Math.Max(5, _config.LongestPeerWaitMinutes)));
            Task placeRequest = Task.CompletedTask;

            var downloadOptions = new TransferOptions(
                stateChanged: (args) =>
                {
                    // Update queued status
                    if (args.Transfer.State.HasFlag(TransferStates.Queued))
                    {
                        // "Queued, Locally" comes first, while the library still contacts the peer (it has its
                        // own time limits for that); only "Queued, Remotely" means the peer took our request.
                        if (args.Transfer.State.HasFlag(TransferStates.Remotely))
                            queueWatch.Join(DateTime.UtcNow);
                        isQueued = true;
                        transferStartedOrQueued = true;
                        if (lastPhase != TransferLifecyclePhase.RemoteQueued)
                        {
                            lastPhase = TransferLifecyclePhase.RemoteQueued;
                            lifecycleUpdate?.Invoke(new TransferLifecycleUpdate(
                                TransferLifecyclePhase.RemoteQueued,
                                "Queued remotely by peer"));
                        }
                    }
                    else if (args.Transfer.State.HasFlag(TransferStates.InProgress))
                    {
                        isQueued = false;
                        transferStartedOrQueued = true;
                        if (lastPhase != TransferLifecyclePhase.Transferring)
                        {
                            lastPhase = TransferLifecyclePhase.Transferring;
                            lifecycleUpdate?.Invoke(new TransferLifecycleUpdate(
                                TransferLifecyclePhase.Transferring,
                                startOffset > 0 ? "Transfer resumed" : "Transfer started"));
                        }
                        
                        tracker.OnBytesTransferred(args.Transfer.BytesTransferred);
                    }
                },
                // Fires as data arrives. Without it bytes were counted only when the transfer
                // changed state, so every download looked stalled (#866).
                progressUpdated: (args) => tracker.OnBytesTransferred(args.Transfer.BytesTransferred));

            // Phase 2.5: Use Append mode if resuming, Create if starting fresh
            var fileMode = startOffset > 0 ? FileMode.Append : FileMode.Create;
            FileStream? fileStream = null;
            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? downloadTask = null;
            var transferCompleted = false;
            
            try
            {
                fileStream = new FileStream(outputPath, fileMode, FileAccess.Write, FileShare.None, 8192, useAsync: true);
                
                // We wrap the Soulseek DownloadAsync in our own task to enforce our custom timeout logic
                // The underlying client has some timeout logic, but we want granular control over "Stalled vs Queued"
                downloadTask = this._client.DownloadAsync(
                    username,
                    filename,
                    () => Task.FromResult((Stream)fileStream),
                    size,
                    startOffset: startOffset,  // Pass the offset to Soulseek client
                    options: downloadOptions,
                    cancellationToken: downloadCts.Token);

                // Mark dispatch for the network activity feed — DownloadManager awaits the underlying
                // call via DownloadCompleted and the stall-detection loop below can cancel/retry
                // independently, so there's no single "call finished" point to wrap with TrackNetworkCallAsync.
                if (_config.EnableNetworkActivityMonitor)
                {
                    _eventBus.Publish(new NetworkActivityEvent(DateTime.UtcNow, "Soulseek", "Download", $"{username}: {filename}", null, true));
                }

                // Monitoring Loop
                while (!downloadTask.IsCompleted)
                {
                    var idleSeconds = (DateTime.UtcNow - tracker.LastActivity).TotalSeconds;
                    if (!transferStartedOrQueued && idleSeconds > connectFailFastSeconds)
                    {
                        downloadCts.Cancel();
                        throw new TimeoutException($"Peer did not respond within {connectFailFastSeconds} seconds.");
                    }

                    // Check if we should time out
                    // Modified: Only timeout if NOT queued and no activity for configured stall window
                    if (!isQueued && idleSeconds > stallTimeoutSeconds)
                    {
                        // STALLED: Not queued, but no bytes moved for configured timeout
                        downloadCts.Cancel();
                        throw new TimeoutException($"Transfer stalled for {stallTimeoutSeconds} seconds (0 bytes received).");
                    }
                    
                    // Waiting in the peer's queue: ask for our place now and then, and leave only for a
                    // real reason (RemoteQueueWatch). Peers don't report a place unless asked.
                    if (isQueued)
                    {
                        if (placeRequest.IsCompleted && queueWatch.TryStartAsking(DateTime.UtcNow))
                            placeRequest = AskQueuePlaceAsync(_client, username, filename, queueWatch,
                                place => { if (isQueued) lifecycleUpdate?.Invoke(place); }, downloadCts.Token);

                        if (queueWatch.ReasonToLeave(DateTime.UtcNow) is { } reason)
                        {
                            downloadCts.Cancel();
                            throw new Services.Downloads.PeerQueueAbandonedException(reason);
                        }
                    }

                    await Task.WhenAny(downloadTask, Task.Delay(1000, ct));
                }

                await downloadTask; // Propagate exceptions/completion
                transferCompleted = true;
                
                this._logger.LogInformation("Download completed: {Filename}", filename);
                progress?.Report(1.0);

                try
                {
                    await TryRecordFrequentSourceDownloadAsync(
                        _frequentSourceService,
                        username,
                        filename,
                        size,
                        tracker.BytesTransferred,
                        DateTime.UtcNow,
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Frequent Sources hook failed for {Username}/{Filename}", username, filename);
                }
                
                DownloadCompleted?.Invoke(this, new DownloadCompletedEventArgs(filename, username, true));
                
                return true;
            }
            finally
            {
                if (!transferCompleted && downloadTask != null)
                {
                    try
                    {
                        if (!downloadCts.IsCancellationRequested)
                        {
                            downloadCts.Cancel();
                        }

                        await downloadTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (downloadCts.IsCancellationRequested)
                    {
                        // intentional: cancelling downloadCts cleanly unwinds terminal transfer cleanup.
                    }
                    catch (TimeoutException)
                    {
                        this._logger.LogWarning("Timed out while awaiting terminal transfer task cleanup for {Filename}", filename);
                    }
                    catch (Exception ex) when (
                        downloadCts.IsCancellationRequested ||
                        ex.Message.Contains("Transfer complete", StringComparison.OrdinalIgnoreCase))
                    {
                        this._logger.LogDebug(ex, "Ignoring terminal download task exception during cleanup for {Filename}", filename);
                    }
                }

                // CRITICAL: Ensure FileStream is always closed properly, even on exception
                // This prevents "file in use" errors on retry attempts
                if (fileStream != null)
                {
                    try
                    {
                        await fileStream.DisposeAsync().ConfigureAwait(false);
                        this._logger.LogDebug("FileStream closed for {Filename}", filename);
                    }
                    catch (Exception disposeEx)
                    {
                        this._logger.LogWarning(disposeEx, "Error disposing stream for {Filename}", filename);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            this._logger.LogWarning("Download cancelled: {Filename}", filename);

            // Not gated by suppressCompletionEventOnFailure: this rethrows, so it always ends the
            // same-peer retry loop immediately (no later attempt to consolidate with) — it's the
            // one and only signal for this episode regardless of which attempt it landed on.
            DownloadCompleted?.Invoke(this, new DownloadCompletedEventArgs(filename, username, false, DownloadCompletedEventArgs.CancelledError));

            throw;
        }
        catch (Services.Downloads.PeerQueueAbandonedException ex)
        {
            this._logger.LogWarning("Left the queue of {Username} for {Filename}: {Message}", username, filename, ex.Message);

            // Rethrown, like a rejection: the caller moves to another peer instead of retrying this one. Our
            // choice, not the peer's fault, so it isn't reported as a timeout.
            DownloadCompleted?.Invoke(this, new DownloadCompletedEventArgs(filename, username, false, DownloadCompletedEventArgs.LeftQueueError));
            throw;
        }
        catch (TimeoutException ex)
        {
            this._logger.LogWarning("Download timeout: {Filename} from {Username} - {Message}", filename, username, ex.Message);

            // Same-peer retry loop (DownloadManager) suppresses this on all but the final attempt
            // of a "give this peer a couple more shots" episode, so one flaky transfer doesn't
            // dock the peer's reliability score once per attempt.
            if (!suppressCompletionEventOnFailure)
                DownloadCompleted?.Invoke(this, new DownloadCompletedEventArgs(filename, username, false, "Timeout"));

            return false;
        }
        catch (IOException ex)
        {
            this._logger.LogError(ex, "I/O error during download: {Filename} from {Username}", filename, username);

            if (!suppressCompletionEventOnFailure)
                DownloadCompleted?.Invoke(this, new DownloadCompletedEventArgs(filename, username, false, "I/O Error: " + ex.Message));

            return false;
        }
        catch (Exception ex) when (ex.Message.Contains("refused") || ex.Message.Contains("aborted") || ex.Message.Contains("Unable to read"))
        {
            this._logger.LogWarning("Network error during download: {Filename} from {Username} - {Message}", filename, username, ex.Message);

            if (!suppressCompletionEventOnFailure)
                DownloadCompleted?.Invoke(this, new DownloadCompletedEventArgs(filename, username, false, "Connection Failed"));

            return false;
        }
        catch (Soulseek.TransferRejectedException ex)
        {
             // RETHROW: "Too many files" or "Banned"
             // This allows DownloadManager to catch it and trigger Exponential Backoff / Retry.
             // Not gated by suppressCompletionEventOnFailure — same reasoning as the Cancelled
             // catch above: rethrows immediately, so it's always the episode's one true signal,
             // and an explicit rejection deserves to be reported, not treated as a transient blip.
             DownloadCompleted?.Invoke(this, new DownloadCompletedEventArgs(filename, username, false, "Rejected: " + ex.Message));
             throw;
        }
        catch (Exception ex)
        {
            this._logger.LogError(ex, "Download failed: {Message}", ex.Message);

            if (!suppressCompletionEventOnFailure)
                DownloadCompleted?.Invoke(this, new DownloadCompletedEventArgs(filename, username, false, ex.Message));

            return false;
        }
    }

    /// <summary>Builds the rules for waiting in a peer's queue; tests shorten the times.</summary>
    internal Func<TimeSpan, Services.Downloads.RemoteQueueWatch> RemoteQueueWatchFactory { get; set; }
        = maxWait => new Services.Downloads.RemoteQueueWatch(maxWait);

    /// <summary>
    /// Asks the peer for our place in its queue. Never throws: no answer is normal for some clients, and
    /// <see cref="Services.Downloads.RemoteQueueWatch"/> decides when silence has lasted too long.
    /// </summary>
    private async Task AskQueuePlaceAsync(
        SoulseekClient client,
        string username,
        string filename,
        Services.Downloads.RemoteQueueWatch watch,
        Action<TransferLifecycleUpdate> placeChanged,
        CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var place = await client.GetDownloadPlaceInQueueAsync(username, filename, limit.Token).ConfigureAwait(false);
            if (watch.RecordPlace(place, DateTime.UtcNow))
            {
                placeChanged(new TransferLifecycleUpdate(
                    TransferLifecyclePhase.QueuePositionUpdate,
                    $"Place {place} in the queue of {username}",
                    place));
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // intentional: the download started, ended or was cancelled while we were asking.
        }
        catch (UserOfflineException)
        {
            watch.RecordOffline();
        }
        catch (Exception ex)
        {
            _logger.LogDebug("No place in queue from {Username} for {Filename}: {Message}", username, filename, ex.Message);
        }
    }

    public async Task<IEnumerable<Track>> GetUserSharesAsync(string username, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        try
        {
            _logger.LogInformation("Browsing shares for user: {Username}", username);
            
            var response = await TrackNetworkCallAsync("Browse", username, () => _client.BrowseAsync(username, cancellationToken: ct));
            
            var tracks = new List<Track>();
            var allFiles = response.Directories
                .Concat(response.LockedDirectories)
                .SelectMany(directory => directory.Files.Select(file => new SearchResponse(
                    username,
                    0,
                    false,
                    0,
                    0,
                    new[]
                    {
                        new Soulseek.File(
                            file.Code,
                            $"{directory.Name.TrimEnd('\\')}\\{file.Filename}",
                            file.Size,
                            file.Extension,
                            file.Attributes)
                    })));

            foreach (var responseItem in allFiles)
            {
                var file = responseItem.Files.First();
                var track = ParseTrackFromFile(file, responseItem);
                if (track != null) tracks.Add(track);
            }
            
            _logger.LogInformation("Found {Count} files in {Username}'s shares", tracks.Count, username);
            return tracks;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to browse user shares for {Username}: {Message}", username, ex.Message);
            return Enumerable.Empty<Track>();
        }
    }

    // ── Social: presence ─────────────────────────────────────────────────

    public async Task<UserWatchSnapshot> WatchUserAsync(string username, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        try
        {
            var data = await TrackNetworkCallAsync("WatchUser", username, () => _client.WatchUserAsync(username, cancellationToken: ct));
            return new UserWatchSnapshot(
                data.Username,
                MapPresence(data.Status),
                data.AverageSpeed,
                data.DirectoryCount,
                data.FileCount,
                data.SlotsFree,
                data.UploadCount,
                data.CountryCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to watch user {Username}: {Message}", username, ex.Message);
            return new UserWatchSnapshot(username, UserPresenceState.Unknown, 0, 0, 0, null, 0, null);
        }
    }

    public async Task SetStatusAsync(UserPresenceState status, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        try
        {
            await TrackNetworkCallAsync("SetStatus", status.ToString(), () => _client.SetStatusAsync(MapPresenceToLibrary(status), cancellationToken: ct));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to set own status to {Status}: {Message}", status, ex.Message);
        }
    }

    public async Task UnwatchUserAsync(string username, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            return;

        try
        {
            await TrackNetworkCallAsync("UnwatchUser", username, () => _client.UnwatchUserAsync(username, cancellationToken: ct));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to unwatch user {Username}: {Message}", username, ex.Message);
        }
    }

    public async Task<UserStatusSnapshot> GetUserStatusAsync(string username, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        try
        {
            var status = await TrackNetworkCallAsync("GetUserStatus", username, () => _client.GetUserStatusAsync(username, cancellationToken: ct));
            return new UserStatusSnapshot(status.Username, MapPresence(status.Presence), status.IsPrivileged);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get status for {Username}: {Message}", username, ex.Message);
            return new UserStatusSnapshot(username, UserPresenceState.Unknown, false);
        }
    }

    public async Task<UserProfileSnapshot> GetUserInfoAsync(string username, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        try
        {
            var info = await TrackNetworkCallAsync("GetUserInfo", username, () => _client.GetUserInfoAsync(username, cancellationToken: ct));
            return new UserProfileSnapshot(
                username,
                info.Description,
                info.HasPicture,
                info.Picture,
                info.HasFreeUploadSlot,
                info.UploadSlots,
                info.QueueLength);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get user info for {Username}: {Message}", username, ex.Message);
            return new UserProfileSnapshot(username, null, false, null, false, 0, 0);
        }
    }

    private static UserPresenceState MapPresence(UserPresence presence) => presence switch
    {
        UserPresence.Online => UserPresenceState.Online,
        UserPresence.Away => UserPresenceState.Away,
        UserPresence.Offline => UserPresenceState.Offline,
        _ => UserPresenceState.Unknown
    };

    private static UserPresence MapPresenceToLibrary(UserPresenceState state) => state switch
    {
        UserPresenceState.Online => UserPresence.Online,
        UserPresenceState.Away => UserPresence.Away,
        UserPresenceState.Offline => UserPresence.Offline,
        _ => UserPresence.Online
    };

    // ── Social: 1:1 chat ─────────────────────────────────────────────────

    public async Task SendPrivateMessageAsync(string username, string message, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        await WaitForMessageTokenAsync(ct).ConfigureAwait(false);
        await TrackNetworkCallAsync("SendMessage", username, () => _client.SendPrivateMessageAsync(username, message, cancellationToken: ct));
    }

    // ── Social: rooms ────────────────────────────────────────────────────

    public async Task<IReadOnlyList<RoomSummary>> GetRoomListAsync(CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        try
        {
            var roomList = await TrackNetworkCallAsync("GetRoomList", "server", () => _client.GetRoomListAsync(cancellationToken: ct));
            return roomList.Public.Select(r => new RoomSummary(r.Name, r.UserCount, IsPrivate: false))
                .Concat(roomList.Private.Select(r => new RoomSummary(r.Name, r.UserCount, IsPrivate: true)))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get room list: {Message}", ex.Message);
            return Array.Empty<RoomSummary>();
        }
    }

    public async Task<RoomSnapshot> JoinRoomAsync(string roomName, bool isPrivate = false, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        try
        {
            var room = await TrackNetworkCallAsync("JoinRoom", roomName, () => _client.JoinRoomAsync(roomName, isPrivate, cancellationToken: ct));
            var members = (room.Users ?? Enumerable.Empty<UserData>())
                .Select(u => new RoomMemberSnapshot(u.Username, MapPresence(u.Status), u.AverageSpeed, u.FileCount, u.DirectoryCount, u.SlotsFree))
                .ToList();
            return new RoomSnapshot(room.Name, room.IsPrivate, room.Owner, members);
        }
        catch (RoomJoinForbiddenException ex)
        {
            _logger.LogWarning(ex, "Server rejected join request for room {RoomName}", roomName);
            throw new InvalidOperationException($"The server rejected joining \"{roomName}\" — some rooms require sharing files or meeting other conditions.", ex);
        }
        catch (Exception ex) when (ex is TimeoutException or NoResponseException)
        {
            _logger.LogWarning(ex, "Join room {RoomName} timed out / no response", roomName);
            throw new InvalidOperationException($"Joining \"{roomName}\" timed out — the room may be very large or the server may be slow to respond.", ex);
        }
    }

    public async Task LeaveRoomAsync(string roomName, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            return;

        try
        {
            await TrackNetworkCallAsync("LeaveRoom", roomName, () => _client.LeaveRoomAsync(roomName, cancellationToken: ct));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to leave room {RoomName}: {Message}", roomName, ex.Message);
        }
    }

    public async Task SendRoomMessageAsync(string roomName, string message, CancellationToken ct = default)
    {
        if (_client == null || !_client.State.HasFlag(SoulseekClientStates.Connected))
            throw new InvalidOperationException("Not connected to Soulseek");

        await WaitForMessageTokenAsync(ct).ConfigureAwait(false);
        await TrackNetworkCallAsync("SendRoomMessage", roomName, () => _client.SendRoomMessageAsync(roomName, message, cancellationToken: ct));
    }

}

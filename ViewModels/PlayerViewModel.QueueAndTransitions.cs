using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Models.Entertainment;
using SLSKDONET.Models.Musical;
using SLSKDONET.Services;
using SLSKDONET.Services.Entertainment;
using SLSKDONET.Services.Similarity;
using SLSKDONET.Views;

using System.Reactive; // Added for ReactiveCommand<Unit, Unit>
using System.Reactive.Linq;
using System.Reactive.Disposables;
using ReactiveUI;

namespace SLSKDONET.ViewModels
{
    using System.ComponentModel;
    using System.Runtime.CompilerServices;


    /// <summary>
    /// Queue management, next/previous/shuffle/repeat navigation, mix transitions, and preloading (#307).
    /// </summary>
    public partial class PlayerViewModel
    {
        private void PlayQueueItem(PlaylistTrackViewModel? track)
        {
            if (track == null)
                return;

            var index = Queue.IndexOf(track);
            if (index >= 0)
                PlayTrackAtIndex(index);
        }

        private void OpenMixTransition(PlaylistTrackViewModel? outgoing)
        {
            if (outgoing?.NextPlaylistTrackId is not Guid incomingId) return;

            var playlistId = outgoing.Model?.PlaylistId ?? Guid.Empty;
            ReactiveUI.MessageBus.Current.SendMessage(
                new SLSKDONET.Events.OpenMixTransitionEvent(playlistId, outgoing.Id, incomingId));
        }

        /// <summary>
        /// Surfaces the transition settings for the current→next pair immediately after starting
        /// playback of a Mix-mode playlist (see the PlayAlbumRequestEvent handler below), instead
        /// of leaving the user to discover the MIX module — and that it does anything — on their
        /// own. Opens the side panel's "Mix" tab (the same route a badge click uses).
        ///
        /// Public so LibraryViewModel can also call it when the "+ Mix" toggle is switched on
        /// mid-playback (not just at the moment Play is first pressed) — turning Mix on should
        /// surface the current pair's settings right away, not only the next time Play happens to
        /// be pressed.
        /// </summary>
        public void ShowMixPanelForCurrentPair()
        {
            LoadCurrentPairIntoMixPanel();

            var nextIndex = PeekNextIndex();
            if (CurrentTrack == null || nextIndex is not int idx || idx < 0 || idx >= Queue.Count) return;
            var next = Queue[idx];
            var playlistId = CurrentTrack.Model?.PlaylistId ?? next.Model?.PlaylistId ?? Guid.Empty;
            if (playlistId == Guid.Empty) return;

            ReactiveUI.MessageBus.Current.SendMessage(
                new SLSKDONET.Events.OpenMixTransitionEvent(playlistId, CurrentTrack.Id, next.Id));
        }

        private void ExecuteMixNow()
        {
            if (_playerService == null || !CanMixNow) return;
            if (_playerService.TriggerMixNow())
            {
                RefreshTransportCanExecute();
            }
        }

        private void OnMixTransitionSavedStateChanged(object? sender, EventArgs e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                ScheduleUpdateQueueTransitionBadges();
                if (MixTransitionVm?.OutgoingTrack is { } outgoing && MixTransitionVm.IncomingTrack is { } incoming)
                {
                    RefreshMixPlanIfAffected(outgoing.Id, incoming.Id);
                }
                else if (CurrentTrack != null && _preloadedQueueIndex != null && MixTransitionVm?.OutgoingTrack == null)
                {
                    SchedulePreloadNext();
                }
            });
        }

        /// <summary>A transition was saved/forgotten in any editor instance; replan the live pair.</summary>
        private void RefreshMixPlanIfAffected(Guid outgoingId, Guid incomingId)
        {
            if (!IsMixSessionActive || CurrentTrack == null) return;
            int? nextIndex = PeekNextIndex();
            if (nextIndex is not int idx || idx < 0 || idx >= Queue.Count) return;
            if (CurrentTrack.Id == outgoingId && Queue[idx].Id == incomingId)
                SchedulePreloadNext();
        }

        private void OnCuePointsSaved(string trackHash)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMixSessionActive || CurrentTrack == null) return;
                int? nextIndex = PeekNextIndex();
                if (nextIndex is not int idx || idx < 0 || idx >= Queue.Count) return;
                string? currentHash = CurrentTrack.Model?.TrackUniqueHash;
                string? nextHash = Queue[idx].Model?.TrackUniqueHash;
                if (string.Equals(trackHash, currentHash, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trackHash, nextHash, StringComparison.OrdinalIgnoreCase))
                    SchedulePreloadNext();
            });
        }

        private void LoadCurrentPairIntoMixPanel()
        {
            if (MixTransitionVm == null) return;

            var nextIndex = PeekNextIndex();
            if (CurrentTrack == null || nextIndex is not int idx || idx < 0 || idx >= Queue.Count) return;

            var next = Queue[idx];
            var playlistId = CurrentTrack.Model?.PlaylistId ?? next.Model?.PlaylistId ?? Guid.Empty;
            if (playlistId == Guid.Empty) return;

            _ = MixTransitionVm.LoadPairAsync(playlistId, CurrentTrack.Id, next.Id);
        }

        // Phase 9.3: Like Feature Implementation
        private async System.Threading.Tasks.Task ToggleLikeAsync()
        {
            if (CurrentTrack == null) return;

            // Toggle local state
            bool newLikedStatus = !IsCurrentTrackLiked;
            IsCurrentTrackLiked = newLikedStatus;

            try
            {
                // Global persistence (Library + all Project instances)
                if (global::Avalonia.Application.Current is SLSKDONET.App app && app.Services != null)
                {
                    var libraryService = app.Services.GetService(typeof(ILibraryService)) as ILibraryService;
                    if (libraryService != null)
                    {
                        await libraryService.UpdateLikeStatusAsync(CurrentTrack.Model.TrackUniqueHash, newLikedStatus);
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[PlayerViewModel] Failed to save global like status");
                // Revert on failure
                IsCurrentTrackLiked = !newLikedStatus;
            }
        }        
        // Queue Management Methods
        private void OnEndReached(object? sender, EventArgs e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                // Cue Forge's own track ended; the playlist stays paused.
                if (IsAuditioning) { PauseAudition(); return; }
                IsPlaying = false;
                
                // Auto-play next track if available
                if (HasNextTrack())
                {
                    PlayNextTrack();
                }
                else if (RepeatMode == RepeatMode.All && Queue.Any())
                {
                    // Restart queue from beginning
                    CurrentQueueIndex = 0;
                    PlayTrackAtIndex(0);
                }
            });
        }
        
        public void AddToQueue(PlaylistTrackViewModel? track)
        {
            if (track == null) return;
            
            Dispatcher.UIThread.Post(() =>
            {
                // The queue finds rows by object, so the same song queued again needs a row of its own.
                Queue.Add(Queue.Contains(track) ? new PlaylistTrackViewModel(track.Model, _eventBus, null, _artworkCacheService) : track);
                
                // If nothing playing, start immediately
                if (!IsPlaying && Queue.Count == 1)
                {
                    CurrentQueueIndex = 0;
                    PlayTrackAtIndex(0);
                }
                else ArmNextAfterQueueEdit();
            });
        }
        
        public void RemoveFromQueue(PlaylistTrackViewModel? track)
        {
            if (track == null) return;
            
            Dispatcher.UIThread.Post(() =>
            {
                var index = Queue.IndexOf(track);
                if (index >= 0)
                {
                    Queue.RemoveAt(index);
                    if (_preloadedQueueIndex is int armed)
                        _preloadedQueueIndex = index == armed ? null : index < armed ? armed - 1 : armed;
                    
                    // Adjust current index if needed
                    if (index < CurrentQueueIndex)
                    {
                        CurrentQueueIndex--;
                    }
                    else if (index == CurrentQueueIndex)
                    {
                        // Removed currently playing track
                        if (Queue.Any())
                        {
                            PlayTrackAtIndex(Math.Min(CurrentQueueIndex, Queue.Count - 1));
                        }
                        else
                        {
                            Stop();
                        }
                        return;
                    }
                    ArmNextAfterQueueEdit();
                }
            });
        }

        /// <summary>The track a queue edit put next while another one was already playing.</summary>
        private PlaylistTrackViewModel? _queuedDuringPlayback;

        /// <summary>
        /// The queue was edited while a track plays: if that changed what plays next, prepare that track. Preparing
        /// only happened when a track started, so a track queued while the last one played was never mixed in, and a
        /// removed or moved one still was. A mix that is already playing is left alone; the track after it is
        /// prepared when it ends.
        /// </summary>
        private void ArmNextAfterQueueEdit()
        {
            if (_playerService == null || CurrentTrack == null || IsCrossfading || _playerService.IsCrossfading) return;
            var next = PeekNextIndex();
            if (next == _preloadedQueueIndex) return;
            _queuedDuringPlayback = next is int i ? Queue[i] : null;
            SchedulePreloadNext();
        }

        /// <summary>True when the playing track is already past (or about to reach) the point where a mix should
        /// start. The engine starts such a mix at once, somewhere in its middle.</summary>
        internal static bool MixStartPassed(double position, double lengthMs, double? mixStartSeconds) =>
            mixStartSeconds is { } start && lengthMs > 0 && position * lengthMs / 1000.0 > start - 1.0;

        /// <summary>
        /// Stops playback synchronously (not posted to the dispatcher) if <paramref name="globalId"/>
        /// is the track currently open — playing or paused. A caller about to permanently delete
        /// that track's file must call this and let it return BEFORE deleting: NAudio's
        /// AudioFileReader holds the file open for as long as this deck is alive, so File.Delete
        /// on a still-playing track fails outright (silently, from DownloadManager's perspective)
        /// until the deck is disposed and releases the handle. Also strips any other occurrences
        /// of the track from the queue so a deleted file can't be played again later in the session.
        /// </summary>
        public void StopIfCurrentTrack(string globalId)
        {
            if (string.IsNullOrEmpty(globalId)) return;

            if (string.Equals(CurrentTrack?.GlobalId, globalId, StringComparison.OrdinalIgnoreCase))
            {
                Stop();
                CurrentTrack = null;
            }

            foreach (var stale in Queue.Where(t => string.Equals(t.GlobalId, globalId, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                RemoveFromQueue(stale);
            }
        }

        /// <summary>
        /// User-facing "Clear all" button handler — confirms first, since ClearQueue() also stops
        /// playback and there was previously no way to back out of a misclick. Matches the
        /// existing confirm-before-destructive-action pattern elsewhere in the app (e.g.
        /// UserProfileViewModel.ClearConversationCommand). ClearQueue() itself stays
        /// confirmation-free for the one other, programmatic caller (TrackOperationsViewModel).
        /// </summary>
        private async Task ClearQueueWithConfirmationAsync()
        {
            if (_dialogService != null)
            {
                var confirmed = await _dialogService.ConfirmAsync(
                    "Clear Queue",
                    "This stops playback and removes every track from the queue. Continue?");
                if (!confirmed) return;
            }

            ClearQueue();
        }

        public void ClearQueue()
        {
            Dispatcher.UIThread.Post(() =>
            {
                Queue.Clear();
                CurrentQueueIndex = -1;
                CurrentTrack = null;
                _shuffleHistory.Clear();
                _shuffleUpNext = null;
                Stop();
            });
        }
        
        /// <summary>
        /// Moves a track in the queue from one position to another.
        /// Used for drag-and-drop reordering.
        /// </summary>
        public void MoveTrack(PlaylistTrackViewModel? track, int targetIndex)
        {
            if (track == null || targetIndex < 0)
                return;
                
            Dispatcher.UIThread.Post(() =>
            {
                var oldIndex = Queue.IndexOf(track);
                if (oldIndex < 0 || oldIndex == targetIndex) return;
                    
                targetIndex = Math.Clamp(targetIndex, 0, Queue.Count - 1);
                Queue.Move(oldIndex, targetIndex);
                if (_preloadedQueueIndex is int armed)
                    _preloadedQueueIndex = oldIndex == armed ? targetIndex
                        : oldIndex < armed && targetIndex >= armed ? armed - 1
                        : oldIndex > armed && targetIndex <= armed ? armed + 1
                        : armed;
                
                if (oldIndex == CurrentQueueIndex)
                    CurrentQueueIndex = targetIndex;
                else if (oldIndex < CurrentQueueIndex && targetIndex >= CurrentQueueIndex)
                    CurrentQueueIndex--;
                else if (oldIndex > CurrentQueueIndex && targetIndex <= CurrentQueueIndex)
                    CurrentQueueIndex++;
                ArmNextAfterQueueEdit();
            });
        }
        
        private void PlayNextTrack()
        {
            NotifyManualSkipAfterMix();
            if (!Queue.Any()) return;
            
            int nextIndex;
            
            if (RepeatMode == RepeatMode.One)
            {
                // Repeat current track
                nextIndex = CurrentQueueIndex;
            }
            else if (PeekFlowNextIndex() is int flowNext)
            {
                // Flow is driving: "next" is the track it planned, which may be anywhere in the
                // queue (flowing back to an earlier track is legal), not just the following row.
                nextIndex = flowNext;
            }
            else if (IsShuffling)
            {
                // The shuffle pick drawn ahead of time (and already preloaded and mixed into), so
                // "next" plays the track the transition was planned for. Nothing else playable:
                // play the current track again if it is playable, otherwise stop.
                if (PeekShuffleIndex() is int picked)
                    nextIndex = picked;
                else if (CurrentQueueIndex >= 0 && IsPlayableQueueItem(CurrentQueueIndex))
                    nextIndex = CurrentQueueIndex;
                else
                    return;
            }
            else
            {
                // Skip tracks whose file is gone — one missing file used to end playback there.
                if (NextPlayableIndex(CurrentQueueIndex + 1, wrap: RepeatMode == RepeatMode.All) is not int found)
                    return; // End of queue
                nextIndex = found;
            }

            PlayTrackAtIndex(nextIndex);
        }

        /// <summary>The queue row has a file on disk that can be played.</summary>
        private bool IsPlayableQueueItem(int index) =>
            index >= 0 && index < Queue.Count
            && Queue[index].Model?.ResolvedFilePath is { Length: > 0 } path
            && System.IO.File.Exists(path);

        /// <summary>
        /// First playable queue index at or after <paramref name="from"/> (wrapping around once when
        /// <paramref name="wrap"/>), or null. Queues are built from every track with a recorded
        /// path, and files do go missing — skipping them keeps a playlist (and its mixes) going.
        /// </summary>
        private int? NextPlayableIndex(int from, bool wrap)
        {
            int count = Queue.Count;
            for (int step = 0; step < count; step++)
            {
                int i = from + step;
                if (i >= count)
                {
                    if (!wrap) return null;
                    i -= count;
                }
                if (IsPlayableQueueItem(i))
                {
                    if (step > 0)
                        Serilog.Log.Information("[Player] Skipping {Count} queued track(s) with no playable file", step);
                    return i;
                }
            }
            return null;
        }
        
        /// <summary>The outgoing track's structure (drops, tempo) from the last mix decision, by track hash.</summary>
        private (string? Hash, SLSKDONET.Engine.Transitions.TrackStructure? Structure) _mixOutgoingStructure;

        /// <summary>Bars before the drop that Previous returns to during a mix.</summary>
        internal const int PreviousDuringMixBars = 16;

        /// <summary>Previous during a mix always leaves at least this much of the outgoing track on
        /// its own before the mix starts again (16 beats). Without it, a Drop Handover (whose window
        /// is exactly the 16 bars before the drop) put the track back right on its mix-out point: the
        /// mix restarted at once, and every further Previous landed on the same spot.</summary>
        internal const int PreviousLeadInBars = 4;

        /// <summary>A second Previous this soon after undoing a mix goes to the track before, rather
        /// than restarting this one from 0:00.</summary>
        internal static readonly TimeSpan PreviousAgainWindow = TimeSpan.FromSeconds(3);

        private DateTime _mixUndoneAtUtc = DateTime.MinValue;

        /// <summary>
        /// Where Previous puts the outgoing track while a mix plays: 16 bars before its last drop
        /// before the mix ends (so you hear that drop again), and always at least
        /// <see cref="PreviousLeadInBars"/> before the mix-out point, so the mix plays again from its
        /// start, lined up. Without a known drop: 16 bars before the mix-out point. Never the start of
        /// the track.
        /// </summary>
        internal static double PreviousDuringMixSeconds(double mixStartSeconds, double mixDurationSeconds, double bpm, params double?[] drops)
        {
            double bar = 240.0 / (bpm > 0 ? bpm : 174.0);
            double mixEnd = mixStartSeconds + Math.Max(0, mixDurationSeconds);
            double? drop = drops.Where(d => d is > 0 && d <= mixEnd + 0.01).Max();
            double target = (drop ?? mixStartSeconds) - PreviousDuringMixBars * bar;
            return Math.Max(0, Math.Min(target, mixStartSeconds - PreviousLeadInBars * bar));
        }

        /// <summary>Where to go back to in the outgoing track to hear the mix that is playing from its start.</summary>
        private double SecondsBeforeCurrentMix() =>
            // A mix started by hand ("Mix now") has no scheduled start: count back from where it is.
            SecondsBeforeMix(_playerService.ScheduledMixStartSeconds ?? _playerService.Time / 1000.0, _playerService.ScheduledMixDurationSeconds ?? 0);

        private double SecondsBeforeMix(double mixStartSeconds, double mixDurationSeconds)
        {
            var structure = _mixOutgoingStructure.Hash == CurrentTrack?.Model?.TrackUniqueHash ? _mixOutgoingStructure.Structure : null;
            double bpm = structure?.Bpm is > 0 ? structure.Bpm : CurrentTrack?.Model?.BPM ?? 0;
            return PreviousDuringMixSeconds(mixStartSeconds, mixDurationSeconds, bpm, structure?.Drop1, structure?.Drop2);
        }

        /// <summary>Previous while a mix plays: undo the mix and go back before the drop (see
        /// <see cref="PreviousDuringMixSeconds"/>). False when no mix can be undone.</summary>
        private bool TryUndoMixForPrevious()
        {
            if (!IsCrossfading) return false;
            if (!_playerService.AbortMix(SecondsBeforeCurrentMix())) return false;
            // Undone, not completed: no mix play is logged, and the incoming lane goes away.
            _activeMixOutgoingHash = _activeMixIncomingHash = _activeMixTechnique = null;
            ClearActiveCrossfadeUiState();
            _mixUndoneAtUtc = DateTime.UtcNow;
            return true;
        }

        private void PlayPreviousTrack()
        {
            if (!Queue.Any()) return;

            // During a mix: back into the outgoing track just before its drop, never to its start.
            if (IsCrossfading && TryUndoMixForPrevious()) return;

            // Pressed again right after undoing a mix: the track before, never this one from 0:00.
            bool againAfterUndo = DateTime.UtcNow - _mixUndoneAtUtc < PreviousAgainWindow;
            _mixUndoneAtUtc = DateTime.MinValue;

            // If more than 3 seconds into track, restart current track
            if (Position > 0.05f && !againAfterUndo)
            {
                Seek(0);
                return;
            }
            
            int prevIndex = CurrentQueueIndex - 1;
            if (prevIndex < 0)
            {
                if (RepeatMode == RepeatMode.All)
                {
                    prevIndex = Queue.Count - 1;
                }
                else
                {
                    return; // Start of queue
                }
            }
            
            PlayTrackAtIndex(prevIndex);
        }
        
        private void PlayTrackAtIndex(int index)
        {
            EndAudition();
            if (!_resuming)
            {
                ClearResumePoint(); // the user chose other playback: the old return point is stale
                _resumedAtFraction = null;
            }
            // A queued track that is missing or fails to open is skipped rather than ending
            // playback there. Bounded to one pass over the queue so a queue of nothing but broken
            // files can't loop forever.
            var failed = new List<UnplayableTrack>();
            for (int attempts = 0; attempts < Math.Max(1, Queue.Count); attempts++)
            {
                if (index < 0 || index >= Queue.Count) break;

                var track = Queue[index];
                SetNowPlayingState(index, track);

                var filePath = track.Model?.ResolvedFilePath;
                bool loaded = false;
                if (!string.IsNullOrEmpty(filePath) && System.IO.File.Exists(filePath))
                {
                    loaded = LoadTrackCore(filePath, track.Title ?? "Unknown", track.Artist ?? "Unknown", autoPlay: true, track.Model?.Loudness, track.Model?.BPM);
                }
                else
                {
                    Serilog.Log.Warning("[Player] Queued track has no file on disk, skipping: {Artist} - {Title} ({Path})", track.Artist, track.Title, filePath);
                    ShowPlaybackError(FileMissingText);
                }

                if (loaded)
                {
                    SchedulePreloadNext();
                    ReportUnplayable(failed, playing: true);
                    return;
                }
                failed.Add(new UnplayableTrack(track.Title ?? "Unknown", Missing: string.IsNullOrEmpty(filePath) || !System.IO.File.Exists(filePath)));

                if (IsShuffling || RepeatMode == RepeatMode.One ||
                    NextPlayableIndex(index + 1, wrap: RepeatMode == RepeatMode.All) is not int next || next == index)
                {
                    break;
                }
                index = next;
            }
            ReportUnplayable(failed, playing: false);
        }

        /// <summary>
        /// Updates queue position, current-track pointer, artwork, and like status. Shared by
        /// PlayTrackAtIndex (starting a track ourselves) and OnTrackAdvanced (the engine already
        /// advanced audio to a preloaded track and we're just syncing UI state to match).
        /// </summary>
        private void SetNowPlayingState(int index, PlaylistTrackViewModel track)
        {
            CurrentQueueIndex = index;
            CurrentTrack = track;
            StartListening(track);
            IsPlayerVisible = true;
            ConsumeShufflePick(index);

            // CurrentFilePath prefers this cached path over CurrentTrack's, and it used to be set
            // only by LoadTrackCore. OnTrackAdvanced (the engine promoting its preloaded deck on a
            // gapless/crossfade hand-over) never calls LoadTrackCore — so after every automatic
            // advance this still reported the PREVIOUS track's file, and anything asking "is the
            // player on this track?" (Cue Forge's attach check, reveal file, …) got a stale answer
            // until the next manually started track.
            if (track.Model?.ResolvedFilePath is { Length: > 0 } advancedPath)
                _currentFilePath = advancedPath;

            // TrackTitle/TrackArtist (what the bottom player bar actually displays) are otherwise
            // only set inside LoadTrackCore — fine for PlayTrackAtIndex, which calls PlayTrack()
            // right after this, but OnTrackAdvanced (the engine autonomously promoting a deck on
            // crossfade completion) deliberately never calls PlayTrack()/LoadTrackCore — the audio
            // is already playing — so without this, the bar kept showing whatever track was
            // playing before the LAST manually-initiated play, unchanged across every automatic
            // crossfade advance for the rest of the session.
            TrackTitle = track.Title ?? "Unknown";
            TrackArtist = track.Artist ?? "Unknown";

            // Flow plans from the track that just started, BEFORE PlayTrackAtIndex asks for the next
            // preload — a plan that lands after SchedulePreloadNext would pick the wrong deck.
            RememberFlowHistory(track);
            PlanFlowPath();
            if (MixTransitionVm != null && !MixTransitionVm.IsDirty && IsMixSessionActive)
            {
                LoadCurrentPairIntoMixPanel();
            }
            RefreshTransportCanExecute();

            // Phase 9.2 & 9.3: Set album artwork and like status
            Dispatcher.UIThread.Post(async () =>
            {
                AlbumArtUrl = track.Model?.AlbumArtUrl;
                IsCurrentTrackLiked = track.Model?.IsLiked ?? false;

                // Ensure bitmap is loaded for UI
                // Phase 0: Artwork loaded via Proxy
                // if (track.ArtworkBitmap == null) await track.LoadAlbumArtworkAsync();
            });
        }

        /// <summary>Queue index the engine currently has preloaded, or null if nothing is preloaded.</summary>
        private int? _preloadedQueueIndex;

        /// <summary>
        /// Works out what track will play after the current one (without side effects) and
        /// asks the engine to have it hot and ready, so the transition can be gapless or
        /// crossfaded instead of a cold file-open. Call whenever the current track changes or
        /// anything that affects "what's next" changes (repeat mode, shuffle toggle).
        /// </summary>
        private void SchedulePreloadNext()
        {
            if (_playerService == null) return;
            // Cue Forge has the player: arming the next track now would mix it into the audition. Resume arms it,
            // with the cues as they are by then.
            if (HasResumePoint) return;

            // Cleared up front so stale info from whatever pair was previously "up next" doesn't
            // linger on screen while the new pair's saved-transition lookup is still in flight.
            UpcomingTransitionPresetName = null;

            var nextIndex = PeekNextIndex();
            if (nextIndex is int idx && idx >= 0 && idx < Queue.Count)
            {
                var path = Queue[idx].Model?.ResolvedFilePath;
                if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                {
                    _playerService.PreloadNext(path, Queue[idx].Model?.Loudness);
                    _preloadedQueueIndex = idx;
                    RefreshTransportCanExecute();

                    // Resolve any saved Mix transition for (current, next) so the crossfade the
                    // engine performs when it reaches this pair reflects what was chosen in the
                    // Mix editor, not the app-wide default. Attached once resolved rather than
                    // blocking the (already-issued) file preload above on a DB round-trip.
                    _ = AttachSavedTransitionAsync(path, CurrentTrack, Queue[idx]);
                    return;
                }
            }

            _playerService.CancelPreload();
            _preloadedQueueIndex = null;
            RefreshTransportCanExecute();
        }

        private readonly SLSKDONET.Services.Transitions.TransitionPlanService? _transitionPlanService;
        private int _transitionAttachVersion;
        private readonly SLSKDONET.Services.Transitions.ITransitionResolver? _transitionResolver;
        private readonly SLSKDONET.Services.Transitions.ITransitionPlayLogService? _transitionPlayLog;
        private string? _activeMixOutgoingHash;
        private string? _activeMixIncomingHash;
        private string? _activeMixTechnique;
        private Guid? _lastLoggedTransitionPlayId;
        private DateTime _lastLoggedTransitionPlayedAtUtc;

        private void BeginTrackingActiveMixPlay(string? presetName)
        {
            _activeMixOutgoingHash = CurrentTrack?.Model?.TrackUniqueHash;
            var nextIndex = PeekNextIndex();
            _activeMixIncomingHash = nextIndex is int idx && idx >= 0 && idx < Queue.Count
                ? Queue[idx].Model?.TrackUniqueHash
                : null;
            _activeMixTechnique = string.IsNullOrWhiteSpace(presetName) ? "Auto" : presetName;
        }

        private async Task RecordCompletedMixPlayAsync()
        {
            var outHash = _activeMixOutgoingHash;
            var inHash = _activeMixIncomingHash;
            var technique = _activeMixTechnique;
            _activeMixOutgoingHash = null;
            _activeMixIncomingHash = null;
            _activeMixTechnique = null;

            if (_transitionPlayLog is null || string.IsNullOrWhiteSpace(outHash) || string.IsNullOrWhiteSpace(inHash))
                return;

            var playedAt = DateTime.UtcNow;
            var playId = await _transitionPlayLog.RecordMixPlayAsync(outHash, inHash, technique, wasSkipped: false);
            if (playId is Guid id)
            {
                _lastLoggedTransitionPlayId = id;
                _lastLoggedTransitionPlayedAtUtc = playedAt;
            }
        }

        private void NotifyManualSkipAfterMix()
        {
            if (_transitionPlayLog is null || _lastLoggedTransitionPlayId is not Guid playId)
                return;

            var playedAt = _lastLoggedTransitionPlayedAtUtc;
            _lastLoggedTransitionPlayId = null;
            _ = _transitionPlayLog.MarkSkippedIfWithinWindowAsync(playId, playedAt, DateTime.UtcNow);
        }

        private async Task AttachSavedTransitionAsync(string preloadedPath, PlaylistTrackViewModel? outgoing, PlaylistTrackViewModel incoming)
        {
            if ((_transitionResolver == null && _transitionRepository == null) || outgoing == null)
            {
                return;
            }

            int version = ++_transitionAttachVersion;
            var decision = await new SLSKDONET.Services.Transitions.PlaybackTransitionDecider(
                    _transitionResolver, _transitionRepository, _transitionPlanService)
                .DecideAsync(ToPairTrack(outgoing), ToPairTrack(incoming),
                    allowEnhanced: _config?.AutoMixAllowDoubleDrop == true);
            var nudge = _mixNudges is null ? null
                : await _mixNudges.GetAsync(outgoing.Model?.TrackUniqueHash, incoming.Model?.TrackUniqueHash);
            // A cue save / transition save while this lookup was in flight starts a newer attach.
            // Never let the older database snapshot overwrite the freshly planned transition.
            if (version != _transitionAttachVersion) return;
            // Previous during this mix goes back to just before the outgoing track's drop.
            _mixOutgoingStructure = (outgoing.Model?.TrackUniqueHash, decision.OutgoingStructure);
            _mixIncomingStructure = (preloadedPath, decision.IncomingStructure);

            if (decision.Path == SLSKDONET.Services.Transitions.PlaybackTransitionPath.Planned && decision.Plan is { } plan)
            {
                Serilog.Log.Information("[Mix] {Out} -> {In}: {Reason} (out {Src:0.0}s, in {Tgt:0.0}s)",
                    outgoing.Title, incoming.Title, plan.Reason, decision.SourceTriggerSeconds, decision.TargetTriggerSeconds);
            }

            // Queued after its mix point had passed: the playing track plays to its end instead of jumping into the mix.
            bool tooLate = ReferenceEquals(incoming, _queuedDuringPlayback) && !_playerService.IsCrossfading
                && MixStartPassed(_playerService.Position, _playerService.Length, decision.SourceTriggerSeconds);
            if (tooLate)
                Serilog.Log.Information("[Mix] {In} was queued after the mix point of {Out}; it follows without the planned mix", incoming.Title, outgoing.Title);

            // Guard against a race: by the time this DB round-trip resolves, playback may already
            // have moved past this pair (e.g. the user skipped ahead) — don't paint stale
            // "up next via <preset>" visibility for a pair that's no longer relevant. Set directly
            // (not inside the Dispatcher.Post below) so this class' own reflection-based unit
            // tests can await it deterministically, matching UpdateQueueTransitionBadgesAsync's
            // equivalent choice just above.
            if (_preloadedQueueIndex is int stillPreloadedIndex && Queue.ElementAtOrDefault(stillPreloadedIndex)?.Model?.ResolvedFilePath == preloadedPath)
            {
                UpcomingTransitionPresetName = tooLate ? null : decision.PresetName;
            }

            if (IsMixSessionActive && !tooLate)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    // Before the mix is armed: a mix whose start has already passed begins at once, out of line.
                    GoBackBeforeMixAfterResume(decision.SourceTriggerSeconds, decision.Plan?.DurationSeconds ?? 0);
                    _playerService.SetPendingTransitionForNext(
                        preloadedPath, decision.Model, decision.IncomingBpm, decision.SourceTriggerSeconds, decision.TargetTriggerSeconds,
                        decision.PresetName, decision.OutgoingBpm, decision.Enhanced);
                    _playerService.SetMixNudge(preloadedPath, nudge);
                    _ = PushSyncGridsAsync();
                });
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _playerService.SetPendingTransitionForNext(preloadedPath, null, null, null, null, null, null, null);
                    _ = PushSyncGridsAsync();
                });
            }
        }

        private void SyncPreloadedTransitionForMixMode()
        {
            if (_playerService == null || _preloadedQueueIndex is not int idx || idx < 0 || idx >= Queue.Count)
                return;

            var path = Queue[idx].Model?.ResolvedFilePath;
            if (string.IsNullOrEmpty(path))
                return;

            if (IsMixSessionActive)
            {
                _ = AttachSavedTransitionAsync(path, CurrentTrack, Queue[idx]);
            }
            else
            {
                _playerService.SetPendingTransitionForNext(path, null, null, null, null, null, null);
                _ = PushSyncGridsAsync();
            }
        }

        /// <summary>
        /// Cue Forge is taking the shared player for a solo audition. A paused mix bus is not enough:
        /// the preloaded/scheduled incoming deck and the mix-bus automation must be disarmed first,
        /// otherwise seeking the outgoing track and pressing Play can start both tracks again.
        /// </summary>
        internal void SuspendMixForCueEditing()
        {
            if (_playerService == null) return;
            // Interrupted, not completed: a mix cut short here must not be logged as played.
            _activeMixOutgoingHash = _activeMixIncomingHash = _activeMixTechnique = null;
            _playerService.CancelPreload();
            // The engine's Pause() is a toggle. Calling it on a paused player started playback on every click.
            if (_playerService.IsPlaying) _playerService.Pause();
            IsPlaying = AuditionIsPlaying = false;
            _preloadedQueueIndex = null;
            UpcomingTransitionPresetName = null;
            RefreshTransportCanExecute();
        }

        private static SLSKDONET.Services.Transitions.PlaybackPairTrack ToPairTrack(PlaylistTrackViewModel track) => new(
            track.Id,
            track.Model?.PlaylistId ?? Guid.Empty,
            track.Model?.TrackUniqueHash,
            track.CamelotDisplay,
            track.Energy,
            track.Model?.BPM is > 0 ? track.Model.BPM : null);

        private bool _queueTransitionBadgesScheduled;

        /// <summary>
        /// Debounces bursts of Queue mutations (bulk-loading a playlist adds one track at a time)
        /// into a single badge recompute per burst, mirroring TrackListViewModel's
        /// ScheduleUpdateMixTransitionBadges for the Library track list's own badges.
        /// </summary>
        private void ScheduleUpdateQueueTransitionBadges()
        {
            if (_queueTransitionBadgesScheduled) return;
            _queueTransitionBadgesScheduled = true;
            Dispatcher.UIThread.Post(() =>
            {
                _queueTransitionBadgesScheduled = false;
                _ = UpdateQueueTransitionBadgesAsync();
            }, DispatcherPriority.Background);
        }

        /// <summary>
        /// Resolves and sets ShowMixTransitionBadge/TransitionPresetLabel/TransitionTier on
        /// every consecutive pair in the live playback Queue — the same properties
        /// TrackListViewModel.UpdateMixTransitionBadgesAsync computes for the Library track list,
        /// but nothing populated them for the player's own Queue instances (a separate set of
        /// PlaylistTrackViewModel objects), so the Up Next strip and queue panel never showed
        /// which preset would actually drive each upcoming hop. Always shown here (not gated by
        /// a "Mix mode" toggle — the Library page's toggle is a track-list display preference,
        /// not a gate on whether saved transitions apply during real playback).
        /// </summary>
        private async Task UpdateQueueTransitionBadgesAsync()
        {
            if ((_transitionRepository == null && _transitionResolver == null) || Queue.Count == 0)
            {
                CurrentTransitionLabel = string.Empty;
                IsCurrentTransitionFromEarlierMix = false;
                return;
            }

            var playlistId = Queue[0].Model?.PlaylistId ?? Guid.Empty;
            var saved = _transitionResolver == null && _transitionRepository != null && playlistId != Guid.Empty
                ? (await _transitionRepository.GetTransitionsForPlaylistAsync(playlistId))
                    .ToDictionary(t => (t.OutgoingPlaylistTrackId, t.IncomingPlaylistTrackId))
                : new Dictionary<(Guid, Guid), Models.Timeline.PlaylistTrackTransition>();

            for (int i = 0; i < Queue.Count; i++)
            {
                var current = Queue[i];
                if (i == Queue.Count - 1)
                {
                    current.ShowMixTransitionBadge = false;
                    current.NextPlaylistTrackId = null;
                    current.IsTransitionFromEarlierMix = false;
                    current.TransitionEarlierMixSourceName = null;
                    continue;
                }

                var next = Queue[i + 1];
                current.ShowMixTransitionBadge = true;
                current.NextPlaylistTrackId = next.Id;

                var score = Services.Playlist.TrackPairCompatibilityScorer.Score(
                    current.CamelotDisplay, next.CamelotDisplay, current.Energy, next.Energy);
                current.TransitionTier = Services.Playlist.TrackPairCompatibilityScorer.CompatibilityTier(score.CombinedScore);

                if (_transitionResolver != null)
                {
                    var resolved = await _transitionResolver.ResolveAsync(
                        Data.Entities.TransitionScopeKind.Playlist,
                        current.Model?.PlaylistId ?? playlistId,
                        current.Id,
                        next.Id,
                        current.Model?.TrackUniqueHash,
                        next.Model?.TrackUniqueHash,
                        score.CombinedScore,
                        storeOverride: _transitionRepository);

                    var label = Services.Transitions.TransitionLabelFormatter.Format(
                        resolved,
                        current.Model?.BPM,
                        next.Model?.BPM);

                    current.TransitionPresetLabel = label.Text;
                    current.IsTransitionFromEarlierMix = label.IsFromEarlierMix;
                    current.TransitionEarlierMixSourceName = label.EarlierMixSourceName;
                }
                else if (saved.TryGetValue((current.Id, next.Id), out var savedTransition))
                {
                    var resolved = new Services.Transitions.ResolvedTransition(
                        Services.Transitions.ResolvedTransitionSource.Container,
                        Data.Entities.TransitionEntity.MapLegacyTechnique(savedTransition.PresetName, savedTransition.Type.ToString()),
                        savedTransition,
                        null,
                        false,
                        null,
                        null,
                        null);
                    var label = Services.Transitions.TransitionLabelFormatter.Format(resolved, current.Model?.BPM, next.Model?.BPM);
                    current.TransitionPresetLabel = label.Text;
                    current.IsTransitionFromEarlierMix = false;
                    current.TransitionEarlierMixSourceName = null;
                }
                else
                {
                    var resolved = new Services.Transitions.ResolvedTransition(
                        Services.Transitions.ResolvedTransitionSource.Auto,
                        "Auto",
                        null,
                        null,
                        false,
                        null,
                        null,
                        null);
                    var label = Services.Transitions.TransitionLabelFormatter.Format(resolved, current.Model?.BPM, next.Model?.BPM);
                    current.TransitionPresetLabel = label.Text;
                    current.IsTransitionFromEarlierMix = false;
                    current.TransitionEarlierMixSourceName = null;
                }
            }

            SyncCurrentTransitionLabel();
        }

        private void SyncCurrentTransitionLabel()
        {
            if (CurrentTrack is { ShowMixTransitionBadge: true } active)
            {
                CurrentTransitionLabel = active.TransitionPresetLabel;
                IsCurrentTransitionFromEarlierMix = active.IsTransitionFromEarlierMix;
            }
            else
            {
                CurrentTransitionLabel = string.Empty;
                IsCurrentTransitionFromEarlierMix = false;
            }
        }

        /// <summary>
        /// One-click "Use Auto instead" on a "From your earlier mix" pair (Epic #517 / #530):
        /// saves a container-scoped Auto override (<c>UseAsPairDefault = false</c>) so this
        /// playlist uses Auto without deleting or altering the earlier mix's shared row.
        /// </summary>
        private async Task UseAutoForPairAsync(PlaylistTrackViewModel? outgoing)
        {
            if (_transitionRepository == null || outgoing == null) return;

            int idx = Queue.IndexOf(outgoing);
            if (idx < 0 || idx + 1 >= Queue.Count) return;

            var incoming = Queue[idx + 1];
            var playlistId = outgoing.Model?.PlaylistId ?? Guid.Empty;
            if (playlistId == Guid.Empty) return;

            var autoOverride = new Models.Timeline.PlaylistTrackTransition
            {
                PlaylistId = playlistId,
                OutgoingPlaylistTrackId = outgoing.Id,
                IncomingPlaylistTrackId = incoming.Id,
                PresetName = "Auto",
                Type = Models.Timeline.TransitionType.Crossfade,
                UseAsPairDefault = false,
            };

            await _transitionRepository.UpsertTransitionAsync(autoOverride);
            await UpdateQueueTransitionBadgesAsync();
        }

        /// <summary>
        /// Determines the next queue index so it can be preloaded and mixed into, in the same order
        /// PlayNextTrack decides it. Safe to call speculatively: shuffle history is only written when
        /// a track actually starts (ConsumeShufflePick).
        /// </summary>
        private int? PeekNextIndex()
        {
            if (!Queue.Any()) return null;
            if (RepeatMode == RepeatMode.One) return CurrentQueueIndex;

            // Flow plans the order while it is active, so the deck preloaded for the crossfade is the
            // track Flow actually picked — not merely "whatever came next in the queue".
            if (PeekFlowNextIndex() is int flowIndex) return flowIndex;

            if (IsShuffling) return PeekShuffleIndex();

            return NextPlayableIndex(CurrentQueueIndex + 1, wrap: RepeatMode == RepeatMode.All);
        }

        /// <summary>The shuffled track drawn to play next (kept by reference: the queue can be edited).</summary>
        private PlaylistTrackViewModel? _shuffleUpNext;

        /// <summary>
        /// The track shuffle plays next, drawn once and then kept until it starts, so it can be
        /// preloaded and Auto-Mix can plan the transition into it. Shuffle used to decide only at
        /// the moment of advancing, so nothing was preloaded and every shuffled track change was a
        /// cold cut with no mix. Avoids the current track and, when it can, recently played ones.
        /// </summary>
        private int? PeekShuffleIndex()
        {
            if (_shuffleUpNext is { } kept)
            {
                int keptIndex = Queue.IndexOf(kept);
                if (keptIndex >= 0 && keptIndex != CurrentQueueIndex && IsPlayableQueueItem(keptIndex))
                    return keptIndex;
            }

            var candidates = Enumerable.Range(0, Queue.Count)
                .Where(i => i != CurrentQueueIndex && IsPlayableQueueItem(i))
                .ToList();
            if (candidates.Count == 0)
            {
                _shuffleUpNext = null;
                return null;
            }

            var notRecent = candidates.Where(i => !_shuffleHistory.Contains(Queue[i])).ToList();
            var pool = notRecent.Count > 0 ? notRecent : candidates;
            int pick = pool[Random.Shared.Next(pool.Count)];
            _shuffleUpNext = Queue[pick];
            return pick;
        }

        /// <summary>A track started: while shuffling, remember it (last 10) and draw a fresh next pick.</summary>
        private void ConsumeShufflePick(int startedIndex)
        {
            _shuffleUpNext = null;
            if (!IsShuffling) return;
            if (startedIndex < 0 || startedIndex >= Queue.Count) return;
            _shuffleHistory.Add(Queue[startedIndex]);
            if (_shuffleHistory.Count > 10)
                _shuffleHistory.RemoveAt(0);
        }

        /// <summary>
        /// The queue row Flow wants to play next, or null when Flow is off/has no plan/the planned
        /// track is gone from the queue. The hash (not the index) is the contract: the queue can be
        /// edited between planning and playback.
        /// </summary>
        private int? PeekFlowNextIndex()
        {
            if (!IsFlowMode) return null;

            var next = FlowModeState.NextStep;
            if (next is null || string.IsNullOrWhiteSpace(next.Hash)) return null;

            for (int i = 0; i < Queue.Count; i++)
            {
                if (string.Equals(Queue[i].GlobalId, next.Hash, StringComparison.OrdinalIgnoreCase) &&
                    IsPlayableQueueItem(i))
                {
                    return i;
                }
            }

            return null;
        }

        /// <summary>
        /// The engine autonomously advanced to the preloaded track (gapless swap or crossfade
        /// completion). Sync our "now playing" state to match — the audio is already playing,
        /// so this must NOT call PlayTrack()/Play() again.
        /// </summary>
        private void OnTrackAdvanced()
        {
            // The engine has already moved to its preloaded deck. If the preloaded index got lost
            // this used to return without updating anything: audio played the next track while
            // the UI stayed on the old one and nothing more was preloaded — so at that track's end
            // "next" was computed from the stale position and the mix chain broke.
            int? resolved = _preloadedQueueIndex is int preloaded && preloaded >= 0 && preloaded < Queue.Count
                ? preloaded
                : PeekNextIndex();
            if (resolved is not int index)
            {
                Serilog.Log.Warning("[Player] Engine advanced but the next queue track is unknown (current index {Index})", CurrentQueueIndex);
                return;
            }
            if (_preloadedQueueIndex == null)
                Serilog.Log.Warning("[Player] Engine advanced without a recorded preload — assuming queue index {Index}", index);

            var track = Queue[index];
            _preloadedQueueIndex = null;
            SetNowPlayingState(index, track);
            SchedulePreloadNext();
        }

        private bool HasNextTrack()
        {
            if (!Queue.Any()) return false;
            // Flow can pick a track that sits before the current one in the queue, so the plain
            // "is there a row after this one" test does not describe it.
            if (IsFlowMode && PeekFlowNextIndex() is not null) return true;
            if (IsShuffling && Queue.Count > 1) return true;
            if (RepeatMode != RepeatMode.Off) return true;
            return CurrentQueueIndex < Queue.Count - 1;
        }
        
        private bool HasPreviousTrack()
        {
            if (!Queue.Any()) return false;
            if (RepeatMode == RepeatMode.All) return true;
            if (CurrentQueueIndex > 0) return true;
            return CurrentTrack != null && Position > 0.05f;
        }
        
        private void ToggleShuffle()
        {
            IsShuffling = !IsShuffling;
            if (!IsShuffling)
            {
                _shuffleHistory.Clear();
                _shuffleUpNext = null;
                return;
            }

            // Shuffle and Flow both decide the play order; the one the user just switched on wins.
            // Leaving both on would make Flow look broken (its picks silently ignored) — so turning
            // shuffle on stands Flow down and the Flow chip visibly goes off.
            if (IsFlowMode)
            {
                if (_flowModeService is not null)
                {
                    _flowModeService.Deactivate();
                    SyncFlowState(_flowModeService.State);
                }
                else
                {
                    IsFlowMode = false;
                }
            }
        }
        
        private void ToggleRepeat()
        {
            RepeatMode = RepeatMode switch
            {
                RepeatMode.Off => RepeatMode.All,
                RepeatMode.All => RepeatMode.One,
                RepeatMode.One => RepeatMode.Off,
                _ => RepeatMode.Off
            };
        }

    }
}

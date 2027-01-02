using System;
using System.Threading.Tasks;
using SLSKDONET.Services.Audio;

namespace SLSKDONET.ViewModels
{
    /// <summary>Counts a play once a queued track has really been listened to (<see cref="ListenTracker"/>).</summary>
    public partial class PlayerViewModel
    {
        private ListenTracker? _listenTracker;

        private void StartListening(PlaylistTrackViewModel track)
        {
            var tracker = _listenTracker ??= new ListenTracker();
            // Coming back from Cue Forge continues the same play instead of starting a second one.
            if (_resuming && tracker.TrackHash == track.GlobalId) return;
            tracker.Start(track.GlobalId);
        }

        private void OnPlaybackTimeForPlayCount(long positionMs)
        {
            if (CurrentTrack is not { } track || !IsPlaying || HasResumePoint) return;
            // Cue Forge and drag-and-drop load other files into the same player.
            if (!string.Equals(_currentFilePath, track.Model?.ResolvedFilePath, StringComparison.OrdinalIgnoreCase)) return;

            // A queue restored at startup has a current track that never went through SetNowPlayingState.
            if (_listenTracker?.TrackHash != track.GlobalId) StartListening(track);
            if (_listenTracker!.Advance(positionMs, LengthMs)) _ = RecordPlayAsync(track);
        }

        private async Task RecordPlayAsync(PlaylistTrackViewModel track)
        {
            try
            {
                var playedAt = DateTime.UtcNow;
                var hash = track.GlobalId;
                // Task.Run: SQLite's async calls block their caller, and this runs on the UI thread during playback.
                var plays = await Task.Run(() => _databaseService.RecordPlayAsync(hash, playedAt));
                if (plays is not { } count) return;
                track.ApplyPlay(count, playedAt);
                _eventBus.Publish(new SLSKDONET.Models.TrackPlayedEvent(hash, count, playedAt));
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[Player] Could not count the play of {Title}", track.Title);
            }
        }
    }
}

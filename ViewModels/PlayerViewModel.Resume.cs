using System;
using System.Linq;
using System.Windows.Input;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels
{
    /// <summary>Where playback was when an editor (Cue Forge) interrupted it.</summary>
    public sealed record PlaybackResumePoint(
        string FilePath, string Title, string Artist, double Fraction, bool WasPlaying, string? QueueTrackHash);

    /// <summary>
    /// "Resume playlist": when Cue Forge takes the shared player over to audition cues (of the playing
    /// track, the next one or any other), the player remembers where the playlist was. The top bar then
    /// offers one click back to it — through the queue, so the following transition is prepared again
    /// with the cues and mix-in/out points just edited. The first interruption wins: auditioning
    /// several cues never moves the return point.
    /// </summary>
    public partial class PlayerViewModel
    {
        private PlaybackResumePoint? _resumePoint;
        private bool _resuming;
        /// <summary>Where a resume just put the track, until its next mix is planned.</summary>
        private double? _resumedAtFraction;
        private ICommand? _resumeInterruptedCommand;

        public bool HasResumePoint => _resumePoint != null;

        /// <summary>"Valhalla · 2:14" — what the resume button goes back to.</summary>
        public string ResumeLabel
        {
            get
            {
                if (_resumePoint is not { } r) return "";
                double seconds = r.Fraction * Math.Max(0, LengthMs) / 1000.0;
                string at = (IsAuditioning || string.Equals(r.FilePath, LoadedFilePath, StringComparison.OrdinalIgnoreCase)) && LengthMs > 0
                    ? " · " + SLSKDONET.Utils.NumFormat.Duration(seconds)
                    : "";
                return r.Title + at;
            }
        }

        public ICommand ResumeInterruptedCommand => _resumeInterruptedCommand ??= new RelayCommand(ResumeInterrupted);

        /// <summary>
        /// Records where playback is, before an editor takes the player over. Ignored when a point is
        /// already recorded (the first interruption wins) or when nothing is loaded.
        /// </summary>
        public void MarkInterrupted()
        {
            if (_resumePoint != null || _resuming) return;
            var path = LoadedFilePath;
            if (string.IsNullOrEmpty(path)) return;
            // Only worth offering when something was playing, or a playlist is lined up.
            if (!IsPlaying && CurrentTrack == null) return;
            // Interrupted during a mix: come back before it, so it plays again from its start, lined up.
            double fraction = IsCrossfading && LengthMs > 0
                ? Math.Clamp(SecondsBeforeCurrentMix() * 1000.0 / LengthMs, 0, 1)
                : Position;
            _resumePoint = new PlaybackResumePoint(path, TrackTitle, TrackArtist, fraction, IsPlaying, CurrentTrack?.GlobalId);
            RaiseResumeChanged();
        }

        public void ClearResumePoint()
        {
            if (_resumePoint == null) return;
            _resumePoint = null;
            RaiseResumeChanged();
        }

        /// <summary>The editor that interrupted playback is done (it hands the player back).</summary>
        public void ResumeInterrupted(bool play) => Resume(_resumePoint ?? _auditionReturn, play);

        /// <summary>The Resume button: always plays, also when the playlist was paused when it was interrupted.</summary>
        private void ResumeInterrupted() => Resume((_resumePoint ?? _auditionReturn) is { } r ? r with { WasPlaying = true } : null, play: true);

        /// <summary>
        /// An edit can move the mix-out point to before the spot playback was resumed from. The mix would then start
        /// at once, somewhere in its middle, so go back far enough to play it from its start.
        /// </summary>
        private void GoBackBeforeMixAfterResume(double? mixStartSeconds, double mixDurationSeconds)
        {
            if (_resumedAtFraction is not { } fraction) return;
            _resumedAtFraction = null;
            double length = _playerService.Length / 1000.0;
            if (length <= 0 || mixStartSeconds is not { } start || fraction * length < start - 0.05) return;
            Seek((float)Math.Clamp(SecondsBeforeMix(start, mixDurationSeconds) / length, 0, 1));
        }

        private void Resume(PlaybackResumePoint? r, bool play)
        {
            if (r == null)
            {
                // Nothing was loaded before Cue Forge: leave the engine empty again.
                if (!IsAuditioning) return;
                _playerService.Stop();
                EndAudition();
                return;
            }
            _resumePoint = null;
            _resuming = true;
            try
            {
                // Back through the queue when the interrupted track is a playlist track: playing it
                // by index prepares the next transition again, now from the edited cues/mix points.
                int index = r.QueueTrackHash is { Length: > 0 } hash
                    ? Queue.ToList().FindIndex(t => string.Equals(t.GlobalId, hash, StringComparison.OrdinalIgnoreCase))
                    : -1;
                bool startPlaying = play && r.WasPlaying;
                _resumedAtFraction = index >= 0 ? Math.Clamp(r.Fraction, 0, 1) : null;
                if (index >= 0 && string.Equals(Queue[index].Model?.ResolvedFilePath, r.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    PlayTrackAtIndex(index);                       // starts playing and re-arms the next transition
                    Seek((float)Math.Clamp(r.Fraction, 0, 1));
                    if (!startPlaying && IsPlaying) { _playerService.Pause(); IsPlaying = false; }
                }
                else
                {
                    LoadTrackPaused(r.FilePath, r.Title, r.Artist);
                    Seek((float)Math.Clamp(r.Fraction, 0, 1));
                    if (startPlaying) { _playerService.Pause(); IsPlaying = true; } // the toggle starts a loaded deck once the seek has landed
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[Player] Resuming the interrupted playlist failed");
                HasPlaybackError = true;
                PlaybackError = "Couldn't resume the playlist where it was interrupted.";
            }
            finally
            {
                _resuming = false;
                RaiseResumeChanged();
            }
        }

        private void RaiseResumeChanged()
        {
            OnPropertyChanged(nameof(HasResumePoint));
            OnPropertyChanged(nameof(ResumeLabel));
        }
    }
}

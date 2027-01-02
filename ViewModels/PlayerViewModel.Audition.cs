using System;

namespace SLSKDONET.ViewModels
{
    /// <summary>
    /// Cue Forge has taken the player over. There is one audio engine (an ASIO or exclusive output allows
    /// only one stream), so while an editor listens to its own track the player keeps showing the playlist's
    /// track, paused where it was, and what the engine plays is reported here instead. Pressing play on the
    /// player ends it and goes on from there; so does any other playback started in the player.
    /// </summary>
    public partial class PlayerViewModel
    {
        /// <summary>What the engine held before, also when that isn't worth a Resume button.</summary>
        private PlaybackResumePoint? _auditionReturn;

        private bool _isAuditioning;
        /// <summary>The engine belongs to Cue Forge; the player is paused.</summary>
        public bool IsAuditioning { get => _isAuditioning; private set => SetProperty(ref _isAuditioning, value); }

        private bool _auditionIsPlaying;
        public bool AuditionIsPlaying
        {
            get => _auditionIsPlaying;
            private set { if (SetProperty(ref _auditionIsPlaying, value)) _analysisQueueService?.SetStealthMode(value || IsPlaying); }
        }

        private float _auditionPosition;
        /// <summary>0.0-1.0 of the file Cue Forge listens to.</summary>
        public float AuditionPosition { get => _auditionPosition; private set => SetProperty(ref _auditionPosition, value); }

        private long _auditionLengthMs;
        public long AuditionLengthMs { get => _auditionLengthMs; private set => SetProperty(ref _auditionLengthMs, value); }

        /// <summary>Takes the player over: it pauses on its own track and position. The sound itself is
        /// left to the caller. Nothing happens when it is taken over already.</summary>
        public void BeginAudition()
        {
            if (IsAuditioning || _resuming) return;
            MarkInterrupted();
            _auditionReturn = _resumePoint ?? (LoadedFilePath is { Length: > 0 } path
                ? new PlaybackResumePoint(path, TrackTitle, TrackArtist, Position, IsPlaying, CurrentTrack?.GlobalId)
                : null);
            AuditionLengthMs = LengthMs;
            AuditionPosition = Position;
            AuditionIsPlaying = _playerService.IsPlaying;
            IsAuditioning = true;
            IsPlaying = false;
            VuLeft = VuRight = 0;
            ClearActiveCrossfadeUiState();
            if (_auditionReturn is { } back) ShowPausedAt(back.Fraction); // before a mix it was in the middle of
        }

        public void LoadForAudition(string filePath, string title)
        {
            BeginAudition();
            AuditionIsPlaying = false;
            try
            {
                _playerService.LoadWithoutPlaying(filePath);
                AuditionPosition = 0;
                AuditionLengthMs = _playerService.Length;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[Player] Could not open {File} for Cue Forge", filePath);
                ReportUnplayable(new[] { new UnplayableTrack(title, Missing: !System.IO.File.Exists(filePath)) }, playing: false);
            }
        }

        public void PlayAudition()
        {
            _libraryPreviewPlayer?.StopPreview();
            _transitionPreviewPlayer?.StopPreview();
            if (!_playerService.IsPlaying) _playerService.Pause(); // the engine's Pause() is a toggle
            AuditionIsPlaying = _playerService.IsPlaying;
        }

        public void PauseAudition()
        {
            if (_playerService.IsPlaying) _playerService.Pause();
            AuditionIsPlaying = false;
        }

        public void SeekAudition(float position)
        {
            _playerService.Position = position;
            AuditionPosition = position;
        }

        /// <summary>The player has the engine again. The caller loads what it should play.</summary>
        private void EndAudition()
        {
            if (!IsAuditioning) return;
            PauseAudition();
            _auditionReturn = null;
            IsAuditioning = false;
        }

        /// <summary>The player's own waveform was clicked while Cue Forge has the engine: play goes on from there.</summary>
        private void MoveInterruptedPosition(float position)
        {
            if (_resumePoint is { } r) _resumePoint = r with { Fraction = position };
            if (_auditionReturn is { } a) _auditionReturn = a with { Fraction = position };
            ShowPausedAt(position);
            RaiseResumeChanged();
        }

        private void ShowPausedAt(double fraction)
        {
            Position = (float)Math.Clamp(fraction, 0, 1);
            if (LengthMs > 0) CurrentTimeStr = SLSKDONET.Utils.NumFormat.DurationMs((long)(Position * LengthMs));
        }
    }
}

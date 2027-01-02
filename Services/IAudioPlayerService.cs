using System;

namespace SLSKDONET.Services
{
    public interface IAudioPlayerService : IDisposable
    {
        /// <summary>The file the audio engine actually has open (its current deck), or null when nothing is
        /// loaded — unlike the player's queue track, which is restored at startup before any file is opened.</summary>
        string? LoadedFilePath => null;

        bool IsPlaying { get; }
        bool IsInitialized { get; } // Check if LibVLC native libraries loaded successfully
        long Length { get; } // Duration in ms
        double Duration { get; } // Duration in seconds
        long Time { get; }   // Current time in ms
        float Position { get; set; } // 0.0 to 1.0

        /// <summary>Position (0.0 to 1.0) of the track mixing in while a crossfade runs, or 0 when
        /// nothing is mixing in. The current deck stays the outgoing track until the mix ends.</summary>
        float IncomingPosition { get; }
        int Volume { get; set; }     // 0 to 100
        bool IsVisualizerActive { get; } // Phase 2: High-Performance rendering coordination

        /// <summary>Call from a visualizer control's OnAttachedToVisualTree. Reference-counted —
        /// safe to call from multiple simultaneously-visible visualizer instances.</summary>
        void NotifyVisualizerAttached();

        /// <summary>Call from a visualizer control's OnDetachedFromVisualTree (must pair 1:1 with
        /// a prior NotifyVisualizerAttached call).</summary>
        void NotifyVisualizerDetached();

        event EventHandler<long> TimeChanged;
        event EventHandler<float> PositionChanged;
        event EventHandler<long> LengthChanged;
        event EventHandler<AudioLevelsEventArgs> AudioLevelsChanged;
        event EventHandler<float[]> SpectrumChanged;
        /// <summary>Mono time-domain sample block for waveform/oscilloscope visuals.</summary>
        event EventHandler<float[]> WaveformChanged;

        /// <summary>Moves playback onto the output device currently selected in Settings, without stopping.</summary>
        void ApplyOutputSettings();

        /// <summary>Playback delay of the output in use (Bluetooth), in seconds. <see cref="TimeChanged"/>,
        /// <see cref="PositionChanged"/> and <see cref="IncomingPosition"/> already trail the decoder by
        /// it, so they show what is heard; <see cref="Time"/> and <see cref="Position"/> stay the
        /// decoder's (where playback continues from).</summary>
        double OutputDelaySeconds => 0;

        /// <summary>Seconds a loop has added so far to the time the playing track has been on: the shown position
        /// goes round with the loop, position plus this runs on. 0 without a loop.</summary>
        double LoopedSeconds => 0;

        /// <summary>Re-reads the delay saved for the configured output device.</summary>
        void RefreshOutputDelay() { }

        /// <summary>Where the scheduled mix starts in the current track (seconds); null when none.</summary>
        double? ScheduledMixStartSeconds => null;

        /// <summary>How long the scheduled mix lasts (seconds); null when none.</summary>
        double? ScheduledMixDurationSeconds => null;

        /// <summary>The mix that is armed or playing, as the engine will really play it; null when none.</summary>
        SLSKDONET.Services.Audio.LiveMixPlan? LiveMix => null;

        /// <summary>Moves the incoming track of <see cref="LiveMix"/> against the outgoing one: above 0 its beats come
        /// sooner. While the mix plays it runs a little faster or slower until it is there. False when there is no mix
        /// to correct, or it can't go further.</summary>
        bool NudgeMix(double milliseconds) => false;

        /// <summary>A correction made earlier for the preloaded track, used when the mix still lines up the same way.</summary>
        void SetMixNudge(string nextFilePath, SLSKDONET.Services.Audio.MixNudge? nudge) { }

        /// <summary>Raised when <see cref="LiveMix"/> may have changed; read it again. From any thread.</summary>
        event EventHandler? LiveMixChanged { add { } remove { } }

        /// <summary>Undoes a mix that is playing: the current track plays on from
        /// <paramref name="outgoingSeconds"/> and the mix is scheduled again. False when none is playing.</summary>
        bool AbortMix(double outgoingSeconds) => false;

        /// <summary>Enables/disables the Cue Forge metronome click, scheduled from the beat grid (issue #222).</summary>
        void SetMetronome(System.Collections.Generic.IReadOnlyList<double>? beatTimes, double downbeatSeconds, bool enabled);

        event EventHandler EndReached;
        event EventHandler PausableChanged;

        /// <summary>Fired when the engine autonomously advances to a preloaded track (gapless
        /// swap or crossfade completion) rather than the caller explicitly starting playback.</summary>
        event EventHandler TrackAdvanced;

        double Pitch { get; set; }

        /// <summary>When enabled, a preloaded next track fades in while the current one fades
        /// out over <see cref="CrossfadeSeconds"/> instead of a hard gapless cut.</summary>
        bool CrossfadeEnabled { get; set; }

        /// <summary>Length of the crossfade overlap, in seconds.</summary>
        double CrossfadeSeconds { get; set; }

        /// <summary>True while an active crossfade (a saved Mix transition or the legacy fixed
        /// overlap) is in progress — previously computed internally with no external visibility
        /// at all, so no UI could show "mixing now" during real queue playback.</summary>
        bool IsCrossfading { get; }

        /// <summary>0.0-1.0 progress through the active crossfade; 0 when none is active.</summary>
        double CrossfadeProgress { get; }

        /// <summary>Raised once when a crossfade begins.</summary>
        event EventHandler<CrossfadeStartedEventArgs>? CrossfadeStarted;

        /// <summary>Raised on every engine tick while a crossfade is in progress.</summary>
        event EventHandler<double>? CrossfadeProgressChanged;

        /// <summary>Raised once when the active crossfade finishes.</summary>
        event EventHandler? CrossfadeEnded;

        /// <summary>Raised when a deck's configured output (Settings → Playback) could not be
        /// opened and the deck plays on a fallback device instead — e.g. the incoming deck of a
        /// mix on an ASIO driver that only allows one stream. Raised from a non-UI thread.</summary>
        event EventHandler<OutputFallbackEventArgs>? OutputFellBack;

        /// <param name="trackLoudnessLufs">The track's already-analyzed integrated loudness (LUFS), if known — used for loudness-normalized playback when enabled in Settings. Null plays at unadjusted gain.</param>
        /// <param name="fileBpm">The track's analysed BPM, if known — with the mix target tempo on, a
        /// track near the target plays at it.</param>
        void Play(string uri, double? trackLoudnessLufs = null, double? fileBpm = null);
        /// <summary>Opens and initializes the output device without starting playback.</summary>
        void LoadWithoutPlaying(string uri, double? trackLoudnessLufs = null, double? fileBpm = null);

        /// <summary>Speed the current track plays at (1 = its own tempo): changed by the pitch fader,
        /// tempo matching in a mix and the mix target tempo.</summary>
        double CurrentPlaybackSpeed => 1.0;

        /// <summary>Sync: every next track within reach keeps the tempo that is playing, and a mix starts where the
        /// beats of both tracks meet. Off: a track is matched during the mix and then returns to its own tempo.</summary>
        bool SyncEnabled { get => false; set { } }

        /// <summary>The tempo Sync holds, as heard; null while it is off or the playing track's BPM isn't known.</summary>
        double? SyncBpm => null;

        /// <summary>The beat grids of the playing and the preloaded track, for <see cref="SyncEnabled"/>; null when unknown.</summary>
        void SetSyncGrids(string nextFilePath, SLSKDONET.Engine.Transitions.SyncGrid? outgoing, SLSKDONET.Engine.Transitions.SyncGrid? incoming) { }

        /// <summary>Re-applies the mix target tempo setting to what is playing.</summary>
        void ApplyTargetTempo() { }

        /// <summary>Opens and initializes the output device for the next track ahead of time so
        /// the transition when the current track ends is a near-instant swap (gapless) or a
        /// timed overlap (crossfade) instead of a cold file-open that causes an audible gap.</summary>
        /// <param name="presetName">Display name of the Mix preset (e.g. "Wave"), if any — carried
        /// through purely for UI visibility (see <see cref="CrossfadeStartedEventArgs.PresetName"/>),
        /// not used by the DSP itself.</param>
        void PreloadNext(string uri, double? trackLoudnessLufs = null, SLSKDONET.Models.Timeline.TransitionModel? transition = null, double? transitionBpm = null,
            double? sourceTriggerSeconds = null, double? targetTriggerSeconds = null, string? presetName = null);
        /// <param name="outgoingBpm">File BPM of the track being mixed out of; enables tempo matching.</param>
        void SetPendingTransitionForNext(string filePath, SLSKDONET.Models.Timeline.TransitionModel? transition, double? transitionBpm,
            double? sourceTriggerSeconds = null, double? targetTriggerSeconds = null, string? presetName = null, double? outgoingBpm = null,
            SLSKDONET.Engine.Transitions.EnhancedMixPlan? enhanced = null);

        /// <summary>Discards any preloaded next track.</summary>
        void CancelPreload();

        /// <summary>Starts a smooth transition immediately into the already-preloaded next track
        /// (no-op returning false if nothing is preloaded or a transition is already active).</summary>
        bool TriggerMixNow(double? durationSeconds = null) => false;

        void Pause();
        void Stop();

        /// <summary>Configures the 3-band master listening EQ (#694); no-op on mock implementations.</summary>
        void SetListeningEq(bool enabled, float lowDb, float midDb, float highDb) { }
    }

    public class AudioLevelsEventArgs : EventArgs
    {
        public float Left { get; set; }
        public float Right { get; set; }
    }

    /// <summary>Raised once when AudioPlayerService begins an active crossfade.</summary>
    public class CrossfadeStartedEventArgs : EventArgs
    {
        /// <summary>Display name of the Mix preset driving this crossfade (e.g. "Wave"), or null
        /// when no saved transition was attached (the legacy fixed equal-power crossfade).</summary>
        public string? PresetName { get; init; }

        /// <summary>Total length of the crossfade, in seconds.</summary>
        public double DurationSeconds { get; init; }
    }

    /// <summary>A deck's configured output failed to open and it plays on <see cref="Actual"/> instead.</summary>
    public sealed class OutputFallbackEventArgs : EventArgs
    {
        /// <summary>The configured output, e.g. "Asio/Focusrite USB ASIO".</summary>
        public required string Configured { get; init; }

        /// <summary>The output the deck actually opened, e.g. "System default output".</summary>
        public required string Actual { get; init; }

        /// <summary>True when the configured mode was ASIO (one stream per driver, so a mix's
        /// second deck can't share it).</summary>
        public bool ConfiguredIsAsio { get; init; }

        /// <summary>Why the configured output failed.</summary>
        public Exception? Reason { get; init; }
    }
}

using System;
using System.Reactive;
using ReactiveUI;
using SLSKDONET.Models.Entertainment;

namespace SLSKDONET.ViewModels
{
    /// <summary>When the full-screen player changes its visual by itself (#846).</summary>
    public enum VisualAutoChange
    {
        Off,
        EveryTrack,
        Every16Bars,
        Every32Bars,
    }

    public partial class PlayerViewModel
    {
        /// <summary>Used for the bar options when the track's BPM is unknown.</summary>
        internal static readonly TimeSpan AutoVisualFallbackInterval = TimeSpan.FromSeconds(30);

        private VisualAutoChange _visualAutoChange;
        private double _autoVisualElapsedMs;
        private long _autoVisualLastTimeMs = -1;

        /// <summary>Change the visual by itself: off, on every new track, or every 16 / 32 bars
        /// (every 30 s when the BPM is unknown). Saved in config.ini.</summary>
        public VisualAutoChange VisualAutoChangeMode
        {
            get => _visualAutoChange;
            set
            {
                if (!SetProperty(ref _visualAutoChange, value)) return;
                _autoVisualElapsedMs = 0;
                OnPropertyChanged(nameof(IsVisualAutoChangeOn));
                OnPropertyChanged(nameof(VisualAutoChangeLabel));
                OnPropertyChanged(nameof(IsVisualAutoChangeOff));
                OnPropertyChanged(nameof(IsVisualAutoChangeEveryTrack));
                OnPropertyChanged(nameof(IsVisualAutoChangeEvery16Bars));
                OnPropertyChanged(nameof(IsVisualAutoChangeEvery32Bars));
                PersistPlaybackSettings(c => c.VisualAutoChange = value.ToString());
            }
        }

        public bool IsVisualAutoChangeOn => _visualAutoChange != VisualAutoChange.Off;

        // Check marks for the menu's four choices.
        public bool IsVisualAutoChangeOff => _visualAutoChange == VisualAutoChange.Off;
        public bool IsVisualAutoChangeEveryTrack => _visualAutoChange == VisualAutoChange.EveryTrack;
        public bool IsVisualAutoChangeEvery16Bars => _visualAutoChange == VisualAutoChange.Every16Bars;
        public bool IsVisualAutoChangeEvery32Bars => _visualAutoChange == VisualAutoChange.Every32Bars;

        /// <summary>Tooltip / menu caption for the current choice.</summary>
        public string VisualAutoChangeLabel => _visualAutoChange switch
        {
            VisualAutoChange.EveryTrack => "Change visual: every new track",
            VisualAutoChange.Every16Bars => "Change visual: every 16 bars",
            VisualAutoChange.Every32Bars => "Change visual: every 32 bars",
            _ => "Change visual automatically: off",
        };

        public ReactiveCommand<VisualAutoChange, Unit> SetVisualAutoChangeCommand { get; private set; } = null!;

        private void InitAutoVisuals()
        {
            if (_config != null && Enum.TryParse<VisualAutoChange>(_config.VisualAutoChange, ignoreCase: true, out var saved))
                _visualAutoChange = saved;
            SetVisualAutoChangeCommand = ReactiveCommand.Create<VisualAutoChange>(mode => VisualAutoChangeMode = mode);
        }

        /// <summary>How long one change lasts with the bar options: bars × 4 beats at the track's
        /// BPM, or <see cref="AutoVisualFallbackInterval"/> when the BPM is unknown.</summary>
        internal TimeSpan AutoVisualInterval
        {
            get
            {
                int bars = _visualAutoChange == VisualAutoChange.Every16Bars ? 16 : 32;
                double bpm = CurrentTrack?.BPM ?? 0;
                return bpm is > 30 and < 300
                    ? TimeSpan.FromMinutes(bars * 4 / bpm)
                    : AutoVisualFallbackInterval;
            }
        }

        /// <summary>Playback time from the engine (ms). Counts only real playback while the
        /// full-screen player is open; pauses and seeks don't count.</summary>
        internal void OnPlaybackTimeForAutoVisual(long timeMs)
        {
            long last = _autoVisualLastTimeMs;
            _autoVisualLastTimeMs = timeMs;
            if (_visualAutoChange is VisualAutoChange.Off or VisualAutoChange.EveryTrack) return;
            if (!IsExpandedPlayerOpen || last < 0) return;

            long delta = timeMs - last;
            if (delta <= 0 || delta > 2000) return; // paused, seek, or a new track
            _autoVisualElapsedMs += delta;
            if (_autoVisualElapsedMs < AutoVisualInterval.TotalMilliseconds) return;
            _autoVisualElapsedMs = 0;
            StepAutoVisual();
        }

        /// <summary>A new track started playing.</summary>
        private void OnTrackChangedForAutoVisual()
        {
            _autoVisualElapsedMs = 0;
            _autoVisualLastTimeMs = -1;
            if (_visualAutoChange == VisualAutoChange.EveryTrack && IsExpandedPlayerOpen) StepAutoVisual();
        }

        /// <summary>Next visual: among those that fit the track when "Auto" (energy and mood) is on,
        /// otherwise through every visual.</summary>
        internal void StepAutoVisual()
        {
            if (!IsMetadataDrivenVisuals)
            {
                CurrentVisualizerPreset = VisualizerPresetPicker.Next(VisualizerPresetPicker.Rotation, CurrentVisualizerPreset);
                return;
            }
            var set = VisualizerPresetPicker.Fitting(CurrentTrack?.Energy ?? 0.5, CurrentTrack?.BPM ?? 0, CurrentTrack?.MoodTag);
            // Auto shows the first fitting visual when the chosen one doesn't fit, so step from
            // the one actually on screen.
            var shown = Array.IndexOf(set, CurrentVisualizerPreset) >= 0 ? CurrentVisualizerPreset : set[0];
            CurrentVisualizerPreset = VisualizerPresetPicker.Next(set, shown);
        }
    }
}

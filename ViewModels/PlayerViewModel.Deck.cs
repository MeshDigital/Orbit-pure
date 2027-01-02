using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows.Input;
using SLSKDONET.Models;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels
{
    /// <summary>What the player deck shows around <see cref="LiveMix"/> (UI uplift step U3b).</summary>
    public partial class PlayerViewModel
    {
        /// <summary>The deck opens its mix timeline this many bars before the mix starts.</summary>
        internal const int DeckLeadInBars = 8;

        /// <summary>Bars across the deck's scrolling mix timeline.</summary>
        public double DeckTimelineBars => 24;

        private string? _liveMixName;
        private int _deckStatusKey = int.MinValue;

        private PlaylistTrackViewModel? _deckNextTrack;
        /// <summary>The track the engine has ready to play next.</summary>
        public PlaylistTrackViewModel? DeckNextTrack
        {
            get => _deckNextTrack;
            private set
            {
                if (!SetProperty(ref _deckNextTrack, value)) return;
                OnPropertyChanged(nameof(DeckNextLabel));
                OnPropertyChanged(nameof(CanEditDeckMix));
                OnPropertyChanged(nameof(ShowDeckNext));
                RefreshSync();
                _ = LoadWaveformAsync(value);
            }
        }

        /// <summary>"Next: Solar System · Drop Handover"; without a mix just the track.</summary>
        public string DeckNextLabel => DeckNextTrack is not { } next ? string.Empty
            : ShowUpcomingTransitionLabel ? $"Next: {next.Title} · {UpcomingTransitionPresetName}" : $"Next: {next.Title}";

        private bool _isTrackOpen;
        /// <summary>The player has opened the current track, so there is something to seek. False after startup, when
        /// last session's track is only remembered: the deck is one row until it is played.</summary>
        public bool IsTrackOpen
        {
            get => _isTrackOpen;
            private set { if (SetProperty(ref _isTrackOpen, value)) OnPropertyChanged(nameof(CanPlay)); }
        }

        /// <summary>There is something the play button can start: a track, or a queue to begin.</summary>
        public bool CanPlay => HasCurrentTrack || IsTrackOpen || !IsQueueEmpty;

        private bool _isDeckMixOpen;
        /// <summary>True from <see cref="DeckLeadInBars"/> before a mix until it is done.</summary>
        public bool IsDeckMixOpen { get => _isDeckMixOpen; private set => SetProperty(ref _isDeckMixOpen, value); }

        private bool _isDeckOnIncomingTrack;
        /// <summary>The incoming track has taken over: the deck shows its title and artwork.</summary>
        public bool IsDeckOnIncomingTrack
        {
            get => _isDeckOnIncomingTrack;
            private set
            {
                if (SetProperty(ref _isDeckOnIncomingTrack, value))
                {
                    OnPropertyChanged(nameof(ShowDeckNext));
                    OnPropertyChanged(nameof(ShowDeckCurrent));
                }
            }
        }

        /// <summary>The deck names the current track: there is one, and the mix has not moved on to the next.</summary>
        public bool ShowDeckCurrent => HasCurrentTrack && !IsDeckOnIncomingTrack;

        /// <summary>Once the next track has taken over, it is no longer "next".</summary>
        public bool ShowDeckNext => DeckNextTrack != null && !IsDeckOnIncomingTrack;

        private double _deckIncomingLevel;
        /// <summary>How far the incoming track is faded in (0-1, in steps of 0.05): the strength of its colour on the deck.</summary>
        public double DeckIncomingLevel
        {
            get => _deckIncomingLevel;
            private set => SetProperty(ref _deckIncomingLevel, value);
        }

        private double _deckOutgoingLevel = 1;
        /// <summary>The same for the playing track, fading out.</summary>
        public double DeckOutgoingLevel
        {
            get => _deckOutgoingLevel;
            private set => SetProperty(ref _deckOutgoingLevel, value);
        }

        private string _deckMixTitle = string.Empty;
        /// <summary>"Drop Handover, 16 bars".</summary>
        public string DeckMixTitle { get => _deckMixTitle; private set => SetProperty(ref _deckMixTitle, value); }

        private string _deckMixStatus = string.Empty;
        /// <summary>"bar 5 of 16 · Bass swap in 8 bars · 174.0 BPM".</summary>
        public string DeckMixStatus { get => _deckMixStatus; private set => SetProperty(ref _deckMixStatus, value); }

        private bool _deckLanes;
        /// <summary>Settings: the two waveforms above each other instead of overlapping.</summary>
        public bool DeckLanes { get => _deckLanes; internal set => SetProperty(ref _deckLanes, value); }

        /// <summary>The coming pair belongs to a playlist, so its transition can be opened and saved.</summary>
        public bool CanEditDeckMix => DeckNextTrack != null && DeckPlaylistId != Guid.Empty;

        private Guid DeckPlaylistId => CurrentTrack?.Model?.PlaylistId is { } id && id != Guid.Empty
            ? id : DeckNextTrack?.Model?.PlaylistId ?? Guid.Empty;

        private ICommand? _toggleMiniPlayerCommand;
        /// <summary>To the mini player, and from there back to the full window.</summary>
        public ICommand ToggleMiniPlayerCommand =>
            _toggleMiniPlayerCommand ??= new RelayCommand(() => _eventBus.Publish(new ToggleMiniPlayerEvent()));

        private ICommand? _editDeckMixCommand;
        public ICommand EditDeckMixCommand => _editDeckMixCommand ??= new RelayCommand(ShowMixPanelForCurrentPair);

        private ICommand? _openDeckNextInCueForgeCommand;
        public ICommand OpenDeckNextInCueForgeCommand =>
            _openDeckNextInCueForgeCommand ??= new AsyncRelayCommand(OpenDeckNextInCueForgeAsync);

        private async Task OpenDeckNextInCueForgeAsync()
        {
            if (!CanEditDeckMix || CurrentTrack is not { } current || DeckNextTrack is not { } next || MixTransitionVm is not { } mix) return;
            // The pair first: it is where Cue Forge's Back link returns to.
            await mix.LoadPairAsync(DeckPlaylistId, current.Id, next.Id);
            await mix.OpenTrackInCueForgeAsync(next);
        }

        private void RefreshDeckNextTrack()
        {
            DeckNextTrack = _preloadedQueueIndex is int i && i >= 0 && i < Queue.Count ? Queue[i] : null;
            OnPropertyChanged(nameof(DeckNextLabel));
        }

        /// <summary>Runs on every position tick, so it only makes new text when a bar passes.</summary>
        private void UpdateDeck()
        {
            if (LiveMix is not { } model || LiveMixPositionSeconds is not { } t || t < -DeckLeadInBars * model.BarSeconds)
            {
                IsDeckOnIncomingTrack = false; // the engine reports its new track in the same breath
                IsDeckMixOpen = false;
                (DeckOutgoingLevel, DeckIncomingLevel) = (1, 0);
                _deckStatusKey = int.MinValue;
                DeckMixTitle = DeckMixStatus = string.Empty;
                return;
            }

            if (!IsDeckMixOpen) RefreshDeckNextTrack();
            IsDeckOnIncomingTrack = t >= model.TakeoverSeconds && DeckNextTrack != null;
            DeckOutgoingLevel = Math.Round(model.OutgoingGainAt(t) * 20) / 20;
            DeckIncomingLevel = Math.Round(model.IncomingGainAt(t) * 20) / 20;
            DeckMixTitle = DescribeDeckMix(_liveMixName, model);
            // Quarter bars: every "in N bars" below changes on one of them at the latest.
            int key = (int)Math.Floor(t / model.BarSeconds * 4);
            if (key != _deckStatusKey)
            {
                _deckStatusKey = key;
                DeckMixStatus = DescribeDeckStatus(model, t) + (IsInSync ? " · in sync" : HasSyncProblem ? " · not in sync" : string.Empty);
            }
            IsDeckMixOpen = true;
        }

        internal static string DescribeDeckMix(string? preset, TransitionOverlayModel model)
        {
            var name = string.IsNullOrWhiteSpace(preset) ? "Crossfade" : preset;
            int bars = model.WindowBars;
            return bars < 1
                ? string.Create(CultureInfo.InvariantCulture, $"{name}, {model.WindowSeconds:0.0} s")
                : $"{name}, {Bars(bars)}";
        }

        internal static string DescribeDeckStatus(TransitionOverlayModel model, double seconds)
        {
            var bpm = string.Create(CultureInfo.InvariantCulture, $"{model.ProjectBpm:0.0} BPM");
            if (seconds < 0) return (model.LoopRegion is { } loop && seconds >= loop.Start && seconds < loop.End ? "looping · " : "")
                                    + $"starts in {Bars(BarsUntil(-seconds, model))} · {bpm}";
            int total = Math.Max(1, model.WindowBars);
            int bar = Math.Clamp((int)Math.Floor(seconds / model.BarSeconds + 1e-6) + 1, 1, total);
            foreach (var marker in model.Markers)
                if (marker.Seconds > seconds)
                    return $"bar {bar} of {total} · {Spoken(marker.Label)} in {Bars(BarsUntil(marker.Seconds - seconds, model))} · {bpm}";
            return $"bar {bar} of {total} · {bpm}";
        }

        private static string Spoken(string marker) => marker switch
        {
            "Drop in" => "incoming drop", // "Drop in in 3 bars" reads badly
            "Drop out" => "outgoing drop",
            _ => marker,
        };

        private static int BarsUntil(double seconds, TransitionOverlayModel model) =>
            Math.Max(1, (int)Math.Ceiling(seconds / model.BarSeconds - 1e-6));

        private static string Bars(int count) => count == 1 ? "1 bar" : $"{count} bars";
    }
}

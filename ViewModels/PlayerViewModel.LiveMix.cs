using SLSKDONET.Engine.Transitions;

namespace SLSKDONET.ViewModels
{
    /// <summary>
    /// The mix that is coming up or playing, as both tracks on one timeline (UI uplift step U3a). It is
    /// built from what the audio engine has armed (<see cref="Services.Audio.LiveMixPlan"/>), never from
    /// a second look at the plan, so what a view draws is what is heard.
    /// </summary>
    public partial class PlayerViewModel
    {
        /// <summary>The incoming track's structure from the last mix decision, by the preloaded file.</summary>
        private (string? Path, TrackStructure? Structure) _mixIncomingStructure;

        private TransitionOverlayModel? _liveMix;
        /// <summary>The armed or playing mix; null when the next track follows without one.</summary>
        public TransitionOverlayModel? LiveMix
        {
            get => _liveMix;
            private set => SetProperty(ref _liveMix, value);
        }

        private double? _liveMixPositionSeconds;
        /// <summary>What is heard now on <see cref="LiveMix"/>'s timeline: 0 = the mix starts, negative
        /// = seconds until it does. Null without a mix.</summary>
        public double? LiveMixPositionSeconds
        {
            get => _liveMixPositionSeconds;
            private set => SetProperty(ref _liveMixPositionSeconds, value);
        }

        private void RefreshLiveMix()
        {
            RefreshSync();
            RaiseNudge();
            if (_playerService.LiveMix is not { } mix)
            {
                LiveMix = null;
                LiveMixPositionSeconds = null;
                UpdateDeck();
                return;
            }
            var outgoing = _mixOutgoingStructure.Hash is { } hash && hash == CurrentTrack?.Model?.TrackUniqueHash
                ? _mixOutgoingStructure.Structure : null;
            var incoming = _mixIncomingStructure.Path == mix.IncomingFilePath ? _mixIncomingStructure.Structure : null;
            _liveMixName = mix.PresetName;
            LiveMix = TransitionOverlayModel.FromLiveMix(mix, outgoing, incoming);
            UpdateLiveMixPosition();
        }

        private void UpdateLiveMixPosition()
        {
            if (LiveMix is not { } model)
            {
                LiveMixPositionSeconds = null;
                return;
            }
            // While mixing, the engine's own progress. It is the decoder's, so take off the output delay
            // that Position already has.
            LiveMixPositionSeconds = _playerService.IsCrossfading
                ? _playerService.CrossfadeProgress * model.WindowSeconds - _playerService.OutputDelaySeconds
                : model.OutgoingSharedTime(Position * model.OutgoingDuration, LoopedSeconds);
            UpdateDeck();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Transitions;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels
{
    /// <summary>The nudge buttons: pull the incoming track into line by ear while two tracks mix. What you end up with is
    /// kept for that pair, and used again as long as the mix lines them up the same way.</summary>
    public partial class PlayerViewModel
    {
        private readonly IMixNudgeStore? _mixNudges;
        private Dictionary<(string Outgoing, string Incoming), MixNudge?>? _nudgesToSave;

        /// <summary>There is a mix, playing or coming up, whose incoming track can be moved.</summary>
        public bool CanNudge => _playerService.LiveMix != null;

        public bool HasNudge => _playerService.LiveMix is { } mix && Math.Abs(mix.NudgeMilliseconds) >= 0.01;

        /// <summary>"+20 ms": how far ahead of the plan the incoming track is.</summary>
        public string NudgeText => string.Create(CultureInfo.InvariantCulture,
            $"{_playerService.LiveMix?.NudgeMilliseconds ?? 0:+0;-0;0} ms");

        private ICommand? _nudgeNextBackCommand, _nudgeNextForwardCommand, _resetNudgeCommand;
        public ICommand NudgeNextBackCommand => _nudgeNextBackCommand ??= new RelayCommand(() => Nudge(-MixNudge.StepMilliseconds));
        public ICommand NudgeNextForwardCommand => _nudgeNextForwardCommand ??= new RelayCommand(() => Nudge(MixNudge.StepMilliseconds));
        public ICommand ResetNudgeCommand => _resetNudgeCommand ??= new RelayCommand(() => Nudge(-(_playerService.LiveMix?.NudgeMilliseconds ?? 0)));

        private void Nudge(double milliseconds)
        {
            if (!_playerService.NudgeMix(milliseconds) || _playerService.LiveMix is not { } mix) return;
            RaiseNudge();
            RefreshSync();
            if (_mixNudges == null || CurrentTrack?.Model?.TrackUniqueHash is not { Length: > 0 } outgoing) return;
            var next = Queue.FirstOrDefault(t => t.Model?.ResolvedFilePath == mix.IncomingFilePath && t != CurrentTrack);
            if (next?.Model?.TrackUniqueHash is not { Length: > 0 } incoming) return;
            _ = KeepNudgeAsync((outgoing, incoming), new MixNudge(mix.NudgeMilliseconds, mix.Planned.Outgoing, mix.Planned.Incoming));
        }

        /// <summary>One save at a time, and only the latest value: a held button makes many.</summary>
        private async Task KeepNudgeAsync((string Outgoing, string Incoming) pair, MixNudge nudge)
        {
            if (_nudgesToSave is { } busy) { busy[pair] = nudge; return; }
            _nudgesToSave = new() { [pair] = nudge };
            bool saved = true;
            try
            {
                while (_nudgesToSave.Count > 0)
                {
                    var (key, value) = _nudgesToSave.First();
                    _nudgesToSave.Remove(key);
                    saved &= await _mixNudges!.SaveAsync(key.Outgoing, key.Incoming, value);
                }
            }
            finally { _nudgesToSave = null; }
            if (!saved)
                _notificationService?.Show("Nudge not kept", "It works for this mix, but it couldn't be saved for next time.", NotificationType.Warning);
        }

        private void RaiseNudge()
        {
            OnPropertyChanged(nameof(CanNudge));
            OnPropertyChanged(nameof(HasNudge));
            OnPropertyChanged(nameof(NudgeText));
        }
    }
}

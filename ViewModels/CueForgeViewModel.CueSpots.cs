using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using ReactiveUI;

namespace SLSKDONET.ViewModels;

/// <summary>The good places for a cue on the open track, shown under the waveform and one step apart.</summary>
public sealed partial class CueForgeViewModel
{
    private IReadOnlyList<CueSpot> _cueSpots = Array.Empty<CueSpot>();
    public IReadOnlyList<CueSpot> CueSpots => _cueSpots;

    public bool HasCueSpots => _cueSpots.Count > 0;
    public bool IsCueSpotLaneVisible => ShowCueSpots && HasCueSpots;

    private bool _showCueSpots;
    public bool ShowCueSpots
    {
        get => _showCueSpots;
        set
        {
            if (_showCueSpots == value) return;
            this.RaiseAndSetIfChanged(ref _showCueSpots, value);
            this.RaisePropertyChanged(nameof(IsCueSpotLaneVisible));
            SaveWaveformPreferences();
        }
    }

    public ReactiveCommand<Unit, Unit> PreviousCueSpotCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> NextCueSpotCommand { get; private set; } = null!;

    private void InitializeCueSpots()
    {
        _showCueSpots = _config.WaveformShowCueSpots;
        var hasSpots = this.WhenAnyValue(x => x.HasCueSpots);
        PreviousCueSpotCommand = ReactiveCommand.Create(() => GoToCueSpot(next: false), hasSpots);
        NextCueSpotCommand = ReactiveCommand.Create(() => GoToCueSpot(next: true), hasSpots);
        PhraseSegments.CollectionChanged += (_, _) => RefreshCueSpots();
        Session.WhenAnyValue(s => s.CueRevision).Subscribe(_ => RefreshCueSpots());
    }

    private void RefreshCueSpots()
    {
        var spots = string.IsNullOrEmpty(TrackHash)
            ? Array.Empty<CueSpot>()
            : SLSKDONET.ViewModels.CueSpots.Find(PhraseSegments, Session.Cues, GridBpm, GridOffset, TrackDuration, VariableBeatTimes);
        if (spots.SequenceEqual(_cueSpots)) return;
        _cueSpots = spots;
        this.RaisePropertyChanged(nameof(CueSpots));
        this.RaisePropertyChanged(nameof(HasCueSpots));
        this.RaisePropertyChanged(nameof(IsCueSpotLaneVisible));
    }

    private void GoToCueSpot(bool next)
    {
        double at = CurrentPlayPosition;
        // While it plays, "previous" goes past the spot you only just left, like a CD player's back button.
        double back = IsPlaying ? 1 : 0.1;
        int index = next
            ? _cueSpots.ToList().FindIndex(s => s.Seconds > at + 0.1)
            : _cueSpots.ToList().FindLastIndex(s => s.Seconds < at - back);
        if (index < 0)
        {
            Session.SetStatus(next ? "No more cue spots after the playhead." : "No cue spots before the playhead.");
            return;
        }
        var spot = _cueSpots[index];
        SetPlayhead(spot.Seconds);
        BringIntoView(spot.Seconds);
        string where = $"{spot.Label}, {CueForgeGrid.FormatBarBeat(spot.Seconds, GridBpm, GridOffset).ToLowerInvariant()}";
        Session.SetStatus(spot.HasCue ? $"{where}. There is a cue here." : $"{where}. Press A for a cue here{(spot.IsDrop ? ", or D for a drop" : "")}.");
    }

    /// <summary>Zoomed in, a spot outside the view is scrolled to the middle.</summary>
    private void BringIntoView(double seconds)
    {
        if (TrackDuration <= 0 || WaveformZoom <= 1) return;
        double fraction = seconds / TrackDuration, width = 1 / WaveformZoom;
        if (fraction >= WaveformScroll && fraction <= WaveformScroll + width) return;
        WaveformScroll = CueForgeGrid.ClampScroll(fraction - width / 2, WaveformZoom);
    }
}

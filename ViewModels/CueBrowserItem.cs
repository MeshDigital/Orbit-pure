using System;
using ReactiveUI;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Lightweight entry for the Cue Forge playlist browser.
/// Replaces the heavy PlaylistTrackViewModel — only carries what the browser needs, plus the
/// transition to the next track in the playlist (#911 HC1), which is filled in after the list loads.
/// </summary>
public sealed class CueBrowserItem : ReactiveObject
{
    public string GlobalId { get; init; } = "";
    public string Title    { get; init; } = "";
    public string Artist   { get; init; } = "";

    /// <summary>The playlist row, or null in the library lists (All tracks, Recently added), which
    /// have no order to mix in.</summary>
    public Guid? PlaylistTrackId { get; init; }
    public Guid PlaylistId { get; init; }

    /// <summary>Right-click "Play mix from here": the playlist from this track, mixed. Null in the
    /// library lists, which have no order to mix in (the menu item is then disabled).</summary>
    public System.Windows.Input.ICommand? PlayMixFromHere { get; init; }

    // What playback reads to score a pair (PlayerViewModel.ToPairTrack), so the connector matches it.
    public string? MusicalKey { get; init; }
    public double? Energy { get; init; }
    public double? Bpm { get; init; }

    private CueTransitionConnector? _nextTransition;
    /// <summary>How playback goes from this track to the next one in the playlist; null until
    /// planned, and for the last track.</summary>
    public CueTransitionConnector? NextTransition
    {
        get => _nextTransition;
        set
        {
            if (ReferenceEquals(_nextTransition, value)) return;
            _nextTransition = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasConnector));
        }
    }

    private bool _connectorsShown = true;
    /// <summary>False while the list is filtered: the row below is then not the next track.</summary>
    public bool ConnectorsShown
    {
        get => _connectorsShown;
        set
        {
            if (_connectorsShown == value) return;
            _connectorsShown = value;
            // Rows without a connector do not bind to ConnectorsShown. Changing the filter must
            // not wake every untouched library row through a HasConnector notification.
            if (_nextTransition != null) this.RaisePropertyChanged(nameof(HasConnector));
        }
    }

    public bool HasConnector => NextTransition != null && ConnectorsShown;
}

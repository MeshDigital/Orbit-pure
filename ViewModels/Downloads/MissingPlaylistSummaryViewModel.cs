using System;
using System.Windows.Input;
using ReactiveUI;
using SLSKDONET.Models;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels.Downloads;

/// <summary>
/// One playlist with tracks still missing, shown in the Download Center's
/// "Playlists with missing tracks" panel so downloads can be started from here
/// (previously only reachable via the Library page's per-playlist context menu).
/// </summary>
public sealed class MissingPlaylistSummaryViewModel : ReactiveObject
{
    public MissingPlaylistSummaryViewModel(
        Guid playlistId,
        string title,
        int missingCount,
        int totalCount,
        Func<MissingPlaylistSummaryViewModel, PlaylistPriority, System.Threading.Tasks.Task> onStart)
    {
        PlaylistId = playlistId;
        Title = title;
        MissingCount = missingCount;
        TotalCount = totalCount;

        StartCommand = ReactiveCommand.CreateFromTask(() => onStart(this, PlaylistPriority.Normal));
        StartHighPriorityCommand = ReactiveCommand.CreateFromTask(() => onStart(this, PlaylistPriority.High));
    }

    public Guid PlaylistId { get; }
    public string Title { get; }
    public int MissingCount { get; }
    public int TotalCount { get; }

    public string CountDisplay => $"{CountFormat.N(MissingCount)} of {CountFormat.N(TotalCount)} missing";

    /// <summary>How complete the playlist is, 0–1.</summary>
    public double Completeness => TotalCount <= 0 ? 0 : Math.Clamp(1 - (double)MissingCount / TotalCount, 0, 1);
    public string CompletenessText => NumFormat.Percent(Completeness);

    private bool _isQueued;
    /// <summary>True when this playlist already has tracks in the active download queue.</summary>
    public bool IsQueued
    {
        get => _isQueued;
        set => this.RaiseAndSetIfChanged(ref _isQueued, value);
    }

    private bool _isStarting;
    /// <summary>
    /// True from the instant Start/Priority Start is clicked until QueueTracks actually runs.
    /// Set synchronously before any await in the click handler so the row gives immediate visual
    /// feedback — the handler does two sequential DB round-trips (SetJobPriorityAsync,
    /// LoadPlaylistTracksAsync) before anything else changes, which otherwise reads as the click
    /// not having registered at all.
    /// </summary>
    public bool IsStarting
    {
        get => _isStarting;
        set => this.RaiseAndSetIfChanged(ref _isStarting, value);
    }

    public ICommand StartCommand { get; }
    public ICommand StartHighPriorityCommand { get; }
}

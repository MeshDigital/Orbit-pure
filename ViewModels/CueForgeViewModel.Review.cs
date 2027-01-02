using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Transitions;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels;

/// <summary>"Good, next track" (Cue Forge V2): walks a list until every track's cues are checked. It stops once at
/// what ORBIT isn't sure about; pressing again says it is right.</summary>
public sealed partial class CueForgeViewModel
{
    private ICueCheckStore? _cueChecks;
    private IReadOnlySet<string> _checkedTracks = new HashSet<string>();
    private int _checksVersion;

    /// <summary>What was already pointed out on the open track, so the next press goes past it.</summary>
    private readonly HashSet<string> _pointedOut = new(StringComparer.Ordinal);
    private int _pointedOutVersion = -1;

    public ReactiveCommand<Unit, Unit> GoodNextTrackCommand { get; private set; } = null!;
    public ReactiveCommand<CueBrowserItem, Unit> CheckAgainCommand { get; private set; } = null!;

    /// <summary>The button belongs to the new page; the classic one stays as it was.</summary>
    public bool ShowsReview => _cueChecks != null && Stage?.IsEnabled == true;

    /// <summary>The open track's cues are checked.</summary>
    public bool IsTrackChecked => ShowsReview && TrackHash is { } hash && _checkedTracks.Contains(hash);

    private string _reviewStop = "";
    private int _reviewStopVersion;
    /// <summary>Why "Good" didn't go on, in two or three words beside the button; the whole sentence is on the status line.</summary>
    public string ReviewStop => _reviewStopVersion == _loadVersion ? _reviewStop : "";
    public bool HasReviewStop => ReviewStop.Length > 0;

    private void StopReview(string reason, string message)
    {
        (_reviewStop, _reviewStopVersion) = (reason, _loadVersion);
        RaiseReviewStop();
        if (message.Length > 0) Session.SetStatus(message);
    }

    private void RaiseReviewStop()
    {
        this.RaisePropertyChanged(nameof(ReviewStop));
        this.RaisePropertyChanged(nameof(HasReviewStop));
    }

    /// <summary>"12 to check" for the tracks the list shows; "All checked" at the end.</summary>
    public string ReviewCount
    {
        get
        {
            if (!ShowsReview || BrowserTracks.Count == 0) return "";
            int left = LeftToCheck();
            return left == 0 ? "All checked" : $"{CountFormat.N(left)} to check";
        }
    }

    private int LeftToCheck() => BrowserTracks.Where(t => !_checkedTracks.Contains(t.GlobalId))
        .Select(t => t.GlobalId).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    private void InitializeReview(IObservable<bool> hasTrack)
    {
        GoodNextTrackCommand = ReactiveCommand.CreateFromTask(GoodNextTrackAsync, hasTrack);
        CheckAgainCommand = ReactiveCommand.CreateFromTask<CueBrowserItem>(CheckAgainAsync);
        Session.Saved += (_, _) => _ = RefreshChecksAsync(); // a saved regenerate puts the track back on the list
    }

    internal void UseCueChecks(ICueCheckStore? store)
    {
        _cueChecks = store;
        _ = RefreshChecksAsync();
    }

    /// <summary>Reads which tracks are checked and shows it in the list and beside the button.</summary>
    private async Task RefreshChecksAsync()
    {
        if (_cueChecks == null) return;
        int version = ++_checksVersion;
        try
        {
            var found = await _cueChecks.CheckedTracksAsync();
            await _ui(() =>
            {
                if (version != _checksVersion) return;
                _checkedTracks = found;
                ShowChecks();
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: couldn't read which tracks are checked");
        }
    }

    private void ShowChecks()
    {
        bool shown = ShowsReview;
        foreach (var item in _allPlaylistTracks) item.IsChecked = shown && _checkedTracks.Contains(item.GlobalId);
        this.RaisePropertyChanged(nameof(ShowsReview));
        this.RaisePropertyChanged(nameof(IsTrackChecked));
        this.RaisePropertyChanged(nameof(ReviewCount));
    }

    private async Task GoodNextTrackAsync()
    {
        if (_cueChecks == null || TrackHash is not { } hash) return;
        StopReview("", "");
        // An unanalysed track has a load error too, but its cues are there to edit and check.
        if (!string.Equals(Session.TrackHash, hash, StringComparison.OrdinalIgnoreCase))
        {
            if (TrackLoadError == null) Session.SetStatus("Still loading this track's cues. Try again in a moment.");
            else Session.SetStatus("This track's cues couldn't be loaded, so it can't be checked.", isError: true);
            return;
        }

        if (_pointedOutVersion != _loadVersion) { _pointedOut.Clear(); _pointedOutVersion = _loadVersion; }
        if (Session.Cues.Count == 0)
        {
            StopReview("No cues yet", "No cues to check yet. Analyse the track, press Regenerate or place a drop (D); the down arrow skips this track.");
            return;
        }
        if (!_checkedTracks.Contains(hash) && StopsAtSomething()) return;

        try
        {
            if (Session.IsDirty && !await Session.SaveAsync()) return; // the reason is on the status line
            await _cueChecks.CheckAsync(hash);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueForge: couldn't store the check of {Hash}", hash);
            Session.SetStatus("Couldn't remember that this track is checked. See the log, then try again.", isError: true);
            return;
        }
        await RefreshChecksAsync();
        if (!string.Equals(TrackHash, hash, StringComparison.OrdinalIgnoreCase)) return; // another track was opened meanwhile

        string title = TrackName;
        if (NextToCheck(hash) is not { } next)
        {
            Session.SetStatus(BrowserTracks.Count == 0 ? $"\"{title}\" is checked." : $"\"{title}\" is checked. Every track in this list is done.");
            return;
        }
        await LoadTrackAsync(next.GlobalId, next.Title, next.Artist);
        if (string.Equals(Session.TrackHash, next.GlobalId, StringComparison.OrdinalIgnoreCase))
            Session.SetStatus($"\"{title}\" is checked. {CountFormat.N(LeftToCheck())} to go.");
    }

    /// <summary>Goes to the next thing ORBIT isn't sure about. False when everything was pointed out before.</summary>
    private bool StopsAtSomething()
    {
        var unsure = Session.Cues.Where(IsUnsure)
            .OrderBy(c => c.Role == CueRole.Drop ? 0 : 1).ThenBy(c => c.Timestamp)
            .FirstOrDefault(c => _pointedOut.Add($"{c.Name}@{Math.Round(c.Timestamp * 1000)}"));
        if (unsure != null)
        {
            if (Stage is { IsEnabled: true } stage) stage.Tool = CueForgeTool.Cues; // where its close-up is
            Session.SelectedCue = unsure;
            SetPlayhead(unsure.Timestamp);
            string name = MixMeeting.Name(Session.Cues, unsure.Timestamp);
            StopReview($"{name} right?", $"ORBIT isn't sure about {name}. Enter plays it. Move it if it's off, or press Good again if it's right.");
            return true;
        }
        if (Session.Cues.All(c => c.Role != CueRole.Drop) && _pointedOut.Add("no drop"))
        {
            StopReview("No drop?", "This track has no drop. Place one at the playhead (D), or press Good again if it has none.");
            return true;
        }
        return false;
    }

    /// <summary>A drop ORBIT guessed or barely found, or an automatic cue the AI check puts elsewhere.</summary>
    internal static bool IsUnsure(OrbitCue cue) => cue.NeedsCheck || cue.IsDetectedDrop
        || (cue.IsAuto && cue.Role == CueRole.Drop && cue.Confidence < TransitionPlanService.MinTrustedAutoDrop2Confidence);

    /// <summary>The first unchecked track after the open one, from the top again at the end of the list.</summary>
    private CueBrowserItem? NextToCheck(string hash)
    {
        var list = BrowserTracks.ToList();
        int at = list.FindIndex(t => string.Equals(t.GlobalId, hash, StringComparison.OrdinalIgnoreCase));
        return list.Skip(at + 1).Concat(list.Take(at + 1)).FirstOrDefault(t => !_checkedTracks.Contains(t.GlobalId));
    }

    private async Task CheckAgainAsync(CueBrowserItem item)
    {
        if (_cueChecks == null || item == null) return;
        try { await _cueChecks.UncheckAsync(item.GlobalId); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueForge: couldn't put {Hash} back on the list", item.GlobalId);
            Session.SetStatus("Couldn't put the track back on the list. See the log, then try again.", isError: true);
            return;
        }
        if (string.Equals(item.GlobalId, TrackHash, StringComparison.OrdinalIgnoreCase)) _pointedOut.Clear();
        await RefreshChecksAsync();
    }
}

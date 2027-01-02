using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Services.Transitions;

namespace SLSKDONET.ViewModels;

/// <summary>One connector between two neighbouring tracks in Cue Forge's list (#911 HC1).</summary>
/// <param name="Label">"Auto · Drop Handover · 32 bars" — what playback will do.</param>
/// <param name="Detail">Why: the planner's reason, or why it fell back.</param>
/// <param name="IsSaved">True when the transition was saved for this pair (or an earlier mix).</param>
/// <param name="Open">Opens the transition overlay for this pair (HC2).</param>
public sealed record CueTransitionConnector(string Label, string Detail, bool IsSaved, ICommand Open);

/// <summary>One immutable request to plan the connectors of a playlist snapshot.</summary>
public sealed record CueForgeTransitionRefresh(int Version, Guid PlaylistId, IReadOnlyList<CueBrowserItem> Items, CancellationToken CancellationToken);

/// <summary>
/// Transitions inside Cue Forge (#911): the connectors between neighbouring tracks of the open
/// playlist (HC1) and the Mix view a connector or the Cues | Mix switch opens (CM1), on the same
/// <see cref="MixTransitionViewModel"/> as Auto-Mix and the Library side panel. Connectors come from
/// <see cref="PlaybackTransitionDecider"/>, so they say what playback will really do.
/// </summary>
public sealed class CueForgeTransitionsViewModel : ReactiveObject, IDisposable
{
    private readonly Func<PlaybackPairTrack, PlaybackPairTrack, CancellationToken, Task<PlaybackTransitionDecision>> _decide;
    private readonly Func<IDisposable>? _beginPlanScope;
    private readonly Func<MixTransitionViewModel>? _inspectorFactory;
    private readonly ILogger _logger;
    private readonly Func<Action, Task> _ui;
    private int _version;
    private Guid _playlistId;
    private List<CueBrowserItem> _items = new();
    private (CueBrowserItem Outgoing, CueBrowserItem Incoming)? _openPair;
    private CancellationTokenSource? _refreshCts;
    private int _openVersion;

    public CueForgeTransitionsViewModel(
        Func<PlaybackPairTrack, PlaybackPairTrack, CancellationToken, Task<PlaybackTransitionDecision>> decide,
        Func<IDisposable>? beginPlanScope,
        Func<MixTransitionViewModel>? inspectorFactory,
        ILogger logger,
        Func<Action, Task>? ui = null)
    {
        _decide = decide;
        _beginPlanScope = beginPlanScope;
        _inspectorFactory = inspectorFactory;
        _logger = logger;
        _ui = ui ?? (a => { a(); return Task.CompletedTask; });
        PreviousTransitionCommand = ReactiveCommand.CreateFromTask(() => OpenAtAsync(PairIndex - 1), this.WhenAnyValue(x => x.CanGoPrevious));
        NextTransitionCommand = ReactiveCommand.CreateFromTask(() => OpenAtAsync(PairIndex + 1), this.WhenAnyValue(x => x.CanGoNext));
    }

    /// <summary>The overlay's editor; created on first use and reused for every pair.</summary>
    public MixTransitionViewModel? Inspector { get; private set; }

    private bool _isInspectorOpen;
    public bool IsInspectorOpen
    {
        get => _isInspectorOpen;
        private set
        {
            if (_isInspectorOpen != value) this.RaiseAndSetIfChanged(ref _isInspectorOpen, value);
            this.RaisePropertyChanged(nameof(IsMixView)); // also when a switch was refused: the button goes back
            this.RaisePropertyChanged(nameof(IsCuesView));
        }
    }

    /// <summary>Cue Forge V2 shows the pair beside the open track, so opening one doesn't switch to the Mix view.</summary>
    public bool InStage { get; set; }

    private void ShowMixView() { if (!InStage) IsInspectorOpen = true; else IsInspectorOpen = IsInspectorOpen; }

    /// <summary>The list was read again or cleared.</summary>
    public event Action? ItemsChanged;

    /// <summary>The tracks before and after one of the list.</summary>
    public (CueBrowserItem? Before, CueBrowserItem? After) NeighboursOf(string? trackHash)
    {
        int at = trackHash == null ? -1 : _items.FindIndex(t => string.Equals(t.GlobalId, trackHash, StringComparison.OrdinalIgnoreCase));
        return at < 0 ? (null, null) : (at > 0 ? _items[at - 1] : null, at + 1 < _items.Count ? _items[at + 1] : null);
    }

    /// <summary>The open pair contains this track, and is still two neighbours of the list.</summary>
    public bool PairHas(string trackHash) => PairIndex >= 0 && _openPair is { } p
        && (string.Equals(p.Outgoing.GlobalId, trackHash, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Incoming.GlobalId, trackHash, StringComparison.OrdinalIgnoreCase));

    public bool PairLeaves(string? trackHash) => PairIndex >= 0 && _openPair is { } p && string.Equals(p.Outgoing.GlobalId, trackHash, StringComparison.OrdinalIgnoreCase);

    /// <summary>Opens the mix into (<paramref name="before"/>) or out of a track of the list.</summary>
    public async Task OpenSideAsync(string trackHash, bool before)
    {
        int at = _items.FindIndex(t => string.Equals(t.GlobalId, trackHash, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return;
        int index = before ? at - 1 : at;
        if (index >= 0 && index + 1 < _items.Count) await OpenAsync(_items[index], _items[index + 1]);
    }

    /// <summary>
    /// Captures the request and claims its generation on the calling (UI) thread. The worker must
    /// not claim the generation: two queued workers can start out of order, and the older list would
    /// then become the "newest" request.
    /// </summary>
    public CueForgeTransitionRefresh BeginRefresh(Guid playlistId, IReadOnlyList<CueBrowserItem> items)
    {
        Clear();
        _refreshCts?.Dispose();
        var cts = _refreshCts = new CancellationTokenSource();
        int version = Interlocked.Increment(ref _version);
        bool otherPlaylist = _playlistId != playlistId;
        _playlistId = playlistId;
        _items = items.ToList();
        // The list was read again: the open pair goes on with its new rows, so a save updates what is shown.
        if (_openPair is { } open
            && _items.Find(t => t.PlaylistTrackId == open.Outgoing.PlaylistTrackId) is { } a
            && _items.Find(t => t.PlaylistTrackId == open.Incoming.PlaylistTrackId) is { } b)
            _openPair = (a, b);
        RaisePair();
        ItemsChanged?.Invoke();
        // Another playlist was picked while mixing: go to its transitions (unsaved changes stay open).
        if (otherPlaylist && IsInspectorOpen && Inspector is not { IsDirty: true }) _ = OpenAroundAsync(OpenTrackHash?.Invoke());
        return new(version, playlistId, _items, cts.Token);
    }

    /// <summary>Plans a request captured by <see cref="BeginRefresh"/>.</summary>
    public Task RefreshAsync(CueForgeTransitionRefresh request) => RefreshCoreAsync(request);

    /// <summary>Plans one complete list. Kept for callers that already have a coherent request.</summary>
    public Task RefreshAsync(Guid playlistId, IReadOnlyList<CueBrowserItem> items, CancellationToken cancellationToken = default)
    {
        _playlistId = playlistId;
        _items = items.ToList();
        return RefreshCoreAsync(new(Interlocked.Increment(ref _version), playlistId, _items, cancellationToken));
    }

    private async Task RefreshCoreAsync(CueForgeTransitionRefresh request)
    {
        var ct = request.CancellationToken;
        // AsyncLocal: each in-flight refresh gets its own structure cache. A newer refresh never
        // reads rows cached by an older one.
        using var scope = _beginPlanScope?.Invoke();
        try
        {
            for (int i = 0; i < request.Items.Count; i++)
            {
                if (!IsCurrent(request.Version)) return;
                ct.ThrowIfCancellationRequested();
                var current = request.Items[i];
                var next = i + 1 < request.Items.Count ? request.Items[i + 1] : null;
                if (next == null || current.PlaylistTrackId == null || next.PlaylistTrackId == null)
                {
                    await _ui(() => current.NextTransition = null);
                    continue;
                }
                var connector = await PlanConnectorAsync(current, next, ct);
                if (!IsCurrent(request.Version)) return;
                await _ui(() => { if (IsCurrent(request.Version)) current.NextTransition = connector; });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // intentional: a superseded list must not leave its connectors on rows the user left.
        }
    }

    private bool IsCurrent(int version) => version == Volatile.Read(ref _version);

    /// <summary>Drops every connector (a library list, or a new list is loading).</summary>
    public void Clear()
    {
        Interlocked.Increment(ref _version);
        _refreshCts?.Cancel();
        foreach (var item in _items) item.NextTransition = null;
        _items = new List<CueBrowserItem>();
        RaisePair();
    }

    private async Task<CueTransitionConnector> PlanConnectorAsync(
        CueBrowserItem outgoing, CueBrowserItem incoming, CancellationToken cancellationToken)
    {
        var open = ReactiveCommand.CreateFromTask(() => OpenAsync(outgoing, incoming));
        try
        {
            var decision = await _decide(ToPair(outgoing), ToPair(incoming), cancellationToken);
            var (label, detail, saved) = Describe(decision);
            return new CueTransitionConnector(label, detail, saved, open);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: couldn't plan {Out} -> {In}", outgoing.GlobalId, incoming.GlobalId);
            return new CueTransitionConnector("Transition unknown", "Couldn't plan this transition. See the log for details.", false, open);
        }
    }

    /// <summary>The same fields <c>PlayerViewModel.ToPairTrack</c> reads from a queue row.</summary>
    internal static PlaybackPairTrack ToPair(CueBrowserItem item) => new(
        item.PlaylistTrackId ?? Guid.Empty,
        item.PlaylistId,
        item.GlobalId,
        !string.IsNullOrEmpty(item.MusicalKey) ? Utils.KeyConverter.ToCamelot(item.MusicalKey) : "—",
        item.Energy ?? 0.0,
        item.Bpm is > 0 ? item.Bpm : null);

    /// <summary>A connector's text for one playback decision: the label, the reason, and whether it
    /// is the user's own transition.</summary>
    internal static (string Label, string Detail, bool IsSaved) Describe(PlaybackTransitionDecision decision)
    {
        int bars = (int)Math.Round(decision.Model.DurationBeats / 4.0);
        // The plan is what Auto would do: it only describes what plays when Auto's plan is what plays.
        int? runUp = decision.Path == PlaybackTransitionPath.Planned ? decision.Plan?.RunUpBars : null;
        string length = runUp is > 0
            ? string.Create(CultureInfo.InvariantCulture, $" · {runUp}-bar run-up")
            : bars > 0 ? string.Create(CultureInfo.InvariantCulture, $" · {bars} bars") : "";
        string name = TransitionDisplayName(decision.PresetName);
        switch (decision.Path)
        {
            case PlaybackTransitionPath.Saved:
                if (decision.Model.HoldLoop is { } loop) length += loop.CueStart is null
                    ? string.Create(CultureInfo.InvariantCulture, $" · loop +{loop.Bars * loop.Repeats} bars") : " · loop";
                bool earlier = decision.ResolvedSource == ResolvedTransitionSource.PairDefault;
                return (earlier ? $"Earlier mix · {name}{length}" : $"Yours · {name}{length}",
                        earlier ? "Saved in another playlist for this pair; save here to change it."
                                : "Saved for this pair.",
                        true);
            case PlaybackTransitionPath.EchoOutFallback:
                return ("Auto · echo-out",
                        decision.Plan == null
                            ? "One of the tracks isn't analysed yet, so it echoes out instead of beat-mixing."
                            : "The tempos are too far apart to sync, so it echoes out.",
                        false);
            default:
                var reason = decision.Plan?.Reason ?? "";
                if (decision.Plan is { VocalClash: true } && !reason.Contains("vocals", StringComparison.OrdinalIgnoreCase))
                    reason += " · vocals overlap";
                return ($"Auto · {name}{length}", reason, false);
        }
    }

    private static string TransitionDisplayName(string preset) => preset switch
    {
        "Drop Handover" or "Drop Sync" or "Rolling" or "Relaxed" or "1-Bar Drop Swap" or "Custom" => preset,
        _ => TransitionLabelFormatter.FriendlyTechnique(preset),
    };

    // ── CM1: the Mix view (HC2's transition editor, at full size) ──────────

    /// <summary>Cue Forge shows the Mix view instead of the open track's cues (the header's Cues | Mix switch).</summary>
    public bool IsMixView
    {
        get => IsInspectorOpen;
        set
        {
            if (value == IsInspectorOpen) return;
            if (value && InStage) { IsInspectorOpen = false; return; } // the stage shows it
            if (value) _ = OpenAroundAsync(OpenTrackHash?.Invoke()); else _ = ShowCuesAsync();
        }
    }

    public bool IsCuesView { get => !IsInspectorOpen; set => IsMixView = !value; }

    /// <summary>The track open in the Cues view: the Mix view starts at its transition.</summary>
    public Func<string?>? OpenTrackHash { get; set; }

    /// <summary>Runs before a pair is read from the store; the host saves its own cue edits. False: stay here.</summary>
    public Func<Task<bool>>? BeforeOpen { get; set; }

    /// <summary>A pair with unsaved changes is about to be replaced: true saves it first.</summary>
    public Func<string, Task<bool>>? AskToSave { get; set; }

    /// <summary>A pair opened: the host keeps its open track on one of the two.</summary>
    public Action<CueBrowserItem, CueBrowserItem>? PairOpened { get; set; }

    public bool HasPair => _openPair != null;
    public bool HasNoPair => _openPair == null;
    public string PairTitle => _openPair is { } p ? $"{p.Outgoing.Title} → {p.Incoming.Title}" : "Mix";

    /// <summary>"Transition 3 of 12"; empty when the open pair isn't two neighbours of the list.</summary>
    public string PairPosition => PairIndex is var i and >= 0
        ? string.Create(CultureInfo.InvariantCulture, $"Transition {i + 1} of {_items.Count - 1}") : "";

    private string _emptyText = "";
    /// <summary>Why the Mix view has no transition to show.</summary>
    public string EmptyText { get => _emptyText; private set => this.RaiseAndSetIfChanged(ref _emptyText, value); }

    public bool CanGoPrevious => PairIndex > 0;
    public bool CanGoNext => PairIndex is var i and >= 0 && i < _items.Count - 2;
    public ReactiveCommand<Unit, Unit> PreviousTransitionCommand { get; }
    public ReactiveCommand<Unit, Unit> NextTransitionCommand { get; }

    /// <summary>The open pair's place in the list, by playlist row: the list is re-read on every visit.</summary>
    private int PairIndex => _openPair is not { } p ? -1
        : _items.FindIndex(t => t.PlaylistTrackId == p.Outgoing.PlaylistTrackId) is var i and >= 0
          && i + 1 < _items.Count && _items[i + 1].PlaylistTrackId == p.Incoming.PlaylistTrackId ? i : -1;

    private void RaisePair()
    {
        foreach (var name in new[] { nameof(HasPair), nameof(HasNoPair), nameof(PairTitle), nameof(PairPosition), nameof(CanGoPrevious), nameof(CanGoNext) })
            this.RaisePropertyChanged(name);
    }

    /// <summary>The Mix view on the transition out of this track (into it, for the last one).</summary>
    public async Task OpenAroundAsync(string? trackHash)
    {
        int at = _items.FindIndex(t => string.Equals(t.GlobalId, trackHash, StringComparison.OrdinalIgnoreCase));
        // Coming back to the pair you were on keeps it, with its unsaved changes.
        if (PairIndex is var open and >= 0 && (at < 0 || at == open || at == open + 1)) at = open;
        else if (at == _items.Count - 1) at--;
        await OpenAtAsync(Math.Max(0, at));
    }

    private async Task OpenAtAsync(int index)
    {
        if (index >= 0 && index + 1 < _items.Count) { await OpenAsync(_items[index], _items[index + 1]); return; }
        if (_openPair != null && !await SaveChangesIfWantedAsync()) { ShowMixView(); return; }
        await ClearPairAsync();
        EmptyText = _items.Count == 1
            ? "This playlist has one downloaded track. A transition needs two."
            : "Pick a playlist in the track list on the left. The Mix view works on the transitions between its tracks.";
        ShowMixView();
    }

    private async Task ClearPairAsync()
    {
        if (Inspector is { } inspector) await StopAsync(inspector);
        _openPair = null;
        RaisePair();
    }

    /// <summary>Back to the Cues view. The transition stays as it is; its cue edits are saved.</summary>
    public async Task ShowCuesAsync()
    {
        _openVersion++;
        // Cue edits first: the Cues view reads the same stored cues.
        if (Inspector is { } inspector) await StopAsync(inspector);
        IsInspectorOpen = false;
    }

    /// <summary>The page was left: nothing keeps playing, and cue edits are kept.</summary>
    public async Task LeaveAsync()
    {
        if ((IsInspectorOpen || InStage) && Inspector is { } inspector) await StopAsync(inspector);
    }

    private async Task StopAsync(MixTransitionViewModel inspector)
    {
        try
        {
            if (inspector.IsPlaying) await inspector.PauseCommand.Execute();
            await inspector.FlushCueEditsAsync();
        }
        catch (Exception ex) { _logger.LogWarning(ex, "CueForge: couldn't put the transition editor away"); }
    }

    /// <summary>True when there was nothing to lose, or it was saved, or the user chose not to save.</summary>
    private async Task<bool> SaveChangesIfWantedAsync()
    {
        if (Inspector is not { IsDirty: true, IsSaveBlocked: false } inspector || AskToSave == null) return true;
        if (!await AskToSave(PairTitle)) return true;
        await inspector.SaveCommand.Execute();
        return !inspector.IsDirty; // a save that failed says so in the editor; stay on it
    }

    private async Task OpenAsync(CueBrowserItem outgoing, CueBrowserItem incoming)
    {
        if (_inspectorFactory == null || outgoing.PlaylistTrackId is not { } outId || incoming.PlaylistTrackId is not { } inId) return;
        int openVersion = ++_openVersion;
        try
        {
            if (!InStage && BeforeOpen != null && !await BeforeOpen()) { IsInspectorOpen = IsInspectorOpen; return; } // puts the switch back
            if (openVersion != _openVersion) return;

            bool same = _openPair is { } p && p.Outgoing.PlaylistTrackId == outId && p.Incoming.PlaylistTrackId == inId;
            if (!same && !await SaveChangesIfWantedAsync()) { ShowMixView(); return; }
            if (openVersion != _openVersion) return;

            if (Inspector == null)
            {
                Inspector = _inspectorFactory();
                Inspector.IsInCueForge = true;
                Inspector.OpenNextTransition = () => _ = OpenAtAsync(PairIndex + 1);
                Inspector.Closed += OnInspectorClosed;
                Inspector.SavedStateChanged += OnInspectorSaved;
                this.RaisePropertyChanged(nameof(Inspector));
            }
            _openPair = (outgoing, incoming);
            RaisePair();
            // "Open this track" on a track opens it in the Cues view; Back reopens this transition.
            Inspector.CueForgeReturnFactory = () =>
            {
                IsInspectorOpen = false;
                return new CueForgeReturnPoint($"Transition · {outgoing.Title} → {incoming.Title}",
                    () => _ = OpenAsync(outgoing, incoming));
            };
            ShowMixView();
            // The same pair with unsaved changes is still loaded: reading it again would drop them.
            if (!same || !Inspector.IsDirty) await Inspector.LoadPairAsync(_playlistId, outId, inId);
            if (openVersion == _openVersion) PairOpened?.Invoke(outgoing, incoming);
            await RefreshNeighboursAsync(openVersion);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CueForge: couldn't open the transition {Out} -> {In}", outgoing.GlobalId, incoming.GlobalId);
            EmptyText = "Couldn't open this transition. See the log for details.";
            _openPair = null;
            RaisePair();
            ShowMixView();
        }
    }

    /// <summary>Tells the editor where the mixes on both sides end and start: a longer mix may run into them.</summary>
    private async Task RefreshNeighboursAsync(int openVersion)
    {
        if (Inspector is not { } inspector || PairIndex is not (var i and >= 0)) return;
        double? previousEnd = null, nextStart = null;
        try
        {
            using var scope = _beginPlanScope?.Invoke();
            if (i > 0) previousEnd = MixChain.EndInIncoming(await _decide(ToPair(_items[i - 1]), ToPair(_items[i]), CancellationToken.None));
            if (PairIndex == i && i + 2 < _items.Count) nextStart = MixChain.StartInOutgoing(await _decide(ToPair(_items[i + 1]), ToPair(_items[i + 2]), CancellationToken.None));
        }
        catch (Exception ex) { _logger.LogWarning(ex, "CueForge: couldn't check the transitions next to this one"); }
        await _ui(() => { if (openVersion == _openVersion && PairIndex == i) inspector.SetNeighbours(new MixNeighbours(previousEnd, nextStart)); });
    }

    private void OnInspectorClosed(object? sender, EventArgs e) => IsInspectorOpen = false;

    /// <summary>Saved or forgotten: re-plan that pair's connector so the list shows the change.</summary>
    private void OnInspectorSaved(object? sender, EventArgs e)
    {
        if (_openPair is not { } pair) return;
        int version = _version;
        _ = Task.Run(async () =>
        {
            using var scope = _beginPlanScope?.Invoke();
            var connector = await PlanConnectorAsync(pair.Outgoing, pair.Incoming, CancellationToken.None);
            if (IsCurrent(version)) await _ui(() => { if (IsCurrent(version)) pair.Outgoing.NextTransition = connector; });
        });
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _version);
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;
        if (Inspector != null)
        {
            Inspector.Closed -= OnInspectorClosed;
            Inspector.SavedStateChanged -= OnInspectorSaved;
            Inspector.Dispose();
        }
    }
}

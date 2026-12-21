using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reactive;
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
/// playlist (HC1) and the transition overlay a connector opens (HC2), which is the same
/// <see cref="MixTransitionViewModel"/> and panel as the Library side panel. Connectors come from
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
    }

    /// <summary>The overlay's editor; created on first use and reused for every pair.</summary>
    public MixTransitionViewModel? Inspector { get; private set; }

    private bool _isInspectorOpen;
    public bool IsInspectorOpen { get => _isInspectorOpen; private set => this.RaiseAndSetIfChanged(ref _isInspectorOpen, value); }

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
        _playlistId = playlistId;
        _items = items.ToList();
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

    // ── HC2: the overlay ──────────────────────────────────────────────────

    private async Task OpenAsync(CueBrowserItem outgoing, CueBrowserItem incoming)
    {
        if (_inspectorFactory == null || outgoing.PlaylistTrackId is not { } outId || incoming.PlaylistTrackId is not { } inId) return;
        if (Inspector == null)
        {
            Inspector = _inspectorFactory();
            Inspector.Closed += OnInspectorClosed;
            Inspector.SavedStateChanged += OnInspectorSaved;
            this.RaisePropertyChanged(nameof(Inspector));
        }
        int openVersion = ++_openVersion;
        _openPair = (outgoing, incoming);
        // "Cue Forge" on a track in the overlay opens it right here; Back reopens this transition.
        Inspector.CueForgeReturnFactory = () =>
        {
            IsInspectorOpen = false;
            return new CueForgeReturnPoint($"Transition · {outgoing.Title} → {incoming.Title}",
                () => _ = OpenAsync(outgoing, incoming));
        };
        IsInspectorOpen = true;
        await Inspector.LoadPairAsync(_playlistId, outId, inId);
        if (openVersion != _openVersion) return;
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

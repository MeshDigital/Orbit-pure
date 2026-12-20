using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reactive;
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

/// <summary>
/// Transitions inside Cue Forge (#911): the connectors between neighbouring tracks of the open
/// playlist (HC1) and the transition overlay a connector opens (HC2), which is the same
/// <see cref="MixTransitionViewModel"/> and panel as the Library side panel. Connectors come from
/// <see cref="PlaybackTransitionDecider"/>, so they say what playback will really do.
/// </summary>
public sealed class CueForgeTransitionsViewModel : ReactiveObject, IDisposable
{
    private readonly Func<PlaybackPairTrack, PlaybackPairTrack, Task<PlaybackTransitionDecision>> _decide;
    private readonly Func<MixTransitionViewModel>? _inspectorFactory;
    private readonly ILogger _logger;
    private readonly Func<Action, Task> _ui;
    private int _version;
    private Guid _playlistId;
    private List<CueBrowserItem> _items = new();
    private (CueBrowserItem Outgoing, CueBrowserItem Incoming)? _openPair;

    public CueForgeTransitionsViewModel(
        Func<PlaybackPairTrack, PlaybackPairTrack, Task<PlaybackTransitionDecision>> decide,
        Func<MixTransitionViewModel>? inspectorFactory,
        ILogger logger,
        Func<Action, Task>? ui = null)
    {
        _decide = decide;
        _inspectorFactory = inspectorFactory;
        _logger = logger;
        _ui = ui ?? (a => { a(); return Task.CompletedTask; });
    }

    /// <summary>The overlay's editor; created on first use and reused for every pair.</summary>
    public MixTransitionViewModel? Inspector { get; private set; }

    private bool _isInspectorOpen;
    public bool IsInspectorOpen { get => _isInspectorOpen; private set => this.RaiseAndSetIfChanged(ref _isInspectorOpen, value); }

    /// <summary>Plans the transition between every pair of neighbouring rows (playlist order).
    /// A newer call, or <see cref="Clear"/>, abandons an older one.</summary>
    public async Task RefreshAsync(Guid playlistId, IReadOnlyList<CueBrowserItem> items)
    {
        int version = ++_version;
        _playlistId = playlistId;
        _items = items.ToList();
        for (int i = 0; i < _items.Count; i++)
        {
            if (version != _version) return;
            var current = _items[i];
            var next = i + 1 < _items.Count ? _items[i + 1] : null;
            if (next == null || current.PlaylistTrackId == null || next.PlaylistTrackId == null)
            {
                await _ui(() => current.NextTransition = null);
                continue;
            }
            var connector = await PlanConnectorAsync(current, next);
            if (version != _version) return;
            await _ui(() => current.NextTransition = connector);
        }
    }

    /// <summary>Drops every connector (a library list, or a new list is loading).</summary>
    public void Clear()
    {
        ++_version;
        foreach (var item in _items) item.NextTransition = null;
        _items = new List<CueBrowserItem>();
    }

    private async Task<CueTransitionConnector> PlanConnectorAsync(CueBrowserItem outgoing, CueBrowserItem incoming)
    {
        var open = ReactiveCommand.CreateFromTask(() => OpenAsync(outgoing, incoming));
        try
        {
            var decision = await _decide(ToPair(outgoing), ToPair(incoming));
            var (label, detail, saved) = Describe(decision);
            return new CueTransitionConnector(label, detail, saved, open);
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
        string length = bars > 0 ? string.Create(CultureInfo.InvariantCulture, $" · {bars} bars") : "";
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
    }

    private void OnInspectorClosed(object? sender, EventArgs e) => IsInspectorOpen = false;

    /// <summary>Saved or forgotten: re-plan that pair's connector so the list shows the change.</summary>
    private void OnInspectorSaved(object? sender, EventArgs e)
    {
        if (_openPair is not { } pair) return;
        int version = _version;
        _ = Task.Run(async () =>
        {
            var connector = await PlanConnectorAsync(pair.Outgoing, pair.Incoming);
            if (version == _version) await _ui(() => pair.Outgoing.NextTransition = connector);
        });
    }

    public void Dispose()
    {
        ++_version;
        if (Inspector != null)
        {
            Inspector.Closed -= OnInspectorClosed;
            Inspector.SavedStateChanged -= OnInspectorSaved;
            Inspector.Dispose();
        }
    }
}

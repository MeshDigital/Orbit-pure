using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using Avalonia.Media;
using ReactiveUI;
using SLSKDONET.Models;
using SLSKDONET.Models.Musical;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Transition bridge data shown between two adjacent cards on the Flow Builder timeline.
/// </summary>
public sealed class FlowBridgeInfo
{
    /// <summary>e.g. "+3.0 BPM" or "-2.5 BPM"</summary>
    public string BpmDeltaDisplay { get; init; } = string.Empty;
    /// <summary>Overall pair score 0-100, drawn as a meter bar (not a coloured pill).</summary>
    public double ScorePercent { get; init; }
    public string ScoreDisplay => ScorePercent.ToString("0");
    /// <summary>Meter tier: good (>= 64), fair (>= 45), poor (below).</summary>
    public bool IsGoodScore => ScorePercent >= 64;
    public bool IsFairScore => ScorePercent is >= 45 and < 64;
    public bool IsPoorScore => ScorePercent < 45;
    /// <summary>"8A → 9A".</summary>
    public string KeyRelationDisplay { get; init; } = string.Empty;
    /// <summary>A10 sub-scores 0-100 when the recommendation engine scored the pair, else null.</summary>
    public double? SimilarityPercent { get; init; }
    public double? HarmonicPercent { get; init; }
    public double? EnergyFitPercent { get; init; }
    public bool HasSubScores => SimilarityPercent.HasValue;
    public string QualityLabel { get; init; } = string.Empty;
    /// <summary>Compatibility label, e.g. "5A -> 6A  Compatible"</summary>
    public string KeyLabel { get; init; } = string.Empty;
    public string BreakdownDisplay { get; init; } = string.Empty;
    public string ReasonSummary { get; init; } = string.Empty;
    public TransitionStyle? TransitionStyle { get; init; }
    public string TransitionStyleLabel { get; init; } = string.Empty;
    public string TransitionStyleReason { get; init; } = string.Empty;
    public string Tooltip  { get; init; } = string.Empty;
}

/// <summary>
/// ViewModel for a single track card in the Flow Builder horizontal timeline.
/// Exposes all properties bound by the DataTemplate in <c>FlowBuilderView.axaml</c>.
/// </summary>
public sealed class FlowTrackCardViewModel : ReactiveObject
{
    // -- Identity --------------------------------------------------------------

    public string  Artist          { get; }
    public string  Title           { get; }

    private string _bpmDisplay = "-";
    public string  BpmDisplay
    {
        get => _bpmDisplay;
        private set => this.RaiseAndSetIfChanged(ref _bpmDisplay, value);
    }

    public string  KeyDisplay      { get; }
    public string  DurationDisplay { get; }
    public string? AlbumArtUrl     { get; }

    /// <summary>The file path, used to load this track onto a deck.</summary>
    public string FilePath  { get; }

    /// <summary>Unique track hash - used for DB lookups (analysis, cues).</summary>
    public string TrackHash { get; }
    public PlaylistTrack Model { get; }

    // -- Energy sparkline ------------------------------------------------------

    /// <summary>
    /// Normalised energy points (0..1) for the SparklineControl.
    /// Derived from <see cref="AudioFeaturesEntity.SegmentedEnergyJson"/> (8 points) or
    /// a flat line at the track's EnergyScore if segmented data is unavailable.
    /// </summary>
    public IReadOnlyList<double> EnergyCurvePoints { get; }

    // -- Transition bridge -----------------------------------------------------

    /// <summary>True when there is a next track and bridge data exists.</summary>
    public bool HasBridge => Bridge != null;

    private int _position;
    /// <summary>1-based position in the set.</summary>
    public int Position
    {
        get => _position;
        set => this.RaiseAndSetIfChanged(ref _position, value);
    }

    private bool _hasSavedTransition;
    /// <summary>A transition to the next track is saved (playback uses it instead of the Auto plan).</summary>
    public bool HasSavedTransition
    {
        get => _hasSavedTransition;
        set => this.RaiseAndSetIfChanged(ref _hasSavedTransition, value);
    }

    private string _transitionLabel = "Auto · phrase-aligned";
    /// <summary>Human-readable label for the transition into the next track (#530, #533).</summary>
    public string TransitionLabel
    {
        get => _transitionLabel;
        set => this.RaiseAndSetIfChanged(ref _transitionLabel, value);
    }

    private bool _nextNeedsAnalysis;
    private bool _nextNeedsAttention;

    /// <summary>This track or the next one has no waveform/cues yet.</summary>
    public bool PairNeedsAnalysis => _nextNeedsAnalysis || NeedsAnalysis;

    /// <summary>This track or the next one cannot currently open a transition.</summary>
    public bool PairNeedsAttention => _nextNeedsAttention || NeedsAttention;

    /// <summary>No waveform or cues yet: mix points can't be picked on phrases.</summary>
    public bool NeedsAnalysis { get; }

    /// <summary>Any readiness issue, including unavailable audio or missing analysis.</summary>
    public bool NeedsAttention { get; }
    public string ReadinessHint { get; }

    private FlowBridgeInfo? _bridge;
    public FlowBridgeInfo? Bridge
    {
        get => _bridge;
        set
        {
            this.RaiseAndSetIfChanged(ref _bridge, value);
            this.RaisePropertyChanged(nameof(HasBridge));
            this.RaisePropertyChanged(nameof(PrimaryTransitionReason));
            this.RaisePropertyChanged(nameof(HasPrimaryTransitionReason));
        }
    }

    public string PrimaryTransitionReason => Bridge?.ReasonSummary ?? string.Empty;
    public bool HasPrimaryTransitionReason => !string.IsNullOrWhiteSpace(PrimaryTransitionReason);

    private bool _isActiveTransition;
    /// <summary>True while the transition from this card to the next is open in the transition
    /// editor — highlights the pair in the editor's mini strip.</summary>
    public bool IsActiveTransition
    {
        get => _isActiveTransition;
        set => this.RaiseAndSetIfChanged(ref _isActiveTransition, value);
    }

    /// <summary>True while this card's own track is playing a quick, single-track preview.</summary>
    private bool _isPreviewingTrack;
    public bool IsPreviewingTrack
    {
        get => _isPreviewingTrack;
        set => this.RaiseAndSetIfChanged(ref _isPreviewingTrack, value);
    }

    // -- Commands --------------------------------------------------------------

    public ReactiveCommand<Unit, Unit> MoveLeftCommand  { get; }
    public ReactiveCommand<Unit, Unit> MoveRightCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveCommand    { get; }
    public ReactiveCommand<Unit, Unit> FindBridgeToNextCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectTransitionInspectorCommand { get; }
    public ReactiveCommand<Unit, Unit> PreviewTrackCommand { get; }

    // -- Constructor -----------------------------------------------------------

    public FlowTrackCardViewModel(
        PlaylistTrack track,
        Action onMoveLeft,
        Action onMoveRight,
        Action onRemove,
        Action? onFindBridgeToNext = null,
        Action? onSelectTransitionInspector = null,
        Func<System.Threading.Tasks.Task>? onPreviewTrack = null)
    {
        Model           = track;
        Artist          = track.Artist  ?? "Unknown Artist";
        Title           = track.Title   ?? "Unknown Title";
        FilePath        = track.ResolvedFilePath ?? string.Empty;
        TrackHash       = track.TrackUniqueHash  ?? string.Empty;
        AlbumArtUrl     = track.AlbumArtUrl;

        _bpmDisplay     = track.BPM.HasValue
            ? track.BPM.Value.ToString("F1", NumFormat.Culture)
            : "-";
        // Key may be in Camelot notation (e.g. "8A") or musical (e.g. "Am")
        KeyDisplay      = DisplayKey(track.Key);
        var issue = SLSKDONET.ViewModels.Workstation.WorkstationDeckViewModel.GetTrackEligibilityIssue(track);
        NeedsAnalysis = issue is SLSKDONET.ViewModels.Workstation.WorkstationTrackEligibilityIssue.MissingWaveform
            or SLSKDONET.ViewModels.Workstation.WorkstationTrackEligibilityIssue.MissingCues
            or SLSKDONET.ViewModels.Workstation.WorkstationTrackEligibilityIssue.MissingAnalysis;
        NeedsAttention = issue != SLSKDONET.ViewModels.Workstation.WorkstationTrackEligibilityIssue.None;
        ReadinessHint = NeedsAttention
            ? SLSKDONET.ViewModels.Workstation.WorkstationDeckViewModel.GetTrackLoadReadinessMessage(track)
            : string.Empty;
        DurationDisplay = track.CanonicalDuration.HasValue
            ? FormatDuration(track.CanonicalDuration.Value)
            : "-";

        EnergyCurvePoints = BuildEnergyCurve(track);

        MoveLeftCommand  = ReactiveCommand.Create(onMoveLeft);
        MoveRightCommand = ReactiveCommand.Create(onMoveRight);
        RemoveCommand    = ReactiveCommand.Create(onRemove);
        // Previously these passed TrackHash back to the owning ViewModel, which re-resolved
        // "which card is this" via a hash lookup (Tracks.FirstOrDefault) — silently wrong when
        // the same track appears twice in a set (explicitly supported elsewhere in this app).
        // The closures now capture this exact card instance directly, same as Move/Remove above.
        FindBridgeToNextCommand = ReactiveCommand.Create(() => onFindBridgeToNext?.Invoke());
        SelectTransitionInspectorCommand = ReactiveCommand.Create(() => onSelectTransitionInspector?.Invoke());
        PreviewTrackCommand = ReactiveCommand.CreateFromTask(() =>
            onPreviewTrack?.Invoke() ?? System.Threading.Tasks.Task.CompletedTask);
    }

    // -- Helpers ---------------------------------------------------------------

    private static IReadOnlyList<double> BuildEnergyCurve(PlaylistTrack track)
    {
        // Use WaveformData (raw byte RMS) if available to produce 8 energy points.
        if (track.WaveformData is { Length: > 0 })
        {
            byte[] src = track.WaveformData;
            int step = Math.Max(1, src.Length / 8);
            var pts = new double[8];
            for (int i = 0; i < 8; i++)
            {
                int start = i * step;
                int end   = Math.Min(start + step, src.Length);
                double sum = 0;
                for (int j = start; j < end; j++) sum += src[j];
                pts[i] = (end > start) ? sum / ((end - start) * 255.0) : 0;
            }
            return pts;
        }

        const double flat = 0.5;
        return new[] { flat, flat, flat, flat, flat, flat, flat, flat };
    }

    private static string FormatDuration(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.Hours > 0
            ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    // -- Bridge scoring --------------------------------------------------------

    /// <summary>
    /// Computes and sets the transition bridge to the <paramref name="next"/> card.
    /// Uses harmonic distance, tempo drift, and local outro->intro energy alignment.
    /// </summary>
    public void SetBridgeTo(
        FlowTrackCardViewModel? next,
        double? sectionBlendScore = null,
        double? doubleDropScore = null,
        PlaylistRecommendation? recommendation = null,
        TransitionStyleResult? transitionStyle = null)
    {
        _nextNeedsAnalysis = next?.NeedsAnalysis ?? false;
        _nextNeedsAttention = next?.NeedsAttention ?? false;
        this.RaisePropertyChanged(nameof(PairNeedsAnalysis));
        this.RaisePropertyChanged(nameof(PairNeedsAttention));
        if (next == null) { Bridge = null; return; }

        // BpmDisplay is written invariantly ("174.0"); a culture parse would read it as 1740 on nl-BE.
        float myBpm   = NumFormat.TryParse(BpmDisplay, out var b1) ? (float)b1 : 0f;
        float nxtBpm  = NumFormat.TryParse(next.BpmDisplay, out var b2) ? (float)b2 : 0f;
        float bpmDiff = myBpm > 0 && nxtBpm > 0 ? nxtBpm - myBpm : 0f;
        string bpmDeltaDisplay = bpmDiff == 0f ? "-" : NumFormat.BpmDelta(bpmDiff);

        double camelotDist = CamelotDistance(KeyDisplay, next.KeyDisplay);
        double harmonicScore = Math.Clamp(1.0 - (camelotDist / 6.0), 0.0, 1.0);
        double tempoScore = myBpm > 0 && nxtBpm > 0
            ? Math.Clamp(Math.Exp(-Math.Abs(bpmDiff) / 4.0), 0.0, 1.0)
            : 0.5;

        double outroEnergy = EnergyCurvePoints.Count > 0
            ? EnergyCurvePoints.Skip(Math.Max(0, EnergyCurvePoints.Count - 2)).Average()
            : 0.5;
        double introEnergy = next.EnergyCurvePoints.Count > 0
            ? next.EnergyCurvePoints.Take(2).Average()
            : 0.5;
        double energyMatch = Math.Clamp(1.0 - Math.Abs(outroEnergy - introEnergy), 0.0, 1.0);

        double sectionMatch = sectionBlendScore ?? energyMatch;

        double transitionScore = recommendation?.Score ?? Math.Clamp(
            (harmonicScore * 0.35) +
            (tempoScore * 0.15) +
            (energyMatch * 0.20) +
            (sectionMatch * 0.30),
            0.0, 1.0);

        string compatLabel = doubleDropScore is >= 0.78
            ? "Double-drop friendly"
            : transitionScore switch
            {
                >= 0.82 => "Smooth blend",
                >= 0.64 => "Good bridge",
                >= 0.45 => "Usable shift",
                _       => "Risky transition",
            };

        string reasonSummary = recommendation?.ReasonTags.FirstOrDefault() switch
        {
            { Length: > 26 } firstReason => firstReason[..26] + "...",
            { Length: > 0 } firstReason => firstReason,
            _ => compatLabel,
        };

        string breakdownDisplay = recommendation != null
            ? $"S {(recommendation.SimilarityScore * 100):F0}% · H {(recommendation.HarmonicScore * 100):F0}% · E {(recommendation.EnergyFitScore * 100):F0}%"
            : $"Section {(sectionMatch * 100):F0}% · Energy {(energyMatch * 100):F0}%";

        string keyLabel = recommendation != null
            ? $"{compatLabel} · {(transitionScore * 100):F0}%"
            : $"{KeyDisplay} -> {next.KeyDisplay} · {(transitionScore * 100):F0}%";
        string tooltip =
            $"Flow: {(transitionScore * 100):F0}% ({compatLabel})\n" +
            (transitionStyle != null ? $"Style: {transitionStyle.Label}\nReason: {transitionStyle.Reason}\n" : string.Empty) +
            $"Key: {KeyDisplay} -> {next.KeyDisplay}\n" +
            $"BPM: {BpmDisplay} -> {next.BpmDisplay} ({bpmDeltaDisplay})\n" +
            $"Outro->Intro section match: {(sectionMatch * 100):F0}%\n" +
            $"Energy contour match: {(energyMatch * 100):F0}%" +
            (doubleDropScore.HasValue ? $"\nDrop-to-drop compatibility: {(doubleDropScore.Value * 100):F0}%" : string.Empty) +
            (recommendation != null
                ? $"\nSimilarity: {(recommendation.SimilarityScore * 100):F0}%\nHarmonic fit: {(recommendation.HarmonicScore * 100):F0}%\nTransition fit: {(recommendation.TransitionScore * 100):F0}%\nEnergy fit: {(recommendation.EnergyFitScore * 100):F0}%\nReasons: {string.Join(", ", recommendation.ReasonTags)}"
                : string.Empty);

        Bridge = new FlowBridgeInfo
        {
            BpmDeltaDisplay = bpmDeltaDisplay,
            ScorePercent = Math.Round(transitionScore * 100),
            KeyRelationDisplay = $"{KeyDisplay} \u2192 {next.KeyDisplay}",
            SimilarityPercent = recommendation != null ? Math.Round(recommendation.SimilarityScore * 100) : null,
            HarmonicPercent = recommendation != null ? Math.Round(recommendation.HarmonicScore * 100) : null,
            EnergyFitPercent = recommendation != null ? Math.Round(recommendation.EnergyFitScore * 100) : null,
            QualityLabel = compatLabel,
            KeyLabel = keyLabel,
            BreakdownDisplay = breakdownDisplay,
            ReasonSummary = reasonSummary,
            TransitionStyle = transitionStyle?.Style,
            TransitionStyleLabel = transitionStyle?.Label ?? string.Empty,
            TransitionStyleReason = transitionStyle?.Reason ?? string.Empty,
            Tooltip = tooltip,
        };
    }

    /// <summary>Applies a BPM edit made elsewhere (the Flow Builder transition editor's Tempo
    /// controls edit a separate PlaylistTrackViewModel for the loaded pair — see
    /// MixTransitionViewModel.LoadPairAsync — so this card's own copy needs an explicit push to
    /// stay in sync). Caller is responsible for calling SetBridgeTo again on this card and on
    /// whichever card bridges INTO this one, since the delta text depends on both sides.</summary>
    public void UpdateBpm(double? bpm)
    {
        Model.BPM = bpm;
        BpmDisplay = bpm.HasValue ? NumFormat.Bpm(bpm.Value) : "-";
    }

    /// <summary>Camelot wheel distance (0 = perfect match, 6 = worst clash).</summary>
    /// <summary>
    /// The key as Camelot, like the Library shows it. Analysis stores musical notation ("Am", "F#");
    /// shown raw, those also failed <see cref="CamelotDistance"/> and scored every pair as a poor
    /// key match (2026-11-28 test-drive).
    /// </summary>
    internal static string DisplayKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "-";
        var camelot = Utils.KeyConverter.ToCamelot(key);
        return string.IsNullOrEmpty(camelot) ? key.Trim() : camelot;
    }

    internal static double CamelotDistance(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a == "-" || b == "-")
            return 3.0;

        if (!TryParseCamelot(a, out int na, out bool minA) ||
            !TryParseCamelot(b, out int nb, out bool minB))
            return 3.0;

        int raw  = Math.Abs(na - nb);
        int dist = Math.Min(raw, 12 - raw);
        return dist + (minA == minB ? 0 : 1);
    }

    private static bool TryParseCamelot(string key, out int number, out bool isMinor)
    {
        number  = 0;
        isMinor = false;
        if (key.Length < 2) return false;
        char suffix = char.ToUpperInvariant(key[^1]);
        if (suffix != 'A' && suffix != 'B') return false;
        isMinor = suffix == 'A';
        return int.TryParse(key[..^1], out number) && number >= 1 && number <= 12;
    }
}

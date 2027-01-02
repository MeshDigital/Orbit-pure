using System;

namespace SLSKDONET.Models.Timeline;

/// <summary>
/// Domain-model wrapper around <see cref="SLSKDONET.Data.Entities.PlaylistTrackTransitionEntity"/> —
/// the persisted Mix transition for one adjacent track pair in a playlist.
/// </summary>
public class PlaylistTrackTransition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PlaylistId { get; set; }
    public Guid OutgoingPlaylistTrackId { get; set; }
    public Guid IncomingPlaylistTrackId { get; set; }
    public string PresetName { get; set; } = "Auto";
    public TransitionType Type { get; set; } = TransitionType.Crossfade;
    public int DurationBars { get; set; } = 16;
    public float? EchoDecayFactor { get; set; }
    public float? FilterStartFrequency { get; set; }
    public float? FilterEndFrequency { get; set; }
    public float? EqLowGain { get; set; }
    public float? EqMidGain { get; set; }
    public float? EqHighGain { get; set; }
    public float? WaveDuckDepth { get; set; }
    public bool? FilterSweepRising { get; set; }
    public bool? EqSwapLow { get; set; }
    public bool? EqSwapMid { get; set; }
    public bool? EqSwapHigh { get; set; }
    public float? EqLowCrossoverHz { get; set; }
    public float? EqHighCrossoverHz { get; set; }
    public int? LoopBars { get; set; }
    public int? LoopRepeats { get; set; }
    /// <summary>"Before" or "During" for a loop that holds the outgoing track (with <see cref="LoopBars"/> and
    /// <see cref="LoopRepeats"/>, its extra passes); null without one.</summary>
    public string? LoopPlacement { get; set; }
    /// <summary>The saved loop cue it uses, in the outgoing track's seconds; null for bars at the mix-out.</summary>
    public double? LoopStartSeconds { get; set; }
    public double? LoopEndSeconds { get; set; }

    public SLSKDONET.Engine.Transitions.HoldLoopSettings? HoldLoop
    {
        get => Enum.TryParse<SLSKDONET.Engine.Transitions.HoldLoopPlacement>(LoopPlacement, out var placement) && LoopRepeats is > 0
            ? new(placement, LoopBars ?? 4, LoopRepeats.Value, LoopStartSeconds, LoopEndSeconds)
            : null;
        set
        {
            LoopPlacement = value?.Placement.ToString();
            LoopBars = value?.Bars;
            LoopRepeats = value?.Repeats;
            LoopStartSeconds = value?.CueStart;
            LoopEndSeconds = value?.CueEnd;
        }
    }

    // Per-pair overrides of the cue-timed fader shape's points (shares of the window, 0–1).
    // Null = the point stays at the preset's own value; changing the technique or bar length
    // clears all five (see MixTransitionViewModel.ClearFaderShapeOverrides).
    public float? DjFaderIncomingStartGain { get; set; }
    public double? DjFaderRiseStart { get; set; }
    public double? DjFaderRiseEnd { get; set; }
    public double? DjFaderBassSwap { get; set; }
    public double? DjFaderOutgoingFadeStart { get; set; }

    /// <summary>True when any fader-shape point has been moved by hand for this pair.</summary>
    public bool HasDjFaderOverrides =>
        DjFaderIncomingStartGain.HasValue || DjFaderRiseStart.HasValue || DjFaderRiseEnd.HasValue ||
        DjFaderBassSwap.HasValue || DjFaderOutgoingFadeStart.HasValue;

    /// <summary>Seconds into the outgoing track where the mix-out begins — see
    /// <see cref="SLSKDONET.Engine.Transitions.TransitionEngine.OptimizeTransition"/>.</summary>
    public double? SourceTriggerSeconds { get; set; }

    /// <summary>Seconds into the incoming track where playback starts.</summary>
    public double? TargetTriggerSeconds { get; set; }

    /// <summary>
    /// Epic #517 / FO1d (#521): when true (default), this transition also answers for the same track
    /// pair in other playlists/sets unless overridden. False = "This playlist only".
    /// </summary>
    public bool UseAsPairDefault { get; set; } = true;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Bars → beats (4 beats per bar) for the DSP layer, which works in beats.</summary>
    public double DurationBeats => DurationBars * 4.0;

    /// <summary>Builds the DSP-facing model consumed by <see cref="SLSKDONET.Services.Timeline.TransitionDsp"/>.</summary>
    public TransitionModel ToTransitionModel()
    {
        var model = new TransitionModel
        {
            Type = Type,
            DurationBeats = DurationBeats,
        };

        if (EchoDecayFactor.HasValue) model.EchoDecayFactor = EchoDecayFactor.Value;
        if (FilterStartFrequency.HasValue) model.FilterStartFrequency = FilterStartFrequency.Value;
        if (FilterEndFrequency.HasValue) model.FilterEndFrequency = FilterEndFrequency.Value;
        if (WaveDuckDepth.HasValue) model.WaveDuckDepth = WaveDuckDepth.Value;
        if (FilterSweepRising.HasValue) model.FilterSweepRising = FilterSweepRising.Value;
        if (EqSwapLow.HasValue) model.EqSwapLow = EqSwapLow.Value;
        if (EqSwapMid.HasValue) model.EqSwapMid = EqSwapMid.Value;
        if (EqSwapHigh.HasValue) model.EqSwapHigh = EqSwapHigh.Value;
        if (EqLowCrossoverHz.HasValue) model.EqLowCrossoverHz = EqLowCrossoverHz.Value;
        if (EqHighCrossoverHz.HasValue) model.EqHighCrossoverHz = EqHighCrossoverHz.Value;
        if (LoopBars.HasValue) model.LoopBars = LoopBars.Value;
        if (LoopRepeats.HasValue) model.LoopRepeats = LoopRepeats.Value;
        model.HoldLoop = HoldLoop;
        // Not a stored column: the hard bass swap on the drop is what these presets are.
        // "Drop Handover" was missing here, so a saved Drop Handover blended the bass gradually.
        model.EqHardLowSwap = PresetName is "Rolling" or "Drop Sync" or "1-Bar Drop Swap" or "Drop Handover";
        model.EqHardLowSwapAtEnd = PresetName is "1-Bar Drop Swap";
        model.EqDropHandoverShape = PresetName is "Drop Handover";
        // Relaxed hands the mids over with the bass; only Custom stores the EQ flags.
        if (!EqSwapMid.HasValue && PresetName is "Relaxed") model.EqSwapMid = true;
        model.EqHardLowSwapPoint = SLSKDONET.Services.Timeline.TransitionPresetLibrary.HardLowSwapPointFor(PresetName, model.DurationBeats / 4.0);
        model.EqDjShape = DjFaderShape.ForPreset(PresetName, model.EqHardLowSwapPoint);
        // The per-pair points the DJ dragged on the overlay win over the preset's defaults.
        if (model.EqDjShape is { } presetShape)
        {
            model.EqDjShape = (HasDjFaderOverrides
                ? new DjFaderShape(
                    DjFaderIncomingStartGain ?? presetShape.IncomingStartGain,
                    DjFaderRiseStart ?? presetShape.RiseStart,
                    DjFaderRiseEnd ?? presetShape.RiseEnd,
                    DjFaderBassSwap ?? presetShape.BassSwap,
                    DjFaderOutgoingFadeStart ?? presetShape.OutgoingFadeStart)
                : presetShape).Normalised();
        }

        return model;
    }
}

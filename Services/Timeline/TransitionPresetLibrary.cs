using SLSKDONET.Models.Timeline;
using SLSKDONET.Services.Playlist;

namespace SLSKDONET.Services.Timeline;

/// <summary>
/// Maps the six Spotify-Mix-style preset names (Auto/Fade/Rise/Blend/Wave/Melt) onto a real
/// <see cref="TransitionModel"/> that <see cref="TransitionDsp"/> can build into an actual
/// NAudio sample-provider chain. "Auto" additionally consults
/// <see cref="TrackPairCompatibilityScorer"/> to pick a duration/type suited to how compatible
/// the two tracks actually are, rather than a single fixed default.
/// </summary>
public static class TransitionPresetLibrary
{
    public static readonly string[] PresetNames = { "Auto", "Drop Handover", "Rolling", "Relaxed", "Drop Sync", "1-Bar Drop Swap", "Fade", "Rise", "Blend", "Wave", "Melt", "Custom" };

    /// <summary>Presets whose timing comes from the track structure (Engine.Transitions.TransitionPlanner),
    /// not just a duration: picking one re-plans the mix-out/mix-in points.</summary>
    public static bool IsStructurePlanned(string? presetName) =>
        presetName is "Auto" or "Drop Handover" or "Rolling" or "Relaxed" or "Drop Sync" or "1-Bar Drop Swap";

    public static TransitionModel Build(string presetName, TrackPairCompatibilityScorer.PairScore? pairScore = null, int? durationBarsOverride = null)
    {
        var model = presetName switch
        {
            "Fade" => new TransitionModel { Type = TransitionType.Crossfade, DurationBeats = 16 * 4 },
            "Rise" => new TransitionModel
            {
                Type = TransitionType.FilterSweep,
                DurationBeats = 8 * 4,
                FilterSweepRising = true,
                FilterStartFrequency = 20_000f,
                FilterEndFrequency = 300f,
            },
            "Blend" => new TransitionModel { Type = TransitionType.EqSwap, DurationBeats = 16 * 4 },
            "Wave" => new TransitionModel { Type = TransitionType.WaveDuck, DurationBeats = 8 * 4, WaveDuckDepth = 0.45f },
            "Melt" or "EchoOut" => new TransitionModel
            {
                Type = TransitionType.EchoOut,
                DurationBeats = 16 * 4,
                EchoDecayFactor = 0.75f,
            },
            "Cut" => new TransitionModel
            {
                Type = TransitionType.Cut,
                DurationBeats = 1 * 4,
            },
            // Default Auto-Mix handover, as a DJ rides it: the incoming track is audible (85 %,
            // no bass) from its first beat, rises to full after half the build, takes the bass
            // three quarters in, and the outgoing track stays at full level until the incoming
            // drop, where it leaves (zero post-drop overlap).
            "Drop Handover" => new TransitionModel
            {
                Type = TransitionType.EqSwap,
                DurationBeats = 16 * 4,
                EqSwapLow = true,
                EqHardLowSwap = true,
                EqDropHandoverShape = true,
            },
            // DnB transitions (Vande Veire's auto-DJ), timed by TransitionPlanner. Rolling and Drop
            // Sync centre the window on the incoming drop and swap the bassline exactly there.
            "Rolling" => new TransitionModel { Type = TransitionType.EqSwap, DurationBeats = 32 * 4, EqSwapLow = true, EqHardLowSwap = true },
            "Drop Sync" => new TransitionModel { Type = TransitionType.EqSwap, DurationBeats = 32 * 4, EqSwapLow = true, EqHardLowSwap = true },
            // One bar out from each drop; the bass stays on the outgoing track for that bar and
            // swaps to the incoming track exactly on the impact (not at the window midpoint).
            "1-Bar Drop Swap" => new TransitionModel
            {
                Type = TransitionType.EqSwap,
                DurationBeats = 1 * 4,
                EqSwapLow = true,
                EqHardLowSwap = true,
                EqHardLowSwapAtEnd = true,
            },
            "Relaxed" => new TransitionModel { Type = TransitionType.EqSwap, DurationBeats = 16 * 4, EqSwapLow = true, EqSwapMid = true },
            _ => BuildAuto(pairScore), // "Auto" and unrecognized/"Custom" (custom overrides are applied by the caller) fall back to Auto's heuristic.
        };

        if (durationBarsOverride.HasValue)
        {
            model.DurationBeats = durationBarsOverride.Value * 4.0;
        }
        model.EqHardLowSwapPoint = HardLowSwapPointFor(presetName, model.DurationBeats / 4.0);
        model.EqDjShape = DjFaderShape.ForPreset(presetName, model.EqHardLowSwapPoint);

        return model;
    }

    /// <summary>The model for a structure plan: <see cref="Build"/>, plus the hold that lets the outgoing vocal
    /// finish. A held window can be 16 bars of run-up and 32 after the drop, so the drop is taken from the plan
    /// here, not guessed from the length.</summary>
    public static TransitionModel BuildForPlan(Engine.Transitions.TransitionPlan plan, TrackPairCompatibilityScorer.PairScore? pairScore = null)
    {
        var model = Build(plan.PresetName, pairScore, plan.DurationBars);
        if (HeldShape(plan) is { } shape)
        {
            model.EqHardLowSwapPoint = shape.BassSwap;
            model.EqDjShape = shape;
        }
        return model;
    }

    /// <summary>The fader shape of a plan that holds the outgoing track for its vocal; null for any other plan.</summary>
    public static DjFaderShape? HeldShape(Engine.Transitions.TransitionPlan plan) =>
        plan is { OutgoingHoldShare: { } hold, RunUpBars: { } runUp, DurationBars: > 0 }
            ? (DjFaderShape.DoubleDrop(runUp / (double)plan.DurationBars) with { OutgoingFadeStart = hold }).Normalised()
            : null;

    /// <summary>Bars of run-up before the drop in a long double-drop window (see
    /// <see cref="HardLowSwapPointFor"/>): both tracks phrased in 32s (they carry [IN -32] cues).</summary>
    public const int LongRunUpBars = 32;

    /// <summary>
    /// Where the bass swaps (0–1 of the window) for presets that swap it on the incoming drop. Drop
    /// Sync and Rolling centre the drop (16+16, 8+8); a window longer than 32 bars is a 32-bar run-up
    /// plus at most 16 after the drop (TransitionPlanner), so the drop — and the swap — sits 32 bars
    /// in. Null keeps the engine's default (midpoint, or the end for the 1-Bar Drop Swap).
    /// </summary>
    public static double? HardLowSwapPointFor(string? presetName, double durationBars) =>
        presetName is "Drop Sync" or "Rolling" && durationBars > LongRunUpBars + 1e-6
            ? LongRunUpBars / durationBars
            : null;

    /// <summary>
    /// Tempo-jump threshold above which beat-matched blending is replaced by an echo-out or cut
    /// fallback (matches <see cref="Engine.Transitions.TransitionEngine"/>'s 6 % threshold).
    /// </summary>
    public const double TempoJumpThreshold = 0.06;

    /// <summary>
    /// Returns true when an automatic pair lacks a beat grid on either side, has a grid whose beats
    /// aren't spaced at its BPM (raw beat-tracker output: syncing to that BPM slides off the beat
    /// within a few bars, #910), or exceeds the 6 % tempo-jump threshold. Playback then falls back
    /// to an echo-out or cut transition instead of attempting a beat-locked EQ blend (Epic #517 / #528).
    /// </summary>
    public static bool RequiresUnreadyFallback(
        Engine.Transitions.TrackStructure? outgoing,
        Engine.Transitions.TrackStructure? incoming,
        double? fallbackOutgoingBpm = null,
        double? fallbackIncomingBpm = null)
    {
        if (outgoing is null || incoming is null) return true;
        if (outgoing.BeatGrid is not { Count: > 0 } || incoming.BeatGrid is not { Count: > 0 }) return true;
        if (!outgoing.GridHoldsBpm || !incoming.GridHoldsBpm) return true;

        double outBpm = outgoing.Bpm > 0 ? outgoing.Bpm : (fallbackOutgoingBpm ?? 0);
        double inBpm = incoming.Bpm > 0 ? incoming.Bpm : (fallbackIncomingBpm ?? 0);
        // Folded like the player's tempo sync: 87 vs 174 BPM beat-matches, it isn't a tempo jump (#610).
        if (outBpm > 0 && inBpm > 0 && Engine.Transitions.TempoFold.RelativeDifference(outBpm, inBpm) > TempoJumpThreshold)
            return true;

        return false;
    }

    /// <summary>
    /// Builds the clean EchoOut fallback used when a pair lacks a beat grid or jumps more than 6 %
    /// in tempo.
    /// </summary>
    public static TransitionModel BuildUnreadyFallback() => new()
    {
        Type = TransitionType.EchoOut,
        DurationBeats = 4 * 4,
        EchoDecayFactor = 0.72f,
    };

    private static TransitionModel BuildAuto(TrackPairCompatibilityScorer.PairScore? pairScore)
    {
        // No analysis data for the pair yet — safe, generic default.
        if (pairScore is not { } score)
        {
            return new TransitionModel { Type = TransitionType.Crossfade, DurationBeats = 16 * 4 };
        }

        // Highly compatible (harmonically locked, similar energy): a long, smooth crossfade
        // reads as the "natural" choice. Low compatibility: shorter, more decisive handoff.
        return score.CombinedScore switch
        {
            >= 70 => new TransitionModel { Type = TransitionType.Crossfade, DurationBeats = 16 * 4 },
            >= 45 => new TransitionModel { Type = TransitionType.EqSwap, DurationBeats = 8 * 4 },
            _ => new TransitionModel { Type = TransitionType.Crossfade, DurationBeats = 4 * 4 },
        };
    }

    /// <summary>
    /// Maps the DSP-facing <see cref="TransitionType"/> (Cut/Crossfade/EchoOut/FilterSweep/EqSwap/WaveDuck)
    /// onto <see cref="SLSKDONET.Services.Audio.TransitionType"/>, the smaller vocabulary
    /// <see cref="SLSKDONET.Services.Audio.TransitionEngine"/>'s automation-curve math understands —
    /// used for both the Mix editor's waveform overlay curves and AudioPlayerService's live
    /// per-tick gain during real playback. EchoOut/WaveDuck each have a dedicated automation
    /// curve (echo taps / duck pulses) approximating their real TransitionDsp provider's math.
    /// </summary>
    public static SLSKDONET.Services.Audio.TransitionType ToAutomationType(this TransitionType type) => type switch
    {
        TransitionType.Cut => SLSKDONET.Services.Audio.TransitionType.Cut,
        TransitionType.Crossfade => SLSKDONET.Services.Audio.TransitionType.Crossfade,
        TransitionType.FilterSweep => SLSKDONET.Services.Audio.TransitionType.FilterSweep,
        TransitionType.EqSwap => SLSKDONET.Services.Audio.TransitionType.EqSwap,
        TransitionType.EchoOut => SLSKDONET.Services.Audio.TransitionType.EchoOut,
        TransitionType.WaveDuck => SLSKDONET.Services.Audio.TransitionType.WaveDuck,
        _ => SLSKDONET.Services.Audio.TransitionType.Crossfade,
    };

    /// <summary>Applies custom-mode overrides (nullable fields — only present ones replace the preset default) on top of a built model.</summary>
    public static void ApplyCustomOverrides(
        TransitionModel model,
        float? echoDecayFactor, float? filterStartFrequency, float? filterEndFrequency,
        float? waveDuckDepth = null, bool? filterSweepRising = null,
        bool? eqSwapLow = null, bool? eqSwapMid = null, bool? eqSwapHigh = null,
        float? eqLowCrossoverHz = null, float? eqHighCrossoverHz = null,
        bool? loopEnabled = null, int? loopBars = null, int? loopRepeats = null)
    {
        if (echoDecayFactor.HasValue) model.EchoDecayFactor = echoDecayFactor.Value;
        if (filterStartFrequency.HasValue) model.FilterStartFrequency = filterStartFrequency.Value;
        if (filterEndFrequency.HasValue) model.FilterEndFrequency = filterEndFrequency.Value;
        if (waveDuckDepth.HasValue) model.WaveDuckDepth = waveDuckDepth.Value;
        if (filterSweepRising.HasValue) model.FilterSweepRising = filterSweepRising.Value;
        if (eqSwapLow.HasValue) model.EqSwapLow = eqSwapLow.Value;
        if (eqSwapMid.HasValue) model.EqSwapMid = eqSwapMid.Value;
        if (eqSwapHigh.HasValue) model.EqSwapHigh = eqSwapHigh.Value;
        if (eqLowCrossoverHz.HasValue) model.EqLowCrossoverHz = eqLowCrossoverHz.Value;
        if (eqHighCrossoverHz.HasValue) model.EqHighCrossoverHz = eqHighCrossoverHz.Value;
        // Loop is a distinct TransitionType (not a flag layered on top of another preset's type,
        // matching how every other Custom-mode effect here already works — Crossfade/EchoOut/
        // FilterSweep/EqSwap/WaveDuck are all mutually exclusive Type selections too), so enabling
        // it switches Type outright rather than adding an orthogonal field.
        if (loopEnabled == true) model.Type = TransitionType.DoubleDrop;
        if (loopBars.HasValue) model.LoopBars = loopBars.Value;
        if (loopRepeats.HasValue) model.LoopRepeats = loopRepeats.Value;
    }
}

using System;
using SLSKDONET.Data.Entities;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>What <see cref="GridHitAligner"/> did with a grid.</summary>
public enum GridHitOutcome
{
    /// <summary>No single tempo, or too short to say anything.</summary>
    NotChecked,
    /// <summary>The drums don't say clearly where the hits are; the grid stays.</summary>
    Unclear,
    /// <summary>Measured and left where it is: it was already on the hits, or it is yours or Rekordbox's.</summary>
    Kept,
    /// <summary>ORBIT's own grid sat beside the hits and is now on them.</summary>
    Moved,
}

/// <summary>Puts ORBIT's own grids on the hits (<see cref="GridHitCheck"/>) and notes for every grid how far off it is.</summary>
public static class GridHitAligner
{
    /// <summary>Closer than this isn't worth moving a grid for: it is what the measuring itself may be off.</summary>
    private const double Enough = 0.003;

    /// <param name="mono">The track as the player plays it: see <see cref="AudioIngestionPipeline.PlayerDecodesItself"/>.</param>
    public static GridHitOutcome Correct(AudioFeaturesEntity features, float[] mono, int sampleRate)
    {
        features.GridHitMs = null;
        var beats = BeatGridFitter.ParseTicks(features.BeatGridJson);
        if (features.IsVariableTempo || !BeatGridFitter.HoldsBpm(beats, features.Bpm)) return GridHitOutcome.NotChecked;
        if (GridHitCheck.Measure(mono, sampleRate, beats) is not { } hits) return GridHitOutcome.Unclear;

        bool slides = hits.PerBeat != 0;
        bool own = !GridWriteRules.IsUserOwned(features) && features.GridSource != GridWriteRules.SourceRekordbox;
        if (!own || (!slides && Math.Abs(hits.Offset) <= Enough))
        {
            // One number can't describe a grid that slides along the hits, so then nothing is confirmed.
            features.GridHitMs = slides ? null : Math.Round(hits.Offset * 1000, 1);
            return slides ? GridHitOutcome.Unclear : GridHitOutcome.Kept;
        }
        if (!BeatGridFitter.MoveOntoHits(features, hits.Offset, hits.PerBeat)) return GridHitOutcome.Unclear;
        features.GridHitMs = 0;
        return GridHitOutcome.Moved;
    }
}

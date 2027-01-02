using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.Rekordbox;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>What <see cref="HalfBeatGridCorrector"/> did with a grid.</summary>
public enum HalfBeatOutcome
{
    /// <summary>Nothing to decide: the user's or Rekordbox's grid, no conflict, or a tempo the check isn't reliable at.</summary>
    NotChecked,
    /// <summary>The drums are on ORBIT's grid, or don't clearly say otherwise.</summary>
    Kept,
    /// <summary>Rekordbox's grid is half a beat away and the drums are on it.</summary>
    TookRekordbox,
    /// <summary>The drums are halfway between ORBIT's beats, so the grid moved half a beat.</summary>
    Moved,
    /// <summary>Rekordbox's grid is half a beat away and the drums don't say which is right: kept, marked for review.</summary>
    Unsure,
}

/// <summary>
/// Corrects a grid that sits exactly half a beat off (accuracy plan AC3). A quarter of the grids with
/// Rekordbox's BPM were half a beat from Rekordbox's own, and neither side is always right: at 115-155 BPM
/// the drums were on Rekordbox's grid nine times out of ten, at drum &amp; bass tempo on ORBIT's
/// (Tests/CueBenchmark --half-beat, 2026-12-28). So the audio decides (<see cref="HalfBeatCheck"/>).
/// </summary>
public static class HalfBeatGridCorrector
{
    /// <summary>Tempos at which a grid is moved without a second opinion. Elsewhere ORBIT's grids are rarely half a
    /// beat off, or the check is wrong too often, so it would do as much harm as good.</summary>
    public const double AloneFromBpm = 115, AloneToBpm = 155;
    private const float UnsureConfidence = 0.5f; // below GridWriteRules.ReviewThreshold

    /// <summary>Whether <see cref="Correct"/> could change this grid; false saves decoding the file.</summary>
    public static bool NeedsAudio(AudioFeaturesEntity features, IReadOnlyList<RekordboxBeat>? rekordbox)
    {
        if (GridWriteRules.IsUserOwned(features) || features.GridSource == GridWriteRules.SourceRekordbox || features.IsVariableTempo) return false;
        var beats = BeatGridFitter.ParseTicks(features.BeatGridJson);
        return beats.Length >= HalfBeatCheck.MinBeats && Compare(features, beats, rekordbox) switch
        {
            Relation.HalfBeatApart => true,
            Relation.Agrees => false,
            _ => features.Bpm is >= (float)AloneFromBpm and < (float)AloneToBpm,
        };
    }

    public static HalfBeatOutcome Correct(AudioFeaturesEntity features, IReadOnlyList<RekordboxBeat>? rekordbox, float[] mono, int sampleRate)
    {
        if (!NeedsAudio(features, rekordbox)) return HalfBeatOutcome.NotChecked;
        var beats = BeatGridFitter.ParseTicks(features.BeatGridJson);

        if (Compare(features, beats, rekordbox) == Relation.HalfBeatApart)
        {
            var times = rekordbox!.Select(b => b.TimeSeconds).ToArray();
            if (HalfBeatCheck.Measure(mono, sampleRate, times) is not { } theirs) return HalfBeatOutcome.NotChecked;
            double score = HalfBeatCheck.Score(theirs);
            if (score >= HalfBeatCheck.SureBetweenTwo)
                return BeatGridFitter.WriteRekordboxGrid(features, rekordbox!, times) ? HalfBeatOutcome.TookRekordbox : HalfBeatOutcome.Kept;
            if (score <= -HalfBeatCheck.SureBetweenTwo) return HalfBeatOutcome.Kept;
            if (features.GridConfidence is null or > UnsureConfidence) features.GridConfidence = UnsureConfidence;
            return HalfBeatOutcome.Unsure;
        }

        if (HalfBeatCheck.Measure(mono, sampleRate, beats) is not { } own) return HalfBeatOutcome.NotChecked;
        return HalfBeatCheck.Score(own) <= -HalfBeatCheck.SureAlone && BeatGridFitter.MoveHalfABeat(features)
            ? HalfBeatOutcome.Moved
            : HalfBeatOutcome.Kept;
    }

    private enum Relation { Unknown, Agrees, HalfBeatApart }

    private static Relation Compare(AudioFeaturesEntity features, IReadOnlyList<double> beats, IReadOnlyList<RekordboxBeat>? rekordbox)
    {
        if (rekordbox is null || rekordbox.Count < HalfBeatCheck.MinBeats) return Relation.Unknown;
        if (features.TrackDuration > 0 && rekordbox[^1].TimeSeconds > features.TrackDuration + 2) return Relation.Unknown; // a longer file
        var bpms = rekordbox.Select(b => b.Bpm).OrderBy(b => b).ToList();
        if (System.Math.Abs(bpms[bpms.Count / 2] - features.Bpm) > 0.05) return Relation.Unknown;
        double offset = System.Math.Abs(BeatGridFitter.MedianOffsetBeats(beats, rekordbox.Select(b => b.TimeSeconds).ToArray()));
        return offset > 0.4 ? Relation.HalfBeatApart : offset < 0.15 ? Relation.Agrees : Relation.Unknown;
    }
}

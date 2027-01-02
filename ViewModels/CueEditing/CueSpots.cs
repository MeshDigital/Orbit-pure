using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;

namespace SLSKDONET.ViewModels;

/// <summary>A place in the track where a cue usually belongs.</summary>
/// <param name="IsDrop">A drop: what the other spots count down to.</param>
/// <param name="HasCue">A cue already stands here.</param>
public readonly record struct CueSpot(double Seconds, string Label, bool IsDrop, bool HasCue);

/// <summary>
/// Finds the places on a track where a DJ usually wants a cue: the drops, 32 and 16 bars before them, and where each
/// section starts. All of them on the beat grid, so going to one is enough: nothing left to line up by eye.
/// </summary>
public static class CueSpots
{
    private static readonly int[] CountdownBars = { 32, 16 };

    /// <param name="beats">The beat list of a track whose tempo changes; null when one tempo fits all of it.</param>
    public static IReadOnlyList<CueSpot> Find(IReadOnlyList<PhraseSegment> phrases, IEnumerable<OrbitCue> cues,
        double bpm, double offset, double duration, IReadOnlyList<double>? beats = null)
    {
        if (bpm <= 0 || duration <= 0) return Array.Empty<CueSpot>();
        double beat = 60.0 / bpm;
        var placed = cues.Where(c => !c.IsLoop).ToList();
        bool listed = beats is { Count: > 1 };

        double Snap(double seconds) => listed ? beats![Nearest(beats, seconds)] : CueForgeGrid.Snap(seconds, bpm, offset, 4);
        double? Before(double seconds, int bars)
        {
            if (!listed) return seconds - bars * 4 * beat;
            int index = Nearest(beats!, seconds) - bars * 4;
            return index >= 0 ? beats![index] : null;
        }

        // Your own drops count; the analysis's are for a track that has none yet.
        var drops = placed.Where(c => c.Role == CueRole.Drop).Select(c => c.Timestamp).OrderBy(t => t).ToList();
        if (drops.Count == 0)
            drops = phrases.Where(p => PhraseSourceResolver.TypeFromLabel(p.Label) == PhraseType.Drop)
                .Select(p => Snap(p.Start)).OrderBy(t => t).ToList();

        // Most telling first: a section that starts where a drop or a countdown is, is that same spot.
        var found = new List<(double Seconds, string Label, bool IsDrop)>();
        void Add(double seconds, string label, bool isDrop)
        {
            if (seconds < 0 || seconds >= duration || found.Any(f => Math.Abs(f.Seconds - seconds) < 2 * beat)) return;
            found.Add((seconds, label, isDrop));
        }
        for (int i = 0; i < drops.Count; i++) Add(drops[i], $"Drop {i + 1}", true);
        foreach (double drop in drops)
            foreach (int bars in CountdownBars)
                if (Before(drop, bars) is { } at) Add(at, $"−{bars}", false);
        foreach (var phrase in phrases)
            Add(Snap(phrase.Start), string.IsNullOrWhiteSpace(phrase.Label) ? "Section" : phrase.Label.Trim(), false);

        return found.OrderBy(f => f.Seconds)
            .Select(f => new CueSpot(f.Seconds, f.Label, f.IsDrop, placed.Any(c => Math.Abs(c.Timestamp - f.Seconds) < beat / 2)))
            .ToList();
    }

    private static int Nearest(IReadOnlyList<double> beats, double seconds)
    {
        int low = 0, high = beats.Count - 1;
        while (high - low > 1)
        {
            int middle = (low + high) / 2;
            if (beats[middle] <= seconds) low = middle; else high = middle;
        }
        return seconds - beats[low] <= beats[high] - seconds ? low : high;
    }
}

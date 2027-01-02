using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models;

namespace SLSKDONET.Services.Playlist;

/// <summary>What a better order would do for the tempo of a mix.</summary>
/// <param name="Ordered">Every track that was asked about, in the smoother order.</param>
/// <param name="Changes">Track changes from the first track that plays to the end of the list.</param>
/// <param name="JumpsBefore">Changes too far apart in tempo to beat-match, in the order as it is.</param>
/// <param name="JumpsAfter">The same in <paramref name="Ordered"/>.</param>
/// <param name="LargestFrom">BPM before the largest jump in the order as it is.</param>
/// <param name="LargestTo">BPM after it.</param>
public sealed record MixFlowPlan(IReadOnlyList<PlaylistTrack> Ordered, int Changes, int JumpsBefore, int JumpsAfter,
    double LargestFrom, double LargestTo)
{
    /// <summary>Worth interrupting someone for: two jumps fewer, or one in a short list.</summary>
    public bool IsWorthwhile => JumpsBefore - JumpsAfter >= 2 || (JumpsBefore > JumpsAfter && JumpsBefore * 5 >= Changes);
}

/// <summary>
/// Checks the tempo flow of a list when a mix starts, and works out a smoother order (AC5). It only plans: the
/// playlist itself is never changed.
/// </summary>
public sealed class MixFlowPlanner
{
    /// <summary>Above this the player can't tempo-match two tracks, so the beats don't line up in the mix.</summary>
    public const double MaxMatchedGap = AudioPlayerService.MaxTempoSyncRatio;

    private readonly PlaylistOptimizer _optimizer;

    public MixFlowPlanner(PlaylistOptimizer optimizer) => _optimizer = optimizer;

    /// <summary>Null when there is nothing to improve, or the list is longer than the optimizer takes.</summary>
    /// <param name="startId">The track the mix starts with. It and everything before it stay where they are.</param>
    public async Task<MixFlowPlan?> PlanAsync(IReadOnlyList<PlaylistTrack> tracks, Guid? startId = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        // A track that is in the list twice is planned once; its other plays follow at the end, not back to back.
        var firstPlay = new Dictionary<string, PlaylistTrack>(StringComparer.Ordinal);
        var rest = new List<PlaylistTrack>();
        var start = startId is Guid id ? tracks.FirstOrDefault(t => t.Id == id) : null;
        var played = start is null ? [] : tracks.TakeWhile(t => t.Id != start.Id).ToList();
        var toPlay = tracks.Skip(played.Count).ToList();
        foreach (var track in toPlay)
            if (string.IsNullOrEmpty(track.TrackUniqueHash) || !firstPlay.TryAdd(track.TrackUniqueHash, track))
                rest.Add(track);
        if (firstPlay.Count < 3 || firstPlay.Count > PlaylistOptimizer.MaxOptimizeTracks) return null;

        var result = await _optimizer.OptimizeAsync(firstPlay.Keys,
            new PlaylistOptimizerOptions { StartTrackHash = start?.TrackUniqueHash }, ct).ConfigureAwait(false);
        var ordered = result.OrderedHashes.Select(h => firstPlay[h]).Concat(rest).ToList();

        var before = Measure(toPlay, result.BpmByHash);
        var after = Measure(ordered, result.BpmByHash);
        return before.Jumps > after.Jumps
            ? new MixFlowPlan([.. played, .. ordered], toPlay.Count - 1, before.Jumps, after.Jumps, before.From, before.To)
            : null;
    }

    private static (int Jumps, double From, double To) Measure(IReadOnlyList<PlaylistTrack> tracks, IReadOnlyDictionary<string, double> bpm)
    {
        double Of(PlaylistTrack t) => bpm.TryGetValue(t.TrackUniqueHash ?? string.Empty, out var b) && b > 0 ? b : t.BPM ?? 0;

        int jumps = 0;
        double largest = 0, from = 0, to = 0;
        for (int i = 1; i < tracks.Count; i++)
        {
            double a = Of(tracks[i - 1]), b = Of(tracks[i]);
            double gap = TempoFold.RelativeDifference(a, b); // 87 and 174 are the same tempo; 0 when unknown
            if (gap <= MaxMatchedGap) continue;
            jumps++;
            if (gap > largest) (largest, from, to) = (gap, a, b);
        }
        return (jumps, from, to);
    }
}

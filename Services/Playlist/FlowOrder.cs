using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace SLSKDONET.Services.Playlist;

/// <summary>
/// Finds a cheap play order through a full cost table (cost[a, b] = playing b right after a). A greedy path
/// (always the cheapest next track) leaves the misfits for last, so it is improved afterwards until no single
/// move helps. Pure and deterministic: the same table gives the same order.
/// </summary>
public static class FlowOrder
{
    private const double Epsilon = 1e-9;
    private const int MaxPasses = 40;
    private const int MaxStartsTried = 24;

    /// <param name="cost">Square table; costs may differ per direction.</param>
    /// <param name="start">The track that must come first, or -1 for any.</param>
    /// <param name="positionCost">[track, position]: what it costs to play a track at that place in the set (an
    /// energy curve). Null = the place doesn't matter.</param>
    public static int[] Order(double[,] cost, int start = -1, double[,]? positionCost = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cost);
        int n = cost.GetLength(0);
        if (n <= 1) return Enumerable.Range(0, n).ToArray();

        int[]? best = null;
        double bestTotal = double.MaxValue;
        foreach (var first in start >= 0 ? new[] { start } : Starts(n))
        {
            ct.ThrowIfCancellationRequested();
            var path = Greedy(cost, first, positionCost);
            double total = Total(path, cost, positionCost);
            if (total < bestTotal - Epsilon) (best, bestTotal) = (path, total);
        }

        int movableFrom = start >= 0 ? 1 : 0;
        for (int pass = 0; pass < MaxPasses; pass++)
        {
            bool improved = positionCost is null
                ? ReverseParts(best!, cost, movableFrom, ct) | MoveParts(best!, cost, movableFrom, ct)
                : SwapTracks(best!, cost, positionCost, movableFrom, ct);
            if (!improved) break;
        }
        return best!;
    }

    public static double Total(IReadOnlyList<int> path, double[,] cost, double[,]? positionCost = null)
    {
        double total = 0;
        for (int i = 0; i < path.Count; i++)
        {
            if (i > 0) total += cost[path[i - 1], path[i]];
            if (positionCost is not null) total += positionCost[path[i], i];
        }
        return total;
    }

    private static IEnumerable<int> Starts(int n) =>
        n <= MaxStartsTried ? Enumerable.Range(0, n) : Enumerable.Range(0, MaxStartsTried).Select(i => i * n / MaxStartsTried);

    private static int[] Greedy(double[,] cost, int first, double[,]? positionCost)
    {
        int n = cost.GetLength(0);
        var path = new int[n];
        var used = new bool[n];
        path[0] = first;
        used[first] = true;
        for (int i = 1; i < n; i++)
        {
            int pick = -1;
            double pickCost = double.MaxValue;
            for (int c = 0; c < n; c++)
            {
                if (used[c]) continue;
                double value = cost[path[i - 1], c] + (positionCost?[c, i] ?? 0);
                if (pick < 0 || value < pickCost) (pick, pickCost) = (c, value);
            }
            path[i] = pick;
            used[pick] = true;
        }
        return path;
    }

    private static double Edge(int[] path, double[,] cost, int from, int to) =>
        from < 0 || to >= path.Length ? 0 : cost[path[from], path[to]];

    /// <summary>Plays a stretch of the set backwards where that is cheaper.</summary>
    private static bool ReverseParts(int[] path, double[,] cost, int from, CancellationToken ct)
    {
        int n = path.Length;
        var forward = new double[n];
        var backward = new double[n];
        void Sum()
        {
            for (int i = 1; i < n; i++)
            {
                forward[i] = forward[i - 1] + cost[path[i - 1], path[i]];
                backward[i] = backward[i - 1] + cost[path[i], path[i - 1]];
            }
        }

        Sum();
        bool improved = false;
        for (int i = from; i < n - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (int j = i + 1; j < n; j++)
            {
                double before = Edge(path, cost, i - 1, i) + forward[j] - forward[i] + Edge(path, cost, j, j + 1);
                double after = Edge(path, cost, i - 1, j) + backward[j] - backward[i] + Edge(path, cost, i, j + 1);
                if (after >= before - Epsilon) continue;
                Array.Reverse(path, i, j - i + 1);
                Sum();
                improved = true;
            }
        }
        return improved;
    }

    /// <summary>Moves one to three neighbouring tracks to another place where that is cheaper.</summary>
    private static bool MoveParts(int[] path, double[,] cost, int from, CancellationToken ct)
    {
        int n = path.Length;
        bool improved = false;
        for (int length = 1; length <= 3; length++)
        {
            for (int i = from; i + length <= n; i++)
            {
                ct.ThrowIfCancellationRequested();
                int last = i + length - 1;
                double removed = Edge(path, cost, i - 1, i) + Edge(path, cost, last, last + 1)
                                 - (i > 0 && last + 1 < n ? cost[path[i - 1], path[last + 1]] : 0);
                int target = -1;
                double gain = Epsilon;
                // "after" = the track the part would follow; -1 = the very start.
                for (int after = from - 1; after < n; after++)
                {
                    if (after >= i - 1 && after <= last) continue;
                    double added = (after >= 0 ? cost[path[after], path[i]] : 0)
                                   + (after + 1 < n ? cost[path[last], path[after + 1]] : 0)
                                   - Edge(path, cost, after, after + 1);
                    if (removed - added > gain) (gain, target) = (removed - added, after);
                }
                if (gain <= Epsilon) continue;

                var part = path.AsSpan(i, length).ToArray();
                if (target < i)
                {
                    Array.Copy(path, target + 1, path, target + 1 + length, i - target - 1);
                    part.CopyTo(path, target + 1);
                }
                else
                {
                    Array.Copy(path, last + 1, path, i, target - last);
                    part.CopyTo(path, target - length + 1);
                }
                improved = true;
            }
        }
        return improved;
    }

    /// <summary>With an energy curve every other move shifts the whole set along it, so only swaps are tried.</summary>
    private static bool SwapTracks(int[] path, double[,] cost, double[,] positionCost, int from, CancellationToken ct)
    {
        int n = path.Length;
        double Around(int i, int j)
        {
            double sum = Edge(path, cost, i - 1, i) + Edge(path, cost, i, i + 1) + Edge(path, cost, j, j + 1);
            if (j - 1 != i) sum += Edge(path, cost, j - 1, j);
            return sum + positionCost[path[i], i] + positionCost[path[j], j];
        }

        bool improved = false;
        for (int i = from; i < n - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (int j = i + 1; j < n; j++)
            {
                double before = Around(i, j);
                (path[i], path[j]) = (path[j], path[i]);
                if (Around(i, j) < before - Epsilon) improved = true;
                else (path[i], path[j]) = (path[j], path[i]);
            }
        }
        return improved;
    }
}

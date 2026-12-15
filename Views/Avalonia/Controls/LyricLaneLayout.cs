using System;
using System.Collections.Generic;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Decides which lyric lines are written out in <see cref="LyricLaneControl"/>. No UI, so it can be tested.</summary>
public static class LyricLaneLayout
{
    private const double TextInset = 4;
    private const double TextGap = 8;
    private const double MinTrimmedWidth = 64;

    /// <summary>
    /// Which lines get their words drawn, and where. Lines that don't fit between their neighbours are left out
    /// (their tick stays) instead of all being cut to a few letters, so what is shown can be read. The line being
    /// sung always shows.
    /// </summary>
    /// <param name="starts">Each line's x, ascending.</param>
    /// <param name="widths">Each line's natural width; 0 for a line without words.</param>
    public static List<(int Index, double X, double Room)> Place(
        IReadOnlyList<double> starts, IReadOnlyList<double> widths, int active, double viewWidth)
    {
        var placed = new List<(int, double, double)>();
        bool activeShown = active >= 0 && widths[active] > 0 && starts[active] <= viewWidth;
        double activeX = activeShown ? Math.Max(starts[active], 0) + TextInset : double.MaxValue;
        double free = 0; // the first x that isn't taken yet
        for (int i = 0; i < starts.Count; i++)
        {
            if (widths[i] <= 0) continue;
            double x = starts[i] + TextInset;
            if (i == active)
            {
                if (!activeShown) continue;
                double room = Math.Min(widths[i], viewWidth - activeX - TextInset);
                if (room <= 0) continue;
                placed.Add((i, activeX, room));
                free = activeX + room + TextGap;
                continue;
            }
            // A line that started left of the view is over, or it would be the active one.
            if (starts[i] < 0 || x < free) continue;
            double limit = i < active ? Math.Min(activeX - TextGap, viewWidth - TextInset) : viewWidth - TextInset;
            double available = limit - x;
            if (available < widths[i] && available < MinTrimmedWidth) continue;
            double used = Math.Min(widths[i], available);
            placed.Add((i, x, used));
            free = x + used + TextGap;
        }
        return placed;
    }
}

using System;
using System.Collections.Generic;
using Avalonia;

namespace SLSKDONET.Services.Shell;

/// <summary>Where the mini player goes on screen.</summary>
public static class MiniPlayerPlacement
{
    private const int EdgeGap = 16;

    /// <summary>
    /// The saved spot, moved just far enough to be fully on the screen it overlaps most. The bottom right corner of
    /// the main screen when there is no saved spot, or its monitor is gone.
    /// </summary>
    public static PixelPoint Resolve(PixelPoint? saved, PixelSize size, IReadOnlyList<PixelRect> screens, PixelRect primary)
    {
        if (saved is { } spot)
        {
            var window = new PixelRect(spot, size);
            long best = 0;
            PixelRect? on = null;
            foreach (var screen in screens)
            {
                var shared = screen.Intersect(window);
                long area = (long)Math.Max(0, shared.Width) * Math.Max(0, shared.Height);
                if (area > best) (best, on) = (area, screen);
            }
            if (on is { } home) return Inside(spot, size, home);
        }
        return Inside(new PixelPoint(primary.Right - size.Width - EdgeGap, primary.Bottom - size.Height - EdgeGap), size, primary);
    }

    private static PixelPoint Inside(PixelPoint p, PixelSize size, PixelRect screen) => new(
        Math.Clamp(p.X, screen.X, Math.Max(screen.X, screen.Right - size.Width)),
        Math.Clamp(p.Y, screen.Y, Math.Max(screen.Y, screen.Bottom - size.Height)));
}

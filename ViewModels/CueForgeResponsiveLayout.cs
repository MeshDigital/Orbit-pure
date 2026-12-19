using System;

namespace SLSKDONET.ViewModels;

/// <summary>Size-threshold policy for Cue Forge; independent of render DPI or display scaling.</summary>
public static class CueForgeResponsiveLayout
{
    public const double TabbedWidthThreshold = 1000;
    public const double CompactToolbarWidthThreshold = 860;

    /// <summary>The dock never gets smaller than this: two rows of pads, or about four cue rows.</summary>
    public const double MinDockHeight = 200;
    public const double MaxDockHeight = 900;

    /// <summary>The detail waveform keeps at least this much before the dock gives way.</summary>
    public const double MinWaveformHeight = 120;

    public static bool UseTabs(double centerWidth) => centerWidth < TabbedWidthThreshold;

    public static bool UseCompactToolbar(double workspaceWidth) =>
        workspaceWidth > 0 && workspaceWidth < CompactToolbarWidthThreshold;

    /// <summary>
    /// How tall the dock is, given the room left for the waveform and the dock together. It is the
    /// height you chose when that fits next to a usable waveform, otherwise smaller, but never under
    /// <see cref="MinDockHeight"/>: a short window shrinks the dock, it no longer hides it (it used to
    /// close below 700 px, so on a laptop your cues were out of sight).
    /// </summary>
    public static double DockHeight(double roomForWaveformAndDock, double preferred) =>
        Math.Max(MinDockHeight, Math.Min(preferred, roomForWaveformAndDock - MinWaveformHeight));

    /// <summary>The dock's height before you ever drag it: about 40% of the room, 240–400 px, so a big
    /// screen gives the cue list and the Generate tab room instead of a 500 px tall waveform.</summary>
    public static double AutoDockHeight(double roomForWaveformAndDock) =>
        Math.Clamp(Math.Round(roomForWaveformAndDock * 0.4), 240, 400);
}

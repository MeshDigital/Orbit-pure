using System;

namespace SLSKDONET.ViewModels;

/// <summary>Size-threshold policy for Cue Forge; independent of render DPI or display scaling.</summary>
public static class CueForgeResponsiveLayout
{
    public const double TabbedWidthThreshold = 1000;
    public const double CompactToolbarWidthThreshold = 860;
    /// <summary>Under this the toolbar uses smaller gaps, so every control still fits one row beside the
    /// track list on a 1440 px laptop.</summary>
    public const double TightToolbarWidthThreshold = 1200;

    /// <summary>All pads and the loop row; the dock's starting height on a laptop.</summary>
    public const double MinAutoDockHeight = 184;
    /// <summary>The tab strip above the panels in a narrow workspace; the loop row was cut off without it.</summary>
    public const double TabStripHeight = 44;

    /// <summary>The dock never gets smaller than this: two rows of pads, or about four cue rows.</summary>
    public const double MinDockHeight = 184;
    public const double MaxDockHeight = 900;

    /// <summary>The detail waveform keeps at least this much before the dock gives way.</summary>
    public const double MinWaveformHeight = 120;

    /// <summary>The side panel beside the cue list: a little narrower on a 1366 px laptop, where the cue names had no room.</summary>
    public static double InspectorWidth(double workspaceWidth) => workspaceWidth < 1100 ? 280 : 320;

    public static bool UseTabs(double centerWidth) => centerWidth < TabbedWidthThreshold;

    /// <summary>V2 gives up the toolbar's words sooner: a second row there costs a track its waveform.</summary>
    public static bool UseCompactToolbar(double workspaceWidth, bool stage = false) =>
        workspaceWidth > 0 && workspaceWidth < (stage ? 1100 : CompactToolbarWidthThreshold);

    /// <summary>From here the header has room for "Back to Library · All Tracks" in words beside a title.</summary>
    public const double HeaderRoomForReturnText = 560;

    /// <summary>Under this the "Good, next track" button says only "Good", so the title keeps its place.</summary>
    public const double HeaderWidthForGoodNext = 1050;

    /// <summary>The widest the title may be so the track facts fit beside it; under 160 px it is no longer
    /// readable, so it takes its own row instead.</summary>
    public static double TitleWidth(double room) => room < 160 ? 420 : Math.Min(420, room);

    public static bool UseTightToolbar(double workspaceWidth) =>
        workspaceWidth >= CompactToolbarWidthThreshold && workspaceWidth < TightToolbarWidthThreshold;

    /// <summary>
    /// How tall the dock is, given the room left for the waveform and the dock together. It is the
    /// height you chose when that fits next to a usable waveform, otherwise smaller, but never under
    /// <see cref="MinDockHeight"/>: a short window shrinks the dock, it no longer hides it (it used to
    /// close below 700 px, so on a laptop your cues were out of sight).
    /// </summary>
    public static double DockHeight(double roomForWaveformAndDock, double preferred, bool twoTracks = false) =>
        twoTracks ? Math.Max(MinDockHeightForTwo, Math.Min(preferred, roomForWaveformAndDock - MinTwoWaveformsHeight))
        : Math.Max(MinDockHeight, Math.Min(preferred, roomForWaveformAndDock - MinWaveformHeight));

    /// <summary>The same for two tracks above each other (Cue Forge V2), each with its ruler and the top one with its lanes.</summary>
    public const double MinTwoWaveformsHeight = 240;
    /// <summary>Two waveforms come before the tools, which scroll.</summary>
    public const double MinDockHeightForTwo = 120;

    /// <summary>Under this V2's row above the waveform leaves out its little pictures.</summary>
    public static bool UseNarrowStageBar(double width) => width < 1200;

    /// <summary>"From …" and "Into …" beside the row's middle part, given the room it leaves for both.</summary>
    public static double StageSideWidth(double room) => Math.Clamp(Math.Floor(room / 2) - 12, 104, 200);

    // ── The workbench: every tool of one track (Cue Forge V2) ──────────────

    /// <summary>Under this the tools go below the selected cue instead of beside it.</summary>
    public static bool StacksWorkbench(double width) => width < 720;

    /// <summary>The selected cue and four rows of tools; a narrower page wraps a few rows.</summary>
    public static double AutoWorkbenchHeight(double width) => width >= 1300 ? 216 : 240;

    /// <summary>The dock's height before you ever drag it: about a third of the room, 184–400 px. The
    /// waveform gets most of the height (UI uplift U5); a bigger screen also gives the cue list more rows.</summary>
    public static double AutoDockHeight(double roomForWaveformAndDock, bool tabs = false) =>
        Math.Clamp(Math.Round(roomForWaveformAndDock * 0.31), MinAutoDockHeight + (tabs ? TabStripHeight : 0), 400);
}

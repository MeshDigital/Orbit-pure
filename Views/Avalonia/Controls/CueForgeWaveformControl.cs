using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// Cue Forge's zoomable detail waveform with editable cue and loop markers.
///
/// Interaction: click empty waveform = move the playhead (hold and drag to scrub); drag a cue
/// marker or loop edge to move it (snapped to the grid, hold Shift for free placement) with a
/// live time / bar readout; mouse wheel zooms around the cursor, Shift/Ctrl + wheel (or a
/// horizontal swipe) scrolls.
///
/// Rendering: everything except the playhead and the drag readout is drawn once into a cached
/// bitmap (rebuilt only when data, cues, zoom/scroll or size change). The waveform itself is
/// written straight into a pixel buffer, and every pen, brush and label is cached, so playback
/// redraws (~30 fps) only blit the cache and draw one line. Control.Render runs on the UI thread,
/// so reading styled properties here is safe (unlike ICustomDrawOperation.Render).
/// </summary>
public class CueForgeWaveformControl : Control
{
    // ── Styled Properties ──────────────────────────────────────────────────

    public static readonly StyledProperty<ObservableCollection<OrbitCue>?> CuesProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, ObservableCollection<OrbitCue>?>(nameof(Cues));
    public ObservableCollection<OrbitCue>? Cues { get => GetValue(CuesProperty); set => SetValue(CuesProperty, value); }

    public static readonly StyledProperty<ObservableCollection<PhraseSegment>?> PhraseSegmentsProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, ObservableCollection<PhraseSegment>?>(nameof(PhraseSegments));
    public ObservableCollection<PhraseSegment>? PhraseSegments { get => GetValue(PhraseSegmentsProperty); set => SetValue(PhraseSegmentsProperty, value); }

    public static readonly StyledProperty<double?> PlayerPositionProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double?>(nameof(PlayerPosition));
    /// <summary>Where the app's player is in this track (seconds), or null when it is on another one. Its own
    /// line, beside the playhead you place and listen from here.</summary>
    public double? PlayerPosition { get => GetValue(PlayerPositionProperty); set => SetValue(PlayerPositionProperty, value); }

    public static readonly StyledProperty<bool> IsPlayerPlayingProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, bool>(nameof(IsPlayerPlaying));
    /// <summary>False: the player is paused there, and its line is drawn faint.</summary>
    public bool IsPlayerPlaying { get => GetValue(IsPlayerPlayingProperty); set => SetValue(IsPlayerPlayingProperty, value); }

    public static readonly StyledProperty<IBrush?> PlayerBrushProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(PlayerBrush));
    public IBrush? PlayerBrush { get => GetValue(PlayerBrushProperty); set => SetValue(PlayerBrushProperty, value); }

    /// <summary>Opacity of the player's line while the player is paused.</summary>
    internal const double PausedPlayerOpacity = 0.5;

    public static readonly StyledProperty<double> CurrentPlayPositionProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(CurrentPlayPosition));
    public double CurrentPlayPosition { get => GetValue(CurrentPlayPositionProperty); set => SetValue(CurrentPlayPositionProperty, value); }

    public static readonly StyledProperty<double> TrackDurationProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(TrackDuration), 300.0);
    public double TrackDuration { get => GetValue(TrackDurationProperty); set => SetValue(TrackDurationProperty, value); }

    /// <summary>Rounded BPM; used only when <see cref="GridBpm"/> isn't set.</summary>
    public static readonly StyledProperty<int> BpmProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, int>(nameof(Bpm), 120);
    public int Bpm { get => GetValue(BpmProperty); set => SetValue(BpmProperty, value); }

    /// <summary>Precise BPM for the beat grid and snapping.</summary>
    public static readonly StyledProperty<double> GridBpmProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(GridBpm));
    public double GridBpm { get => GetValue(GridBpmProperty); set => SetValue(GridBpmProperty, value); }

    /// <summary>Downbeat offset (seconds) the grid is anchored at.</summary>
    public static readonly StyledProperty<double> GridOffsetProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(GridOffset));
    public double GridOffset { get => GetValue(GridOffsetProperty); set => SetValue(GridOffsetProperty, value); }

    /// <summary>Index of the selected phrase in <see cref="PhraseSegments"/> (−1 = none), outlined in the strip (#225).</summary>
    public static readonly StyledProperty<int> SelectedPhraseIndexProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, int>(nameof(SelectedPhraseIndex), -1);
    public int SelectedPhraseIndex { get => GetValue(SelectedPhraseIndexProperty); set => SetValue(SelectedPhraseIndexProperty, value); }

    /// <summary>Bars a dragged phrase boundary snaps to (1, 8, 16 or 32), counted from Bar 1 (#225).</summary>
    public static readonly StyledProperty<int> PhraseSnapBarsProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, int>(nameof(PhraseSnapBars), 1);
    public int PhraseSnapBars { get => GetValue(PhraseSnapBarsProperty); set => SetValue(PhraseSnapBarsProperty, value); }

    /// <summary>Click in the phrase strip: selects the phrase at that time (parameter: seconds).</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> PhraseSelectedCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(PhraseSelectedCommand));
    public System.Windows.Input.ICommand? PhraseSelectedCommand { get => GetValue(PhraseSelectedCommandProperty); set => SetValue(PhraseSelectedCommandProperty, value); }

    /// <summary>A phrase boundary was dragged (parameter: <see cref="PhraseBoundaryMove"/>).</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> PhraseBoundaryMovedCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(PhraseBoundaryMovedCommand));
    public System.Windows.Input.ICommand? PhraseBoundaryMovedCommand { get => GetValue(PhraseBoundaryMovedCommandProperty); set => SetValue(PhraseBoundaryMovedCommandProperty, value); }

    /// <summary>True when <paramref name="p"/> is in the phrase strip under the waveform (the page opens the phrase menu there).</summary>
    public bool IsInPhraseStrip(Point p) => p.Y >= Bounds.Height - PhraseMapHeight && p.Y <= Bounds.Height;

    public const string PhraseStripTip = "Click a phrase to select it · drag a boundary to move it · right-click for phrase actions";

    /// <summary>Variable-tempo beat list (#226). When set, the grid is drawn beat by beat from it
    /// (bars counted from the beat nearest <see cref="GridOffset"/>) instead of from one BPM.</summary>
    public static readonly StyledProperty<IReadOnlyList<double>?> BeatTimesProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IReadOnlyList<double>?>(nameof(BeatTimes));
    public IReadOnlyList<double>? BeatTimes { get => GetValue(BeatTimesProperty); set => SetValue(BeatTimesProperty, value); }

    /// <summary>A suggested grid (#221 compare overlay): its bar lines are drawn dashed over the waveform.</summary>
    public static readonly StyledProperty<IReadOnlyList<double>?> CompareBeatTimesProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IReadOnlyList<double>?>(nameof(CompareBeatTimes));
    public IReadOnlyList<double>? CompareBeatTimes { get => GetValue(CompareBeatTimesProperty); set => SetValue(CompareBeatTimesProperty, value); }

    public static readonly StyledProperty<double> CompareDownbeatProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(CompareDownbeat));
    public double CompareDownbeat { get => GetValue(CompareDownbeatProperty); set => SetValue(CompareDownbeatProperty, value); }

    public static readonly StyledProperty<double?> MusicStartSecondsProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double?>(nameof(MusicStartSeconds));
    /// <summary>First audible sound (seconds); the area before it is shaded (issue #224).</summary>
    public double? MusicStartSeconds { get => GetValue(MusicStartSecondsProperty); set => SetValue(MusicStartSecondsProperty, value); }

    public static readonly StyledProperty<bool> SnapToGridProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, bool>(nameof(SnapToGrid), true);
    public bool SnapToGrid { get => GetValue(SnapToGridProperty); set => SetValue(SnapToGridProperty, value); }

    /// <summary>Snap resolution in beats (1 = beat, 4 = bar…).</summary>
    public static readonly StyledProperty<int> SnapBeatsProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, int>(nameof(SnapBeats), 1);
    public int SnapBeats { get => GetValue(SnapBeatsProperty); set => SetValue(SnapBeatsProperty, value); }

    public static readonly StyledProperty<SLSKDONET.Services.Audio.WaveformDetail?> DetailProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, SLSKDONET.Services.Audio.WaveformDetail?>(nameof(Detail));
    /// <summary>The same sound in fine steps, drawn once you zoom in past what the stored waveform can show.</summary>
    public SLSKDONET.Services.Audio.WaveformDetail? Detail { get => GetValue(DetailProperty); set => SetValue(DetailProperty, value); }

    public static readonly StyledProperty<byte[]?> WaveformLowProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, byte[]?>(nameof(WaveformLow));
    public byte[]? WaveformLow { get => GetValue(WaveformLowProperty); set => SetValue(WaveformLowProperty, value); }

    public static readonly StyledProperty<byte[]?> WaveformMidProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, byte[]?>(nameof(WaveformMid));
    public byte[]? WaveformMid { get => GetValue(WaveformMidProperty); set => SetValue(WaveformMidProperty, value); }

    public static readonly StyledProperty<byte[]?> WaveformHighProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, byte[]?>(nameof(WaveformHigh));
    public byte[]? WaveformHigh { get => GetValue(WaveformHighProperty); set => SetValue(WaveformHighProperty, value); }

    public static readonly StyledProperty<float[]?> EnergyCurveProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, float[]?>(nameof(EnergyCurve));
    public float[]? EnergyCurve { get => GetValue(EnergyCurveProperty); set => SetValue(EnergyCurveProperty, value); }


    public static readonly StyledProperty<float[]?> OnsetDensityCurveProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, float[]?>(nameof(OnsetDensityCurve));
    public float[]? OnsetDensityCurve { get => GetValue(OnsetDensityCurveProperty); set => SetValue(OnsetDensityCurveProperty, value); }

    public static readonly StyledProperty<bool> ShowEnergyCurveProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, bool>(nameof(ShowEnergyCurve));
    public bool ShowEnergyCurve { get => GetValue(ShowEnergyCurveProperty); set => SetValue(ShowEnergyCurveProperty, value); }

    public static readonly StyledProperty<bool> ShowOnsetDensityProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, bool>(nameof(ShowOnsetDensity));
    public bool ShowOnsetDensity { get => GetValue(ShowOnsetDensityProperty); set => SetValue(ShowOnsetDensityProperty, value); }


    public static readonly StyledProperty<bool> ShowPhraseSectionsProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, bool>(nameof(ShowPhraseSections));
    public bool ShowPhraseSections { get => GetValue(ShowPhraseSectionsProperty); set => SetValue(ShowPhraseSectionsProperty, value); }

    public static readonly StyledProperty<bool> ShowBeatGridProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, bool>(nameof(ShowBeatGrid), true);
    public bool ShowBeatGrid { get => GetValue(ShowBeatGridProperty); set => SetValue(ShowBeatGridProperty, value); }

    public static readonly StyledProperty<double> WaveformGainProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(WaveformGain), 1.0);
    public double WaveformGain { get => GetValue(WaveformGainProperty); set => SetValue(WaveformGainProperty, value); }

    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(Background));
    public IBrush? Background { get => GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }

    /// <summary>Bump to redraw after an in-place cue edit (rename, recolour, move).</summary>
    public static readonly StyledProperty<int> RevisionProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, int>(nameof(Revision));
    public int Revision { get => GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }

    public static readonly StyledProperty<double> MaxZoomProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(MaxZoom), 32.0);
    public double MaxZoom { get => GetValue(MaxZoomProperty); set => SetValue(MaxZoomProperty, value); }

    /// <summary>Executed with the clicked / scrubbed time in seconds (double).</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> SeekCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(SeekCommand));
    public System.Windows.Input.ICommand? SeekCommand { get => GetValue(SeekCommandProperty); set => SetValue(SeekCommandProperty, value); }

    /// <summary>
    /// Pressing or dragging in the bar ruler places the cursor there (parameter: seconds) without
    /// playing: the host pauses, so the cursor stays exactly where it was put — for "Bar 1 here" (B)
    /// on a bass hit or placing a drop (D). Null keeps the ruler a plain seek area.
    /// </summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> PlaceCursorCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(PlaceCursorCommand));
    public System.Windows.Input.ICommand? PlaceCursorCommand { get => GetValue(PlaceCursorCommandProperty); set => SetValue(PlaceCursorCommandProperty, value); }

    /// <summary>Fired when a cue or loop is pressed, so it opens in the inspector.</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> SelectCueCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(SelectCueCommand));
    public System.Windows.Input.ICommand? SelectCueCommand { get => GetValue(SelectCueCommandProperty); set => SetValue(SelectCueCommandProperty, value); }

    /// <summary>Fired on the first real drag movement, before the cue moves (undo snapshot).</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> CueDragStartedCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(CueDragStartedCommand));
    public System.Windows.Input.ICommand? CueDragStartedCommand { get => GetValue(CueDragStartedCommandProperty); set => SetValue(CueDragStartedCommandProperty, value); }

    /// <summary>Fired on release once a cue or loop edge actually moved.</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> CueUpdatedCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(CueUpdatedCommand));
    public System.Windows.Input.ICommand? CueUpdatedCommand { get => GetValue(CueUpdatedCommandProperty); set => SetValue(CueUpdatedCommandProperty, value); }

    public static readonly StyledProperty<OrbitCue?> SelectedCueProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, OrbitCue?>(nameof(SelectedCue));
    public OrbitCue? SelectedCue { get => GetValue(SelectedCueProperty); set => SetValue(SelectedCueProperty, value); }

    /// <summary>Magnification (1 = whole track).</summary>
    public static readonly StyledProperty<double> ZoomLevelProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(ZoomLevel), 1.0,
            defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public double ZoomLevel { get => GetValue(ZoomLevelProperty); set => SetValue(ZoomLevelProperty, value); }

    /// <summary>Fraction of the track at the left edge (0..1 - 1/zoom).</summary>
    public static readonly StyledProperty<double> ScrollOffsetProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(ScrollOffset), 0.0,
            defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public double ScrollOffset { get => GetValue(ScrollOffsetProperty); set => SetValue(ScrollOffsetProperty, value); }

    /// <summary>Fired on a click (press + release without dragging) on a cue flag or loop: Cue Forge
    /// plays from the cue (prelisten). A drag moves the marker instead and never fires this.</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> CueClickedCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(CueClickedCommand));
    public System.Windows.Input.ICommand? CueClickedCommand { get => GetValue(CueClickedCommandProperty); set => SetValue(CueClickedCommandProperty, value); }

    // Section regions (Intro end / Outro markers) — token brushes from the view.
    public static readonly StyledProperty<IBrush?> IntroRegionFillProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(IntroRegionFill));
    public IBrush? IntroRegionFill { get => GetValue(IntroRegionFillProperty); set => SetValue(IntroRegionFillProperty, value); }
    public static readonly StyledProperty<IBrush?> IntroRegionEdgeProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(IntroRegionEdge));
    public IBrush? IntroRegionEdge { get => GetValue(IntroRegionEdgeProperty); set => SetValue(IntroRegionEdgeProperty, value); }
    public static readonly StyledProperty<IBrush?> OutroRegionFillProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(OutroRegionFill));
    public IBrush? OutroRegionFill { get => GetValue(OutroRegionFillProperty); set => SetValue(OutroRegionFillProperty, value); }
    public static readonly StyledProperty<IBrush?> OutroRegionEdgeProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(OutroRegionEdge));
    public IBrush? OutroRegionEdge { get => GetValue(OutroRegionEdgeProperty); set => SetValue(OutroRegionEdgeProperty, value); }

    // ── Mix point (Cue Forge's Mix view; null elsewhere) ──────────────────

    /// <summary>Where this track mixes out or in: a line with a handle in the strip under the waveform.</summary>
    public static readonly StyledProperty<double?> MixPointSecondsProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double?>(nameof(MixPointSeconds));
    public double? MixPointSeconds { get => GetValue(MixPointSecondsProperty); set => SetValue(MixPointSecondsProperty, value); }

    /// <summary>End of the part that overlaps the other track.</summary>
    public static readonly StyledProperty<double> MixRegionEndSecondsProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(MixRegionEndSeconds));
    public double MixRegionEndSeconds { get => GetValue(MixRegionEndSecondsProperty); set => SetValue(MixRegionEndSecondsProperty, value); }

    /// <summary>The part that repeats around the mix (start, end and how often), or null.</summary>
    public static readonly StyledProperty<SLSKDONET.Engine.Transitions.HoldLoopSpan?> MixLoopProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, SLSKDONET.Engine.Transitions.HoldLoopSpan?>(nameof(MixLoop));
    public SLSKDONET.Engine.Transitions.HoldLoopSpan? MixLoop { get => GetValue(MixLoopProperty); set => SetValue(MixLoopProperty, value); }

    public static readonly StyledProperty<string?> MixPointLabelProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, string?>(nameof(MixPointLabel));
    public string? MixPointLabel { get => GetValue(MixPointLabelProperty); set => SetValue(MixPointLabelProperty, value); }

    public static readonly StyledProperty<IBrush?> MixBrushProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(MixBrush));
    public IBrush? MixBrush { get => GetValue(MixBrushProperty); set => SetValue(MixBrushProperty, value); }

    public static readonly StyledProperty<IBrush?> MixFillProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(MixFill));
    public IBrush? MixFill { get => GetValue(MixFillProperty); set => SetValue(MixFillProperty, value); }

    /// <summary>Fired on release with the new, already snapped, mix point (seconds).</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> MixPointMovedCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(MixPointMovedCommand));
    public System.Windows.Input.ICommand? MixPointMovedCommand { get => GetValue(MixPointMovedCommandProperty); set => SetValue(MixPointMovedCommandProperty, value); }

    // ── Two tracks on one time scale (Cue Forge V2) ─────────────────────────

    public static readonly StyledProperty<bool> IsLinkedProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, bool>(nameof(IsLinked));
    /// <summary>Shown beside another track on the same time scale: the view may run past the track's own start and
    /// end, and a short track may take less than the full width.</summary>
    public bool IsLinked { get => GetValue(IsLinkedProperty); set => SetValue(IsLinkedProperty, value); }

    public static readonly StyledProperty<double> MinZoomProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double>(nameof(MinZoom), 1.0);
    public double MinZoom { get => GetValue(MinZoomProperty); set => SetValue(MinZoomProperty, value); }

    public static readonly StyledProperty<double?> MeetSecondsProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, double?>(nameof(MeetSeconds));
    /// <summary>Where this track meets the other one; null without a pair.</summary>
    public double? MeetSeconds { get => GetValue(MeetSecondsProperty); set => SetValue(MeetSecondsProperty, value); }

    public static readonly StyledProperty<IBrush?> MeetBrushProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, IBrush?>(nameof(MeetBrush));
    public IBrush? MeetBrush { get => GetValue(MeetBrushProperty); set => SetValue(MeetBrushProperty, value); }

    public static readonly StyledProperty<bool> DragMovesTrackProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, bool>(nameof(DragMovesTrack));
    /// <summary>The meeting line gets a grip: dragging that slides the track under the line. The rest of the
    /// waveform works as everywhere else: a click or drag moves the playhead.</summary>
    public bool DragMovesTrack { get => GetValue(DragMovesTrackProperty); set => SetValue(DragMovesTrackProperty, value); }

    public static readonly StyledProperty<System.Windows.Input.ICommand?> TrackMovedCommandProperty =
        AvaloniaProperty.Register<CueForgeWaveformControl, System.Windows.Input.ICommand?>(nameof(TrackMovedCommand));
    /// <summary>Gets the moment of this track (seconds) that was dropped on the meeting line.</summary>
    public System.Windows.Input.ICommand? TrackMovedCommand { get => GetValue(TrackMovedCommandProperty); set => SetValue(TrackMovedCommandProperty, value); }

    private double _slide;       // seconds the track is moved while dragging it
    private double _dragMeet;    // what would meet if it were dropped now
    private readonly PlayerPen _meetPen = new(), _mixPen = new(); // by colour: the theme fills it in after loading

    private bool CanMoveTrack => DragMovesTrack && MeetSeconds != null && TrackMovedCommand != null;

    private const double GripSize = 24;
    private static readonly Geometry GripArrows = StreamGeometry.Parse("M -3,-4 L -7,0 L -3,4 M 3,-4 L 7,0 L 3,4 M -7,0 L 7,0");

    private double GripMiddle(double height) => RulerHeight + (height - RulerHeight - PhraseMapHeight) / 2;

    /// <summary>The middle of the grip, for a test's pointer.</summary>
    public Point GripPoint => new(MeetSeconds is { } at ? TimeToX(at, Bounds.Width) : 0, GripMiddle(Bounds.Height));

    private bool OnGrip(Point pt) => CanMoveTrack && TrackDuration > 0
        && Math.Abs(pt.X - TimeToX(MeetSeconds!.Value, Bounds.Width)) <= GripSize / 2 + 2
        && Math.Abs(pt.Y - GripMiddle(Bounds.Height)) <= GripSize / 2 + 2;

    private void SlideTrack(Point pt, KeyModifiers mods)
    {
        double w = Bounds.Width, meet = MeetSeconds!.Value;
        double line = TimeToX(meet - _slide, w);
        _slide = (pt.X - _pressPoint.X) / w / Zoom * TrackDuration;
        _dragMeet = SnapMixPoint(Math.Clamp(meet - _slide, 0, TrackDuration), line, mods);
        _slide = meet - _dragMeet;
        _readoutX = line;
        var bar = CueForgeGrid.FormatBarBeat(_dragMeet, EffectiveBpm, GridOffset);
        _readout = new FormattedText($"{CueForgeGrid.FormatTime(_dragMeet)}  {bar}".TrimEnd(),
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11, LabelTextBrush);
        InvalidateStaticThrottled();
    }

    /// <summary>One line through both tracks: it stands still while a track is dragged under it.</summary>
    private void DrawMeetingLine(DrawingContext ctx, Size size)
    {
        if (MeetSeconds is not { } at || _meetPen.For(MeetBrush) is not { } pen) return;
        double x = TimeToX(at - _slide, size.Width);
        if (x < 0 || x > size.Width) return;
        ctx.DrawLine(pen, new Point(x, 0), new Point(x, size.Height));
        if (!CanMoveTrack) return;
        double middle = GripMiddle(size.Height);
        ctx.DrawRectangle(ReadoutBgBrush, pen, new Rect(x - GripSize / 2, middle - GripSize / 2, GripSize, GripSize), 4, 4);
        using (ctx.PushTransform(Matrix.CreateTranslation(x, middle)))
            ctx.DrawGeometry(null, pen, GripArrows);
    }

    private double KeepInView(double scroll, double zoom) =>
        IsLinked ? CueForgeGrid.ClampLinkedScroll(scroll, zoom) : CueForgeGrid.ClampScroll(scroll, zoom);

    private FormattedText? _mixLabel;
    private double _dragMixTime;
    private bool _mixTipShown, _gripTipShown;

    private double MixHandleWidth => (_mixLabel?.Width ?? 0) + 12;

    private bool OnMixHandle(Point pt)
    {
        if (MixPointSeconds is not { } at || MixPointMovedCommand is null || pt.Y < Bounds.Height - PhraseMapHeight) return false;
        double x = MixHandleX(TimeToX(at, Bounds.Width), Bounds.Width);
        return pt.X >= x - 4 && pt.X <= x + MixHandleWidth + 4;
    }

    // The label sits right of the line, or left of it at the right edge; off-screen it isn't there.
    private double MixHandleX(double lineX, double width) => lineX + MixHandleWidth > width && lineX <= width ? lineX - MixHandleWidth : lineX;

    /// <summary>Drawn over the cached layer, so dragging it never redraws the waveform.</summary>
    private void DrawMixPoint(DrawingContext ctx, Size size)
    {
        if (MixPointSeconds is not { } at || TrackDuration <= 0) return;
        bool dragging = _drag == DragKind.MixPoint && _dragMoved;
        double shift = dragging ? _dragMixTime - at : 0;
        double x = TimeToX(at + shift, size.Width), end = TimeToX(MixRegionEndSeconds + shift, size.Width);
        double left = Math.Max(0, x), right = Math.Min(size.Width, end), bottom = size.Height - PhraseMapHeight;
        if (right > left && MixFill is { } fill) ctx.FillRectangle(fill, new Rect(left, RulerHeight, right - left, bottom - RulerHeight));
        if (_mixPen.For(MixBrush) is not { } mixPen || MixBrush is not { } brush) return;
        if (MixLoop is { } loop && !dragging) // it follows once the mix point is dropped
        {
            double l0 = TimeToX(loop.Start, size.Width), l1 = TimeToX(loop.End, size.Width);
            if (l1 > 0 && l0 < size.Width)
            {
                double from = Math.Max(0, l0), to = Math.Min(size.Width, l1);
                if (MixFill is { } loopFill) ctx.FillRectangle(loopFill, new Rect(from, RulerHeight, to - from, bottom - RulerHeight));
                ctx.FillRectangle(brush, new Rect(from, RulerHeight, to - from, 3));
                if (l0 >= 0) ctx.FillRectangle(brush, new Rect(l0, RulerHeight, 3, 12));
                if (l1 <= size.Width) ctx.FillRectangle(brush, new Rect(l1 - 3, RulerHeight, 3, 12));
                var text = GetText($"Loop, plays {loop.Repeats + 1} times", UiTypeface, 10, LabelTextBrush);
                if (to - from > text.Width + 12)
                {
                    ctx.FillRectangle(LabelBgBrush, new Rect(from + 6, RulerHeight + 5, text.Width + 6, text.Height + 2), 2);
                    ctx.DrawText(text, new Point(from + 9, RulerHeight + 6));
                }
            }
        }
        if (end >= 0 && end <= size.Width) ctx.DrawLine(mixPen, new Point(end, bottom - 8), new Point(end, bottom));
        if (x < 0 || x > size.Width) return;
        ctx.DrawLine(mixPen, new Point(x, RulerHeight), new Point(x, size.Height));
        double h = MixHandleX(x, size.Width);
        ctx.FillRectangle(brush, new Rect(h, bottom, MixHandleWidth, PhraseMapHeight), 2);
        if (_mixLabel != null) ctx.DrawText(_mixLabel, new Point(h + 6, bottom + (PhraseMapHeight - _mixLabel.Height) / 2));
    }

    private double SnapMixPoint(double t, double x, KeyModifiers mods)
    {
        if ((mods & KeyModifiers.Shift) != 0) return Math.Clamp(t, 0, TrackDuration);
        // A cue under the pointer wins over the grid.
        double best = HitRadius, at = double.NaN;
        foreach (var cue in Cues ?? Enumerable.Empty<OrbitCue>())
            if (Math.Abs(TimeToX(cue.Timestamp, Bounds.Width) - x) is var d && d <= best) { best = d; at = cue.Timestamp; }
        return double.IsNaN(at) ? ApplySnap(t, mods) : at;
    }

    /// <summary>The cue or loop under a point, for the context menu.</summary>
    public OrbitCue? CueAt(Point p) => HitTest(p).Cue;

    /// <summary>Shown while hovering a cue flag.</summary>
    public const string CueFlagTip = "Click to play from here · drag to move";

    /// <summary>True while the user holds the mouse down scrubbing the playhead.</summary>
    public event EventHandler<bool>? ScrubbingChanged;

    // ── Layout ─────────────────────────────────────────────────────────────

    private const double RulerHeight = 16.0;
    private const double PhraseMapHeight = 14.0;
    private const double HitRadius = 6.0;
    private const double FlagWidth = 16.0;
    private const double FlagHeight = 14.0;

    // ── Cached drawing resources (allocated once, never in Render) ─────────

    private static readonly IBrush RulerBrush = new SolidColorBrush(Color.FromArgb(255, 18, 19, 22)).ToImmutable();
    private static readonly IBrush RulerTextBrush = new SolidColorBrush(Color.FromArgb(200, 168, 173, 181)).ToImmutable();
    internal static readonly IBrush LabelBgBrush = new SolidColorBrush(Color.FromArgb(200, 15, 16, 18)).ToImmutable();
    private static readonly IBrush LabelTextBrush = new SolidColorBrush(Color.FromArgb(255, 232, 234, 237)).ToImmutable();
    private static readonly IBrush FlagTextBrush = new SolidColorBrush(Color.FromArgb(255, 15, 16, 18)).ToImmutable();
    private static readonly IBrush SelectionBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)).ToImmutable();
    private static readonly IBrush DoubleDropBrush = new SolidColorBrush(Color.FromArgb(22, 170, 114, 255)).ToImmutable();
    private static readonly IBrush PreMusicStartBrush = new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)).ToImmutable();
    // Grid lines stay faint so cue flags and the waveform read first (bar lines at full opacity
    // turned the zoomed-out view into a cage).
    private static readonly IPen BeatPen = new Pen(new SolidColorBrush(Color.FromArgb(16, 255, 255, 255)).ToImmutable(), 1).ToImmutable();
    private static readonly IPen BarPen = new Pen(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)).ToImmutable(), 1).ToImmutable();
    private static readonly IPen PhrasePen = new Pen(new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)).ToImmutable(), 1).ToImmutable();
    // Every 4th bar a step stronger than a single bar, so downbeat structure reads at a glance (#222).
    private static readonly IPen FourBarPen = new Pen(new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)).ToImmutable(), 1).ToImmutable();
    // Suggested grid (#221): amber, dashed, so it can't be mistaken for the real grid.
    private static readonly IPen ComparePen = new Pen(new SolidColorBrush(Color.FromArgb(190, 245, 166, 35)).ToImmutable(), 1,
        dashStyle: new DashStyle(new double[] { 3, 3 }, 0)).ToImmutable();
    private static readonly IPen PhraseSelectedPen = new Pen(new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)).ToImmutable(), 1.5).ToImmutable();
    private static readonly IBrush PhraseLabelBrush = new SolidColorBrush(Color.FromArgb(230, 15, 16, 18)).ToImmutable();
    private static readonly IBrush CompareTextBrush = new SolidColorBrush(Color.FromArgb(220, 245, 166, 35)).ToImmutable();
    private static readonly IPen RulerTickPen = new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)).ToImmutable(), 1).ToImmutable();

    /// <summary>Below this bar width only 8-bar phrase lines run through the waveform; single bars
    /// get a tick in the ruler instead.</summary>
    private const double FullHeightBarMinPx = 12;
    private static readonly IPen DividerPen = new Pen(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)).ToImmutable(), 1).ToImmutable();
    private static readonly IPen EnergyPen = new Pen(new SolidColorBrush(Color.FromArgb(90, 78, 201, 176)).ToImmutable(), 1.5).ToImmutable();
    private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)).ToImmutable();
    private static readonly IPen PlayheadPen = new Pen(PlayheadBrush, 1.5).ToImmutable();
    private static readonly IBrush ReadoutBgBrush = new SolidColorBrush(Color.FromArgb(235, 34, 35, 39)).ToImmutable();
    private static readonly Typeface UiTypeface = new("Inter");
    private static readonly Typeface MonoTypeface = new(new FontFamily("Cascadia Mono, Consolas, monospace"));
    private static readonly Cursor HandleCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor ScrubCursor = new(StandardCursorType.Ibeam);
    private static readonly Geometry PlayheadHead = CreateTriangle(new Point(-5, 0), new Point(5, 0), new Point(0, 7));
    private static readonly Geometry EdgeArrowLeft = CreateTriangle(new Point(0, 0), new Point(7, -5), new Point(7, 5));
    private static readonly Geometry EdgeArrowRight = CreateTriangle(new Point(0, 0), new Point(-7, -5), new Point(-7, 5));

    private static readonly Dictionary<string, (IBrush Fill, IBrush Band, IPen Edge)> PhraseStyles = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, IBrush> _brushCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IBrush> _loopFillCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IPen> _penCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FormattedText> _textCache = new();

    // ── Static-layer cache ─────────────────────────────────────────────────

    private RenderTargetBitmap? _staticBitmap;
    private WriteableBitmap? _waveBitmap;
    private int[]? _pixels;
    private Size _staticBitmapSize;
    private double _staticScale;
    private bool _staticDirty = true;

    // ── Drag state ─────────────────────────────────────────────────────────

    private enum DragKind { None, Scrub, Cue, LoopStart, LoopEnd, PhraseBoundary, Cursor, MixPoint, Pan, Track }
    private int _dragPhraseIndex = -1;
    private double _dragPhraseTime;
    private DragKind _drag;
    private OrbitCue? _dragCue;
    private bool _dragMoved;
    private Point _pressPoint;
    private FormattedText? _readout;
    private double _readoutX;
    private double _panFrom;
    private DateTime _lastInvalidate = DateTime.MinValue;
    private DateTime _lastScrubSeek = DateTime.MinValue;
    private const double ThrottleMs = 33.0;

    public CueForgeWaveformControl()
    {
        ClipToBounds = true;
        Focusable = false;
    }

    // ── Coordinate mapping ─────────────────────────────────────────────────

    private double EffectiveBpm => GridBpm > 0 ? GridBpm : Bpm;
    private double Zoom => Math.Max(IsLinked ? 0.02 : 1.0, ZoomLevel);

    private double TimeToX(double seconds, double width) =>
        TrackDuration <= 0 ? 0 : ((seconds + _slide) / TrackDuration - ScrollOffset) * Zoom * width;

    private double XToTime(double x, double width) =>
        width <= 0 ? 0 : (x / width / Zoom + ScrollOffset) * TrackDuration - _slide;

    /// <summary>Track time (seconds) under a point in this control — used by the page's context menu.</summary>
    public double TimeAt(Point p) => Math.Clamp(XToTime(p.X, Bounds.Width), 0, Math.Max(0, TrackDuration));

    private double ApplySnap(double t, KeyModifiers mods)
    {
        t = Math.Clamp(t, 0, TrackDuration);
        if (!SnapToGrid || (mods & KeyModifiers.Shift) != 0) return t;
        if (BeatTimes is { Count: > 1 } beats)
            return Math.Clamp(SnapToBeatList(beats, t, GridOffset, Math.Max(1, SnapBeats)), 0, TrackDuration);
        return Math.Clamp(CueForgeGrid.Snap(t, EffectiveBpm, GridOffset, Math.Max(1, SnapBeats)), 0, TrackDuration);
    }

    // ── Rendering ──────────────────────────────────────────────────────────

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        var size = Bounds.Size;
        if (size.Width < 1 || size.Height < 1) return;

        EnsureStaticBitmap(size);
        if (_staticBitmap is not null)
            // Source rect in PIXELS: Avalonia 11.2's DrawImage(img, dest) passes img.Size (DIPs) as the
            // source rect, which Skia reads as pixels, so at 150% scaling only the top-left 2/3 of a
            // DPI-scaled bitmap was drawn, stretched (cues/ruler 1.5x off, end of track missing).
            ctx.DrawImage(_staticBitmap, CueForgeOverviewControl.PixelRect(_staticBitmap), new Rect(size));

        DrawMixPoint(ctx, size);
        DrawMeetingLine(ctx, size);
        DrawPlayhead(ctx, size);

        if (_readout != null && _drag is DragKind.Track or DragKind.MixPoint or DragKind.Cue or DragKind.LoopStart or DragKind.LoopEnd or DragKind.PhraseBoundary or DragKind.Cursor)
        {
            double w = _readout.Width + 12, h = _readout.Height + 6;
            double x = Math.Clamp(_readoutX + 8, 0, Math.Max(0, size.Width - w));
            double y = RulerHeight + 4;
            ctx.FillRectangle(ReadoutBgBrush, new Rect(x, y, w, h), 4);
            ctx.DrawText(_readout, new Point(x + 6, y + 3));
        }
    }

    private void DrawPlayhead(DrawingContext ctx, Size size)
    {
        if (TrackDuration <= 0) return;
        DrawLine(ctx, size, CurrentPlayPosition, PlayheadBrush, PlayheadPen);
        // On top: when both are at the same place, it is the player you hear.
        if (PlayerPosition is not { } player || _playerPen.For(PlayerBrush) is not { } pen) return;
        using (ctx.PushOpacity(IsPlayerPlaying ? 1 : PausedPlayerOpacity))
        {
            double x = TimeToX(player, size.Width);
            if (x >= 0 && x <= size.Width) ctx.DrawLine(PlayerPen.Edge, new Point(x, RulerHeight), new Point(x, size.Height - PhraseMapHeight));
            DrawLine(ctx, size, player, PlayerBrush!, pen);
        }
    }

    private readonly PlayerPen _playerPen = new();

    /// <summary>A play line with its head, or an arrow at the edge it is beyond, low on the waveform: in the ruler it covered a bar number.</summary>
    private void DrawLine(DrawingContext ctx, Size size, double seconds, IBrush brush, IPen pen)
    {
        double bottom = size.Height - PhraseMapHeight;
        double x = TimeToX(seconds, size.Width);
        if (x < 0)
        {
            ctx.FillRectangle(LabelBgBrush, new Rect(0, bottom - 18, 12, 16), 2);
            using (ctx.PushTransform(Matrix.CreateTranslation(2, bottom - 10)))
                ctx.DrawGeometry(brush, null, EdgeArrowLeft);
            return;
        }
        if (x > size.Width)
        {
            ctx.FillRectangle(LabelBgBrush, new Rect(size.Width - 12, bottom - 18, 12, 16), 2);
            using (ctx.PushTransform(Matrix.CreateTranslation(size.Width - 2, bottom - 10)))
                ctx.DrawGeometry(brush, null, EdgeArrowRight);
            return;
        }
        ctx.DrawLine(pen, new Point(x, 0), new Point(x, bottom));
        using (ctx.PushTransform(Matrix.CreateTranslation(x, 0)))
            ctx.DrawGeometry(brush, null, PlayheadHead);
    }

    private void EnsureStaticBitmap(Size size)
    {
        double scale = VisualRoot?.RenderScaling ?? 1.0;
        bool sizeChanged = _staticBitmap is null ||
            Math.Abs(_staticBitmapSize.Width - size.Width) > 0.5 ||
            Math.Abs(_staticBitmapSize.Height - size.Height) > 0.5 ||
            Math.Abs(_staticScale - scale) > 0.01;
        if (!_staticDirty && !sizeChanged) return;

        var pixelSize = new PixelSize(Math.Max(1, (int)Math.Ceiling(size.Width * scale)),
                                      Math.Max(1, (int)Math.Ceiling(size.Height * scale)));
        if (sizeChanged)
        {
            _staticBitmap?.Dispose();
            _staticBitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));
        }

        int waveTopPx = (int)Math.Round(RulerHeight * scale);
        int waveBottomPx = (int)Math.Round((size.Height - PhraseMapHeight) * scale);
        RenderWavePixels(pixelSize.Width, Math.Max(1, waveBottomPx - waveTopPx), scale);

        using (var ctx = _staticBitmap!.CreateDrawingContext())
        {
            var wave = new Rect(0, RulerHeight, size.Width, Math.Max(1, size.Height - RulerHeight - PhraseMapHeight));
            ctx.FillRectangle(RulerBrush, new Rect(0, 0, size.Width, RulerHeight));
            if (_waveBitmap != null) ctx.DrawImage(_waveBitmap, CueForgeOverviewControl.PixelRect(_waveBitmap), wave); // pixel source rect, see Render
            DrawMusicStartShade(ctx, wave);
            if (ShowPhraseSections) DrawSectionBands(ctx, wave);
            DrawSectionRegions(ctx, wave);
            DrawPhraseMap(ctx, size, wave);
            if (ShowEnergyCurve) DrawEnergy(ctx, wave);
            if (ShowBeatGrid) DrawGridAndRuler(ctx, size, wave);
            DrawCompareGrid(ctx, size, wave);
            DrawDoubleDropZone(ctx, wave);
            DrawLoops(ctx, wave);
            DrawCueMarkers(ctx, wave);
            ctx.DrawLine(DividerPen, new Point(0, RulerHeight - 0.5), new Point(size.Width, RulerHeight - 0.5));
        }

        _staticBitmapSize = size;
        _staticScale = scale;
        _staticDirty = false;
    }

    /// <summary>Once a stored point is wider than two pixels it is just a block: time to draw the real detail.</summary>
    public static bool NeedsDetail(double width, double zoom, int storedPoints) => storedPoints > 0 && width * zoom / storedPoints > 2;

    /// <summary>Writes background + onset tint + RGB waveform columns into a pixel buffer.</summary>
    private void RenderWavePixels(int w, int h, double scale)
    {
        if (_waveBitmap == null || _waveBitmap.PixelSize.Width != w || _waveBitmap.PixelSize.Height != h)
        {
            _waveBitmap?.Dispose();
            _waveBitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96 * scale, 96 * scale),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            _pixels = new int[w * h];
        }
        var px = _pixels!;

        var bg = (Background as ISolidColorBrush)?.Color ?? Color.FromRgb(15, 16, 18);
        var low = WaveformLow; var mid = WaveformMid; var high = WaveformHigh;
        var onset = ShowOnsetDensity ? OnsetDensityCurve : null;
        double gain = Math.Clamp(WaveformGain, 1.0, 2.0);
        double dur = TrackDuration;
        bool hasWave = low is { Length: > 1 } && mid is { Length: > 0 } && high is { Length: > 0 } &&
                       mid.Length == low.Length && high.Length == low.Length && dur > 0;
        int n = hasWave ? low!.Length : 0;
        double pointsPerSecond = hasWave ? n / dur : 0;
        if (hasWave && Detail is { } detail && NeedsDetail(w, Zoom, n))
        {
            (low, mid, high) = (detail.Low, detail.Mid, detail.High);
            pointsPerSecond = SLSKDONET.Services.Audio.WaveformDetail.PointsPerSecond;
        }
        double centerY = h * 0.5;
        double maxHalf = h * 0.47;

        for (int x = 0; x < w; x++)
        {
            double t0 = XToTime(x / scale, w / scale);
            double t1 = XToTime((x + 1) / scale, w / scale);
            double frac0 = dur > 0 ? t0 / dur : 0;

            // Column background, tinted by onset density at this time.
            float br = bg.R, bgc = bg.G, bb = bg.B;
            if (frac0 >= 0 && frac0 <= 1)
            {
                if (onset is { Length: > 1 })
                {
                    float d = onset[(int)Math.Clamp(frac0 * onset.Length, 0, onset.Length - 1)];
                    if (d > 0.05f) { float a = d * 0.08f; br += (90 - br) * a; bgc += (167 - bgc) * a; bb += (232 - bb) * a; }
                }
            }
            int bgPixel = Pack(255, (int)br, (int)bgc, (int)bb);

            int top = 0, bottom = -1, wavePixel = 0;
            if (hasWave && frac0 >= 0 && frac0 <= 1)
            {
                double i0f = t0 * pointsPerSecond, i1f = t1 * pointsPerSecond;
                // Preserve the strongest event in each collapsed column. Averaging here erased
                // kick transients and the exact bass-return edge that makes a drop recognizable.
                var column = WaveformColumnSampler.Sample(low!, mid!, high!, i0f, i1f);
                int r = column.Low, g = column.Mid, b = column.High;
                double amp = (r + g + b) / 3.0 / 255.0;
                double half = Math.Max(0.5, amp * gain * maxHalf);
                top = (int)Math.Floor(centerY - half);
                bottom = (int)Math.Ceiling(centerY + half);
                // Brighten so quiet passages stay readable on the dark background.
                double boost = 255.0 / Math.Max(64, Math.Max(r, Math.Max(g, b)));
                boost = Math.Min(boost, 1.6);
                wavePixel = Pack(255, (int)Math.Min(255, r * boost), (int)Math.Min(255, g * boost), (int)Math.Min(255, b * boost));
            }

            for (int y = 0; y < h; y++)
                px[y * w + x] = y >= top && y <= bottom ? wavePixel : bgPixel;
        }

        using var fb = _waveBitmap.Lock();
        int rowInts = fb.RowBytes / 4;
        if (rowInts == w)
            Marshal.Copy(px, 0, fb.Address, w * h);
        else
            for (int y = 0; y < h; y++)
                Marshal.Copy(px, y * w, fb.Address + y * fb.RowBytes, w);
    }

    private static int Pack(int a, int r, int g, int b) =>
        (Math.Clamp(a, 0, 255) << 24) | (Math.Clamp(r, 0, 255) << 16) | (Math.Clamp(g, 0, 255) << 8) | Math.Clamp(b, 0, 255);

    private void DrawSectionBands(DrawingContext ctx, Rect wave)
    {
        if (PhraseSegments is not { Count: > 0 } segments) return;
        foreach (var seg in segments)
        {
            double x1 = TimeToX(seg.Start, wave.Width), x2 = TimeToX(seg.Start + seg.Duration, wave.Width);
            if (x2 <= 0 || x1 >= wave.Width) continue;
            var style = GetPhraseStyle(seg.Label);
            ctx.FillRectangle(style.Band, new Rect(Math.Max(0, x1), wave.Top, Math.Min(wave.Width, x2) - Math.Max(0, x1), wave.Height));
            if (x1 >= 0) ctx.DrawLine(style.Edge, new Point(x1, wave.Top), new Point(x1, wave.Bottom));
        }
    }

    /// <summary>Intro region (track start / Intro cue → Intro end) and outro region (Outro → end),
    /// tinted with the view's token brushes. Drawn into the cached static layer.</summary>
    private void DrawSectionRegions(DrawingContext ctx, Rect wave)
    {
        if (Cues is null || TrackDuration <= 0) return;
        if (Engine.Cueing.SectionMarkers.IntroRegion(Cues) is { } intro)
            DrawRegion(ctx, wave, intro.Start, intro.End, IntroRegionFill, IntroRegionEdge, edgeAtStart: false);
        if (Engine.Cueing.SectionMarkers.OutroRegion(Cues, TrackDuration) is { } outro)
            DrawRegion(ctx, wave, outro.Start, outro.End, OutroRegionFill, OutroRegionEdge, edgeAtStart: true);
    }

    private void DrawRegion(DrawingContext ctx, Rect wave, double start, double end, IBrush? fill, IBrush? edge, bool edgeAtStart)
    {
        double x1 = TimeToX(start, wave.Width), x2 = TimeToX(end, wave.Width);
        if (x2 <= 0 || x1 >= wave.Width || x2 - x1 < 0.5) return;
        double l = Math.Max(0, x1), r = Math.Min(wave.Width, x2);
        if (fill != null) ctx.FillRectangle(fill, new Rect(l, wave.Top, r - l, wave.Height));
        if (edge == null) return;
        double ex = edgeAtStart ? x1 : x2;
        if (ex >= 0 && ex <= wave.Width) ctx.DrawLine(GetRegionPen(edge), new Point(ex, wave.Top), new Point(ex, wave.Bottom));
    }

    private readonly Dictionary<IBrush, IPen> _regionPens = new();
    private IPen GetRegionPen(IBrush brush)
    {
        if (!_regionPens.TryGetValue(brush, out var pen))
            _regionPens[brush] = pen = new Pen(brush, 1, dashStyle: new DashStyle(new double[] { 3, 3 }, 0)).ToImmutable();
        return pen;
    }

    private void DrawPhraseMap(DrawingContext ctx, Size size, Rect wave)
    {
        var strip = new Rect(0, size.Height - PhraseMapHeight, size.Width, PhraseMapHeight);
        ctx.FillRectangle(RulerBrush, strip);
        if (ShowPhraseSections && PhraseSegments is { Count: > 0 } segments)
        {
            double barSec = EffectiveBpm > 0 ? 240.0 / EffectiveBpm : 0;
            for (int i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                double start = seg.Start, end = seg.Start + seg.Duration;
                // Live preview of a boundary drag: the dragged boundary is the end of i−1 / start of i.
                if (_drag == DragKind.PhraseBoundary)
                {
                    if (i == _dragPhraseIndex) start = _dragPhraseTime;
                    if (i == _dragPhraseIndex - 1) end = _dragPhraseTime;
                }
                double x1 = TimeToX(start, size.Width), x2 = TimeToX(end, size.Width);
                if (x2 <= 0 || x1 >= size.Width) continue;
                x1 = Math.Max(0, x1); x2 = Math.Min(size.Width, x2);
                var rect = new Rect(x1, strip.Top + 2, Math.Max(1, x2 - x1 - 1), PhraseMapHeight - 3);
                ctx.FillRectangle(GetPhraseStyle(seg.Label).Fill, rect);
                if (i == SelectedPhraseIndex) ctx.DrawRectangle(null, PhraseSelectedPen, rect.Deflate(0.75));
                if (rect.Width >= 56)
                {
                    int bars = barSec > 0 ? (int)Math.Round((end - start) / barSec) : 0;
                    string text = bars > 0 ? $"{seg.Label} · {bars.ToString(CultureInfo.InvariantCulture)}" : seg.Label;
                    var label = GetText(text, MonoTypeface, 9, PhraseLabelBrush);
                    if (label.Width + 6 <= rect.Width)
                        ctx.DrawText(label, new Point(rect.X + 3, rect.Y + (rect.Height - label.Height) / 2));
                }
            }
        }
        ctx.DrawLine(DividerPen, new Point(0, strip.Top + 0.5), new Point(size.Width, strip.Top + 0.5));
    }

    private void DrawEnergy(DrawingContext ctx, Rect wave)
    {
        var curve = EnergyCurve;
        if (curve is not { Length: > 1 } || TrackDuration <= 0) return;
        int steps = Math.Max(2, (int)(wave.Width / 3));
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            for (int i = 0; i <= steps; i++)
            {
                double x = wave.Width * i / steps;
                double frac = XToTime(x, wave.Width) / TrackDuration;
                float v = curve[(int)Math.Clamp(frac * curve.Length, 0, curve.Length - 1)];
                var p = new Point(x, wave.Bottom - 4 - v * wave.Height * 0.3);
                if (i == 0) g.BeginFigure(p, false); else g.LineTo(p);
            }
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, EnergyPen, geo);
    }

    private void DrawGridAndRuler(DrawingContext ctx, Size size, Rect wave)
    {
        if (BeatTimes is { Count: > 1 } beatTimes)
        {
            DrawGridFromBeats(ctx, size, wave, beatTimes);
            return;
        }
        double bpm = EffectiveBpm;
        if (bpm <= 0 || TrackDuration <= 0) return;
        double beatSec = 60.0 / bpm, barSec = beatSec * 4;
        double pxPerSec = size.Width * Zoom / TrackDuration;
        double barPx = barSec * pxPerSec, beatPx = beatSec * pxPerSec;
        double tStart = XToTime(0, size.Width), tEnd = XToTime(size.Width, size.Width);

        // Bar numbering step so labels never overlap (~40 px apart).
        int labelStep = 1;
        while (labelStep * barPx < 40 && labelStep < 1024) labelStep *= 2;

        long firstBar = (long)Math.Floor((tStart - GridOffset) / barSec);
        long lastBar = (long)Math.Ceiling((tEnd - GridOffset) / barSec);
        if (lastBar - firstBar > 4000) return;

        for (long k = firstBar; k <= lastBar; k++)
        {
            double t = GridOffset + k * barSec;
            double x = TimeToX(t, size.Width);
            if (x >= -1 && x <= size.Width + 1 && t >= 0)
            {
                DrawBarLine(ctx, wave, x, k, barPx);
                if (k % labelStep == 0)
                {
                    var label = GetText(BarLabel(k), MonoTypeface, 10, RulerTextBrush);
                    ctx.DrawText(label, new Point(x + 3, (RulerHeight - label.Height) / 2));
                    ctx.DrawLine(BarPen, new Point(Math.Round(x) + 0.5, RulerHeight - 5), new Point(Math.Round(x) + 0.5, RulerHeight));
                }
            }
            if (beatPx >= FullHeightBarMinPx)
            {
                for (int i = 1; i < 4; i++)
                {
                    double bx = TimeToX(t + beatSec * i, size.Width);
                    if (bx >= 0 && bx <= size.Width)
                        ctx.DrawLine(BeatPen, new Point(Math.Round(bx) + 0.5, wave.Top), new Point(Math.Round(bx) + 0.5, wave.Bottom));
                }
            }
        }
    }

    /// <summary>Bar k (0 = Bar 1) as the DJ reads it: 1, 2, 3 … and pickup bars before Bar 1 as −1, −2 (#222).</summary>
    private static string BarLabel(long k) =>
        k >= 0 ? (k + 1).ToString(CultureInfo.InvariantCulture) : "−" + (-k).ToString(CultureInfo.InvariantCulture);

    private void DrawBarLine(DrawingContext ctx, Rect wave, double x, long k, double barPx)
    {
        bool phrase = k % 8 == 0;
        bool fourBar = k % 4 == 0;
        double px = Math.Round(x) + 0.5;
        if (phrase || barPx >= FullHeightBarMinPx)
            ctx.DrawLine(phrase ? PhrasePen : fourBar ? FourBarPen : BarPen, new Point(px, wave.Top), new Point(px, wave.Bottom));
        else if (fourBar && barPx >= 3)
            ctx.DrawLine(FourBarPen, new Point(px, wave.Top), new Point(px, wave.Top + wave.Height * 0.15));
        else if (barPx >= 4)
            ctx.DrawLine(RulerTickPen, new Point(px, RulerHeight - 3), new Point(px, RulerHeight));
    }

    /// <summary>
    /// Variable-tempo grid (#226): every beat from the stored list, bars counted from the beat nearest
    /// Bar 1, so sections at different tempos line up with the music instead of one BPM's projection.
    /// </summary>
    private void DrawGridFromBeats(DrawingContext ctx, Size size, Rect wave, IReadOnlyList<double> beats)
    {
        if (TrackDuration <= 0) return;
        int downbeatIndex = NearestIndex(beats, GridOffset);
        double pxPerSec = size.Width * Zoom / TrackDuration;
        double typicalBeat = (beats[^1] - beats[0]) / Math.Max(1, beats.Count - 1);
        double beatPx = typicalBeat * pxPerSec, barPx = beatPx * 4;
        int labelStep = 1;
        while (labelStep * barPx < 40 && labelStep < 1024) labelStep *= 2;

        double tStart = XToTime(-2, size.Width), tEnd = XToTime(size.Width + 2, size.Width);
        int first = Math.Max(0, NearestIndex(beats, tStart) - 4);
        for (int i = first; i < beats.Count && beats[i] <= tEnd; i++)
        {
            double x = TimeToX(beats[i], size.Width);
            if (x < -1 || x > size.Width + 1) continue;
            int rel = i - downbeatIndex;
            int beatInBar = ((rel % 4) + 4) % 4;
            if (beatInBar == 0)
            {
                long k = (long)Math.Floor(rel / 4.0);
                DrawBarLine(ctx, wave, x, k, barPx);
                if (k % labelStep == 0)
                {
                    var label = GetText(BarLabel(k), MonoTypeface, 10, RulerTextBrush);
                    ctx.DrawText(label, new Point(x + 3, (RulerHeight - label.Height) / 2));
                    ctx.DrawLine(BarPen, new Point(Math.Round(x) + 0.5, RulerHeight - 5), new Point(Math.Round(x) + 0.5, RulerHeight));
                }
            }
            else if (beatPx >= FullHeightBarMinPx)
            {
                ctx.DrawLine(BeatPen, new Point(Math.Round(x) + 0.5, wave.Top), new Point(Math.Round(x) + 0.5, wave.Bottom));
            }
        }
    }

    /// <summary>Suggested grid's bar lines, dashed amber, in the top part of the waveform (#221 compare).</summary>
    private void DrawCompareGrid(DrawingContext ctx, Size size, Rect wave)
    {
        if (CompareBeatTimes is not { Count: > 1 } beats || TrackDuration <= 0) return;
        int downbeatIndex = NearestIndex(beats, CompareDownbeat);
        double tStart = XToTime(-2, size.Width), tEnd = XToTime(size.Width + 2, size.Width);
        double pxPerSec = size.Width * Zoom / TrackDuration;
        double barPx = (beats[^1] - beats[0]) / Math.Max(1, beats.Count - 1) * 4 * pxPerSec;
        int step = barPx >= 6 ? 1 : barPx >= 1.5 ? 4 : 8;
        int first = Math.Max(0, NearestIndex(beats, tStart) - 4);
        double bottom = wave.Top + wave.Height * 0.45;
        for (int i = first; i < beats.Count && beats[i] <= tEnd; i++)
        {
            int rel = i - downbeatIndex;
            if (((rel % (4 * step)) + 4 * step) % (4 * step) != 0) continue;
            double x = TimeToX(beats[i], size.Width);
            if (x < 0 || x > size.Width) continue;
            ctx.DrawLine(ComparePen, new Point(Math.Round(x) + 0.5, wave.Top), new Point(Math.Round(x) + 0.5, bottom));
        }
        var tag = GetText("Suggested grid", UiTypeface, 10, CompareTextBrush);
        ctx.FillRectangle(LabelBgBrush, new Rect(wave.Right - tag.Width - 12, wave.Top + 4, tag.Width + 8, tag.Height + 4), 3);
        ctx.DrawText(tag, new Point(wave.Right - tag.Width - 8, wave.Top + 6));
    }

    private static int NearestIndex(IReadOnlyList<double> values, double t)
    {
        int lo = 0, hi = values.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (values[mid] < t) lo = mid + 1; else hi = mid;
        }
        if (lo > 0 && Math.Abs(values[lo - 1] - t) <= Math.Abs(values[lo] - t)) lo--;
        return lo;
    }

    /// <summary>Snap to the nearest beat whose distance from Bar 1 is a multiple of <paramref name="beatsStep"/> (variable grids).</summary>
    internal static double SnapToBeatList(IReadOnlyList<double> beats, double t, double downbeat, int beatsStep)
    {
        int nearest = NearestIndex(beats, t);
        int d = NearestIndex(beats, downbeat);
        int rel = nearest - d;
        int snappedRel = (int)Math.Round(rel / (double)beatsStep) * beatsStep;
        int idx = Math.Clamp(d + snappedRel, 0, beats.Count - 1);
        return beats[idx];
    }

    private void DrawMusicStartShade(DrawingContext ctx, Rect wave)
    {
        if (MusicStartSeconds is not { } ms || ms <= 0) return;
        double x = TimeToX(ms, wave.Width);
        if (x <= 0) return;
        ctx.FillRectangle(PreMusicStartBrush, new Rect(0, wave.Top, Math.Min(x, wave.Width), wave.Height));
    }

    private void DrawDoubleDropZone(DrawingContext ctx, Rect wave)
    {
        if (Cues is null) return;
        double? d1 = null, d2 = null;
        foreach (var c in Cues)
        {
            if (c.IsLoop || c.Role != CueRole.Drop) continue;
            if (d1 == null || c.Timestamp < d1) { d2 = d1; d1 = c.Timestamp; }
            else if (d2 == null || c.Timestamp < d2) d2 = c.Timestamp;
        }
        if (d1 is not { } a || d2 is not { } b) return;
        double x1 = TimeToX(a, wave.Width), x2 = TimeToX(b, wave.Width);
        if (x2 - x1 < 2 || x2 < 0 || x1 > wave.Width) return;
        ctx.FillRectangle(DoubleDropBrush, new Rect(Math.Max(0, x1), wave.Top, Math.Min(wave.Width, x2) - Math.Max(0, x1), wave.Height));
    }

    private void DrawLoops(DrawingContext ctx, Rect wave)
    {
        if (Cues is null) return;
        foreach (var loop in Cues)
        {
            if (!loop.IsLoop) continue;
            double x1 = TimeToX(loop.Timestamp, wave.Width), x2 = TimeToX(loop.LoopEndSeconds, wave.Width);
            if (x2 <= 0 || x1 >= wave.Width) continue;
            bool selected = ReferenceEquals(loop, SelectedCue);
            ctx.FillRectangle(GetLoopFill(loop.Color, selected), new Rect(Math.Max(0, x1), wave.Top, Math.Min(wave.Width, x2) - Math.Max(0, x1), wave.Height));
            var pen = GetPen(loop.Color, selected ? 2 : 1.5);
            var brush = GetBrush(loop.Color);
            ctx.DrawLine(pen, new Point(x1, wave.Top), new Point(x1, wave.Bottom));
            ctx.DrawLine(pen, new Point(x2, wave.Top), new Point(x2, wave.Bottom));
            // Grab handles
            ctx.FillRectangle(brush, new Rect(x1, wave.Top, 6, 10));
            ctx.FillRectangle(brush, new Rect(x2 - 6, wave.Top, 6, 10));
            var name = GetText(loop.Name, UiTypeface, 10, LabelTextBrush);
            if (x2 - x1 > name.Width + 16)
            {
                ctx.FillRectangle(LabelBgBrush, new Rect(x1 + 8, wave.Bottom - name.Height - 6, name.Width + 6, name.Height + 2), 2);
                ctx.DrawText(name, new Point(x1 + 11, wave.Bottom - name.Height - 5));
            }
        }
    }

    private void DrawCueMarkers(DrawingContext ctx, Rect wave)
    {
        if (Cues is null) return;
        var occupiedLabels = new List<Rect>();
        // The flags come first: a long name must not run over the next cue's letter.
        foreach (var cue in Cues)
        {
            if (cue.IsLoop) continue;
            double x = TimeToX(cue.Timestamp, wave.Width);
            occupiedLabels.Add(cue.SlotIndex is >= 0 and <= 7 ? new Rect(x, wave.Top, FlagWidth, FlagHeight) : new Rect(x - 5, wave.Top, 10, 8));
        }
        // Reserve the selected name first. Other names yield to it instead of forming an unreadable stack.
        if (SelectedCue is { IsLoop: false } selected) DrawCue(ctx, wave, selected, true, occupiedLabels);
        foreach (var cue in Cues)
        {
            if (cue.IsLoop || ReferenceEquals(cue, SelectedCue)) continue;
            DrawCue(ctx, wave, cue, false, occupiedLabels);
        }
    }

    private void DrawCue(DrawingContext ctx, Rect wave, OrbitCue cue, bool isSelected, List<Rect> occupiedLabels)
    {
        double x = TimeToX(cue.Timestamp, wave.Width);
        if (x < -FlagWidth || x > wave.Width + 1) return;
        var brush = GetBrush(cue.Color);
        if (isSelected) ctx.FillRectangle(SelectionBrush, new Rect(x - 3, wave.Top, 6, wave.Height));
        ctx.DrawLine(GetPen(cue.Color, isSelected ? 2 : 1), new Point(x, wave.Top), new Point(x, wave.Bottom));

        double labelX;
        if (cue.SlotIndex is >= 0 and <= 7)
        {
            // Hot cue: coloured flag with its pad letter.
            ctx.FillRectangle(brush, new Rect(x, wave.Top, FlagWidth, FlagHeight), 2);
            var letter = GetText(cue.SlotLabel, UiTypeface, 10, FlagTextBrush, FontWeight.Bold);
            ctx.DrawText(letter, new Point(x + (FlagWidth - letter.Width) / 2, wave.Top + (FlagHeight - letter.Height) / 2));
            labelX = x + FlagWidth + 3;
        }
        else
        {
            // Memory cue: small downward triangle, like the CDJ's memory markers.
            using (ctx.PushTransform(Matrix.CreateTranslation(x, wave.Top)))
                ctx.DrawGeometry(brush, null, MemoryMarker);
            labelX = x + 7;
        }

        var name = string.IsNullOrWhiteSpace(cue.Name) ? cue.Role.ToString() : cue.Name;
        var label = GetText(name, UiTypeface, isSelected ? 11 : 10, LabelTextBrush, isSelected ? FontWeight.SemiBold : FontWeight.Normal);
        if (!CueLabelLayout.TryPlace(labelX, label.Width, label.Height, wave.Width,
                wave.Top + 1, wave.Bottom - 2, occupiedLabels, out var placement)) return;
        occupiedLabels.Add(placement);
        ctx.FillRectangle(LabelBgBrush, placement, 2);
        ctx.DrawText(label, new Point(placement.X + 2, placement.Y));
    }

    private static readonly Geometry MemoryMarker = CreateTriangle(new Point(-5, 0), new Point(5, 0), new Point(0, 8));

    // ── Resource caches ────────────────────────────────────────────────────

    private static Geometry CreateTriangle(Point a, Point b, Point c)
    {
        var geo = new StreamGeometry();
        using (var g = geo.Open()) { g.BeginFigure(a, true); g.LineTo(b); g.LineTo(c); g.EndFigure(true); }
        return geo;
    }

    private static Color ParseColor(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var c)) return c;
        return Color.FromRgb(232, 234, 237);
    }

    private IBrush GetBrush(string? hex)
    {
        hex ??= "";
        if (!_brushCache.TryGetValue(hex, out var b))
            _brushCache[hex] = b = new SolidColorBrush(ParseColor(hex)).ToImmutable();
        return b;
    }

    private IBrush GetLoopFill(string? hex, bool selected)
    {
        var key = (hex ?? "") + (selected ? "|s" : "");
        if (!_loopFillCache.TryGetValue(key, out var b))
        {
            var c = ParseColor(hex);
            _loopFillCache[key] = b = new SolidColorBrush(Color.FromArgb(selected ? (byte)70 : (byte)45, c.R, c.G, c.B)).ToImmutable();
        }
        return b;
    }

    private IPen GetPen(string? hex, double thickness)
    {
        var key = (hex ?? "") + "|" + thickness.ToString(CultureInfo.InvariantCulture);
        if (!_penCache.TryGetValue(key, out var p))
            _penCache[key] = p = new Pen(GetBrush(hex), thickness).ToImmutable();
        return p;
    }

    private FormattedText GetText(string text, Typeface typeface, double size, IBrush brush, FontWeight weight = FontWeight.Normal)
    {
        var key = $"{text}|{size}|{(int)weight}|{typeface.FontFamily.Name}|{brush.GetHashCode()}";
        if (_textCache.TryGetValue(key, out var ft)) return ft;
        if (_textCache.Count > 1024) _textCache.Clear();
        ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(typeface.FontFamily, FontStyle.Normal, weight), size, brush);
        _textCache[key] = ft;
        return ft;
    }

    private static (IBrush Fill, IBrush Band, IPen Edge) GetPhraseStyle(string? label)
    {
        label ??= "";
        if (PhraseStyles.TryGetValue(label, out var s)) return s;
        var c = label.ToLowerInvariant() switch
        {
            "intro" => Color.FromRgb(90, 167, 232),
            "build" or "buildup" => Color.FromRgb(229, 166, 69),
            "drop" => Color.FromRgb(229, 96, 90),
            "breakdown" => Color.FromRgb(170, 114, 255),
            "outro" => Color.FromRgb(78, 201, 176),
            "bridge" => Color.FromRgb(122, 128, 138),
            _ => Color.FromRgb(92, 98, 107),
        };
        s = (new SolidColorBrush(Color.FromArgb(170, c.R, c.G, c.B)).ToImmutable(),
             new SolidColorBrush(Color.FromArgb(12, c.R, c.G, c.B)).ToImmutable(),
             new Pen(new SolidColorBrush(Color.FromArgb(50, c.R, c.G, c.B)).ToImmutable(), 1).ToImmutable());
        PhraseStyles[label] = s;
        return s;
    }

    // ── Mouse interaction ──────────────────────────────────────────────────

    private (DragKind Kind, OrbitCue? Cue) HitTest(Point pt)
    {
        if (Cues is null) return (DragKind.None, null);
        double w = Bounds.Width;
        double best = HitRadius;
        (DragKind, OrbitCue?) hit = (DragKind.None, null);

        foreach (var c in Cues)
        {
            if (c.IsLoop)
            {
                double d1 = Math.Abs(pt.X - TimeToX(c.Timestamp, w));
                double d2 = Math.Abs(pt.X - TimeToX(c.LoopEndSeconds, w));
                if (d1 < best) { best = d1; hit = (DragKind.LoopStart, c); }
                if (d2 < best) { best = d2; hit = (DragKind.LoopEnd, c); }
            }
            else
            {
                double x = TimeToX(c.Timestamp, w);
                double d = Math.Abs(pt.X - x);
                // The hot cue flag (to the right of the line) is grabbable too.
                bool onFlag = c.SlotIndex >= 0 && pt.Y >= RulerHeight && pt.Y <= RulerHeight + FlagHeight && pt.X >= x && pt.X <= x + FlagWidth;
                if (onFlag) d = Math.Min(d, 0.5);
                if (d < best) { best = d; hit = (DragKind.Cue, c); }
            }
        }
        return hit;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var props = e.GetCurrentPoint(this).Properties;
        var pt = e.GetPosition(this);
        if (props.IsMiddleButtonPressed && _drag == DragKind.None && TrackDuration > 0)
        {
            // Middle button: take hold of the waveform and pull it along.
            _drag = DragKind.Pan;
            _pressPoint = pt;
            _panFrom = ScrollOffset;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed || TrackDuration <= 0 || _drag == DragKind.Pan) return;
        _pressPoint = pt;
        _dragMoved = false;

        // The bar ruler is the precise cursor: no cue grabbing, no playback.
        if (pt.Y < RulerHeight && PlaceCursorCommand is not null)
        {
            _drag = DragKind.Cursor;
            e.Pointer.Capture(this);
            PlaceCursor(TimeAt(pt), Bounds.Width);
            e.Handled = true;
            return;
        }

        if (OnMixHandle(pt))
        {
            _drag = DragKind.MixPoint;
            _dragMixTime = MixPointSeconds!.Value;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (ShowPhraseSections && IsInPhraseStrip(pt) && PhraseSegments is { Count: > 0 } phrases)
        {
            int boundary = PhraseBoundaryAt(pt.X, phrases);
            if (boundary > 0)
            {
                _drag = DragKind.PhraseBoundary;
                _dragPhraseIndex = boundary;
                _dragPhraseTime = phrases[boundary].Start;
                e.Pointer.Capture(this);
                return;
            }
            double at = TimeAt(pt);
            if (PhraseSelectedCommand?.CanExecute(at) == true) PhraseSelectedCommand.Execute(at);
            e.Handled = true;
            return;
        }

        if (OnGrip(pt))
        {
            _drag = DragKind.Track;
            _dragMeet = MeetSeconds!.Value;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        var (kind, cue) = HitTest(pt);
        if (kind != DragKind.None && cue != null)
        {
            _drag = kind;
            _dragCue = cue;
            if (SelectCueCommand?.CanExecute(cue) == true) SelectCueCommand.Execute(cue);
            e.Pointer.Capture(this);
            return;
        }

        // Empty waveform: move the playhead, and keep scrubbing while held.
        _drag = DragKind.Scrub;
        e.Pointer.Capture(this);
        ScrubbingChanged?.Invoke(this, true);
        Seek(TimeAt(pt), force: true);
    }

    private void PlaceCursor(double seconds, double width)
    {
        seconds = Math.Clamp(seconds, 0, TrackDuration);
        _readoutX = TimeToX(seconds, width);
        var barBeat = CueForgeGrid.FormatBarBeat(seconds, EffectiveBpm, GridOffset);
        _readout = new FormattedText(barBeat.Length > 0 ? $"{CueForgeGrid.FormatTime(seconds)}  {barBeat}" : CueForgeGrid.FormatTime(seconds),
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11, LabelTextBrush);
        if (PlaceCursorCommand?.CanExecute(seconds) == true) PlaceCursorCommand.Execute(seconds);
        InvalidateVisual();
    }

    private void Seek(double seconds, bool force)
    {
        var now = DateTime.UtcNow;
        if (!force && (now - _lastScrubSeek).TotalMilliseconds < ThrottleMs) return;
        _lastScrubSeek = now;
        if (SeekCommand?.CanExecute(seconds) == true) SeekCommand.Execute(seconds);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pt = e.GetPosition(this);
        double w = Bounds.Width;

        switch (_drag)
        {
            case DragKind.None:
                if (ShowPhraseSections && IsInPhraseStrip(pt) && PhraseSegments is { Count: > 0 } hoverPhrases)
                {
                    Cursor = PhraseBoundaryAt(pt.X, hoverPhrases) > 0 ? HandleCursor : Cursor.Default;
                    SetPhraseTip(true);
                    return;
                }
                SetPhraseTip(false);
                if (pt.Y < RulerHeight && PlaceCursorCommand is not null)
                {
                    Cursor = HandleCursor;
                    ToolTip.SetTip(this, "Click or drag in the bar ruler to place the cursor without playing");
                    return;
                }
                bool onMix = OnMixHandle(pt);
                if (onMix != _mixTipShown)
                {
                    _mixTipShown = onMix;
                    ToolTip.SetTip(this, onMix ? $"{MixPointLabel}: drag to move · snaps to cues and the grid, Shift = free" : null);
                }
                if (onMix) { Cursor = HandleCursor; return; }
                bool onGrip = OnGrip(pt);
                if (onGrip != _gripTipShown)
                {
                    _gripTipShown = onGrip;
                    ToolTip.SetTip(this, onGrip ? "Drag to slide this track under the line · snaps to cues and the grid, Shift = free" : null);
                }
                if (onGrip) { Cursor = HandleCursor; return; }
                var (kind, _) = HitTest(pt);
                Cursor = kind == DragKind.None ? ScrubCursor : HandleCursor;
                SetHoverTip(kind != DragKind.None);
                return;

            case DragKind.Scrub:
                Seek(TimeAt(pt), force: false);
                return;

            case DragKind.Cursor:
                PlaceCursor(TimeAt(pt), w);
                return;

            case DragKind.Pan:
                if (w > 0) ScrollOffset = KeepInView(_panFrom - (pt.X - _pressPoint.X) / w / Zoom, Zoom);
                return;

            case DragKind.Track:
                if (!_dragMoved && Math.Abs(pt.X - _pressPoint.X) < MarkerGesture<OrbitCue>.DragThresholdPixels) return;
                _dragMoved = true;
                SlideTrack(pt, e.KeyModifiers);
                return;
            case DragKind.MixPoint:
                if (!_dragMoved && Math.Abs(pt.X - _pressPoint.X) < MarkerGesture<OrbitCue>.DragThresholdPixels) return;
                _dragMoved = true;
                // From where it was, not from under the pointer: the handle is wider than the line.
                double raw = MixPointSeconds!.Value + (pt.X - _pressPoint.X) / w / Zoom * TrackDuration;
                _dragMixTime = SnapMixPoint(raw, TimeToX(raw, w), e.KeyModifiers);
                _readoutX = TimeToX(_dragMixTime, w);
                var mixBar = CueForgeGrid.FormatBarBeat(_dragMixTime, EffectiveBpm, GridOffset);
                _readout = new FormattedText($"{CueForgeGrid.FormatTime(_dragMixTime)}  {mixBar}".TrimEnd(),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11, LabelTextBrush);
                InvalidateVisual();
                return;

            case DragKind.PhraseBoundary:
                if (!_dragMoved && Math.Abs(pt.X - _pressPoint.X) < MarkerGesture<OrbitCue>.DragThresholdPixels) return;
                _dragMoved = true;
                _dragPhraseTime = ClampPhraseBoundary(SnapPhraseTime(XToTime(pt.X, w), e.KeyModifiers));
                _readoutX = TimeToX(_dragPhraseTime, w);
                var phraseBar = CueForgeGrid.FormatBarBeat(_dragPhraseTime, EffectiveBpm, GridOffset);
                _readout = new FormattedText(phraseBar.Length > 0 ? $"{CueForgeGrid.FormatTime(_dragPhraseTime)}  {phraseBar}" : CueForgeGrid.FormatTime(_dragPhraseTime),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11, LabelTextBrush);
                InvalidateStaticThrottled();
                return;
        }

        if (_dragCue == null) return;
        if (!_dragMoved)
        {
            if (Math.Abs(pt.X - _pressPoint.X) < MarkerGesture<OrbitCue>.DragThresholdPixels) return; // a click, not a drag
            _dragMoved = true;
            if (CueDragStartedCommand?.CanExecute(_dragCue) == true) CueDragStartedCommand.Execute(_dragCue);
        }

        double t = ApplySnap(XToTime(pt.X, w), e.KeyModifiers);
        switch (_drag)
        {
            case DragKind.Cue: _dragCue.Timestamp = t; break;
            case DragKind.LoopStart: _dragCue.Timestamp = Math.Min(t, _dragCue.LoopEndSeconds - 0.05); t = _dragCue.Timestamp; break;
            case DragKind.LoopEnd: _dragCue.LoopEndSeconds = Math.Max(t, _dragCue.Timestamp + 0.05); t = _dragCue.LoopEndSeconds; break;
        }

        _readoutX = TimeToX(t, w);
        var bar = CueForgeGrid.FormatBarBeat(t, EffectiveBpm, GridOffset);
        var text = bar.Length > 0 ? $"{CueForgeGrid.FormatTime(t)}  {bar}" : CueForgeGrid.FormatTime(t);
        _readout = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoTypeface, 11, LabelTextBrush);
        InvalidateStaticThrottled();
    }

    private bool _phraseTipShown;
    private void SetPhraseTip(bool inStrip)
    {
        if (inStrip == _phraseTipShown) return;
        _phraseTipShown = inStrip;
        if (inStrip) _hoverTipShown = false;
        ToolTip.SetTip(this, inStrip ? PhraseStripTip : null);
    }

    /// <summary>Index i ≥ 1 of the phrase whose start boundary is within the hit radius of <paramref name="x"/>; 0 when none.</summary>
    private int PhraseBoundaryAt(double x, IReadOnlyList<PhraseSegment> phrases)
    {
        int best = 0;
        double bestDist = HitRadius;
        for (int i = 1; i < phrases.Count; i++)
        {
            double d = Math.Abs(TimeToX(phrases[i].Start, Bounds.Width) - x);
            if (d <= bestDist) { bestDist = d; best = i; }
        }
        return best;
    }

    /// <summary>Snaps a boundary to multiples of <see cref="PhraseSnapBars"/> bars from Bar 1 (Shift = free).</summary>
    private double SnapPhraseTime(double t, KeyModifiers mods)
    {
        if ((mods & KeyModifiers.Shift) != 0 || EffectiveBpm <= 0) return t;
        double step = 240.0 / EffectiveBpm * Math.Max(1, PhraseSnapBars);
        return GridOffset + Math.Round((t - GridOffset) / step) * step;
    }

    /// <summary>Keeps a dragged boundary at least one bar inside its two neighbouring phrases.</summary>
    private double ClampPhraseBoundary(double t)
    {
        if (PhraseSegments is not { } phrases || _dragPhraseIndex < 1 || _dragPhraseIndex >= phrases.Count) return t;
        double minGap = EffectiveBpm > 0 ? 240.0 / EffectiveBpm : 1.0;
        double lo = phrases[_dragPhraseIndex - 1].Start + minGap;
        var cur = phrases[_dragPhraseIndex];
        double hi = cur.Start + cur.Duration - minGap;
        return hi > lo ? Math.Clamp(t, lo, hi) : t;
    }

    private bool _hoverTipShown;
    private void SetHoverTip(bool overMarker)
    {
        if (overMarker == _hoverTipShown) return;
        _hoverTipShown = overMarker;
        ToolTip.SetTip(this, overMarker ? CueFlagTip : null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHoverTip(false);
    }

    private void InvalidateStaticThrottled()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastInvalidate).TotalMilliseconds < ThrottleMs) { InvalidateVisual(); return; }
        _lastInvalidate = now;
        InvalidateStaticCache();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EndDrag(e.Pointer, commit: true, e.GetPosition(this));
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag(null, commit: true, null);
    }

    private void EndDrag(IPointer? pointer, bool commit, Point? at)
    {
        var kind = _drag;
        var cue = _dragCue;
        bool moved = _dragMoved;
        if (kind == DragKind.PhraseBoundary)
        {
            int index = _dragPhraseIndex;
            double time = _dragPhraseTime;
            _drag = DragKind.None;
            _dragPhraseIndex = -1;
            _dragMoved = false;
            _readout = null;
            pointer?.Capture(null);
            if (commit && moved && PhraseBoundaryMovedCommand is { } cmd)
            {
                var move = new PhraseBoundaryMove(index, time);
                if (cmd.CanExecute(move)) cmd.Execute(move);
            }
            InvalidateStaticCache();
            return;
        }
        _drag = DragKind.None;
        _dragCue = null;
        _dragMoved = false;
        _readout = null;
        pointer?.Capture(null);

        if (kind == DragKind.Scrub)
        {
            if (at is { } p) Seek(TimeAt(p), force: true);
            ScrubbingChanged?.Invoke(this, false);
        }
        else if (kind == DragKind.Track)
        {
            _slide = 0;
            if (!commit) { }
            else if (moved)
            {
                if (TrackMovedCommand?.CanExecute(_dragMeet) == true) TrackMovedCommand.Execute(_dragMeet);
            }
            else if (at is { } clicked) Seek(TimeAt(clicked), force: true);
            InvalidateStaticCache();
        }
        else if (kind == DragKind.MixPoint)
        {
            if (commit && moved && MixPointMovedCommand?.CanExecute(_dragMixTime) == true) MixPointMovedCommand.Execute(_dragMixTime);
        }
        else if (kind == DragKind.Cursor)
        {
            if (at is { } p && PlaceCursorCommand?.CanExecute(TimeAt(p)) == true) PlaceCursorCommand.Execute(TimeAt(p));
        }
        else if (commit && moved && cue != null)
        {
            InvalidateStaticCache();
            if (CueUpdatedCommand?.CanExecute(cue) == true) CueUpdatedCommand.Execute(cue);
        }
        else if (commit && !moved && cue != null && at != null)
        {
            // Released without passing the drag threshold: a click — play from the cue. The cue
            // itself was never touched, so a click can't nudge it.
            if (CueClickedCommand?.CanExecute(cue) == true) CueClickedCommand.Execute(cue);
        }
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (TrackDuration <= 0 || Bounds.Width <= 0) return;
        double zoom = Zoom;
        double window = 1.0 / zoom;
        bool scrollMode = (e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Control)) != 0 || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y);

        if (scrollMode)
        {
            double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
            ScrollOffset = KeepInView(ScrollOffset - delta * window * 0.15, zoom);
        }
        else
        {
            double anchor = e.GetPosition(this).X / Bounds.Width;
            double newZoom = Math.Clamp(zoom * Math.Pow(1.2, e.Delta.Y), MinZoom, Math.Max(MinZoom, MaxZoom));
            double scroll = IsLinked ? KeepInView(ScrollOffset + anchor / zoom - anchor / newZoom, newZoom)
                : CueForgeGrid.ZoomAround(ScrollOffset, zoom, newZoom, anchor);
            ZoomLevel = newZoom;
            ScrollOffset = scroll;
        }
        e.Handled = true;
    }

    // ── Invalidation ───────────────────────────────────────────────────────

    private void InvalidateStaticCache()
    {
        _staticDirty = true;
        InvalidateVisual();
    }

    private void OnCuesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateStaticCache();
    private void OnPhrasesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateStaticCache();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CuesProperty)
        {
            if (change.OldValue is ObservableCollection<OrbitCue> old) old.CollectionChanged -= OnCuesCollectionChanged;
            if (change.NewValue is ObservableCollection<OrbitCue> fresh) fresh.CollectionChanged += OnCuesCollectionChanged;
        }
        else if (change.Property == PhraseSegmentsProperty)
        {
            if (change.OldValue is ObservableCollection<PhraseSegment> old) old.CollectionChanged -= OnPhrasesCollectionChanged;
            if (change.NewValue is ObservableCollection<PhraseSegment> fresh) fresh.CollectionChanged += OnPhrasesCollectionChanged;
        }

        if (change.Property == CurrentPlayPositionProperty || change.Property == PlayerPositionProperty ||
            change.Property == IsPlayerPlayingProperty || change.Property == PlayerBrushProperty)
        {
            InvalidateVisual(); // playhead only — never rebuilds the cache
            return;
        }

        if (change.Property == MixBrushProperty || change.Property == MixPointLabelProperty)
        {
            _mixLabel = string.IsNullOrEmpty(MixPointLabel) ? null : new FormattedText(MixPointLabel, CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface(UiTypeface.FontFamily, FontStyle.Normal, FontWeight.SemiBold), 10, FlagTextBrush);
            InvalidateVisual();
            return;
        }
        if (change.Property == MeetSecondsProperty || change.Property == MeetBrushProperty) { InvalidateVisual(); return; }

        if (change.Property == MixPointSecondsProperty || change.Property == MixRegionEndSecondsProperty || change.Property == MixLoopProperty || change.Property == MixFillProperty)
        {
            InvalidateVisual();
            return;
        }

        if (change.Property == RevisionProperty)
        {
            if (_drag is DragKind.Cue or DragKind.LoopStart or DragKind.LoopEnd) InvalidateStaticThrottled();
            else InvalidateStaticCache();
            return;
        }

        if (change.Property == CuesProperty || change.Property == PhraseSegmentsProperty ||
            change.Property == BpmProperty || change.Property == GridBpmProperty || change.Property == GridOffsetProperty ||
            change.Property == BeatTimesProperty || change.Property == CompareBeatTimesProperty ||
            change.Property == SelectedPhraseIndexProperty ||
            change.Property == CompareDownbeatProperty || change.Property == MusicStartSecondsProperty ||
            change.Property == TrackDurationProperty || change.Property == BackgroundProperty ||
            change.Property == DetailProperty || change.Property == WaveformLowProperty || change.Property == WaveformMidProperty ||
            change.Property == WaveformHighProperty || change.Property == EnergyCurveProperty ||
            change.Property == OnsetDensityCurveProperty ||
            change.Property == ShowEnergyCurveProperty || change.Property == ShowOnsetDensityProperty ||
            change.Property == ShowPhraseSectionsProperty ||
            change.Property == ShowBeatGridProperty || change.Property == WaveformGainProperty ||
            change.Property == ZoomLevelProperty || change.Property == ScrollOffsetProperty ||
            change.Property == SelectedCueProperty ||
            change.Property == IntroRegionFillProperty || change.Property == IntroRegionEdgeProperty ||
            change.Property == OutroRegionFillProperty || change.Property == OutroRegionEdgeProperty)
        {
            InvalidateStaticCache();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_drag != DragKind.None) EndDrag(null, commit: true, null);
    }
}

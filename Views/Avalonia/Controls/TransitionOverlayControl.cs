using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// The transition editor's overlay: the outgoing track A and the incoming track B drawn on top of
/// each other on one shared, tempo-corrected timeline (<see cref="TransitionOverlayModel"/>), with
/// the blend window shaded, both gain curves, EQ swap points, bar numbers and the preview playhead.
/// Drag horizontally to shift where B comes in (snapped to cues, else B's bars; Shift = beats, Alt = free); the result goes
/// to <see cref="ShiftIncomingCommand"/> (the same mix-in state as the nudge buttons, undoable).
///
/// Performance: the two waveform envelopes and the two gain curves are built as geometries only
/// when the model, the waveform data or the size change. A frame (playhead moves during preview)
/// draws cached geometries, cached pens/brushes and cached labels — no allocations. Control.Render
/// runs on the UI thread, so reading styled properties here is safe.
/// </summary>
public sealed class TransitionOverlayControl : Control, global::Avalonia.Rendering.ICustomHitTest
{
    /// <summary>The whole overlay is interactive — shift-B from anywhere, and the handles where they
    /// are drawn. Without this Avalonia hit-tests the stroked curves themselves and misses the gaps.</summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    public static readonly StyledProperty<TransitionOverlayModel?> ModelProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, TransitionOverlayModel?>(nameof(Model));
    public static readonly StyledProperty<WaveformAnalysisData?> OutgoingWaveformProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, WaveformAnalysisData?>(nameof(OutgoingWaveform));
    public static readonly StyledProperty<WaveformAnalysisData?> IncomingWaveformProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, WaveformAnalysisData?>(nameof(IncomingWaveform));
    public static readonly StyledProperty<double?> PlayerPositionProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, double?>(nameof(PlayerPosition));
    /// <summary>Where the app's player is on this timeline (0 = mix-out), or null when it plays neither track.
    /// Its own line, beside <see cref="PlayheadSeconds"/>, for the editors; the player's own views don't set it.</summary>
    public double? PlayerPosition { get => GetValue(PlayerPositionProperty); set => SetValue(PlayerPositionProperty, value); }

    public static readonly StyledProperty<bool> IsPlayerPlayingProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, bool>(nameof(IsPlayerPlaying));
    /// <summary>False: the player is paused there, and its line is drawn faint.</summary>
    public bool IsPlayerPlaying { get => GetValue(IsPlayerPlayingProperty); set => SetValue(IsPlayerPlayingProperty, value); }

    public static readonly StyledProperty<IBrush?> PlayerBrushProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(PlayerBrush));
    public IBrush? PlayerBrush { get => GetValue(PlayerBrushProperty); set => SetValue(PlayerBrushProperty, value); }

    /// <summary>Opacity of the player's line while the player is paused.</summary>
    internal const double PausedPlayerOpacity = 0.5;

    public static readonly StyledProperty<double?> PlayheadSecondsProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, double?>(nameof(PlayheadSeconds));
    public static readonly StyledProperty<System.Windows.Input.ICommand?> ShiftIncomingCommandProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, System.Windows.Input.ICommand?>(nameof(ShiftIncomingCommand));
    /// <summary>Receives an <see cref="OverlayFaderDrag"/> when a fader-shape handle is dropped on a bar line.</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> SetFaderPointCommandProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, System.Windows.Input.ICommand?>(nameof(SetFaderPointCommand));

    /// <summary>Playback view: this many bars fill the width and the timeline scrolls under a fixed playhead.
    /// 0 (the editor) fits the whole timeline and moves the playhead instead.</summary>
    public static readonly StyledProperty<double> FollowBarsProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, double>(nameof(FollowBars));
    /// <summary>A above and B below, instead of over each other.</summary>
    /// <summary>0 = the two tracks lie over each other, 1 = outgoing above and incoming below. Values between slide them
    /// apart (class "splits-on-hover"; the movement is in Themes/Motion.axaml).</summary>
    public static readonly StyledProperty<double> SplitProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, double>(nameof(Split));
    public static readonly StyledProperty<bool> LanesProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, bool>(nameof(Lanes));

    public static readonly StyledProperty<IBrush?> OutgoingFillProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(OutgoingFill));
    public static readonly StyledProperty<IBrush?> IncomingFillProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(IncomingFill));
    public static readonly StyledProperty<IBrush?> OutgoingCurveBrushProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(OutgoingCurveBrush));
    public static readonly StyledProperty<IBrush?> IncomingCurveBrushProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(IncomingCurveBrush));
    public static readonly StyledProperty<IBrush?> OverlapFillProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(OverlapFill));
    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(GridBrush));
    public static readonly StyledProperty<IBrush?> LabelBrushProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(LabelBrush));
    public static readonly StyledProperty<IBrush?> MarkerBrushProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(MarkerBrush));
    public static readonly StyledProperty<IBrush?> PlayheadBrushProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, IBrush?>(nameof(PlayheadBrush));

    public TransitionOverlayModel? Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }
    public WaveformAnalysisData? OutgoingWaveform { get => GetValue(OutgoingWaveformProperty); set => SetValue(OutgoingWaveformProperty, value); }
    public WaveformAnalysisData? IncomingWaveform { get => GetValue(IncomingWaveformProperty); set => SetValue(IncomingWaveformProperty, value); }
    public double? PlayheadSeconds { get => GetValue(PlayheadSecondsProperty); set => SetValue(PlayheadSecondsProperty, value); }
    public System.Windows.Input.ICommand? ShiftIncomingCommand { get => GetValue(ShiftIncomingCommandProperty); set => SetValue(ShiftIncomingCommandProperty, value); }
    public System.Windows.Input.ICommand? SetFaderPointCommand { get => GetValue(SetFaderPointCommandProperty); set => SetValue(SetFaderPointCommandProperty, value); }
    public double FollowBars { get => GetValue(FollowBarsProperty); set => SetValue(FollowBarsProperty, value); }
    public bool Lanes { get => GetValue(LanesProperty); set => SetValue(LanesProperty, value); }
    public double Split { get => GetValue(SplitProperty); set => SetValue(SplitProperty, value); }
    public IBrush? OutgoingFill { get => GetValue(OutgoingFillProperty); set => SetValue(OutgoingFillProperty, value); }
    public IBrush? IncomingFill { get => GetValue(IncomingFillProperty); set => SetValue(IncomingFillProperty, value); }
    public IBrush? OutgoingCurveBrush { get => GetValue(OutgoingCurveBrushProperty); set => SetValue(OutgoingCurveBrushProperty, value); }
    public IBrush? IncomingCurveBrush { get => GetValue(IncomingCurveBrushProperty); set => SetValue(IncomingCurveBrushProperty, value); }
    public IBrush? OverlapFill { get => GetValue(OverlapFillProperty); set => SetValue(OverlapFillProperty, value); }
    public IBrush? GridBrush { get => GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public IBrush? LabelBrush { get => GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }
    public IBrush? MarkerBrush { get => GetValue(MarkerBrushProperty); set => SetValue(MarkerBrushProperty, value); }
    public IBrush? PlayheadBrush { get => GetValue(PlayheadBrushProperty); set => SetValue(PlayheadBrushProperty, value); }

    public static readonly StyledProperty<double?> MeetSecondsProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, double?>(nameof(MeetSeconds));
    /// <summary>Where the two tracks' cues meet (shared seconds); null draws nothing.</summary>
    public double? MeetSeconds { get => GetValue(MeetSecondsProperty); set => SetValue(MeetSecondsProperty, value); }

    public static readonly StyledProperty<bool> ShowBassProperty =
        AvaloniaProperty.Register<TransitionOverlayControl, bool>(nameof(ShowBass));
    /// <summary>A strip along the bottom: which track's bass you hear.</summary>
    public bool ShowBass { get => GetValue(ShowBassProperty); set => SetValue(ShowBassProperty, value); }

    private const double BassStripHeight = 16;
    /// <summary>What is left for the waveforms, curves and handles.</summary>
    private Size PlotSize => ShowBass ? Bounds.Size.WithHeight(Math.Max(0, Bounds.Height - BassStripHeight)) : Bounds.Size;

    /// <summary>When each track's bass sounds: up to and from a hard swap, else as long as the track is in the mix.</summary>
    public static (double OutgoingEnd, double IncomingStart) BassSpans(TransitionOverlayModel model)
    {
        foreach (var marker in model.Markers)
            if (marker.Label == "Bass swap") return (marker.Seconds, marker.Seconds);
        return (model.WindowSeconds, 0);
    }

    private void DrawBass(DrawingContext ctx, TransitionOverlayModel model, double w, double top)
    {
        var (outgoingEnd, incomingStart) = BassSpans(model);
        double name = 0;
        if (Label("Bass") is { } label) { ctx.DrawText(label, new Point(4, top + (BassStripHeight - label.Height) / 2)); name = label.Width + 12; }
        double x0 = Math.Max(name, TimeToX(Math.Max(model.StartTime, model.OutgoingSharedTime(0)), model, w)), x1 = TimeToX(outgoingEnd, model, w), x2 = Math.Max(name, TimeToX(incomingStart, model, w));
        if (OutgoingCurveBrush != null && x1 > x0) ctx.FillRectangle(OutgoingCurveBrush, new Rect(x0, top + 3, x1 - x0, 4), 2);
        if (IncomingCurveBrush != null && w > x2) ctx.FillRectangle(IncomingCurveBrush, new Rect(x2, top + 9, w - x2, 4), 2);
    }

    private const double RulerHeight = 14;
    /// <summary>Below this height no bar numbers or names are drawn.</summary>
    private const double SmallHeight = 40;
    private bool _small;
    private const double ColumnStep = 2; // px per envelope sample
    /// <summary>Where the fixed playhead stands in the playback view (share of the width).</summary>
    public const double FollowPlayheadShare = 0.36;
    /// <summary>Height of the plain bar drawn for a track without a waveform (share of full).</summary>
    private const double PlainBarLevel = 0.35;

    // Cached geometry (rebuilt on model / data / size change only).
    private StreamGeometry? _outgoingEnvelope, _incomingEnvelope, _outgoingCurve, _incomingCurve;
    private Size _builtFor;
    private bool _geometryDirty = true;

    // Cached pens and labels (rebuilt when a brush changes).
    private IPen? _gridPen, _barPen, _edgePen, _markerPen, _playheadPen, _outCurvePen, _inCurvePen;
    private IPen? _inStemPen, _outStemPen, _faderOutlinePen;
    private bool _pensDirty = true;
    private readonly Dictionary<int, FormattedText> _barLabels = new();
    private readonly Dictionary<string, FormattedText> _textLabels = new();
    private static readonly Typeface MonoTypeface = new(new FontFamily("Cascadia Mono, Consolas, monospace"));
    private static readonly Typeface UiTypeface = new("Inter");

    // Drag state (shift B).
    private bool _pressed, _dragging;
    private double _pressX, _dragOffsetSeconds;
    private double _ghostTarget;
    private SnapKind _ghostSnapKind;
    private string? _ghostSnapLabel;

    // Drag state (one of the fader-shape handles).
    private OverlayFaderPoint? _faderPressed;
    private bool _faderDragging;
    private double _faderPressX, _faderGhostShare;

    static readonly OverlayFaderPoint[] FaderPoints =
    {
        OverlayFaderPoint.IncomingFullLevel,
        OverlayFaderPoint.BassSwap,
        OverlayFaderPoint.OutgoingFadeStart,
    };

    private const double FaderHandleRadius = 4.5;
    private const double IncomingFullLaneOffset = 9;   // y below the ruler
    private const double OutgoingFadeLaneOffset = 21;  // y below the ruler

    static TransitionOverlayControl()
    {
        AffectsRender<TransitionOverlayControl>(PlayheadSecondsProperty, PlayerPositionProperty, IsPlayerPlayingProperty, SetFaderPointCommandProperty, SplitProperty, MeetSecondsProperty, ShowBassProperty);
        FocusableProperty.OverrideDefaultValue<TransitionOverlayControl>(false);
    }

    public TransitionOverlayControl()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FollowBarsProperty)
            Cursor = FollowBars > 0 ? Cursor.Default : new Cursor(StandardCursorType.SizeWestEast);
        if (change.Property == ModelProperty || change.Property == FollowBarsProperty || change.Property == LanesProperty || change.Property == OutgoingWaveformProperty || change.Property == IncomingWaveformProperty)
        {
            _geometryDirty = true;
            InvalidateVisual();
        }
        else if (change.Property == OutgoingCurveBrushProperty || change.Property == IncomingCurveBrushProperty ||
                 change.Property == GridBrushProperty || change.Property == LabelBrushProperty ||
                 change.Property == MarkerBrushProperty || change.Property == PlayheadBrushProperty || change.Property == PlayerBrushProperty ||
                 change.Property == OutgoingFillProperty || change.Property == IncomingFillProperty ||
                 change.Property == OverlapFillProperty)
        {
            _pensDirty = true;
            _barLabels.Clear();
            _textLabels.Clear();
            InvalidateVisual();
        }
    }

    // ── Mapping ──────────────────────────────────────────────────────────────────────────

    /// <summary>Shared-timeline seconds → x (pure, for tests and drawing).</summary>
    public static double TimeToX(double seconds, TransitionOverlayModel model, double width) =>
        width <= 0 ? 0 : (seconds - model.StartTime) / model.SpanSeconds * width;

    /// <summary>x → shared-timeline seconds.</summary>
    public static double XToTime(double x, TransitionOverlayModel model, double width) =>
        width <= 0 ? model.StartTime : model.StartTime + x / width * model.SpanSeconds;

    /// <summary>Width of the whole timeline when <paramref name="followBars"/> of it fill the view (0 = it fits).</summary>
    public static double TimelineWidth(TransitionOverlayModel model, double viewWidth, double followBars) =>
        followBars > 0 ? viewWidth * model.SpanSeconds / (followBars * model.BarSeconds) : viewWidth;

    // ── Rendering ────────────────────────────────────────────────────────────────────────

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        var size = PlotSize;
        var model = Model;
        if (model == null || size.Width < 2 || size.Height < RulerHeight + 8) return;

        if (_pensDirty) BuildPens();
        // In a small bar the bar numbers and names would take half the room: only the waveforms, over the
        // full height, by drawing the ruler above the top edge.
        _small = size.Height < SmallHeight;
        if (_small)
        {
            using (ctx.PushClip(new Rect(size)))
            using (ctx.PushTransform(Matrix.CreateTranslation(0, -RulerHeight)))
                DrawAll(ctx, model, size.WithHeight(size.Height + RulerHeight));
            return;
        }
        DrawAll(ctx, model, size);
        if (ShowBass) DrawBass(ctx, model, size.Width, size.Height);
        if (MeetSeconds is { } meet && _playheadPen != null)
        {
            double x = TimeToX(meet, model, size.Width);
            ctx.DrawLine(_playheadPen, new Point(x, 0), new Point(x, size.Height));
            if (Label("Meet here") is { } here) ctx.DrawText(here, new Point(Math.Min(x + 4, size.Width - here.Width - 2), (size.Height - here.Height) / 2));
        }
    }

    private void DrawAll(DrawingContext ctx, TransitionOverlayModel model, Size size)
    {
        if (FollowBars > 0)
        {
            // The same drawing on a wider timeline, slid so that "now" stays under the playhead.
            double wide = TimelineWidth(model, size.Width, FollowBars), at = size.Width * FollowPlayheadShare;
            using (ctx.PushTransform(Matrix.CreateTranslation(at - TimeToX(PlayheadSeconds ?? 0, model, wide), 0)))
                DrawTimeline(ctx, model, new Size(wide, size.Height));
            if (_playheadPen != null) ctx.DrawLine(_playheadPen, new Point(at, 0), new Point(at, size.Height));
            return;
        }
        DrawTimeline(ctx, model, size);
    }

    private void DrawTimeline(DrawingContext ctx, TransitionOverlayModel model, Size size)
    {
        if (_geometryDirty || Math.Abs(_builtFor.Width - size.Width) > 0.5 || Math.Abs(_builtFor.Height - size.Height) > 0.5)
            BuildGeometry(model, size);

        double w = size.Width, top = RulerHeight, h = size.Height;

        // Blend window.
        double ox0 = TimeToX(0, model, w), ox1 = TimeToX(model.WindowSeconds, model, w);
        if (OverlapFill != null && model.HasBlendZone) ctx.FillRectangle(OverlapFill, new Rect(ox0, top, Math.Max(0, ox1 - ox0), h - top));

        DrawGrid(ctx, model, w, h);

        // A, then B (B shifted while dragging).
        // Splitting moves the finished shapes, so a frame of it costs no more than any other.
        double split = Lanes ? 0 : Split;
        var toUpper = LaneTransform(split, h, upper: true);
        if (split > 0.01 && _gridPen != null) ctx.DrawLine(_gridPen, new Point(0, (top + h) / 2), new Point(w, (top + h) / 2));
        using (ctx.PushTransform(toUpper))
            if (_outgoingEnvelope != null && OutgoingFill != null) ctx.DrawGeometry(OutgoingFill, null, _outgoingEnvelope);
        double shiftPx = _dragging ? _dragOffsetSeconds / model.SpanSeconds * w : 0;
        using (ctx.PushTransform(LaneTransform(split, h, upper: false) * Matrix.CreateTranslation(shiftPx, 0)))
        {
            if (_incomingEnvelope != null && IncomingFill != null) ctx.DrawGeometry(IncomingFill, null, _incomingEnvelope);
            if (_incomingCurve != null && _inCurvePen != null) ctx.DrawGeometry(null, _inCurvePen, _incomingCurve);
        }
        using (ctx.PushTransform(toUpper))
            if (_outgoingCurve != null && _outCurvePen != null) ctx.DrawGeometry(null, _outCurvePen, _outgoingCurve);

        if (model.LoopRegion is { } loop) DrawLoop(ctx, model, loop, w, h, toUpper);

        // Window edges.
        if (_edgePen != null)
        {
            ctx.DrawLine(_edgePen, new Point(ox0, top), new Point(ox0, h));
            ctx.DrawLine(_edgePen, new Point(ox1, top), new Point(ox1, h));
        }

        // Cues: A's hang from the ruler, B's stand on the bottom edge (they move with B while dragging it).
        DrawCues(ctx, model.OutgoingCues, model, w, h, outgoing: true, 0);
        DrawCues(ctx, model.IncomingCues, model, w, h, outgoing: false, shiftPx);
        double markerLift = model.IncomingCues.Count > 0 ? CueLabelHeight : 0;

        // EQ swap points.
        if (_markerPen != null)
        {
            _markerNames.Clear();
            foreach (var m in model.Markers)
            {
                double mx = TimeToX(m.Seconds, model, w);
                ctx.DrawLine(_markerPen, new Point(mx, top), new Point(mx, h));
                if (Label(m.Label) is not { } label) continue;
                double lx = Math.Min(mx + 4, w - label.Width - 2), bottom = h - 2 - markerLift;
                int row = FreeRow(_markerNames, lx, label.Width, (int)((bottom - top) / label.Height));
                if (row >= 0) ctx.DrawText(label, new Point(lx, bottom - (row + 1) * label.Height));
            }
        }

        // Drag handles of the cue-timed fader shape (only when dragging them can change something).
        if (model.FaderShape is not null && SetFaderPointCommand != null)
        {
            DrawFaderHandles(ctx, model, w, h);

            if (_faderPressed is { } draggedHandle && _faderDragging)
            {
                var ghostCenter = FaderHandleAt(draggedHandle, _faderGhostShare, model, w, h);
                DrawFaderGlyph(ctx, draggedHandle, ghostCenter, ghost: true);
                if (GhostFaderText(model, draggedHandle) is { } faderGhost)
                    ctx.DrawText(faderGhost, new Point(Math.Clamp(ghostCenter.X + 8, 0, Math.Max(0, w - faderGhost.Width)), top + 2));
            }
        }

        // Ghost readout while dragging: where B would come in.
        var ghostText = _ghostSnapLabel is { } snapLabel && _ghostSnapKind != SnapKind.None
            ? $"B in {FormatTime(_ghostTarget)} · {snapLabel}"
            : $"B in {FormatTime(_ghostTarget)}";
        if (_dragging && Label(ghostText) is { } ghost)
            ctx.DrawText(ghost, new Point(Math.Clamp(ox0 + shiftPx + 4, 0, Math.Max(0, w - ghost.Width)), top + 2));

        // Preview playhead.
        if (FollowBars <= 0 && PlayheadSeconds is { } p && _playheadPen != null && p >= model.StartTime && p <= model.EndTime)
        {
            double px = TimeToX(p, model, w);
            ctx.DrawLine(_playheadPen, new Point(px, 0), new Point(px, h));
        }
        if (PlayerPosition is { } player && _playerPen.For(PlayerBrush) is { } pen)
        {
            using var _ = ctx.PushOpacity(IsPlayerPlaying ? 1 : PausedPlayerOpacity);
            double x = TimeToX(player, model, w);
            // Before or after the part shown: an arrow says which way it is.
            if (x < 0 || x > w)
                using (ctx.PushTransform(Matrix.CreateTranslation(x < 0 ? 2 : w - 2, h / 2)))
                    ctx.DrawGeometry(PlayerBrush, null, x < 0 ? PlayerBefore : PlayerAfter);
            else
            {
                ctx.DrawLine(PlayerPen.Edge, new Point(x, RulerHeight), new Point(x, h));
                ctx.DrawLine(pen, new Point(x, 0), new Point(x, h));
            }
        }
    }

    private readonly List<(double Left, double Right, int Row)> _markerNames = new();

    /// <summary>The lowest row in which a name doesn't run into one already placed (a bass swap and a double drop
    /// share the same beat), and remembers it there. -1 when no row is free: the name is left out, its line stays.</summary>
    internal static int FreeRow(List<(double Left, double Right, int Row)> placed, double left, double width, int rows)
    {
        for (int row = 0; row < Math.Max(1, rows); row++)
        {
            bool free = true;
            foreach (var other in placed)
                if (other.Row == row && left < other.Right + 4 && other.Left < left + width + 4) { free = false; break; }
            if (!free) continue;
            placed.Add((left, left + width, row));
            return row;
        }
        return -1;
    }

    private IBrush? _loopFill;
    private readonly PlayerPen _playerPen = new();
    // Made on first use: loading the class must not need a graphics platform.
    private static Geometry? _playerBefore;
    private static Geometry PlayerBefore => _playerBefore ??= Geometry.Parse("M 0 0 L 7 -5 L 7 5 Z");
    private static Geometry? _playerAfter;
    private static Geometry PlayerAfter => _playerAfter ??= Geometry.Parse("M 0 0 L -7 -5 L -7 5 Z");

    /// <summary>The loop A is held in: a band from where it starts to where it stops, with a line where each
    /// repeat begins, and how long it lasts.</summary>
    private void DrawLoop(DrawingContext ctx, TransitionOverlayModel model, (double Start, double End, double Pass) loop, double w, double h, Matrix lane)
    {
        if (_loopFill is null || _outCurvePen is null || _outStemPen is null) return;
        double x0 = TimeToX(loop.Start, model, w), x1 = TimeToX(loop.End, model, w), pass = loop.Pass / model.SpanSeconds * w;
        using (ctx.PushTransform(lane))
        {
            ctx.FillRectangle(_loopFill, new Rect(x0, RulerHeight, Math.Max(1, x1 - x0), h - RulerHeight));
            ctx.DrawLine(_outCurvePen, new Point(x0, RulerHeight), new Point(x0, h));
            ctx.DrawLine(_outCurvePen, new Point(x1, RulerHeight), new Point(x1, h));
            if (pass >= 6)
                for (double x = x0 + pass; x < x1 - 1; x += pass) ctx.DrawLine(_outStemPen, new Point(x, RulerHeight), new Point(x, h));
        }
        if (Label(model.LoopLabel) is not { } name) return;
        double x2 = Math.Clamp(x0 + 5, 0, Math.Max(0, w - name.Width - 6)), y = RulerHeight + CueLabelHeight + 2;
        ctx.FillRectangle(CueForgeWaveformControl.LabelBgBrush, new Rect(x2, y, name.Width + 6, name.Height + 2), 2);
        ctx.DrawText(name, new Point(x2 + 3, y + 1));
    }

    private const double CueLabelHeight = 13, CueTick = 18;

    /// <summary>One track's cues: a coloured tick with its name, and a shaded band for a loop. A name that
    /// would run into the one before it is left out; its tick stays.</summary>
    private void DrawCues(DrawingContext ctx, IReadOnlyList<OverlayCue> cues, TransitionOverlayModel model, double w, double h, bool outgoing, double shiftPx)
    {
        double free = double.NegativeInfinity;
        foreach (var cue in cues)
        {
            var (pen, fill) = CueBrushes(cue.Color);
            double x = TimeToX(cue.Seconds, model, w) + shiftPx;
            double y0 = outgoing ? RulerHeight : h - CueTick, y1 = outgoing ? RulerHeight + CueTick : h;
            if (cue.EndSeconds is { } end)
            {
                double x1 = TimeToX(end, model, w) + shiftPx;
                double half = (RulerHeight + h) / 2;
                ctx.FillRectangle(fill, new Rect(x, outgoing ? RulerHeight : half, Math.Max(1, x1 - x), h - half));
                ctx.DrawLine(pen, new Point(x1, y0), new Point(x1, y1));
            }
            ctx.DrawLine(pen, new Point(x, y0), new Point(x, y1));
            if (x + 3 < free || Label(cue.Label) is not { } name || x + 3 + name.Width > w) continue;
            ctx.DrawText(name, new Point(x + 3, outgoing ? RulerHeight + 1 : h - CueLabelHeight));
            free = x + 3 + name.Width + 4;
        }
    }

    /// <summary>The cue under the pointer (outgoing above, incoming below), as its place on the timeline.</summary>
    public (double Seconds, bool Outgoing)? CueAt(Point position)
    {
        if (Model is not { } model || PlotSize is not { Width: > 0 } size) return null;
        bool outgoing = position.Y < (RulerHeight + size.Height) / 2;
        (double, bool)? found = null;
        double best = 10;
        foreach (var cue in outgoing ? model.OutgoingCues : model.IncomingCues)
        {
            double x = TimeToX(cue.Seconds, model, size.Width), name = Math.Abs(position.X - x);
            if (name < best) { best = name; found = (cue.Seconds, outgoing); }
        }
        return found;
    }

    private readonly Dictionary<string, (IPen Line, IBrush Fill)> _cueBrushes = new();

    private (IPen Line, IBrush Fill) CueBrushes(string color)
    {
        if (_cueBrushes.TryGetValue(color, out var brushes)) return brushes;
        // The colour is the cue's own data; an unreadable one is drawn like a label.
        var c = Color.TryParse(color, out var parsed) ? parsed : (LabelBrush as ISolidColorBrush)?.Color ?? Colors.Gray;
        if (_cueBrushes.Count > 64) _cueBrushes.Clear();
        return _cueBrushes[color] = (new Pen(new SolidColorBrush(c).ToImmutable(), 2).ToImmutable(), new SolidColorBrush(c, 0.22).ToImmutable());
    }

    /// <summary>From the full height (<paramref name="split"/> 0) to the upper or lower half (1), keeping a small gap.</summary>
    public static Matrix LaneTransform(double split, double height, bool upper)
    {
        double mid = (RulerHeight + height) / 2, quarter = (height - RulerHeight) / 4;
        double scale = 1 - split * 0.52, center = mid + (upper ? -split : split) * quarter;
        return Matrix.CreateScale(1, scale) * Matrix.CreateTranslation(0, center - mid * scale);
    }

    private void DrawGrid(DrawingContext ctx, TransitionOverlayModel model, double w, double h)
    {
        if (_barPen == null || _gridPen == null) return;
        double bar = model.BarSeconds;
        double barPx = bar / model.SpanSeconds * w;
        if (barPx <= 0) return;
        int labelEvery = 1;
        while (labelEvery * barPx < 28 && labelEvery < 64) labelEvery *= 2;
        int first = (int)Math.Ceiling(model.StartTime / bar - 1e-6);
        int last = (int)Math.Floor(model.EndTime / bar + 1e-6);
        for (int k = first; k <= last; k++)
        {
            double x = Math.Round(TimeToX(k * bar, model, w)) + 0.5;
            bool phrase = k % 4 == 0;
            ctx.DrawLine(phrase ? _barPen : _gridPen, new Point(x, RulerHeight), new Point(x, h));
            if (k % labelEvery == 0 && BarLabel(TransitionOverlayModel.BarLabel(k)) is { } label)
                ctx.DrawText(label, new Point(x + 3, (RulerHeight - label.Height) / 2));
        }
    }

    // ── Fader-shape handles ──────────────────────────────────────────────────────────────

    /// <summary>Where <paramref name="point"/>'s handle is drawn, and what the pointer hits. Each
    /// handle owns a lane: the three coincide on a double drop (one bar, three points), and must
    /// stay separately grabbable there. Null when the current technique has no fader shape.</summary>
    public static Point? FaderHandleCenter(TransitionOverlayModel model, OverlayFaderPoint point, double width, double height)
    {
        if (model.FaderShape is not { } shape) return null;
        double share = point switch
        {
            OverlayFaderPoint.IncomingFullLevel => shape.RiseEnd,
            OverlayFaderPoint.BassSwap => shape.BassSwap,
            _ => shape.OutgoingFadeStart,
        };
        return FaderHandleAt(point, share, model, width, height);
    }

    private static Point FaderHandleAt(OverlayFaderPoint point, double share, TransitionOverlayModel model, double width, double height)
    {
        double x = TimeToX(share * model.ShapeSeconds, model, width);
        double y = point switch
        {
            OverlayFaderPoint.IncomingFullLevel => RulerHeight + IncomingFullLaneOffset,
            OverlayFaderPoint.OutgoingFadeStart => RulerHeight + OutgoingFadeLaneOffset,
            _ => RulerHeight + (height - RulerHeight) / 2,
        };
        return new Point(x, y);
    }

    private static double FaderShareOf(TransitionOverlayModel model, OverlayFaderPoint point) =>
        model.FaderShape is not { } shape ? 0 : point switch
        {
            OverlayFaderPoint.IncomingFullLevel => shape.RiseEnd,
            OverlayFaderPoint.BassSwap => shape.BassSwap,
            _ => shape.OutgoingFadeStart,
        };

    private static string FaderPointLabel(OverlayFaderPoint point) => point switch
    {
        OverlayFaderPoint.IncomingFullLevel => "B full level",
        OverlayFaderPoint.BassSwap => "Bass swap",
        _ => "A fade start",
    };

    private static OverlayFaderPoint? HitTestFaderHandle(TransitionOverlayModel model, Point position, Size size)
    {
        if (model.FaderShape is null) return null;
        OverlayFaderPoint? found = null;
        double best = double.MaxValue;
        foreach (var point in FaderPoints)
        {
            if (FaderHandleCenter(model, point, size.Width, size.Height) is not { } center) continue;
            double dx = Math.Abs(position.X - center.X);
            double dy = Math.Abs(position.Y - center.Y);
            if (dx > 10 || dy > 10) continue;
            double distance = dx + dy;
            if (distance < best) { best = distance; found = point; }
        }
        return found;
    }

    /// <summary>Draws the three handles at their current points, with a thin stem to the curve
    /// point each one controls. Stroke choices are cached in <see cref="BuildPens"/>.</summary>
    private void DrawFaderHandles(DrawingContext ctx, TransitionOverlayModel model, double w, double h)
    {
        if (model.FaderShape is null) return;
        if (FaderHandleCenter(model, OverlayFaderPoint.IncomingFullLevel, w, h) is { } full)
        {
            if (_inStemPen != null) ctx.DrawLine(_inStemPen, new Point(full.X, RulerHeight), full);
            DrawFaderGlyph(ctx, OverlayFaderPoint.IncomingFullLevel, full, ghost: false);
        }
        if (FaderHandleCenter(model, OverlayFaderPoint.OutgoingFadeStart, w, h) is { } fade)
        {
            if (_outStemPen != null) ctx.DrawLine(_outStemPen, new Point(fade.X, RulerHeight), fade);
            DrawFaderGlyph(ctx, OverlayFaderPoint.OutgoingFadeStart, fade, ghost: false);
        }
        if (FaderHandleCenter(model, OverlayFaderPoint.BassSwap, w, h) is { } bass)
            DrawFaderGlyph(ctx, OverlayFaderPoint.BassSwap, bass, ghost: false);
    }

    private void DrawFaderGlyph(DrawingContext ctx, OverlayFaderPoint point, Point center, bool ghost)
    {
        IBrush? fill = point switch
        {
            OverlayFaderPoint.IncomingFullLevel => IncomingCurveBrush,
            OverlayFaderPoint.OutgoingFadeStart => OutgoingCurveBrush,
            _ => MarkerBrush,
        };
        if (fill is null) return;
        var outline = ghost ? _playheadPen : _faderOutlinePen;
        if (point == OverlayFaderPoint.IncomingFullLevel)
            ctx.DrawEllipse(fill, outline, center, FaderHandleRadius, FaderHandleRadius);
        else if (point == OverlayFaderPoint.OutgoingFadeStart)
            ctx.DrawRectangle(fill, outline, new Rect(center.X - 4, center.Y - 4, 8, 8), 1.5, 1.5);
        else
            ctx.DrawRectangle(fill, outline, new Rect(center.X - 5, center.Y - 3, 10, 6), 2, 2);
    }

    private FormattedText? GhostFaderText(TransitionOverlayModel model, OverlayFaderPoint point)
    {
        int bars = Math.Max(1, model.ShapeBars);
        int bar = (int)Math.Round(_faderGhostShare * bars, MidpointRounding.AwayFromZero) + 1;
        return Label($"{FaderPointLabel(point)} · bar {bar}");
    }

    private void BuildPens()
    {
        _pensDirty = false;
        _gridPen = GridBrush != null ? new Pen(GridBrush, 1).ToImmutable() : null;
        _barPen = GridBrush != null ? new Pen(GridBrush, 2).ToImmutable() : null; // every 4th bar
        _edgePen = LabelBrush != null ? new Pen(LabelBrush, 1).ToImmutable() : null;
        _markerPen = MarkerBrush != null ? new Pen(MarkerBrush, 1, dashStyle: new DashStyle(new double[] { 3, 3 }, 0)).ToImmutable() : null;
        _playheadPen = PlayheadBrush != null ? new Pen(PlayheadBrush, 1.5).ToImmutable() : null;
        _outCurvePen = OutgoingCurveBrush != null ? new Pen(OutgoingCurveBrush, 1.5).ToImmutable() : null;
        _inCurvePen = IncomingCurveBrush != null ? new Pen(IncomingCurveBrush, 1.5).ToImmutable() : null;
        _inStemPen = IncomingCurveBrush != null ? new Pen(IncomingCurveBrush, 1, dashStyle: new DashStyle(new double[] { 2, 2 }, 0)).ToImmutable() : null;
        _outStemPen = OutgoingCurveBrush != null ? new Pen(OutgoingCurveBrush, 1, dashStyle: new DashStyle(new double[] { 2, 2 }, 0)).ToImmutable() : null;
        _loopFill = OutgoingCurveBrush is ISolidColorBrush loop ? new SolidColorBrush(loop.Color, 0.16).ToImmutable() : null;
        _faderOutlinePen = LabelBrush != null ? new Pen(LabelBrush, 1).ToImmutable() : null;
    }

    private FormattedText? BarLabel(int bar)
    {
        if (LabelBrush == null || _small) return null;
        if (!_barLabels.TryGetValue(bar, out var ft))
        {
            if (_barLabels.Count > 512) _barLabels.Clear();
            _barLabels[bar] = ft = new FormattedText(bar.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, MonoTypeface, 10, LabelBrush);
        }
        return ft;
    }

    private FormattedText? Label(string text)
    {
        if (LabelBrush == null || _small) return null;
        if (!_textLabels.TryGetValue(text, out var ft))
        {
            if (_textLabels.Count > 256) _textLabels.Clear();
            _textLabels[text] = ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, 10, LabelBrush);
        }
        return ft;
    }

    private static string FormatTime(double seconds) =>
        SLSKDONET.Utils.NumFormat.Duration(Math.Max(0, seconds));

    /// <summary>Envelopes (mirrored around the centre of the lane) and gain curves for the current
    /// model and size — the only place geometry is allocated.</summary>
    private void BuildGeometry(TransitionOverlayModel model, Size size)
    {
        _geometryDirty = false;
        _builtFor = size;
        double w = size.Width, top = RulerHeight + 2, bottom = size.Height - 2;
        double mid = (top + bottom) / 2, half = (bottom - top) / 2 * 0.92;

        // In playback the waveforms also follow the faders, so what you hear least is drawn smallest.
        bool live = FollowBars > 0;
        int upper = Lanes ? 1 : 0;
        _outgoingEnvelope = Envelope(OutgoingWaveform, model, w, mid, half, outgoing: true, live, upper);
        _incomingEnvelope = Envelope(IncomingWaveform, model, w, mid, half, outgoing: false, live, -upper);
        _outgoingCurve = Curve(model, w, top, bottom, outgoing: true);
        _incomingCurve = Curve(model, w, top, bottom, outgoing: false);
    }

    /// <param name="live">Scale by the fader, and draw a plain bar when there is no waveform.</param>
    /// <param name="side">0 mirrored around the centre, 1 above it only, -1 below it only.</param>
    private static StreamGeometry? Envelope(WaveformAnalysisData? data, TransitionOverlayModel model, double w, double mid, double half,
        bool outgoing, bool live, int side)
    {
        if (data != null && (data.PeakData.Length < 2 || data.DurationSeconds <= 0)) data = null;
        if (data == null && !live) return null;
        int cols = Math.Max(2, (int)(w / ColumnStep));
        var amps = new double[cols + 1];
        var sounds = new bool[cols + 1];
        bool any = false;
        double perSecond = data == null ? 0 : data.PeakData.Length / data.DurationSeconds;
        for (int c = 0; c <= cols; c++)
        {
            double t0 = XToTime(c * ColumnStep, model, w), t1 = XToTime((c + 1) * ColumnStep, model, w);
            bool on = outgoing ? model.OutgoingSoundsAt(t0) : model.IncomingSoundsAt(t0);
            sounds[c] = on;
            if (!on) continue;
            any = true;
            double gain = !live ? 1 : outgoing ? model.OutgoingGainAt(t0) : model.IncomingGainAt(t0);
            if (data == null)
            {
                amps[c] = PlainBarLevel * gain * half;
                continue;
            }
            double a0 = outgoing ? model.OutgoingTrackTime(t0) : model.IncomingTrackTime(t0);
            double a1 = outgoing ? model.OutgoingTrackTime(t1) : model.IncomingTrackTime(t1);
            int i0 = (int)Math.Clamp(a0 * perSecond, 0, data.PeakData.Length - 1);
            int i1 = (int)Math.Clamp(Math.Ceiling(a1 * perSecond), i0 + 1, data.PeakData.Length);
            int peak = 0;
            for (int i = i0; i < i1; i++) if (data.PeakData[i] > peak) peak = data.PeakData[i];
            amps[c] = peak / 255.0 * half * gain;
        }
        if (!any) return null;
        double up = side >= 0 ? 1 : 0, down = side <= 0 ? 1 : 0;

        // One closed figure per contiguous run where the track sounds.
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            int c = 0;
            while (c <= cols)
            {
                while (c <= cols && !sounds[c]) c++;
                if (c > cols) break;
                int start = c;
                while (c <= cols && sounds[c]) c++;
                int end = c - 1;
                g.BeginFigure(new Point(start * ColumnStep, mid - up * amps[start]), true);
                for (int k = start + 1; k <= end; k++) g.LineTo(new Point(k * ColumnStep, mid - up * amps[k]));
                for (int k = end; k >= start; k--) g.LineTo(new Point(k * ColumnStep, mid + down * amps[k]));
                g.EndFigure(true);
            }
        }
        return geo;
    }

    private static StreamGeometry Curve(TransitionOverlayModel model, double w, double top, double bottom, bool outgoing)
    {
        int cols = Math.Max(2, (int)(w / ColumnStep));
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            bool started = false;
            for (int c = 0; c <= cols; c++)
            {
                double x = c * ColumnStep;
                double t = XToTime(x, model, w);
                if (outgoing ? t > model.WindowSeconds + model.SpanSeconds / cols : t < -model.SpanSeconds / cols) { if (started) break; continue; }
                double gain = outgoing ? model.OutgoingGainAt(t) : model.IncomingGainAt(t);
                var p = new Point(x, bottom - Math.Clamp(gain, 0, 1) * (bottom - top));
                if (!started) { g.BeginFigure(p, false); started = true; }
                else g.LineTo(p);
            }
            if (started) g.EndFigure(false);
        }
        return geo;
    }

    // ── Drag B and the fader-shape handles ───────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Model is not { } model || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var position = e.GetPosition(this);
        if (SetFaderPointCommand != null && HitTestFaderHandle(model, position, PlotSize) is { } handle)
        {
            _faderPressed = handle;
            _faderDragging = false;
            _faderPressX = position.X;
            _faderGhostShare = FaderShareOf(model, handle);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (ShiftIncomingCommand == null) return;
        _pressed = true;
        _dragging = false;
        _pressX = position.X;
        _dragOffsetSeconds = 0;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Model is not { } model || Bounds.Width <= 0) return;

        if (_faderPressed is { } handle)
        {
            if (model.WindowSeconds <= 0) return;
            double handleX = e.GetPosition(this).X;
            if (!_faderDragging && Math.Abs(handleX - _faderPressX) < MarkerGesture<object>.DragThresholdPixels) return;
            _faderDragging = true;
            // The handles snap to the blend window's bar lines (the same bars the grid draws).
            double share = XToTime(handleX, model, Bounds.Width) / Math.Max(1e-6, model.ShapeSeconds);
            double snapped = model.SnapFaderShare(share);
            if (Math.Abs(snapped - _faderGhostShare) > 1e-9)
            {
                _faderGhostShare = snapped;
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        if (!_pressed) return;
        double x = e.GetPosition(this).X;
        if (!_dragging && Math.Abs(x - _pressX) < MarkerGesture<object>.DragThresholdPixels) return;
        _dragging = true;
        double raw = (x - _pressX) / Bounds.Width * model.SpanSeconds;
        double pixelsPerSecond = Bounds.Width / model.SpanSeconds;
        bool altHeld = (e.KeyModifiers & KeyModifiers.Alt) != 0;
        bool shiftHeld = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        var snap = model.SnapTargetTrigger(raw, pixelsPerSecond, tolerancePx: 8, altHeld: altHeld, shiftHeld: shiftHeld);
        _ghostTarget = snap.Seconds;
        _ghostSnapKind = snap.Kind;
        _ghostSnapLabel = snap.Label;
        _dragOffsetSeconds = model.DrawOffsetFor(_ghostTarget); // B jumps bar by bar (snapped)
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (_faderPressed is { } handle)
        {
            bool faderDragged = _faderDragging;
            double share = _faderGhostShare;
            EndFaderDrag();
            e.Pointer.Capture(null);
            var drag = new OverlayFaderDrag(handle, share);
            if (faderDragged && SetFaderPointCommand?.CanExecute(drag) == true) SetFaderPointCommand.Execute(drag);
            e.Handled = true;
            return;
        }

        if (!_pressed) return;
        bool dragged = _dragging;
        double target = _ghostTarget;
        EndDrag();
        e.Pointer.Capture(null);
        if (dragged && ShiftIncomingCommand?.CanExecute(target) == true) ShiftIncomingCommand.Execute(target);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndFaderDrag();
        EndDrag();
    }

    private void EndDrag()
    {
        _pressed = false;
        _dragging = false;
        _dragOffsetSeconds = 0;
        _ghostSnapKind = SnapKind.None;
        _ghostSnapLabel = null;
        InvalidateVisual();
    }

    private void EndFaderDrag()
    {
        if (_faderPressed is null) return;
        _faderPressed = null;
        _faderDragging = false;
        _faderGhostShare = 0;
        InvalidateVisual();
    }
}

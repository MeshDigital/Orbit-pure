using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SLSKDONET.Services.Audio;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// The selected cue seen from close by: the real sound around it, with the beats. The cue is the line in the middle
/// and stands still; drag the sound under it to move the cue, without snapping. A click plays from the cue, the
/// wheel looks closer or wider.
/// </summary>
public sealed class CueCloseUpControl : Control
{
    public static readonly StyledProperty<WaveformDetail?> DetailProperty =
        AvaloniaProperty.Register<CueCloseUpControl, WaveformDetail?>(nameof(Detail));
    public static readonly StyledProperty<double> CueSecondsProperty =
        AvaloniaProperty.Register<CueCloseUpControl, double>(nameof(CueSeconds));
    public static readonly StyledProperty<double> DurationSecondsProperty =
        AvaloniaProperty.Register<CueCloseUpControl, double>(nameof(DurationSeconds));
    public static readonly StyledProperty<double> PlaySecondsProperty =
        AvaloniaProperty.Register<CueCloseUpControl, double>(nameof(PlaySeconds));
    public static readonly StyledProperty<double> BpmProperty =
        AvaloniaProperty.Register<CueCloseUpControl, double>(nameof(Bpm));
    public static readonly StyledProperty<double> GridOffsetProperty =
        AvaloniaProperty.Register<CueCloseUpControl, double>(nameof(GridOffset));
    public static readonly StyledProperty<IReadOnlyList<double>?> BeatTimesProperty =
        AvaloniaProperty.Register<CueCloseUpControl, IReadOnlyList<double>?>(nameof(BeatTimes));
    public static readonly StyledProperty<IBrush?> CueBrushProperty =
        AvaloniaProperty.Register<CueCloseUpControl, IBrush?>(nameof(CueBrush));
    public static readonly StyledProperty<IBrush?> LowBrushProperty =
        AvaloniaProperty.Register<CueCloseUpControl, IBrush?>(nameof(LowBrush));
    public static readonly StyledProperty<IBrush?> RestBrushProperty =
        AvaloniaProperty.Register<CueCloseUpControl, IBrush?>(nameof(RestBrush));
    public static readonly StyledProperty<IBrush?> BeatBrushProperty =
        AvaloniaProperty.Register<CueCloseUpControl, IBrush?>(nameof(BeatBrush));
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<CueCloseUpControl, IBrush?>(nameof(Foreground));
    public static readonly StyledProperty<ICommand?> MovedCommandProperty =
        AvaloniaProperty.Register<CueCloseUpControl, ICommand?>(nameof(MovedCommand));
    public static readonly StyledProperty<ICommand?> ClickedCommandProperty =
        AvaloniaProperty.Register<CueCloseUpControl, ICommand?>(nameof(ClickedCommand));
    public static readonly StyledProperty<object?> ClickedParameterProperty =
        AvaloniaProperty.Register<CueCloseUpControl, object?>(nameof(ClickedParameter));

    private const double DragThreshold = 3, SecondsWithoutTempo = 2;
    private static readonly double[] BeatsShown = { 1, 2, 4, 8 };
    private static readonly Typeface Mono = new("Cascadia Mono, Consolas, monospace");
    private static readonly Cursor DragCursor = new(StandardCursorType.SizeWestEast);
    private IPen? _cuePen, _beatPen, _playPen;
    private FormattedText? _readout;
    private int _span = 2;
    private double _pressX;
    private double _shift; // seconds the cue would move if released now
    private bool _pressed, _moved;

    static CueCloseUpControl() => AffectsRender<CueCloseUpControl>(DetailProperty, CueSecondsProperty, PlaySecondsProperty,
        BpmProperty, GridOffsetProperty, BeatTimesProperty, CueBrushProperty, LowBrushProperty, RestBrushProperty, BeatBrushProperty, ForegroundProperty);

    public CueCloseUpControl() => Cursor = DragCursor;

    public WaveformDetail? Detail { get => GetValue(DetailProperty); set => SetValue(DetailProperty, value); }
    public double CueSeconds { get => GetValue(CueSecondsProperty); set => SetValue(CueSecondsProperty, value); }
    public double DurationSeconds { get => GetValue(DurationSecondsProperty); set => SetValue(DurationSecondsProperty, value); }
    public double PlaySeconds { get => GetValue(PlaySecondsProperty); set => SetValue(PlaySecondsProperty, value); }
    public double Bpm { get => GetValue(BpmProperty); set => SetValue(BpmProperty, value); }
    public double GridOffset { get => GetValue(GridOffsetProperty); set => SetValue(GridOffsetProperty, value); }
    public IReadOnlyList<double>? BeatTimes { get => GetValue(BeatTimesProperty); set => SetValue(BeatTimesProperty, value); }
    public IBrush? CueBrush { get => GetValue(CueBrushProperty); set => SetValue(CueBrushProperty, value); }
    public IBrush? LowBrush { get => GetValue(LowBrushProperty); set => SetValue(LowBrushProperty, value); }
    public IBrush? RestBrush { get => GetValue(RestBrushProperty); set => SetValue(RestBrushProperty, value); }
    public IBrush? BeatBrush { get => GetValue(BeatBrushProperty); set => SetValue(BeatBrushProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public ICommand? MovedCommand { get => GetValue(MovedCommandProperty); set => SetValue(MovedCommandProperty, value); }
    public ICommand? ClickedCommand { get => GetValue(ClickedCommandProperty); set => SetValue(ClickedCommandProperty, value); }
    public object? ClickedParameter { get => GetValue(ClickedParameterProperty); set => SetValue(ClickedParameterProperty, value); }

    /// <summary>How much time the control is wide.</summary>
    public double SpanSeconds => Bpm > 0 ? BeatsShown[_span] * 60 / Bpm : SecondsWithoutTempo;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CueBrushProperty) _cuePen = CueBrush is { } cue ? new Pen(cue, 2) : null;
        else if (change.Property == BeatBrushProperty) _beatPen = BeatBrush is { } beat ? new Pen(beat, 1) : null;
        else if (change.Property == ForegroundProperty) _playPen = Foreground is { } play ? new Pen(play, 1) : null;
        else if (change.Property == ClickedParameterProperty) Release(); // another cue: a drag of the last one is over
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width, height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        // Transparent hit surface so pointer events work across the whole control.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, width, height));

        double span = SpanSeconds, left = CueSeconds + _shift - span / 2, middle = height / 2;
        double X(double seconds) => (seconds - left) / span * width;

        if (Detail is { } detail)
        {
            const double Column = 2;
            for (double x = 0; x < width; x += Column)
            {
                double from = (left + x / width * span) * WaveformDetail.PointsPerSecond;
                double to = from + Column / width * span * WaveformDetail.PointsPerSecond;
                if (to <= 0 || from >= detail.Low.Length) continue;
                var level = WaveformColumnSampler.Sample(detail.Low, detail.Mid, detail.High, from, to);
                double rest = Math.Max(level.Mid, level.High) / 255.0 * middle * 0.9, low = level.Low / 255.0 * middle * 0.9;
                if (RestBrush != null && rest > 0.5) context.FillRectangle(RestBrush, new Rect(x, middle - rest, Column - 0.5, rest * 2));
                if (LowBrush != null && low > 0.5) context.FillRectangle(LowBrush, new Rect(x, middle - low, Column - 0.5, low * 2));
            }
        }

        if (_beatPen != null) DrawBeats(context, left, left + span, X, height);
        if (_playPen != null && X(PlaySeconds) is >= 0 and var play && play <= width)
            context.DrawLine(_playPen, new Point(play, 0), new Point(play, height));
        if (_cuePen != null) context.DrawLine(_cuePen, new Point(width / 2, 0), new Point(width / 2, height));
        if (_readout != null) context.DrawText(_readout, new Point(width / 2 + 8, 4));
    }

    private void DrawBeats(DrawingContext context, double from, double to, Func<double, double> x, double height)
    {
        if (BeatTimes is { Count: > 0 } beats)
        {
            foreach (double beat in beats)
                if (beat >= from && beat <= to) context.DrawLine(_beatPen!, new Point(x(beat), 0), new Point(x(beat), height));
            return;
        }
        if (Bpm <= 0) return;
        double step = 60 / Bpm;
        for (double beat = GridOffset + Math.Ceiling((from - GridOffset) / step) * step; beat <= to; beat += step)
            context.DrawLine(_beatPen!, new Point(x(beat), 0), new Point(x(beat), height));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _pressed = true;
        _moved = false;
        _pressX = e.GetPosition(this).X;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_pressed || Bounds.Width <= 0) return;
        double dx = e.GetPosition(this).X - _pressX;
        if (!_moved && Math.Abs(dx) < DragThreshold) return;
        _moved = true;
        // The sound follows the pointer, so pulling it right puts an earlier moment under the cue.
        double to = Math.Clamp(CueSeconds - dx / Bounds.Width * SpanSeconds, 0, DurationSeconds > 0 ? DurationSeconds : double.MaxValue);
        _shift = to - CueSeconds;
        _readout = new FormattedText(SLSKDONET.Utils.NumFormat.Ui($"{_shift * 1000:+0;-0;0} ms"), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Mono, 11, Foreground);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed) return;
        double target = CueSeconds + _shift;
        bool moved = _moved;
        Release();
        e.Pointer.Capture(null);
        if (moved)
        {
            if (MovedCommand?.CanExecute(target) == true) MovedCommand.Execute(target);
        }
        else if (ClickedCommand?.CanExecute(ClickedParameter) == true) ClickedCommand.Execute(ClickedParameter);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        Release();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_pressed || e.Delta.Y == 0) return;
        _span = Math.Clamp(_span - Math.Sign(e.Delta.Y), 0, BeatsShown.Length - 1);
        e.Handled = true;
        InvalidateVisual();
    }

    private void Release()
    {
        _pressed = _moved = false;
        _shift = 0;
        _readout = null;
        InvalidateVisual();
    }
}

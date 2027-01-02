using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SLSKDONET.Models.EditLab;
using SLSKDONET.Services.EditLab;
using SLSKDONET.ViewModels.EditLab;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// The shape of a track blend: one row per layer (vocals, drums, bass, melody; or bass and rest),
/// with track A's level above track B's. Drag a dot to change where a fade starts or ends, or
/// anywhere else in the strip to move the whole fade. Snaps to beats; Shift places freely, Esc puts
/// it back. Keys: Up/Down pick a strip, Left/Right move it by a beat, Shift+Left/Right change its length.
/// Drawn on the UI thread; brushes, pens and texts are cached.
/// </summary>
public sealed class BlendDesignerControl : Control
{
    private const double LabelWidth = 72, RulerHeight = 20, RowGap = 4, Dot = 4, Grip = 10, RightMargin = 12;
    private const double PreferredRow = 40;

    static BlendDesignerControl()
    {
        FocusableProperty.OverrideDefaultValue<BlendDesignerControl>(true);
        ClipToBoundsProperty.OverrideDefaultValue<BlendDesignerControl>(true);
    }

    private IBlendDesignerHost? _host;

    private bool _resourcesReady;
    private IBrush _bg = Brushes.Transparent, _strip = Brushes.Transparent, _text1 = Brushes.Transparent, _text2 = Brushes.Transparent;
    private IBrush _fillA = Brushes.Transparent, _lineA = Brushes.Transparent;
    private Pen _barPen = new(), _beatPen = new(), _penA = new(), _playheadPen = new(), _focusPen = new();
    private readonly Dictionary<BlendLayer, (IBrush Fill, IBrush Solid, Pen Line)> _paint = new();
    private readonly Dictionary<(string, bool), FormattedText> _texts = new();
    private Typeface _typeface, _mono;

    private enum Part { None, From, To, Whole }
    private Part _drag;
    private int _row;            // the strip that keys act on
    private bool _incoming;
    private double _pressAt;
    private BlendMove? _moveAtPress;
    private bool _moved;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_host != null)
        {
            _host.ArrangementChanged -= InvalidateVisual;
            _host.PlayheadChanged -= InvalidateVisual;
        }
        _host = DataContext as IBlendDesignerHost;
        if (_host != null)
        {
            _host.ArrangementChanged += InvalidateVisual;
            _host.PlayheadChanged += InvalidateVisual;
        }
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _resourcesReady = false;
        ActualThemeVariantChanged += OnThemeChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ActualThemeVariantChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _resourcesReady = false;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width,
        Math.Min(availableSize.Height, RulerHeight + 4 * (PreferredRow + RowGap)));

    // ── geometry ─────────────────────────────────────────────────────────────

    private IReadOnlyList<BlendLayer> Layers => _host?.Blend?.UseStems == true ? BlendRecipe.StemLayers : BlendRecipe.BandLayers;
    private double PlotWidth => Math.Max(1, Bounds.Width - LabelWidth - RightMargin);
    private double RowHeight => Math.Max(24, Math.Min(56, (Bounds.Height - RulerHeight) / Layers.Count - RowGap));
    private double X(double at) => LabelWidth + at * PlotWidth;
    private double At(double x) => (x - LabelWidth) / PlotWidth;
    private double RowTop(int row) => RulerHeight + row * (RowHeight + RowGap);

    private Rect Strip(int row, bool incoming)
    {
        double half = (RowHeight - 2) / 2;
        return new Rect(LabelWidth, RowTop(row) + (incoming ? half + 2 : 0), PlotWidth, half);
    }

    private static (double From, double To) Ends(BlendMove m, bool incoming) => incoming ? (m.InFrom, m.InTo) : (m.OutFrom, m.OutTo);

    private static BlendMove With(BlendMove m, bool incoming, double from, double to) =>
        incoming ? m with { InFrom = from, InTo = to } : m with { OutFrom = from, OutTo = to };

    private (Point From, Point To) Dots(int row, bool incoming, BlendMove move)
    {
        var strip = Strip(row, incoming);
        var (from, to) = Ends(move, incoming);
        double high = strip.Top + Dot, low = strip.Bottom - Dot;
        return incoming ? (new Point(X(from), low), new Point(X(to), high)) : (new Point(X(from), high), new Point(X(to), low));
    }

    private (int Row, bool Incoming, Part Part)? Hit(Point p)
    {
        if (_host?.Blend is not { } blend) return null;
        for (int row = 0; row < Layers.Count; row++)
        {
            foreach (bool incoming in new[] { false, true })
            {
                if (!Strip(row, incoming).Inflate(new Thickness(Grip, 1)).Contains(p)) continue;
                var (from, to) = Dots(row, incoming, blend.Moves[Layers[row]]);
                double toFrom = Distance(p, from), toTo = Distance(p, to);
                var part = Math.Min(toFrom, toTo) > Grip ? Part.Whole : toFrom < toTo ? Part.From : Part.To;
                return (row, incoming, part);
            }
        }
        return null;
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private int Beats => Math.Max(1, (_host?.Blend?.LengthBars ?? 16) * 4);
    private double Snap(double at, bool free) => free ? at : Math.Round(at * Beats) / Beats;

    private void Apply(BlendMove start, Part part, double by, bool free)
    {
        var (from, to) = Ends(start, _incoming);
        switch (part)
        {
            case Part.From: from = Math.Clamp(Snap(from + by, free), 0, to); break;
            case Part.To: to = Math.Clamp(Snap(to + by, free), from, 1); break;
            default:
                double length = to - from;
                from = Math.Clamp(Snap(from + by, free), 0, 1 - length);
                to = from + length;
                break;
        }
        _host!.SetBlendMove(Layers[_row], With(start, _incoming, from, to));
    }

    // ── input ────────────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (_host?.Blend is not { } blend || !point.Properties.IsLeftButtonPressed) return;
        Focus();
        e.Handled = true;
        if (Hit(point.Position) is not { } hit) return;
        (_row, _incoming, _drag) = hit;
        _pressAt = At(point.Position.X);
        _moveAtPress = blend.Moves[Layers[_row]];
        _moved = false;
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_drag == Part.None || _moveAtPress == null)
        {
            SetCursor(Hit(p) is null ? StandardCursorType.Arrow : StandardCursorType.SizeWestEast);
            return;
        }
        double by = At(p.X) - _pressAt;
        if (!_moved)
        {
            if (Math.Abs(by) * PlotWidth < 3) return;
            _moved = true;
            _host!.BeginClipGesture();
        }
        Apply(_moveAtPress, _drag, by, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EndDrag(commit: true);
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag(commit: true);
    }

    private void EndDrag(bool commit)
    {
        bool moved = _moved;
        (_drag, _moved, _moveAtPress) = (Part.None, false, null);
        if (!moved) return;
        if (commit) _host?.EndClipGesture();
        else _host?.CancelClipGesture();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _drag != Part.None)
        {
            EndDrag(commit: false);
            e.Handled = true;
            return;
        }
        if (_host?.Blend is { } blend && _drag == Part.None && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            int strips = Layers.Count * 2;
            int strip = Math.Min(_row * 2 + (_incoming ? 1 : 0), strips - 1);
            int step = e.Key switch { Key.Left => -1, Key.Right => 1, _ => 0 };
            if (e.Key is Key.Up or Key.Down)
            {
                strip = Math.Clamp(strip + (e.Key == Key.Down ? 1 : -1), 0, strips - 1);
                (_row, _incoming) = (strip / 2, strip % 2 == 1);
                InvalidateVisual();
                e.Handled = true;
            }
            else if (step != 0)
            {
                _row = Math.Min(_row, Layers.Count - 1);
                Apply(blend.Moves[Layers[_row]], e.KeyModifiers == KeyModifiers.Shift ? Part.To : Part.Whole, step / (double)Beats, free: false);
                e.Handled = true;
            }
        }
        if (!e.Handled) base.OnKeyDown(e);
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostFocus(global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    private StandardCursorType _cursor = StandardCursorType.Arrow;
    private void SetCursor(StandardCursorType wanted)
    {
        if (_cursor == wanted) return;
        _cursor = wanted;
        Cursor = new Cursor(wanted);
    }

    // ── drawing ──────────────────────────────────────────────────────────────

    private IBrush Res(string key) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : Brushes.Transparent;
    private static IBrush WithOpacity(IBrush brush, double opacity) => brush is ISolidColorBrush s ? new SolidColorBrush(s.Color, opacity) : brush;

    private void EnsureResources()
    {
        if (_resourcesReady) return;
        _resourcesReady = true;
        _bg = Res("BrushBg0");
        _strip = Res("BrushBg2");
        _text1 = Res("BrushText1");
        _text2 = Res("BrushText2");
        _lineA = _text1;
        _fillA = WithOpacity(_text1, 0.18);
        _barPen = new Pen(Res("BrushBorder1"), 1);
        _beatPen = new Pen(Res("BrushBorder0"), 1);
        _penA = new Pen(_lineA, 1.5);
        _playheadPen = new Pen(Res("BrushAccent"), 1.5);
        _focusPen = new Pen(Res("BrushAccentBorder"), 1);
        _paint.Clear();
        void Layer(BlendLayer layer, string key)
        {
            var b = Res(key);
            _paint[layer] = (WithOpacity(b, 0.28), b, new Pen(b, 1.5));
        }
        Layer(BlendLayer.Vocals, "BrushStemVocals");
        Layer(BlendLayer.Drums, "BrushStemDrums");
        Layer(BlendLayer.Bass, "BrushStemBass");
        Layer(BlendLayer.Other, "BrushStemOther");
        Layer(BlendLayer.Rest, "BrushStemOther");
        _typeface = new Typeface(this.TryFindResource("FontUI", out var f) && f is FontFamily ui ? ui : FontFamily.Default);
        _mono = new Typeface(this.TryFindResource("FontMono", out var m) && m is FontFamily mf ? mf : FontFamily.Default);
        _texts.Clear();
    }

    private FormattedText Text(string text, bool mono)
    {
        if (_texts.TryGetValue((text, mono), out var ft)) return ft;
        return _texts[(text, mono)] = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono ? _mono : _typeface, mono ? 11 : 12, mono ? _text2 : _text1);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        EnsureResources();
        context.FillRectangle(_bg, new Rect(Bounds.Size));
        if (_host?.Blend is not { } blend) return;

        var layers = Layers;
        double bottom = RowTop(layers.Count - 1) + RowHeight;
        for (int row = 0; row < layers.Count; row++)
        {
            var label = Text(BlendLayout.LayerLabel(layers[row]), false);
            context.DrawText(label, new Point(12, RowTop(row) + (RowHeight - label.Height) / 2));
            foreach (bool incoming in new[] { false, true })
            {
                var strip = Strip(row, incoming);
                context.FillRectangle(_strip, strip);
                var letter = Text(incoming ? "B" : "A", true);
                context.DrawText(letter, new Point(LabelWidth - 12, strip.Top + (strip.Height - letter.Height) / 2));
            }
        }

        // Grid: bars, with numbers where there is room, and beats when they are wide enough.
        int bars = blend.LengthBars;
        double perBar = PlotWidth / bars;
        int every = 1;
        while (perBar * every < 28) every *= 2;
        for (int bar = 0; bar <= bars; bar++)
        {
            double x = Math.Round(X(bar / (double)bars)) + 0.5;
            if (bar % every == 0)
            {
                context.DrawLine(_barPen, new Point(x, RulerHeight - 4), new Point(x, bottom));
                if (bar < bars) context.DrawText(Text((bar + 1).ToString(CultureInfo.InvariantCulture), true), new Point(x + 4, 2));
            }
            else context.DrawLine(_beatPen, new Point(x, RulerHeight), new Point(x, bottom));
            if (bar == bars || perBar < 40) continue;
            for (int beat = 1; beat < 4; beat++)
            {
                double bx = Math.Round(X((bar + beat / 4.0) / bars)) + 0.5;
                context.DrawLine(_beatPen, new Point(bx, RulerHeight), new Point(bx, bottom));
            }
        }

        for (int row = 0; row < layers.Count; row++)
        {
            var paint = _paint[layers[row]];
            var move = blend.Moves[layers[row]];
            DrawCurve(context, row, false, move, _fillA, _lineA, _penA);
            DrawCurve(context, row, true, move, paint.Fill, paint.Solid, paint.Line);
        }

        if (IsFocused && _row < layers.Count) context.DrawRectangle(null, _focusPen, Strip(_row, _incoming).Inflate(1));
        if (_host.BlendPlayhead is { } at) context.DrawLine(_playheadPen, new Point(X(at), 0), new Point(X(at), bottom));
    }

    private void DrawCurve(DrawingContext context, int row, bool incoming, BlendMove move, IBrush fill, IBrush solid, Pen pen)
    {
        var strip = Strip(row, incoming);
        var (from, to) = Dots(row, incoming, move);
        double high = strip.Top + Dot, low = strip.Bottom - Dot;
        var geometry = new StreamGeometry();
        var line = new StreamGeometry();
        using (var area = geometry.Open())
        using (var edge = line.Open())
        {
            // The equal-power curve the sound follows, not a straight line.
            var points = new List<Point> { new(strip.Left, incoming ? low : high) };
            const int steps = 16;
            for (int i = 0; i <= steps; i++)
            {
                double t = i / (double)steps;
                double level = incoming ? Math.Sin(t * Math.PI / 2) : Math.Cos(t * Math.PI / 2);
                points.Add(new Point(from.X + (to.X - from.X) * t, low + (high - low) * level));
            }
            points.Add(new Point(strip.Right, incoming ? high : low));
            area.BeginFigure(new Point(strip.Left, strip.Bottom), true);
            edge.BeginFigure(points[0], false);
            foreach (var p in points)
            {
                area.LineTo(p);
                edge.LineTo(p);
            }
            area.LineTo(new Point(strip.Right, strip.Bottom));
            area.EndFigure(true);
            edge.EndFigure(false);
        }
        context.DrawGeometry(fill, null, geometry);
        context.DrawGeometry(null, pen, line);
        context.DrawEllipse(solid, null, from, Dot, Dot);
        context.DrawEllipse(solid, null, to, Dot, Dot);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SLSKDONET.Utils;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// The good places for a cue, right under Cue Forge's waveform and lined up with it: a full mark where a cue already
/// stands, an open one where none does. A click moves the playhead exactly there, a double-click also puts a cue there.
/// </summary>
public sealed class CueSpotLaneControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<CueSpot>?> SpotsProperty =
        AvaloniaProperty.Register<CueSpotLaneControl, IReadOnlyList<CueSpot>?>(nameof(Spots));
    public static readonly StyledProperty<double> DurationSecondsProperty =
        AvaloniaProperty.Register<CueSpotLaneControl, double>(nameof(DurationSeconds));
    public static readonly StyledProperty<double> ZoomLevelProperty =
        AvaloniaProperty.Register<CueSpotLaneControl, double>(nameof(ZoomLevel), 1.0);
    public static readonly StyledProperty<double> ViewOffsetProperty =
        AvaloniaProperty.Register<CueSpotLaneControl, double>(nameof(ViewOffset));
    public static readonly StyledProperty<ICommand?> GoToCommandProperty =
        AvaloniaProperty.Register<CueSpotLaneControl, ICommand?>(nameof(GoToCommand));
    public static readonly StyledProperty<ICommand?> AddCueCommandProperty =
        AvaloniaProperty.Register<CueSpotLaneControl, ICommand?>(nameof(AddCueCommand));
    public static readonly StyledProperty<IBrush?> DropBrushProperty =
        AvaloniaProperty.Register<CueSpotLaneControl, IBrush?>(nameof(DropBrush));
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<CueSpotLaneControl, IBrush?>(nameof(Foreground));

    private const double Mark = 4, HitRadius = 10, Gap = 8;
    private static readonly Typeface LabelTypeface = new(FontFamily.Default);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private readonly List<FormattedText> _labels = new();
    private IPen? _dropPen, _pen;
    private int _hover = -1;

    static CueSpotLaneControl() => AffectsRender<CueSpotLaneControl>(
        SpotsProperty, DurationSecondsProperty, ZoomLevelProperty, ViewOffsetProperty, DropBrushProperty, ForegroundProperty);

    public IReadOnlyList<CueSpot>? Spots { get => GetValue(SpotsProperty); set => SetValue(SpotsProperty, value); }
    public double DurationSeconds { get => GetValue(DurationSecondsProperty); set => SetValue(DurationSecondsProperty, value); }
    public double ZoomLevel { get => GetValue(ZoomLevelProperty); set => SetValue(ZoomLevelProperty, value); }
    public double ViewOffset { get => GetValue(ViewOffsetProperty); set => SetValue(ViewOffsetProperty, value); }
    public ICommand? GoToCommand { get => GetValue(GoToCommandProperty); set => SetValue(GoToCommandProperty, value); }
    public ICommand? AddCueCommand { get => GetValue(AddCueCommandProperty); set => SetValue(AddCueCommandProperty, value); }
    public IBrush? DropBrush { get => GetValue(DropBrushProperty); set => SetValue(DropBrushProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>Where a spot is drawn, for its click.</summary>
    public double X(double seconds) =>
        TimeRegionOverlay.TimeToX(seconds, DurationSeconds, ZoomLevel, ViewOffset, Bounds.Width);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SpotsProperty && change.Property != DropBrushProperty && change.Property != ForegroundProperty) return;
        if (change.Property == SpotsProperty) Hover(-1);
        _dropPen = DropBrush is { } drop ? new Pen(drop, 1.5) : null;
        _pen = Foreground is { } plain ? new Pen(plain, 1.5) : null;
        _labels.Clear();
        if (Spots is not { } spots) return;
        foreach (var spot in spots)
            _labels.Add(new FormattedText(spot.Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelTypeface, 10,
                spot.IsDrop ? DropBrush : Foreground));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width, height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        // Transparent hit surface so pointer events work across the whole lane.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, width, height));
        if (Spots is not { } spots || DurationSeconds <= 0 || _labels.Count != spots.Count) return;

        double middle = height / 2;
        for (int i = 0; i < spots.Count; i++)
        {
            double x = X(spots[i].Seconds);
            if (x < -Mark || x > width + Mark) continue;
            var brush = spots[i].IsDrop ? DropBrush : Foreground;
            context.DrawEllipse(spots[i].HasCue || i == _hover ? brush : null, spots[i].IsDrop ? _dropPen : _pen, new Point(x, middle), Mark, Mark);
            // A label only where it doesn't run into the next mark; the drops' own always show.
            double next = i + 1 < spots.Count ? X(spots[i + 1].Seconds) - Mark : width, left = x + Gap;
            if (left + _labels[i].Width <= next || (spots[i].IsDrop && left + _labels[i].Width <= width))
                context.DrawText(_labels[i], new Point(left, middle - _labels[i].Height / 2));
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Hover(SpotAt(e.GetPosition(this).X));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Hover(-1);
    }

    private void Hover(int spot)
    {
        if (spot == _hover) return;
        _hover = spot;
        Cursor = spot >= 0 ? HandCursor : Cursor.Default;
        ToolTip.SetTip(this, spot >= 0 && Spots is { } spots
            ? $"{spots[spot].Label}, {NumFormat.CuePosition(spots[spot].Seconds)}. Click to go there{(spots[spot].HasCue ? "." : ", double-click to put a cue there.")}"
            : null);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        int hit = SpotAt(e.GetPosition(this).X);
        if (hit < 0 || Spots is not { } spots) return;
        double at = spots[hit].Seconds;
        var command = e.ClickCount == 2 && !spots[hit].HasCue ? AddCueCommand : GoToCommand;
        if (command?.CanExecute(at) != true) return;
        command.Execute(at);
        e.Handled = true;
    }

    /// <summary>The nearest spot within reach.</summary>
    private int SpotAt(double x)
    {
        if (Spots is not { } spots || DurationSeconds <= 0) return -1;
        int best = -1;
        double distance = HitRadius;
        for (int i = 0; i < spots.Count; i++)
        {
            double d = Math.Abs(X(spots[i].Seconds) - x);
            if (d <= distance) { best = i; distance = d; }
        }
        return best;
    }
}

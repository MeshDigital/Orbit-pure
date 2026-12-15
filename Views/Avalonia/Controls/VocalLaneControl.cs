using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SLSKDONET.Engine.Analysis;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// The vocal lane under Cue Forge's waveform: one labelled block per vocal part, with the exact singing filled in
/// along its bottom edge. Lines up with the waveform (<see cref="TimeRegionOverlay.TimeToX"/>). Clicking a part
/// moves the playhead to where it starts.
/// </summary>
public sealed class VocalLaneControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<VocalSection>?> PartsProperty =
        AvaloniaProperty.Register<VocalLaneControl, IReadOnlyList<VocalSection>?>(nameof(Parts));
    public static readonly StyledProperty<IReadOnlyList<VocalSection>?> SectionsProperty =
        AvaloniaProperty.Register<VocalLaneControl, IReadOnlyList<VocalSection>?>(nameof(Sections));
    public static readonly StyledProperty<double> BpmProperty =
        AvaloniaProperty.Register<VocalLaneControl, double>(nameof(Bpm));
    public static readonly StyledProperty<double> DurationSecondsProperty =
        AvaloniaProperty.Register<VocalLaneControl, double>(nameof(DurationSeconds));
    public static readonly StyledProperty<double> ZoomLevelProperty =
        AvaloniaProperty.Register<VocalLaneControl, double>(nameof(ZoomLevel), 1.0);
    public static readonly StyledProperty<double> ViewOffsetProperty =
        AvaloniaProperty.Register<VocalLaneControl, double>(nameof(ViewOffset));
    public static readonly StyledProperty<ICommand?> PartClickedCommandProperty =
        AvaloniaProperty.Register<VocalLaneControl, ICommand?>(nameof(PartClickedCommand));
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<VocalLaneControl, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<VocalLaneControl, IBrush?>(nameof(Foreground));

    private const double SungHeight = 4;
    private static readonly Typeface LabelTypeface = new(FontFamily.Default);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private int _hover = -1;

    static VocalLaneControl() => AffectsRender<VocalLaneControl>(
        PartsProperty, SectionsProperty, BpmProperty, DurationSecondsProperty, ZoomLevelProperty, ViewOffsetProperty,
        FillProperty, ForegroundProperty);

    public IReadOnlyList<VocalSection>? Parts { get => GetValue(PartsProperty); set => SetValue(PartsProperty, value); }
    public IReadOnlyList<VocalSection>? Sections { get => GetValue(SectionsProperty); set => SetValue(SectionsProperty, value); }
    public double Bpm { get => GetValue(BpmProperty); set => SetValue(BpmProperty, value); }
    public double DurationSeconds { get => GetValue(DurationSecondsProperty); set => SetValue(DurationSecondsProperty, value); }
    public double ZoomLevel { get => GetValue(ZoomLevelProperty); set => SetValue(ZoomLevelProperty, value); }
    public double ViewOffset { get => GetValue(ViewOffsetProperty); set => SetValue(ViewOffsetProperty, value); }
    public ICommand? PartClickedCommand { get => GetValue(PartClickedCommandProperty); set => SetValue(PartClickedCommandProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>"Vocal 2 · 16 bars"; seconds when the tempo is unknown.</summary>
    public static string Label(int index, VocalSection part, double bpm)
    {
        if (bpm <= 0) return $"Vocal {index + 1} · {part.Length:0} s";
        int bars = Math.Max(1, (int)Math.Round(part.Length * bpm / 240));
        return $"Vocal {index + 1} · {bars} {(bars == 1 ? "bar" : "bars")}";
    }

    private double X(double seconds) =>
        TimeRegionOverlay.TimeToX(seconds, DurationSeconds, ZoomLevel, ViewOffset, Bounds.Width);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width, height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        // Transparent hit surface so pointer events work across the whole lane.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, width, height));
        if (Parts is not { } parts || Fill is not { } fill || DurationSeconds <= 0) return;

        for (int i = 0; i < parts.Count; i++)
        {
            double x0 = Math.Clamp(X(parts[i].Start), 0, width), x1 = Math.Clamp(X(parts[i].End), 0, width);
            if (x1 - x0 < 0.5) continue;
            using (context.PushOpacity(i == _hover ? 0.4 : 0.2))
                context.FillRectangle(fill, new Rect(x0, 0, x1 - x0, height));
            if (Foreground is not { } fg || x1 - x0 < 32) continue;
            var text = new FormattedText(Label(i, parts[i], Bpm), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelTypeface, 10, fg)
            {
                MaxTextWidth = x1 - x0 - 8,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            context.DrawText(text, new Point(x0 + 4, Math.Max(0, (height - SungHeight - text.Height) / 2)));
        }

        if (Sections is not { } sections) return;
        for (int i = 0; i < sections.Count; i++)
        {
            double x0 = Math.Clamp(X(sections[i].Start), 0, width), x1 = Math.Clamp(X(sections[i].End), 0, width);
            if (x1 > x0) context.FillRectangle(fill, new Rect(x0, height - SungHeight, x1 - x0, SungHeight));
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        int hit = PartAt(e.GetPosition(this).X);
        if (hit == _hover) return;
        _hover = hit;
        Cursor = hit >= 0 ? HandCursor : Cursor.Default;
        ToolTip.SetTip(this, hit >= 0 && Parts is { } parts
            ? $"{Label(hit, parts[hit], Bpm)}, {Clock(parts[hit].Start)} to {Clock(parts[hit].End)}. Click to go there."
            : null);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover < 0) return;
        _hover = -1;
        Cursor = Cursor.Default;
        ToolTip.SetTip(this, null);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        int hit = PartAt(e.GetPosition(this).X);
        if (hit < 0 || Parts is not { } parts || PartClickedCommand is not { } command) return;
        double start = parts[hit].Start;
        if (!command.CanExecute(start)) return;
        command.Execute(start);
        e.Handled = true;
    }

    private static string Clock(double seconds) => $"{(int)(seconds / 60)}:{(int)seconds % 60:00}";

    private int PartAt(double x)
    {
        if (Parts is not { } parts || DurationSeconds <= 0) return -1;
        for (int i = 0; i < parts.Count; i++)
            if (x >= X(parts[i].Start) && x < X(parts[i].End)) return i;
        return -1;
    }
}

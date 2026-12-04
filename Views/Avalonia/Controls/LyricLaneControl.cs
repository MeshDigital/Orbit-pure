using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SLSKDONET.Services.Lyrics;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// A horizontal lyrics lane aligned with Cue Forge's waveform (#676). Uses <see cref="TimeRegionOverlay.TimeToX"/>
/// so every lyric line sits at its exact timestamp under the waveform. Clicking a line moves the playhead there
/// so cues can be placed straight on a lyric.
/// </summary>
public sealed class LyricLaneControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<LyricLine>?> LinesProperty =
        AvaloniaProperty.Register<LyricLaneControl, IReadOnlyList<LyricLine>?>(nameof(Lines));
    public static readonly StyledProperty<double> DurationSecondsProperty =
        AvaloniaProperty.Register<LyricLaneControl, double>(nameof(DurationSeconds));
    public static readonly StyledProperty<double> ZoomLevelProperty =
        AvaloniaProperty.Register<LyricLaneControl, double>(nameof(ZoomLevel), 1.0);
    public static readonly StyledProperty<double> ViewOffsetProperty =
        AvaloniaProperty.Register<LyricLaneControl, double>(nameof(ViewOffset));
    public static readonly StyledProperty<double> CurrentPlayPositionProperty =
        AvaloniaProperty.Register<LyricLaneControl, double>(nameof(CurrentPlayPosition));
    public static readonly StyledProperty<string?> StatusTextProperty =
        AvaloniaProperty.Register<LyricLaneControl, string?>(nameof(StatusText));
    public static readonly StyledProperty<ICommand?> LineClickedCommandProperty =
        AvaloniaProperty.Register<LyricLaneControl, ICommand?>(nameof(LineClickedCommand));
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<LyricLaneControl, IBrush?>(nameof(Foreground));
    public static readonly StyledProperty<IBrush?> MutedForegroundProperty =
        AvaloniaProperty.Register<LyricLaneControl, IBrush?>(nameof(MutedForeground));
    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<LyricLaneControl, IBrush?>(nameof(AccentBrush));
    public static readonly StyledProperty<IBrush?> TickBrushProperty =
        AvaloniaProperty.Register<LyricLaneControl, IBrush?>(nameof(TickBrush));

    private static readonly Typeface LaneTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
    private static readonly Typeface ActiveTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private Pen? _tickPen, _activeTickPen;
    private int _hoverIndex = -1;

    static LyricLaneControl()
    {
        AffectsRender<LyricLaneControl>(
            LinesProperty, DurationSecondsProperty, ZoomLevelProperty, ViewOffsetProperty,
            CurrentPlayPositionProperty, StatusTextProperty,
            ForegroundProperty, MutedForegroundProperty, AccentBrushProperty, TickBrushProperty);
    }

    public IReadOnlyList<LyricLine>? Lines { get => GetValue(LinesProperty); set => SetValue(LinesProperty, value); }
    public double DurationSeconds { get => GetValue(DurationSecondsProperty); set => SetValue(DurationSecondsProperty, value); }
    public double ZoomLevel { get => GetValue(ZoomLevelProperty); set => SetValue(ZoomLevelProperty, value); }
    public double ViewOffset { get => GetValue(ViewOffsetProperty); set => SetValue(ViewOffsetProperty, value); }
    public double CurrentPlayPosition { get => GetValue(CurrentPlayPositionProperty); set => SetValue(CurrentPlayPositionProperty, value); }
    public string? StatusText { get => GetValue(StatusTextProperty); set => SetValue(StatusTextProperty, value); }
    public ICommand? LineClickedCommand { get => GetValue(LineClickedCommandProperty); set => SetValue(LineClickedCommandProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public IBrush? MutedForeground { get => GetValue(MutedForegroundProperty); set => SetValue(MutedForegroundProperty, value); }
    public IBrush? AccentBrush { get => GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }
    public IBrush? TickBrush { get => GetValue(TickBrushProperty); set => SetValue(TickBrushProperty, value); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width, height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        // Transparent hit surface so pointer events work across the whole lane.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, width, height));

        var muted = MutedForeground ?? Brushes.Gray;
        var fg = Foreground ?? Brushes.White;
        var accent = AccentBrush ?? fg;
        var tick = TickBrush ?? muted;

        double duration = DurationSeconds, zoom = ZoomLevel, offset = ViewOffset;
        if (Lines is not { Count: > 0 } lines || duration <= 0)
        {
            if (!string.IsNullOrEmpty(StatusText))
            {
                var statusFt = new FormattedText(StatusText, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    LaneTypeface, 11, muted)
                {
                    MaxTextWidth = Math.Max(0, width - 20),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
                context.DrawText(statusFt, new Point(10, Math.Max(0, (height - statusFt.Height) / 2)));
            }
            return;
        }

        double pos = CurrentPlayPosition;
        int activeIndex = -1;
        for (int i = 0; i < lines.Count && lines[i].Seconds <= pos; i++) activeIndex = i;

        // Drawn many times a second during playback: pens are made again only when a colour changes.
        if (!ReferenceEquals(_tickPen?.Brush, tick)) _tickPen = new Pen(tick, 1);
        if (!ReferenceEquals(_activeTickPen?.Brush, accent)) _activeTickPen = new Pen(accent, 1.5);
        Pen tickPen = _tickPen!, activeTickPen = _activeTickPen!;

        for (int i = 0; i < lines.Count; i++)
        {
            double x = TimeRegionOverlay.TimeToX(lines[i].Seconds, duration, zoom, offset, width);
            double nextX = i + 1 < lines.Count
                ? TimeRegionOverlay.TimeToX(lines[i + 1].Seconds, duration, zoom, offset, width)
                : width;

            if (nextX < 0) continue;
            if (x > width) break;

            bool isActive = i == activeIndex;
            bool isHovered = i == _hoverIndex;

            if (x >= 0 && x <= width)
                context.DrawLine(isActive || isHovered ? activeTickPen : tickPen, new Point(x, 3), new Point(x, height - 3));

            string text = lines[i].Text;
            if (string.IsNullOrWhiteSpace(text)) continue;

            double textStart = Math.Max(x + 4, 4);
            double available = Math.Min(nextX, width) - textStart - 4;
            if (available < 22) continue;

            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                isActive ? ActiveTypeface : LaneTypeface, 11, isActive || isHovered ? fg : muted)
            {
                MaxTextWidth = available,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            context.DrawText(ft, new Point(textStart, Math.Max(0, (height - ft.Height) / 2)));
        }

        // Playhead line aligned with the waveform above.
        double playX = TimeRegionOverlay.TimeToX(pos, duration, zoom, offset, width);
        if (playX >= 0 && playX <= width)
            context.DrawLine(activeTickPen, new Point(playX, 0), new Point(playX, height));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        int hit = HitTestLine(e.GetPosition(this).X);
        if (hit == _hoverIndex) return;
        _hoverIndex = hit;
        Cursor = hit >= 0 ? HandCursor : Cursor.Default;
        if (hit >= 0 && Lines is { } lines && hit < lines.Count)
        {
            var line = lines[hit];
            var ts = TimeSpan.FromSeconds(Math.Max(0, line.Seconds));
            string formatted = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}";
            string label = string.IsNullOrWhiteSpace(line.Text) ? "♪" : line.Text;
            ToolTip.SetTip(this, $"{formatted} — {label} (click to jump here)");
        }
        else
        {
            ToolTip.SetTip(this, null);
        }
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            Cursor = Cursor.Default;
            ToolTip.SetTip(this, null);
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        int hit = HitTestLine(e.GetPosition(this).X);
        if (hit >= 0 && Lines is { } lines && hit < lines.Count)
        {
            double seconds = lines[hit].Seconds;
            if (LineClickedCommand?.CanExecute(seconds) == true)
            {
                LineClickedCommand.Execute(seconds);
                e.Handled = true;
            }
        }
    }

    private int HitTestLine(double pointerX)
    {
        double width = Bounds.Width, duration = DurationSeconds, zoom = ZoomLevel, offset = ViewOffset;
        if (Lines is not { Count: > 0 } lines || duration <= 0 || width <= 0) return -1;

        for (int i = 0; i < lines.Count; i++)
        {
            double x0 = TimeRegionOverlay.TimeToX(lines[i].Seconds, duration, zoom, offset, width);
            double x1 = i + 1 < lines.Count
                ? TimeRegionOverlay.TimeToX(lines[i + 1].Seconds, duration, zoom, offset, width)
                : width;
            if (pointerX >= x0 && pointerX < x1) return i;
        }
        return -1;
    }
}

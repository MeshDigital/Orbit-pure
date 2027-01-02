using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// A thin line for the whole track: how far it is, and click or drag to jump. It stands in for the player's
/// waveform while a mix is shown, so there is only one waveform on screen and seeking keeps working.
/// </summary>
public sealed class SeekLine : Control, global::Avalonia.Rendering.ICustomHitTest
{
    public static readonly StyledProperty<float> ProgressProperty =
        AvaloniaProperty.Register<SeekLine, float>(nameof(Progress));
    public static readonly StyledProperty<ICommand?> SeekCommandProperty =
        AvaloniaProperty.Register<SeekLine, ICommand?>(nameof(SeekCommand));
    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<SeekLine, IBrush?>(nameof(Track));
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<SeekLine, IBrush?>(nameof(Fill));

    /// <summary>Position in the track, 0-1.</summary>
    public float Progress { get => GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    /// <summary>Gets the new position (0-1, a float) when the mouse is released.</summary>
    public ICommand? SeekCommand { get => GetValue(SeekCommandProperty); set => SetValue(SeekCommandProperty, value); }
    public IBrush? Track { get => GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    private const double Thickness = 4;
    private const double Knob = 5;
    private float? _dragged;

    static SeekLine() => AffectsRender<SeekLine>(ProgressProperty, TrackProperty, FillProperty);

    public SeekLine() => Cursor = new Cursor(StandardCursorType.Hand);

    /// <summary>The whole height takes the mouse, not just the line.</summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    public override void Render(DrawingContext context)
    {
        double y = (Bounds.Height - Thickness) / 2;
        double x = Math.Clamp(_dragged ?? Progress, 0f, 1f) * Bounds.Width;
        if (Track is { } track) context.DrawRectangle(track, null, new Rect(0, y, Bounds.Width, Thickness), Thickness / 2, Thickness / 2);
        if (Fill is not { } fill) return;
        context.DrawRectangle(fill, null, new Rect(0, y, x, Thickness), Thickness / 2, Thickness / 2);
        context.DrawEllipse(fill, null, new Point(x, Bounds.Height / 2), Knob, Knob);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (SeekCommand == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(this);
        DragTo(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragged != null) DragTo(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragged is not float target) return;
        _dragged = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        InvalidateVisual();
        if (SeekCommand?.CanExecute(target) == true) SeekCommand.Execute(target);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragged = null;
        InvalidateVisual();
    }

    private void DragTo(PointerEventArgs e)
    {
        if (Bounds.Width <= 0) return;
        _dragged = (float)Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1);
        e.Handled = true;
        InvalidateVisual();
    }
}

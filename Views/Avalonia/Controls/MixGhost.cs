using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// Over the playing track's full waveform: the next track's waveform, faint, from the point where it will
/// come in. Drawn from cached geometry; takes no clicks, so seeking works through it.
/// </summary>
public sealed class MixGhost : Control
{
    public static readonly StyledProperty<TransitionOverlayModel?> ModelProperty =
        AvaloniaProperty.Register<MixGhost, TransitionOverlayModel?>(nameof(Model));
    public static readonly StyledProperty<WaveformAnalysisData?> WaveformProperty =
        AvaloniaProperty.Register<MixGhost, WaveformAnalysisData?>(nameof(Waveform));
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<MixGhost, IBrush?>(nameof(Fill));

    public TransitionOverlayModel? Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }
    public WaveformAnalysisData? Waveform { get => GetValue(WaveformProperty); set => SetValue(WaveformProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    private const double Step = 2;
    private const double PlainLevel = 0.35; // a track without a waveform

    private StreamGeometry? _shape;
    private Size _builtFor;
    private bool _dirty = true;

    static MixGhost() => AffectsRender<MixGhost>(ModelProperty, WaveformProperty, FillProperty);

    public MixGhost() => IsHitTestVisible = false;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ModelProperty || change.Property == WaveformProperty) _dirty = true;
    }

    public override void Render(DrawingContext context)
    {
        if (Fill == null) return;
        if (_dirty || _builtFor != Bounds.Size)
        {
            _shape = Build(Model, Waveform, Bounds.Size);
            (_builtFor, _dirty) = (Bounds.Size, false);
        }
        if (_shape != null) context.DrawGeometry(Fill, null, _shape);
    }

    /// <summary>Where on the full waveform (0-1) the next track comes in; null when that is unknown.</summary>
    internal static double? StartShare(TransitionOverlayModel? model) =>
        model is { OutgoingDuration: > 0 } && model.SourceTrigger >= 0 && model.SourceTrigger < model.OutgoingDuration
            ? model.SourceTrigger / model.OutgoingDuration : null;

    private static StreamGeometry? Build(TransitionOverlayModel? model, WaveformAnalysisData? data, Size size)
    {
        if (StartShare(model) is not { } share || size.Width < Step * 2) return null;
        var peaks = data is { PeakData.Length: > 1, DurationSeconds: > 0 } ? data.PeakData : null;
        double x0 = share * size.Width, mid = size.Height / 2;
        double secondsPerPixel = model!.OutgoingDuration / size.Width / model.OutgoingRate;
        int columns = (int)((size.Width - x0) / Step);
        if (columns < 1) return null;

        var heights = new double[columns + 1];
        for (int c = 0; c <= columns; c++)
        {
            double at = model.IncomingTrackTime(c * Step * secondsPerPixel);
            if (model.IncomingDuration > 0 && at > model.IncomingDuration) continue;
            heights[c] = mid * (peaks == null ? PlainLevel
                : peaks[(int)Math.Clamp(at / data!.DurationSeconds * peaks.Length, 0, peaks.Length - 1)] / 255.0);
        }

        var shape = new StreamGeometry();
        using var g = shape.Open();
        g.BeginFigure(new Point(x0, mid - heights[0]), true);
        for (int c = 1; c <= columns; c++) g.LineTo(new Point(x0 + c * Step, mid - heights[c]));
        for (int c = columns; c >= 0; c--) g.LineTo(new Point(x0 + c * Step, mid + heights[c]));
        g.EndFigure(true);
        return shape;
    }
}

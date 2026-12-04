using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SLSKDONET.Engine.Analysis;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// A slim bar over a waveform that is filled where the track has vocals (#675). Uses the same zoom/offset mapping
/// as both waveform controls (<see cref="TimeRegionOverlay.TimeToX"/>). Drawn in <see cref="Render"/> on the UI
/// thread, so reading styled properties here is safe; nothing is allocated per frame.
/// </summary>
public sealed class VocalBandOverlay : Control
{
    public static readonly StyledProperty<IReadOnlyList<VocalSection>?> SectionsProperty =
        AvaloniaProperty.Register<VocalBandOverlay, IReadOnlyList<VocalSection>?>(nameof(Sections));
    public static readonly StyledProperty<double> DurationSecondsProperty =
        AvaloniaProperty.Register<VocalBandOverlay, double>(nameof(DurationSeconds));
    public static readonly StyledProperty<double> ZoomLevelProperty =
        AvaloniaProperty.Register<VocalBandOverlay, double>(nameof(ZoomLevel), 1.0);
    public static readonly StyledProperty<double> ViewOffsetProperty =
        AvaloniaProperty.Register<VocalBandOverlay, double>(nameof(ViewOffset));
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<VocalBandOverlay, IBrush?>(nameof(Fill));

    static VocalBandOverlay()
    {
        AffectsRender<VocalBandOverlay>(SectionsProperty, DurationSecondsProperty, ZoomLevelProperty, ViewOffsetProperty, FillProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<VocalBandOverlay>(false);
    }

    public IReadOnlyList<VocalSection>? Sections { get => GetValue(SectionsProperty); set => SetValue(SectionsProperty, value); }
    public double DurationSeconds { get => GetValue(DurationSecondsProperty); set => SetValue(DurationSecondsProperty, value); }
    public double ZoomLevel { get => GetValue(ZoomLevelProperty); set => SetValue(ZoomLevelProperty, value); }
    public double ViewOffset { get => GetValue(ViewOffsetProperty); set => SetValue(ViewOffsetProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width, duration = DurationSeconds, zoom = ZoomLevel, offset = ViewOffset;
        if (Sections is not { } sections || Fill is not { } fill || duration <= 0 || width <= 0) return;
        for (int i = 0; i < sections.Count; i++)
        {
            double x0 = Math.Clamp(TimeRegionOverlay.TimeToX(sections[i].Start, duration, zoom, offset, width), 0, width);
            double x1 = Math.Clamp(TimeRegionOverlay.TimeToX(sections[i].End, duration, zoom, offset, width), 0, width);
            if (x1 > x0) context.FillRectangle(fill, new Rect(x0, 0, x1 - x0, Bounds.Height));
        }
    }
}

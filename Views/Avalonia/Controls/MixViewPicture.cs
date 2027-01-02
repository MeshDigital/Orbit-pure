using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SLSKDONET.Models;

namespace SLSKDONET.Views.Avalonia.Controls;

public enum MixView { First, Overlap, Both, Second }

/// <summary>
/// A small picture of what a Cue Forge view shows, drawn from the two tracks' own waveforms: one of them, both
/// overlapping, or both under each other.
/// </summary>
public sealed class MixViewPicture : Control
{
    private const int Bars = 12;

    public static readonly StyledProperty<MixView> ViewProperty = AvaloniaProperty.Register<MixViewPicture, MixView>(nameof(View));
    public MixView View { get => GetValue(ViewProperty); set => SetValue(ViewProperty, value); }

    public static readonly StyledProperty<WaveformAnalysisData?> FirstProperty = AvaloniaProperty.Register<MixViewPicture, WaveformAnalysisData?>(nameof(First));
    public WaveformAnalysisData? First { get => GetValue(FirstProperty); set => SetValue(FirstProperty, value); }

    public static readonly StyledProperty<WaveformAnalysisData?> SecondProperty = AvaloniaProperty.Register<MixViewPicture, WaveformAnalysisData?>(nameof(Second));
    public WaveformAnalysisData? Second { get => GetValue(SecondProperty); set => SetValue(SecondProperty, value); }

    public static readonly StyledProperty<IBrush?> FirstBrushProperty = AvaloniaProperty.Register<MixViewPicture, IBrush?>(nameof(FirstBrush));
    public IBrush? FirstBrush { get => GetValue(FirstBrushProperty); set => SetValue(FirstBrushProperty, value); }

    public static readonly StyledProperty<IBrush?> SecondBrushProperty = AvaloniaProperty.Register<MixViewPicture, IBrush?>(nameof(SecondBrush));
    public IBrush? SecondBrush { get => GetValue(SecondBrushProperty); set => SetValue(SecondBrushProperty, value); }

    private double[] _first = Shape(null), _second = Shape(null);

    static MixViewPicture() => AffectsRender<MixViewPicture>(ViewProperty, FirstProperty, SecondProperty, FirstBrushProperty, SecondBrushProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FirstProperty) _first = Shape(First);
        else if (change.Property == SecondProperty) _second = Shape(Second);
    }

    /// <summary>The track's loudness in twelve bars (0–1); an even row while there is no waveform yet.</summary>
    public static double[] Shape(WaveformAnalysisData? data)
    {
        var bars = new double[Bars];
        var levels = data is null ? Array.Empty<byte>() : data.RmsData.Length >= Bars ? data.RmsData : data.PeakData;
        if (levels.Length < Bars) { Array.Fill(bars, 0.5); return bars; }
        double loudest = 0;
        for (int i = 0; i < Bars; i++)
        {
            int from = i * levels.Length / Bars, to = (i + 1) * levels.Length / Bars;
            double sum = 0;
            for (int j = from; j < to; j++) sum += levels[j];
            loudest = Math.Max(loudest, bars[i] = sum / (to - from));
        }
        for (int i = 0; i < Bars; i++) bars[i] = loudest > 0 ? Math.Max(0.12, bars[i] / loudest) : 0.12;
        return bars;
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        switch (View)
        {
            case MixView.First: Draw(context, _first, FirstBrush, 0, w, 0, h); break;
            case MixView.Second: Draw(context, _second, SecondBrush, 0, w, 0, h); break;
            case MixView.Overlap:
                Draw(context, _first, FirstBrush, 0, w * 0.68, 0, h);
                Draw(context, _second, SecondBrush, w * 0.32, w * 0.68, 0, h);
                break;
            case MixView.Both:
                Draw(context, _first, FirstBrush, 0, w, 0, h / 2 - 1);
                Draw(context, _second, SecondBrush, 0, w, h / 2 + 1, h / 2 - 1);
                break;
        }
    }

    private static void Draw(DrawingContext context, double[] bars, IBrush? brush, double x, double width, double y, double height)
    {
        if (brush is null) return;
        double step = width / Bars;
        for (int i = 0; i < Bars; i++)
        {
            double tall = Math.Max(1, bars[i] * height);
            context.FillRectangle(brush, new Rect(x + i * step, y + (height - tall) / 2, Math.Max(1, step - 1), tall));
        }
    }
}

using System;
using Avalonia;
using Avalonia.Controls;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// One row of cards that together fill the visible width exactly: as many as fit at <see cref="MinItemWidth"/>, the
/// rest a scroll away. Fewer cards become wider, so the row never ends in an empty stretch.
/// </summary>
public class ShelfPanel : Panel
{
    public static readonly StyledProperty<double> ViewportWidthProperty =
        AvaloniaProperty.Register<ShelfPanel, double>(nameof(ViewportWidth));
    public static readonly StyledProperty<double> MinItemWidthProperty =
        AvaloniaProperty.Register<ShelfPanel, double>(nameof(MinItemWidth), 160);
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<ShelfPanel, double>(nameof(Spacing), 12);

    static ShelfPanel() => AffectsMeasure<ShelfPanel>(ViewportWidthProperty, MinItemWidthProperty, SpacingProperty);

    /// <summary>Width of the scroll viewer around the shelf.</summary>
    public double ViewportWidth { get => GetValue(ViewportWidthProperty); set => SetValue(ViewportWidthProperty, value); }
    public double MinItemWidth { get => GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
    public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    internal static double ItemWidth(double viewport, int items, double minWidth, double spacing)
    {
        if (items <= 0 || viewport <= 0) return minWidth;
        var visible = Math.Clamp((int)((viewport + spacing) / (minWidth + spacing)), 1, items);
        return (viewport - spacing * (visible - 1)) / visible;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = ItemWidth(ViewportWidth, Children.Count, MinItemWidth, Spacing);
        double height = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(width, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(Math.Max(0, Children.Count * (width + Spacing) - Spacing), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = ItemWidth(ViewportWidth, Children.Count, MinItemWidth, Spacing);
        for (int i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(i * (width + Spacing), 0, width, finalSize.Height));
        return finalSize;
    }
}

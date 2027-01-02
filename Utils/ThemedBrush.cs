using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace SLSKDONET.Utils;

/// <summary>
/// For code that names a colour itself (track status, key, genre) and shows it as text or an icon. Those colours were
/// chosen for a dark background. In the light theme the same hue is darkened until it can be read there.
/// </summary>
public static class ThemedBrush
{
    /// <summary>A selected row in the light theme: the darkest surface that carries running text.</summary>
    internal static readonly Color LightSurface = Color.FromRgb(0xC7, 0xDB, 0xD9);
    private const double MinimumContrast = 4.5; // WCAG AA

    private static readonly Dictionary<Color, SolidColorBrush> Shared = new();
    private static Application? _watched;

    /// <summary>One shared brush per colour, so whoever already holds it follows a theme change.</summary>
    public static IBrush Of(Color color)
    {
        // No app (unit tests), or a background thread: a brush that others can't change is the safe answer.
        if (Application.Current is not { } app || !Dispatcher.UIThread.CheckAccess())
            return new ImmutableSolidColorBrush(color);

        if (!ReferenceEquals(_watched, app))
        {
            _watched = app;
            app.ActualThemeVariantChanged += (_, _) =>
            {
                foreach (var (original, shared) in Shared) shared.Color = For(original, app);
            };
        }
        if (!Shared.TryGetValue(color, out var brush)) Shared[color] = brush = new SolidColorBrush(For(color, app));
        return brush;
    }

    private static Color For(Color color, Application app) =>
        app.ActualThemeVariant == ThemeVariant.Light ? ReadableOnLight(color) : color;

    /// <summary>The same hue, darkened only as far as needed.</summary>
    internal static Color ReadableOnLight(Color color)
    {
        if (color.A == 0) return color;
        for (var keep = 1.0; keep > 0; keep -= 0.04)
        {
            var darker = Color.FromArgb(color.A, (byte)(color.R * keep), (byte)(color.G * keep), (byte)(color.B * keep));
            if (ReadableText.Contrast(darker, LightSurface) >= MinimumContrast) return darker;
        }
        return Colors.Black;
    }
}

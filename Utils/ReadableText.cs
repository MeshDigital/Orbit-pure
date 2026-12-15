using System;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace SLSKDONET.Utils;

/// <summary>Picks dark or light text for a coloured badge, whichever is easier to read (WCAG contrast).</summary>
public static class ReadableText
{
    private static readonly Color Dark = Color.FromRgb(0x0B, 0x15, 0x13);  // ColorOnAccent
    private static readonly Color Light = Colors.White; // ColorText0 falls just short on teal (1A)
    private static readonly IBrush DarkBrush = new ImmutableSolidColorBrush(Dark);
    private static readonly IBrush LightBrush = new ImmutableSolidColorBrush(Light);

    /// <summary>The text brush for <paramref name="background"/>; light on anything that isn't a visible solid colour.</summary>
    public static IBrush On(IBrush? background)
        => background is ISolidColorBrush { Color: { A: > 0 } color } && Contrast(Dark, color) > Contrast(Light, color)
            ? DarkBrush
            : LightBrush;

    /// <summary>WCAG 2 contrast ratio, 1 (same) to 21 (black on white).</summary>
    public static double Contrast(Color a, Color b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Color c)
    {
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

        static double Linear(byte channel)
        {
            var v = channel / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
    }
}

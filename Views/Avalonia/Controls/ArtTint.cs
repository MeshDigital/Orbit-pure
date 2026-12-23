using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// The deck's background wash: the outgoing artwork's colour from the left and the incoming one's from
/// the right, each as strong as its track is faded in. The colour is read once per picture.
/// </summary>
public sealed class ArtTint : Control
{
    public static readonly StyledProperty<Bitmap?> OutgoingArtProperty =
        AvaloniaProperty.Register<ArtTint, Bitmap?>(nameof(OutgoingArt));
    public static readonly StyledProperty<Bitmap?> IncomingArtProperty =
        AvaloniaProperty.Register<ArtTint, Bitmap?>(nameof(IncomingArt));
    public static readonly StyledProperty<double> OutgoingLevelProperty =
        AvaloniaProperty.Register<ArtTint, double>(nameof(OutgoingLevel), 1);
    public static readonly StyledProperty<double> IncomingLevelProperty =
        AvaloniaProperty.Register<ArtTint, double>(nameof(IncomingLevel));

    public Bitmap? OutgoingArt { get => GetValue(OutgoingArtProperty); set => SetValue(OutgoingArtProperty, value); }
    public Bitmap? IncomingArt { get => GetValue(IncomingArtProperty); set => SetValue(IncomingArtProperty, value); }
    public double OutgoingLevel { get => GetValue(OutgoingLevelProperty); set => SetValue(OutgoingLevelProperty, value); }
    public double IncomingLevel { get => GetValue(IncomingLevelProperty); set => SetValue(IncomingLevelProperty, value); }

    /// <summary>Strongest tint: a colour cast, with the text on top still readable.</summary>
    private const double MaxOpacity = 0.30;
    private const int SampleSize = 16;

    private static readonly ConditionalWeakTable<Bitmap, StrongBox<Color?>> Colors = new();

    private IBrush? _left, _right;

    static ArtTint()
    {
        AffectsRender<ArtTint>(OutgoingArtProperty, IncomingArtProperty, OutgoingLevelProperty, IncomingLevelProperty);
    }

    public ArtTint() => IsHitTestVisible = false;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OutgoingArtProperty || change.Property == OutgoingLevelProperty)
            _left = Wash(OutgoingArt, OutgoingLevel, fromLeft: true);
        else if (change.Property == IncomingArtProperty || change.Property == IncomingLevelProperty)
            _right = Wash(IncomingArt, IncomingLevel, fromLeft: false);
    }

    public override void Render(DrawingContext context)
    {
        var area = new Rect(Bounds.Size);
        if (_left != null) context.FillRectangle(_left, area);
        if (_right != null) context.FillRectangle(_right, area);
    }

    private static IBrush? Wash(Bitmap? art, double level, bool fromLeft)
    {
        if (art == null || level <= 0 || ColorOf(art) is not { } color) return null;
        var strong = new Color((byte)(255 * MaxOpacity * Math.Min(1, level)), color.R, color.G, color.B);
        var clear = new Color(0, color.R, color.G, color.B);
        return new ImmutableLinearGradientBrush(
            new[] { new ImmutableGradientStop(0, strong), new ImmutableGradientStop(1, clear) },
            startPoint: new RelativePoint(fromLeft ? 0 : 1, 0, RelativeUnit.Relative),
            endPoint: new RelativePoint(fromLeft ? 0.7 : 0.3, 0, RelativeUnit.Relative));
    }

    private static Color? ColorOf(Bitmap art) => Colors.GetValue(art, static a => new StrongBox<Color?>(Read(a))).Value;

    private static Color? Read(Bitmap art)
    {
        try
        {
            using var small = art.CreateScaledBitmap(new PixelSize(SampleSize, SampleSize), BitmapInterpolationMode.MediumQuality);
            var bytes = new byte[SampleSize * SampleSize * 4];
            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                small.CopyPixels(new PixelRect(0, 0, SampleSize, SampleSize), handle.AddrOfPinnedObject(), bytes.Length, SampleSize * 4);
            }
            finally
            {
                handle.Free();
            }
            return Dominant(bytes, rgba: small.Format == PixelFormat.Rgba8888);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "No colour could be read from the artwork; the deck stays neutral");
            return null;
        }
    }

    /// <summary>The average colour with vivid pixels counting most, so a dark cover with one bright shape gives
    /// that shape's colour; null for a grey cover.</summary>
    internal static Color? Dominant(ReadOnlySpan<byte> pixels, bool rgba)
    {
        double r = 0, g = 0, b = 0, total = 0;
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            byte red = rgba ? pixels[i] : pixels[i + 2], green = pixels[i + 1], blue = rgba ? pixels[i + 2] : pixels[i];
            double vivid = Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue));
            double weight = vivid * vivid;
            r += red * weight; g += green * weight; b += blue * weight; total += weight;
        }
        if (total < pixels.Length / 4 * 100.0) return null; // on average under 10 of 255 between the channels
        return Color.FromRgb((byte)(r / total), (byte)(g / total), (byte)(b / total));
    }
}

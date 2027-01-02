using Avalonia.Media;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// The pen of the player's own play line. A theme brush gets its colour only after it is assigned, so the pen
/// is made when it is first drawn, and again when the colour changes.
/// </summary>
internal sealed class PlayerPen
{
    private IPen? _pen;
    private Color _color;

    /// <summary>Dark, drawn under the line: the accent colour alone is lost on a coloured waveform.</summary>
    public static readonly IPen Edge = new Pen(new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)).ToImmutable(), 5).ToImmutable();

    public IPen? For(IBrush? brush)
    {
        if (brush is not ISolidColorBrush { Color: var color }) return null;
        if (_pen is null || color != _color) (_pen, _color) = (new Pen(new SolidColorBrush(color).ToImmutable(), 2).ToImmutable(), color);
        return _pen;
    }
}

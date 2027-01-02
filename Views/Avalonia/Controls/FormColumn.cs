using Avalonia;
using Avalonia.Controls;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>A left-aligned column of form sections that is as wide as it may be (its MaxWidth), whatever is in it.
/// A plain StackPanel takes the width of its widest row, so every Settings tab had cards of another width.</summary>
public sealed class FormColumn : StackPanel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        return double.IsInfinity(availableSize.Width) ? size : size.WithWidth(availableSize.Width);
    }
}

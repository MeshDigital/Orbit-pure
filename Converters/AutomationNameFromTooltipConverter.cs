using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.LogicalTree;

namespace SLSKDONET.Converters;

/// <summary>
/// Derives a screen-reader <see cref="Avalonia.Automation.AutomationProperties.NameProperty"/> from a
/// control's tooltip (or inner text content when there is no tooltip) so icon-only buttons,
/// sliders, and composite-content buttons don't fall back to reporting type names such as
/// <c>Avalonia.Controls.PathIcon</c> or <c>Avalonia.Controls.StackPanel</c>.
/// </summary>
public sealed class AutomationNameFromTooltipConverter : IMultiValueConverter, IValueConverter
{
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var tip = values.Count > 0 ? values[0] : null;
        var content = values.Count > 1 ? values[1] : null;

        // Plain string content already supplies a native automation name; leave it alone.
        if (content is string text && !string.IsNullOrWhiteSpace(text))
            return AvaloniaProperty.UnsetValue;

        var tipText = ExtractText(tip);
        if (!string.IsNullOrEmpty(tipText))
            return tipText;

        var contentText = ExtractText(content);
        if (!string.IsNullOrEmpty(contentText))
            return contentText;

        return AvaloniaProperty.UnsetValue;
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        ExtractText(value) ?? AvaloniaProperty.UnsetValue;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string? ExtractText(object? value)
    {
        switch (value)
        {
            case null:
            case UnsetValueType:
                return null;
            case string s:
                return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            case TextBlock tb:
                return tb.IsVisible && !string.IsNullOrWhiteSpace(tb.Text) ? tb.Text.Trim() : null;
            case ILogical logical:
            {
                var parts = new List<string>();
                CollectVisibleText(logical, parts);
                return parts.Count > 0 ? string.Join(" ", parts) : null;
            }
            default:
                return null;
        }
    }

    private static void CollectVisibleText(ILogical node, List<string> parts)
    {
        if (node is Visual { IsVisible: false })
            return;

        if (node is TextBlock tb)
        {
            if (!string.IsNullOrWhiteSpace(tb.Text))
                parts.Add(tb.Text.Trim());
            return;
        }

        foreach (var child in node.GetLogicalChildren())
            CollectVisibleText(child, parts);
    }
}

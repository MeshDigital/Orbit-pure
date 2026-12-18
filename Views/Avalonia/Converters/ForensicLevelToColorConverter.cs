using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using SLSKDONET.ViewModels.Diagnostics;
using System;
using System.Globalization;

namespace SLSKDONET.Views.Avalonia.Converters
{
    /// <summary>
    /// Maps <see cref="ForensicLogLevel"/> values (or log-level names such as ERROR, WARN, INFO)
    /// to semantic status brushes in Themes/DesignTokens.axaml (<c>BrushError</c>,
    /// <c>BrushWarning</c>, <c>BrushAccent</c>, <c>BrushInfo</c>; anything else <c>BrushText2</c>).
    /// </summary>
    public class ForensicLevelToColorConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var key = KeyFor(value);

            if (Application.Current is { } app
                && app.TryGetResource(key, app.ActualThemeVariant, out var res)
                && res is IBrush brush)
                return brush;

            return Brushes.Gray;
        }

        internal static string KeyFor(object? value) => value switch
        {
            ForensicLogLevel.Error or ForensicLogLevel.Rejected => "BrushError",
            ForensicLogLevel.Warn => "BrushWarning",
            ForensicLogLevel.Info or ForensicLogLevel.Accepted => "BrushAccent",
            ForensicLogLevel.Spectral => "BrushInfo",
            string level => KeyForString(level),
            _ => "BrushText2",
        };

        private static string KeyForString(string level) => level.ToUpperInvariant() switch
        {
            "ERROR" or "FAIL" or "REJECTED" => "BrushError",
            "WARN" or "WARNING" or "STALL" or "STALLED" => "BrushWarning",
            "INFO" or "SUCCESS" or "ACCEPTED" => "BrushAccent",
            "SPECTRAL" => "BrushInfo",
            _ => "BrushText2",
        };

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}

using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace SLSKDONET.Converters;

public class LogLevelColorConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string level)
        {
            var upperLevel = level.ToUpperInvariant();
            return upperLevel switch
            {
                "SUCCESS" => Utils.ThemedBrush.Of(Colors.LimeGreen),
                "INFO" => Utils.ThemedBrush.Of(Colors.DeepSkyBlue),
                "WARN" or "WARNING" => Utils.ThemedBrush.Of(Colors.Orange),
                "ERROR" or "FAIL" or "FAILED" => Utils.ThemedBrush.Of(Colors.Red),
                "DEBUG" => Utils.ThemedBrush.Of(Colors.Gray),
                _ => Utils.ThemedBrush.Of(Colors.White)
            };
        }
        return Utils.ThemedBrush.Of(Colors.White);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

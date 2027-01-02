using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using SLSKDONET.Services.Rekordbox;

namespace SLSKDONET.Converters;

/// <summary>"Red" for a cue colour's code, for its tooltip.</summary>
public sealed class CueColorNameConverter : IValueConverter
{
    public static readonly CueColorNameConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string hex ? RekordboxCueColors.NameOf(hex) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

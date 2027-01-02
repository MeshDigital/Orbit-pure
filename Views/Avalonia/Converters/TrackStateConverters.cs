using Avalonia.Data.Converters;
using Avalonia.Media;
using SLSKDONET.Models;
using System;
using System.Globalization;

namespace SLSKDONET.Views.Avalonia.Converters;

/// <summary>
/// Converts PlaylistTrackState to a colored brush for status badges.
/// </summary>
public class TrackStateToColorConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not PlaylistTrackState state)
            return Utils.ThemedBrush.Of(Color.Parse("#666666")); // Default gray

        return state switch
        {
            PlaylistTrackState.Completed => Utils.ThemedBrush.Of(Color.Parse("#238636")), // Muted Green
            PlaylistTrackState.Downloading => Utils.ThemedBrush.Of(Color.Parse("#388BFD")), // Muted Blue
            PlaylistTrackState.Searching => Utils.ThemedBrush.Of(Color.Parse("#A371F7")), // Muted Purple
            PlaylistTrackState.Queued => Utils.ThemedBrush.Of(Color.Parse("#9E6A03")), // Muted Bronze/Orange
            PlaylistTrackState.Failed => Utils.ThemedBrush.Of(Color.Parse("#DA3633")), // Muted Red
            PlaylistTrackState.Pending => Utils.ThemedBrush.Of(Color.Parse("#8B949E")), // Muted Gray
            PlaylistTrackState.Cancelled => Utils.ThemedBrush.Of(Color.Parse("#484F58")), // Dark Gray
            _ => Utils.ThemedBrush.Of(Color.Parse("#484F58"))
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


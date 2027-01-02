using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SLSKDONET.ViewModels.Shell;

/// <summary>
/// The one status dot in the title bar: Soulseek, Spotify and sharing in one colour and one line of text.
/// The flyout behind it lists all three. Spotify is optional, so being signed out of it is only mentioned.
/// </summary>
public sealed class ConnectionSummaryViewModel : INotifyPropertyChanged, IDisposable
{
    /// <summary>What the app says when there is nothing to report; the connection is more useful then.</summary>
    internal const string IdleStatus = "Ready";

    private string _appStatus = IdleStatus;

    public ConnectionSummaryViewModel(ConnectionViewModel connection, StatusBarViewModel sharing)
    {
        Connection = connection;
        Sharing = sharing;
        connection.PropertyChanged += OnSourceChanged;
        sharing.PropertyChanged += OnSourceChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ConnectionViewModel Connection { get; }
    public StatusBarViewModel Sharing { get; }

    public bool IsGood => Connection.IsConnected && !NeedsSharing;
    public bool IsWarning => Connection.IsConnected && NeedsSharing;

    private bool NeedsSharing => Sharing.IsShareLow || Sharing.IsShareCritical;

    /// <summary>The connection in a few words, so the colour never has to be read on its own.</summary>
    public string State => !Connection.IsConnected ? "Soulseek offline"
        : Sharing.IsShareCritical ? "Nothing shared"
        : Sharing.IsShareLow ? "Sharing little"
        : "Online";

    /// <summary>Beside the dot: what the app is doing, or the connection when it is doing nothing.</summary>
    public string Label => string.IsNullOrWhiteSpace(_appStatus) || _appStatus == IdleStatus ? State : _appStatus;

    public string SoulseekText => Connection.IsConnected && Connection.ReachText.Length > 0
        ? $"{Connection.StatusText}. {Connection.ReachText}" : Connection.StatusText;
    public string SpotifyText => Connection.IsSpotifyConnected ? "Connected" : "Not connected (optional)";
    public string SharingText => Sharing.ShareHealthTooltip;

    public string Tooltip =>
        $"{Label}\nSoulseek: {SoulseekText}\nSpotify: {SpotifyText}\nSharing: {SharingText}\nClick to manage";

    /// <summary>For screen readers: the button's name says the state too.</summary>
    public string AccessibleName => $"Connections: {State}";

    public void SetAppStatus(string status)
    {
        _appStatus = status;
        Raise(nameof(Label));
        Raise(nameof(Tooltip));
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(ConnectionViewModel.IsConnected) or nameof(ConnectionViewModel.IsSpotifyConnected)
            or nameof(ConnectionViewModel.StatusText) or nameof(ConnectionViewModel.ReachText) or nameof(StatusBarViewModel.ReputationLevel) or nameof(StatusBarViewModel.ShareHealthTooltip)
            or nameof(StatusBarViewModel.SharedFileCount)))
            return;

        foreach (var name in new[] { nameof(IsGood), nameof(IsWarning), nameof(State), nameof(Label), nameof(SoulseekText),
                                     nameof(SpotifyText), nameof(SharingText), nameof(Tooltip), nameof(AccessibleName) })
            Raise(name);
    }

    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        Connection.PropertyChanged -= OnSourceChanged;
        Sharing.PropertyChanged -= OnSourceChanged;
    }
}

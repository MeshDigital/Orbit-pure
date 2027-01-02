using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Library;
using SLSKDONET.Utils;
using SLSKDONET.Views;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace SLSKDONET.ViewModels;

/// <summary>The top of Home: what to go on with, and a shelf of playlists or tracks that play from here.</summary>
public partial class HomeViewModel
{
    private const int ShelfTrackCount = 16;

    public ObservableCollection<PlaylistCardViewModel> RecentPlaylists { get; } = new();
    /// <summary>The playlists on the shelf: all recent ones, minus the one the large card already shows.</summary>
    public ObservableCollection<PlaylistCardViewModel> ShelfPlaylists { get; } = new();
    public ObservableCollection<DiscoverTrackCardViewModel> RecentDownloads { get; } = new();
    public ObservableCollection<DiscoverTrackCardViewModel> LikedPicks { get; } = new();
    public ObservableCollection<DiscoverTrackCardViewModel> SurprisePicks { get; } = new();

    public ICommand SelectDiscoverTabCommand { get; private set; } = null!;
    public ICommand ViewPlaylistCommand { get; private set; } = null!;
    public ICommand PlayPlaylistCommand { get; private set; } = null!;
    public ICommand MixPlaylistCommand { get; private set; } = null!;
    /// <summary>Plays the shown tracks, from the given card on; without one, from the first.</summary>
    public ICommand PlayShelfCommand { get; private set; } = null!;
    public ICommand QueueShelfTrackCommand { get; private set; } = null!;
    public ICommand NewSurpriseCommand { get; private set; } = null!;
    public ICommand OpenNowPlayingCommand { get; private set; } = null!;
    public ICommand ShowLikedCommand { get; private set; } = null!;

    private string _selectedDiscoverTab = "RecentlyAdded";
    public string SelectedDiscoverTab
    {
        get => _selectedDiscoverTab;
        set
        {
            if (!SetProperty(ref _selectedDiscoverTab, value)) return;
            OnPropertyChanged(nameof(IsRecentlyAddedTabActive));
            OnPropertyChanged(nameof(IsDownloadedTabActive));
            OnPropertyChanged(nameof(IsLikedTabActive));
            OnPropertyChanged(nameof(IsSurpriseTabActive));
            OnPropertyChanged(nameof(ShelfTracks));
            RaiseShelfState();
            if (IsLikedTabActive) _ = LoadLikedPicksAsync();
            if (IsSurpriseTabActive && SurprisePicks.Count == 0) _ = LoadSurprisePicksAsync();
        }
    }

    public bool IsRecentlyAddedTabActive => SelectedDiscoverTab == "RecentlyAdded";
    public bool IsDownloadedTabActive => SelectedDiscoverTab == "Downloaded";
    public bool IsLikedTabActive => SelectedDiscoverTab == "Liked";
    public bool IsSurpriseTabActive => SelectedDiscoverTab == "Surprise";

    /// <summary>The tracks of the open tab; the playlists tab has none.</summary>
    public ObservableCollection<DiscoverTrackCardViewModel> ShelfTracks => SelectedDiscoverTab switch
    {
        "Liked" => LikedPicks,
        "Surprise" => SurprisePicks,
        _ => RecentDownloads,
    };

    public bool HasShelfTracks => !IsRecentlyAddedTabActive && ShelfTracks.Count > 0;
    public bool IsShelfLoading => SelectedDiscoverTab switch
    {
        "Liked" => _isLoadingLiked && LikedPicks.Count == 0,
        "Surprise" => _isLoadingSurprise && SurprisePicks.Count == 0,
        "Downloaded" => IsLoadingRecentDownloads && RecentDownloads.Count == 0,
        _ => IsLoadingRecent && RecentPlaylists.Count == 0,
    };
    public bool ShowRecentPlaylistsEmptyState => IsRecentlyAddedTabActive && !IsLoadingRecent && RecentPlaylists.Count == 0;
    public bool ShowTracksEmptyState => !IsRecentlyAddedTabActive && !IsShelfLoading && ShelfTracks.Count == 0;
    public string TracksEmptyTitle => SelectedDiscoverTab switch
    {
        "Liked" => "No liked tracks yet",
        "Surprise" => "No music on this PC yet",
        _ => "No finished downloads yet",
    };
    public string TracksEmptyText => IsLikedTabActive
        ? "Give a track a heart and it shows up here."
        : "Search for music, or add a folder in the Library.";

    private void RaiseShelfState()
    {
        OnPropertyChanged(nameof(HasShelfTracks));
        OnPropertyChanged(nameof(IsShelfLoading));
        OnPropertyChanged(nameof(ShowRecentPlaylistsEmptyState));
        OnPropertyChanged(nameof(ShowTracksEmptyState));
        OnPropertyChanged(nameof(TracksEmptyTitle));
        OnPropertyChanged(nameof(TracksEmptyText));
    }

    private bool _isLoadingRecent = true;
    public bool IsLoadingRecent
    {
        get => _isLoadingRecent;
        set { if (SetProperty(ref _isLoadingRecent, value)) RaiseShelfState(); }
    }

    private bool _isLoadingRecentDownloads = true;
    public bool IsLoadingRecentDownloads
    {
        get => _isLoadingRecentDownloads;
        set { if (SetProperty(ref _isLoadingRecentDownloads, value)) RaiseShelfState(); }
    }

    private bool _isLoadingLiked;
    private bool _isLoadingSurprise;

    // ── The large card: what plays or waits in the player, else the newest playlist ──

    public PlayerViewModel Player => _libraryViewModel.PlayerViewModel;

    /// <summary>The track the play button goes on with: the current one, or the next in a remembered queue.</summary>
    public PlaylistTrackViewModel? ContinueTrack => Player.CurrentTrack
        ?? Player.Queue.ElementAtOrDefault(Math.Max(0, Player.CurrentQueueIndex));
    public bool HasContinueTrack => ContinueTrack != null;
    public string ContinueLabel => Player.IsPlaying ? "NOW PLAYING" : "CONTINUE LISTENING";
    public string ContinueActionText => Player.IsPlaying ? "Pause" : "Play";

    public PlaylistCardViewModel? FeaturedPlaylist => HasContinueTrack ? null : RecentPlaylists.FirstOrDefault();
    public bool HasFeaturedPlaylist => FeaturedPlaylist != null;
    public bool HasHero => HasContinueTrack || HasFeaturedPlaylist;

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.CurrentTrack) or nameof(PlayerViewModel.CurrentQueueIndex)
            or nameof(PlayerViewModel.IsPlaying) or nameof(PlayerViewModel.IsQueueEmpty))
            Dispatcher.UIThread.Post(RefreshHero);
    }

    private void RefreshHero()
    {
        OnPropertyChanged(nameof(ContinueTrack));
        OnPropertyChanged(nameof(HasContinueTrack));
        OnPropertyChanged(nameof(ContinueLabel));
        OnPropertyChanged(nameof(ContinueActionText));
        OnPropertyChanged(nameof(FeaturedPlaylist));
        OnPropertyChanged(nameof(HasFeaturedPlaylist));
        OnPropertyChanged(nameof(HasHero));

        // The only playlist stays on the shelf too; an empty shelf beside it would look broken.
        var shelf = RecentPlaylists.Count > 1 ? RecentPlaylists.Where(p => p != FeaturedPlaylist).ToList() : RecentPlaylists.ToList();
        if (shelf.SequenceEqual(ShelfPlaylists)) return;
        ShelfPlaylists.Clear();
        foreach (var p in shelf) ShelfPlaylists.Add(p);
    }

    private void InitDiscover()
    {
        SelectDiscoverTabCommand = new RelayCommand<string>(tab =>
        {
            if (!string.IsNullOrEmpty(tab)) SelectedDiscoverTab = tab;
        });
        ViewPlaylistCommand = new RelayCommand<PlaylistCardViewModel>(ExecuteViewPlaylist);
        PlayPlaylistCommand = new RelayCommand<PlaylistCardViewModel>(c => { if (c != null) _libraryViewModel.PlayAlbumCommand.Execute(c.Model); });
        MixPlaylistCommand = new RelayCommand<PlaylistCardViewModel>(c => { if (c != null) _libraryViewModel.MixPlaylistCommand.Execute(c.Model); });
        PlayShelfCommand = new RelayCommand<DiscoverTrackCardViewModel>(PlayShelf);
        QueueShelfTrackCommand = new RelayCommand<DiscoverTrackCardViewModel>(QueueShelfTrack);
        NewSurpriseCommand = new AsyncRelayCommand(LoadSurprisePicksAsync);
        OpenNowPlayingCommand = new RelayCommand(() => _navigationService.NavigateTo("NowPlaying"));
        ShowLikedCommand = new RelayCommand(() =>
        {
            _libraryViewModel.ShowLikedTracks();
            _navigationService.NavigateTo("Library");
        });
        Player.PropertyChanged += OnPlayerChanged;
    }

    private void PlayShelf(DiscoverTrackCardViewModel? from)
    {
        var tracks = ShelfTracks.Select(c => c.Model).ToList();
        if (tracks.Count > 0) _eventBus.Publish(new PlayAlbumRequestEvent(tracks, StartTrackId: from?.Model.Id));
    }

    private void QueueShelfTrack(DiscoverTrackCardViewModel? card)
    {
        if (card == null) return;
        Player.AddToQueue(new PlaylistTrackViewModel(card.Model, _eventBus, null, _artworkCacheService));
        _notificationService.Show("Added to queue", card.Title);
    }

    private async Task LoadRecentPlaylistsAsync()
    {
        Dispatcher.UIThread.Post(() => IsLoadingRecent = true);
        try
        {
            var recent = await _dashboardService.GetRecentPlaylistsAsync(16);

            // Map to ViewModels on background thread
            var viewModels = recent.Select(p => new PlaylistCardViewModel(p, _artworkCacheService, _mosaicService)).ToList();

            Dispatcher.UIThread.Post(() =>
            {
                RecentPlaylists.Clear();
                foreach (var vm in viewModels) RecentPlaylists.Add(vm);
                RefreshHero();
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsLoadingRecent = false);
        }
    }

    private async Task LoadRecentDownloadsAsync()
    {
        Dispatcher.UIThread.Post(() => IsLoadingRecentDownloads = true);
        try
        {
            var downloads = await _dashboardService.GetRecentDownloadedTracksAsync(ShelfTrackCount * 3);
            // The same track in two playlists is one download to the listener.
            var cards = downloads.DistinctBy(t => string.IsNullOrEmpty(t.TrackUniqueHash) ? t.Id.ToString() : t.TrackUniqueHash)
                .Take(ShelfTrackCount).Select(t => new DiscoverTrackCardViewModel(t, _artworkCacheService, showCompleted: true)).ToList();
            Dispatcher.UIThread.Post(() => Fill(RecentDownloads, cards));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load recent downloads");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsLoadingRecentDownloads = false);
        }
    }

    private int _likedLoad;
    private int _surpriseLoad;

    private Task LoadLikedPicksAsync() => LoadPicksAsync(LikedPicks, DiscoverPicks.LikedAsync, v => _isLoadingLiked = v, () => Interlocked.Increment(ref _likedLoad), () => Volatile.Read(ref _likedLoad));
    private Task LoadSurprisePicksAsync() => LoadPicksAsync(SurprisePicks, DiscoverPicks.SurpriseAsync, v => _isLoadingSurprise = v, () => Interlocked.Increment(ref _surpriseLoad), () => Volatile.Read(ref _surpriseLoad));

    /// <summary>Called on the UI thread. The last call wins when two overlap.</summary>
    private async Task LoadPicksAsync(ObservableCollection<DiscoverTrackCardViewModel> target, Func<int, Task<List<string>>> pick,
        Action<bool> setLoading, Func<int> begin, Func<int> latest)
    {
        var mine = begin();
        setLoading(true);
        RaiseShelfState();
        List<DiscoverTrackCardViewModel>? cards = null;
        try
        {
            cards = await Task.Run(async () =>
            {
                var hashes = await pick(ShelfTrackCount);
                if (hashes.Count == 0) return new List<DiscoverTrackCardViewModel>();
                var byHash = (await _libraryService.GetOrderedPlaylistTracksAsync(Guid.Empty, downloadedOnly: true, hashFilter: hashes))
                    .DistinctBy(t => t.TrackUniqueHash).ToDictionary(t => t.TrackUniqueHash);
                return hashes.Where(byHash.ContainsKey).Select(h => new DiscoverTrackCardViewModel(byHash[h], _artworkCacheService)).ToList();
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load Home's track picks");
            _notificationService.Show("Couldn't load these tracks", ex.Message, NotificationType.Error);
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (mine != latest()) return;
            setLoading(false);
            if (cards != null) Fill(target, cards);
            else RaiseShelfState();
        });
    }

    private void Fill(ObservableCollection<DiscoverTrackCardViewModel> target, List<DiscoverTrackCardViewModel> cards)
    {
        // An unchanged list stays as it is, so a refresh doesn't make the covers flash.
        if (!target.Select(c => (c.Model.TrackUniqueHash, c.Detail)).SequenceEqual(cards.Select(c => (c.Model.TrackUniqueHash, c.Detail))))
        {
            target.Clear();
            foreach (var card in cards) target.Add(card);
        }
        RaiseShelfState();
    }

    private void ExecuteViewPlaylist(PlaylistCardViewModel? card)
    {
        if (card == null) return;
        _libraryViewModel.SelectedProject = card.Model;
        _navigationService.NavigateTo("Library");
    }
}

/// <summary>A track on Home's shelf.</summary>
public class DiscoverTrackCardViewModel
{
    public DiscoverTrackCardViewModel(PlaylistTrack track, ArtworkCacheService? artworkCacheService = null, bool showCompleted = false)
    {
        Model = track;
        Artwork = artworkCacheService != null ? new ArtworkProxy(artworkCacheService, track.AlbumArtUrl) : null;
        Detail = showCompleted ? CompletedDetail(track) : MusicDetail(track);
    }

    public PlaylistTrack Model { get; }

    /// <summary>Lazily loads the track's art from its (typically remote) URL on first access.</summary>
    public ArtworkProxy? Artwork { get; }
    public Avalonia.Media.IBrush FallbackArtBrush => ArtworkFallback.GetBrush($"{Artist} - {Title}");
    public string FallbackArtLetter => ArtworkFallback.GetLetter(Title);

    public string Title => string.IsNullOrWhiteSpace(Model.Title) ? "Unknown title" : Model.Title;
    public string Artist => string.IsNullOrWhiteSpace(Model.Artist) ? "Unknown artist" : Model.Artist;
    public string FullName => $"{Artist} - {Title}";
    public string PlayName => $"Play {Title}";
    public string QueueName => $"Add {Title} to the queue";

    /// <summary>What was downloaded and when, or the tempo, key and format.</summary>
    public string Detail { get; }

    private static string Format(PlaylistTrack t) => string.IsNullOrWhiteSpace(t.Format) ? "" : t.Format.TrimStart('.').ToUpperInvariant();

    private static string CompletedDetail(PlaylistTrack t) => Join(Format(t), t.CompletedAt?.ToLocalTime().ToString("d MMM, HH:mm", NumFormat.Culture));

    private static string MusicDetail(PlaylistTrack t) => Join(
        t.BPM > 0 ? NumFormat.Ui($"{t.BPM:0} BPM") : null,
        string.IsNullOrWhiteSpace(t.MusicalKey) ? null : KeyConverter.ToCamelot(t.MusicalKey),
        Format(t));

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
}

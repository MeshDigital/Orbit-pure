using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ReactiveUI;
using SLSKDONET.Models;
using SLSKDONET.Services;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace SLSKDONET.ViewModels;

/// <summary>
/// ViewModel wrapper for playlist cards on the Mission Control dashboard.
/// Provides UI-specific properties and formatting.
/// </summary>
public class PlaylistCardViewModel : ReactiveObject
{
    private readonly PlaylistJob _playlist;
    private readonly ArtworkCacheService? _artworkCacheService;
    private readonly PlaylistMosaicService? _mosaicService;

    public Guid Id => _playlist.Id;
    public string Name => _playlist.SourceTitle;
    public string PlayName => $"Play {Name}";
    public string? CoverImageUrl => _playlist.DisplayArtUrl;

    /// <summary>No cover anywhere: a coloured tile with the first letter, the same colour every time.</summary>
    public Avalonia.Media.IBrush FallbackArtBrush => Utils.ArtworkFallback.GetBrush(Name);
    public string FallbackArtLetter => Utils.ArtworkFallback.GetLetter(Name);

    public int TrackCount => _playlist.TotalTracks;

    private Bitmap? _coverBitmap;
    /// <summary>
    /// The cover bitmap to display for this card. Loaded asynchronously: the playlist's own
    /// cover URL if it has one, otherwise a 2x2 mosaic generated from up to four distinct
    /// track album-art images. Mirrors <see cref="LibraryPlaylistCardViewModel"/>'s loading logic.
    /// </summary>
    public Bitmap? CoverBitmap
    {
        get => _coverBitmap;
        private set => this.RaiseAndSetIfChanged(ref _coverBitmap, value);
    }

    /// <summary>How much of the playlist is on disk, 0–100.</summary>
    public double DownloadedPercent => TrackCount > 0 ? (double)_playlist.SuccessfulCount / TrackCount * 100 : 0;

    public bool IsIncomplete => _playlist.SuccessfulCount < TrackCount;

    public string TrackCountText => $"{TrackCount} track{(TrackCount != 1 ? "s" : "")}";

    /// <summary>"24 tracks" when everything is on disk, otherwise "16 of 24 tracks".</summary>
    public string DownloadedText => IsIncomplete
        ? $"{SLSKDONET.Utils.CountFormat.N(_playlist.SuccessfulCount)} of {SLSKDONET.Utils.CountFormat.N(TrackCount)} tracks"
        : TrackCountText;

    private bool _isHovered;
    public bool IsHovered
    {
        get => _isHovered;
        set => this.RaiseAndSetIfChanged(ref _isHovered, value);
    }

    public PlaylistCardViewModel(PlaylistJob playlist, ArtworkCacheService? artworkCacheService = null, PlaylistMosaicService? mosaicService = null)
    {
        _playlist = playlist ?? throw new ArgumentNullException(nameof(playlist));
        _artworkCacheService = artworkCacheService;
        _mosaicService = mosaicService;

        _ = LoadCoverBitmapAsync();
    }

    /// <summary>
    /// Asynchronously loads the cover bitmap.
    /// Priority: playlist's own cover URL → 2×2 mosaic from track art → nothing.
    /// </summary>
    private async Task LoadCoverBitmapAsync()
    {
        try
        {
            Bitmap? bmp = null;
            var coverUrl = _playlist.AlbumArtUrl;

            if (!string.IsNullOrWhiteSpace(coverUrl) && _artworkCacheService != null)
            {
                bmp = await _artworkCacheService.GetBitmapAsync(coverUrl);
            }
            else if (_mosaicService != null && _playlist.PlaylistTracks?.Count > 0)
            {
                var trackArtUrls = _playlist.PlaylistTracks
                    .Select(t => t.AlbumArtUrl)
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .Distinct()
                    .Take(4);

                bmp = await _mosaicService.GenerateMosaicAsync(trackArtUrls);
            }

            if (bmp != null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => CoverBitmap = bmp);
            }
        }
        catch (Exception ex)
        {
            if (System.Threading.Interlocked.Exchange(ref _loggedCoverLoadFailure, 1) == 0)
                Serilog.Log.Debug(ex, "Cover bitmap load failed for playlist {PlaylistId}; showing placeholder", _playlist.Id);
        }
    }
    private static int _loggedCoverLoadFailure;

    // Explicit access to the underlying model if needed for commands
    public PlaylistJob Model => _playlist;
}

using System;
using System.Collections.Generic;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Models;

// Player Events
public record TrackPlaybackStartedEvent(string FilePath, string Artist, string Title);
public record TrackPlaybackPausedEvent();
public record TrackPlaybackResumedEvent();
public record TrackPlaybackStoppedEvent();
public record PlaybackProgressEvent(TimeSpan Position, TimeSpan Duration);

// Navigation & Global UI Events
public record NavigationEvent(PageType PageType);
public record TrackSelectionChangedEvent(PlaylistTrack? Track); // Phase 12.6: Inspector Sync
public record PlayTrackRequestEvent(PlaylistTrackViewModel Track);
/// <param name="MixModeEnabled">True when the playlist's own "+ Mix" toggle was on at the moment
/// Play was pressed — tells PlayerViewModel to surface the inline Mix editor for the first hop
/// immediately, instead of requiring a separate click to discover the transition settings.</param>
/// <param name="StartTrackId">PlaylistTrack.Id to start playing from (the selected track, or the
/// one right-clicked with Mix on). The whole list is still queued, so earlier tracks stay reachable
/// with Previous and the mix continues from this track onward. Null = start at the first track.</param>
public record PlayAlbumRequestEvent(IEnumerable<PlaylistTrack> Tracks, bool MixModeEnabled = false, Guid? StartTrackId = null);
public record RequestTheaterModeEvent();

public record AddToProjectRequestEvent(IEnumerable<PlaylistTrack> Tracks, Action? OnSaved = null); // Phase 12.7: Context Menu Actions
public record RevealFileRequestEvent(string FilePath);
public record LabsEnabledChangedEvent(bool Enabled);

/// <summary>Settings → Appearance → Glass was switched.</summary>
public record GlassEnabledChangedEvent(bool Enabled);

/// <summary>Settings → Appearance → Theme was changed.</summary>
public record ThemeChangedEvent(Configuration.AppThemeChoice Theme);

/// <summary>Settings → Appearance → Reduce motion was switched.</summary>
public record ReduceMotionChangedEvent(bool Reduce);

/// <summary>Settings → Appearance → New player deck, or its mix view, was switched.</summary>
public record PlayerDeckChangedEvent(bool Enabled, bool Lanes);

/// <summary>Swap the main window for the mini player, or back.</summary>
public record ToggleMiniPlayerEvent();

/// <summary>Published after navigating to the Search page via Ctrl+F/"Focus Search" so
/// SearchPage's code-behind can actually put keyboard focus in the search box — navigation alone
/// only makes the page visible, it doesn't focus anything inside it.</summary>
public record FocusSearchBoxRequestedEvent();

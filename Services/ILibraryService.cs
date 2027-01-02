using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using SLSKDONET.Data.Entities;
using SLSKDONET.Data;
using SLSKDONET.Models;

namespace SLSKDONET.Services;

/// <summary>
/// Interface for library persistence and management.
/// Manages three distinct indexes: LibraryEntry (main), PlaylistJob (header), PlaylistTrack (relational).
/// </summary>
public interface ILibraryService
{
    // Events now published via IEventBus (ProjectDeletedEvent, ProjectUpdatedEvent)

    /// <summary>
    /// Fired when a new playlist job is created/added.
    /// </summary>



    // ===== INDEX 1: LibraryEntry (Main Global Index) =====
    
    /// <summary>
    /// Retrieves a library entry by its UniqueHash (asynchronous).
    /// </summary>
    Task<LibraryEntry?> FindLibraryEntryAsync(string uniqueHash);
    Task<LibraryEntryEntity?> GetTrackEntityByHashAsync(string uniqueHash);

    /// <summary>
    /// Loads all library entries (main global index).
    /// </summary>
    Task<List<LibraryEntry>> LoadAllLibraryEntriesAsync();

    /// <summary>
    /// Loads a specific set of library entries by their UniqueHash.
    /// Used for Smart Crates and bulk retrievals.
    /// </summary>
    Task<List<LibraryEntry>> GetLibraryEntriesByHashesAsync(List<string> hashes);
    
    /// <summary>
    /// Searches library entries and returns enrichment status.
    /// </summary>
    Task<List<LibraryEntry>> SearchLibraryEntriesWithStatusAsync(string query, int limit = 50);

    /// <summary>
    /// Atomically saves (inserts or updates) a library entry based on its UniqueHash.
    /// This replaces separate Add and Update methods to prevent race conditions.
    /// </summary>
    Task SaveOrUpdateLibraryEntryAsync(LibraryEntry entry);
    
    /// <summary>
    /// Scans all completed PlaylistTracks and populates the global LibraryEntry index if missing.
    /// Called on startup to fix "All Tracks" empty view for existing downloads.
    /// </summary>
    Task SyncLibraryEntriesFromTracksAsync();

    /// <summary>
    /// Standardized entry point for adding a successful download to the global library index.
    /// </summary>
    Task AddTrackToLibraryIndexAsync(PlaylistTrack track, string finalPath);

    /// <summary>
    /// Removes a track from the global library index.
    /// Does NOT delete the physical file (handled by caller).
    /// </summary>
    Task RemoveTrackFromLibraryAsync(string trackHash);

    /// <summary>
    /// Deletes the PlaylistTrack row(s) for this hash out of every playlist that contains it.
    /// For a genuine permanent delete — contrast with marking a track TrackStatus.Missing, which
    /// means "not yet downloaded, queue it for search": using that status for a deliberate delete
    /// made the track both stay visible in every playlist (a Missing row is still a real row) and
    /// get auto re-acquired by GhostAcquisitionOrchestrator's Missing/Failed/OnHold sweep — the
    /// app searching Soulseek for a file the user just told it to get rid of.
    /// </summary>
    Task RemoveTrackFromAllPlaylistsAsync(string trackHash);

    /// <summary>
    /// Deletes a library entry by its ID (for orphaned entries).
    /// </summary>
    Task DeleteLibraryEntryAsync(Guid id);

    // ===== INDEX 2: PlaylistJob (Playlist Headers) =====

    /// <summary>
    /// Loads all playlist jobs (playlist history).
    /// Used to populate the Playlist List view in the UI.
    /// </summary>
    /// <summary>
    /// Loads all playlist jobs (playlist history).
    /// Used to populate the Playlist List view in the UI.
    /// </summary>
    Task<List<PlaylistJob>> LoadAllPlaylistJobsAsync();

    /// <summary>The lines between playlists in the sidebar (<see cref="PlaylistJob.DividerSourceType"/>), in their order.</summary>
    Task<List<PlaylistJob>> LoadPlaylistDividersAsync();

    /// <summary>Adds a line between playlists, or changes its name, folder and place.</summary>
    Task SavePlaylistDividerAsync(PlaylistJob divider);

    Task DeletePlaylistDividerAsync(Guid dividerId);

    /// <summary>
    /// Loads historical (completed/cancelled) jobs for history view.
    /// </summary>
        Task<List<PlaylistJob>> GetHistoricalJobsAsync();
        
        // Activity Logging
        Task LogPlaylistActivityAsync(Guid playlistId, string action, string details);
        Task<bool> UndoLastActivityAsync(Guid playlistId, string action);

    /// <summary>
    /// Loads a specific playlist job by ID (asynchronous).
    /// Includes related PlaylistTrack entries.
    /// </summary>
    Task<PlaylistJob?> FindPlaylistJobAsync(Guid playlistId);

    /// <summary>
    /// Finds a playlist job by its SourceType (e.g., "Spotify Liked").
    /// Used to detect if a sync job already exists.
    /// </summary>
    Task<PlaylistJob?> FindPlaylistJobBySourceTypeAsync(string sourceType);
    
    /// <summary>
    /// Finds a playlist job by its Source URL (ignoring query parameters if implemented).
    /// Used for robust duplicate detection.
    /// </summary>
    Task<PlaylistJob?> FindPlaylistJobBySourceUrlAsync(string sourceUrl);

    /// <summary>
    /// Saves a new or existing playlist job.
    /// Called when importing a new source.
    /// </summary>
    Task SavePlaylistJobAsync(PlaylistJob job);

    /// <summary>
    /// Atomically saves a new playlist job AND its tracks.
    /// Updates the reactive Playlists collection immediately.
    /// </summary>
    Task SavePlaylistJobWithTracksAsync(PlaylistJob job);

    /// <summary>
    /// Deletes a playlist job and its related PlaylistTrack entries.
    /// </summary>
    Task DeletePlaylistJobAsync(Guid playlistId);
    Task<List<PlaylistJob>> LoadDeletedPlaylistJobsAsync();
    Task RestorePlaylistJobAsync(Guid jobId);
    
    // Phase 15
    Task<List<StyleDefinitionEntity>> GetStyleDefinitionsAsync();
    Task DeletePlaylistTracksAsync(Guid jobId);
    Task DeletePlaylistTrackAsync(Guid playlistTrackId);

    // Phase 16.2: Vibe Match
    Task<List<AudioFeaturesEntity>> GetAllAudioFeaturesAsync();

    /// <summary>
    /// Creates a new empty user playlist.
    /// </summary>
    Task<PlaylistJob> CreateEmptyPlaylistAsync(string title);

    /// <summary>
    /// Updates sort order of tracks in a playlist.
    /// </summary>
    Task SaveTrackOrderAsync(Guid playlistId, IEnumerable<PlaylistTrack> tracks);

    // ===== Playlist Folders =====

    /// <summary>
    /// Loads all playlist folders, used to build the nested folder tree in the sidebar.
    /// </summary>
    Task<List<PlaylistFolder>> LoadAllPlaylistFoldersAsync();

    /// <summary>
    /// Creates a new playlist folder, optionally nested under an existing parent folder.
    /// </summary>
    Task<PlaylistFolder> CreatePlaylistFolderAsync(string name, Guid? parentFolderId);

    /// <summary>
    /// Renames an existing playlist folder.
    /// </summary>
    Task RenamePlaylistFolderAsync(Guid folderId, string newName);

    /// <summary>
    /// Moves a folder under a new parent (or to root if null). Returns false if the move
    /// would create a cycle (e.g. moving a folder into one of its own descendants).
    /// </summary>
    Task<bool> MovePlaylistFolderAsync(Guid folderId, Guid? newParentFolderId);

    /// <summary>
    /// Deletes a folder. Playlists and subfolders inside it move up to its parent (or root)
    /// rather than being deleted.
    /// </summary>
    Task DeletePlaylistFolderAsync(Guid folderId);

    /// <summary>
    /// Moves a playlist into a folder (or back to root level if null).
    /// </summary>
    Task MovePlaylistToFolderAsync(Guid playlistId, Guid? folderId);

    // ===== INDEX 3: PlaylistTrack (Relational Index) =====

    /// <summary>
    /// Loads all tracks for a specific playlist job.
    /// Used for the Playlist Track Detail view.
    /// </summary>
    Task<List<PlaylistTrack>> LoadPlaylistTracksAsync(Guid playlistId);

    /// <summary>
    /// Lean whole-library rows (or only liked tracks) for the Playlist Intelligence overview of
    /// "All Tracks" / "Liked Songs", which have no PlaylistTracks rows of their own.
    /// </summary>
    Task<List<PlaylistTrack>> LoadLibraryOverviewTracksAsync(bool likedOnly = false) =>
        Task.FromResult(new List<PlaylistTrack>());

    /// <summary>Field → source ("artwork" → "deezer") recorded by library enrichment for a track.</summary>
    Task<Dictionary<string, string>> GetMetadataProvenanceAsync(string trackHash) =>
        Task.FromResult(new Dictionary<string, string>());

    /// <summary>The track's library genre and who wrote it, for metadata-first genre resolution (GA8 #253).</summary>
    Task<Engine.Analysis.GenreFusion.TrackGenreContext?> GetTrackGenreContextAsync(string trackHash) =>
        Task.FromResult<Engine.Analysis.GenreFusion.TrackGenreContext?>(null);

    /// <summary>
    /// Loads ALL tracks from all active playlists.
    /// Used for "All Tracks" view.
    /// </summary>
    Task<List<PlaylistTrack>> GetAllPlaylistTracksAsync();
    
    /// <summary>
    /// Gets the count of tracks in a playlist, optionally filtered.
    /// </summary>
    Task<int> GetTrackCountAsync(Guid playlistId, string? filter = null, bool? downloadedOnly = null, IEnumerable<string>? hashFilter = null, string? camelotKeyFilter = null, string? qualityTier = null);

    /// <summary>
    /// Loads a page of tracks for a specific playlist.
    /// </summary>
    Task<List<PlaylistTrack>> GetPagedPlaylistTracksAsync(Guid playlistId, int skip, int take, string? filter = null, bool? downloadedOnly = null, IEnumerable<string>? hashFilter = null, string? camelotKeyFilter = null, TrackSortColumn sortColumn = TrackSortColumn.Default, bool sortDescending = false, string? qualityTier = null);

    /// <summary>
    /// Loads the full unpaged, ordered track list matching the exact grid query (filters + sort) for
    /// a playlist or All Tracks (<see cref="Guid.Empty"/>) (Epic #561 / #565 GV4, #566 GV5).
    /// </summary>
    Task<List<PlaylistTrack>> GetOrderedPlaylistTracksAsync(Guid playlistId, string? filter = null, bool? downloadedOnly = null, IEnumerable<string>? hashFilter = null, string? camelotKeyFilter = null, TrackSortColumn sortColumn = TrackSortColumn.Default, bool sortDescending = false, string? qualityTier = null);

    /// <summary>
    /// The error of the most recent <see cref="GetTrackCountAsync"/> /
    /// <see cref="GetPagedPlaylistTracksAsync"/> call, or null when it succeeded. Those two return
    /// 0 / an empty page on failure (many callers rely on that), so the track grid reads this to
    /// tell "the query failed" apart from "nothing here" instead of showing endless loading rows.
    /// </summary>
    string? LastTrackQueryError { get; }

    /// <summary>
    /// Loads a specific track from a playlist by its unique hash.
    /// Used for efficient metadata updates without reloading the entire playlist.
    /// </summary>
    Task<PlaylistTrack?> GetPlaylistTrackByHashAsync(Guid playlistId, string trackHash);

    /// <summary>Ids of the playlists that contain <paramref name="trackHash"/> (Cue Forge's browser
    /// opens on one of them). Default: none, for test doubles.</summary>
    Task<IReadOnlyList<Guid>> GetPlaylistIdsContainingTrackAsync(string trackHash) =>
        Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());

    /// <summary>
    /// Saves a single playlist track entry.
    /// Called during import to create the relational index.
    /// </summary>
    Task SavePlaylistTrackAsync(PlaylistTrack track);

    /// <summary>
    /// Updates a playlist track (e.g., status or resolved path).
    /// Called when a download completes.
    /// </summary>
    Task UpdatePlaylistTrackAsync(PlaylistTrack track);

    /// <summary>
    /// Bulk save multiple playlist tracks.
    /// Called after initial import to create all relational entries at once.
    /// </summary>
    Task SavePlaylistTracksAsync(List<PlaylistTrack> tracks);

    // ===== Legacy / Compatibility =====

    /// <summary>
    /// Async version of LoadDownloadedTracks.
    /// </summary>
    Task<List<LibraryEntry>> LoadDownloadedTracksAsync();

    /// <summary>
    /// Adds a track to the library with optional source playlist reference (legacy).
    /// </summary>
    Task AddTrackAsync(Track track, string actualFilePath, Guid sourcePlaylistId);

    // Phase 1: Heavy Data Lazy Loading
    Task<TrackTechnicalEntity?> GetTechnicalDetailsAsync(Guid playlistTrackId);
    Task SaveTechnicalDetailsAsync(TrackTechnicalEntity details);

    // Phase 11.5: Verification
    Task MarkTrackAsVerifiedAsync(string trackHash);
    
    // Phase 16.2: Vibe Match
    Task<AudioFeaturesEntity?> GetAudioFeaturesByHashAsync(string uniqueHash);


    Task<List<LibraryEntry>> GetTracksAddedSinceAsync(DateTime since);

    /// <summary>
    /// Adds existing tracks to a project by creating new relational entries.
    /// </summary>
    Task AddTracksToProjectAsync(System.Collections.Generic.IEnumerable<PlaylistTrack> tracks, Guid targetProjectId);

    /// <summary>
    /// Removes tracks from a single playlist only — deletes the playlist-track relational
    /// row(s) but leaves the underlying LibraryEntry (and the file on disk) untouched, so the
    /// track stays visible in All Tracks and any other playlist it belongs to.
    /// </summary>
    Task RemoveTracksFromPlaylistAsync(Guid playlistId, System.Collections.Generic.List<Guid> playlistTrackIds);

    /// <summary>
    /// Updates the cue points for all instances of a track (Library and Playlist entries).
    /// </summary>
    Task UpdateTrackCuePointsAsync(string trackHash, string cuePointsJson);

    /// <summary>
    /// Updates the resolved file path for all instances of a track (Library and every Playlist
    /// entry sharing the same hash), keeping them in sync after a rename/move/repoint.
    /// </summary>
    Task UpdateTrackFilePathAsync(string trackHash, string newFilePath);

    /// <summary>
    /// Phase 2: Updates the surgical structural features for a track.
    /// </summary>
    Task UpdateAudioFeaturesAsync(AudioFeaturesEntity entity);

    /// <summary>
    /// Global "Like" update: synchronizes status across Library and all Projects.
    /// </summary>
    Task UpdateLikeStatusAsync(string trackHash, bool isLiked);
    Task UpdateRatingAsync(string trackHash, int rating);
    Task UpdateColorTagAsync(string trackHash, string? colorTag);

    /// <summary>Energy set by hand (1-10, null clears it) for a track across Library, Tracks and PlaylistTracks.</summary>
    Task UpdateManualEnergyAsync(string trackHash, int? energy);

    /// <summary>Writes a corrected BPM (and ManualBPM) for a track across Library, Tracks and PlaylistTracks.</summary>
    Task UpdateBpmAsync(string trackHash, double bpm);

    /// <summary>
    /// Searches tracks across all playlists.
    /// </summary>
    Task<List<PlaylistTrack>> SearchAllPlaylists(string query, int limit = 50);

    /// <summary>
    /// Phase 2: Synergy - Finds if a track exists in other projects.
    /// </summary>
    Task<List<PlaylistTrack>> FindTrackInOtherProjectsAsync(string artist, string title, Guid currentProjectId);

    /// <summary>
    /// Phase 2: Structural - Loads all detected phrases for a track.
    /// </summary>
    Task<List<TrackPhraseEntity>> GetPhrasesByHashAsync(string trackHash);

    /// <summary>Replaces one source's phrase rows (the user's edits: "User"); an empty list removes them (#225).</summary>
    Task ReplacePhrasesForSourceAsync(string trackHash, string source, IReadOnlyList<TrackPhraseEntity> rows);

    /// <summary>Replaces every phrase row of a track exactly (undo/redo of phrase edits, #225).</summary>
    Task ReplaceAllPhrasesAsync(string trackHash, IReadOnlyList<TrackPhraseEntity> rows);

    /// <summary>
    /// Phase 2: Structural - Persists detected structural segments.
    /// </summary>
    Task SavePhrasesAsync(List<TrackPhraseEntity> phrases);

    /// <summary>
    /// Walks every PlaylistTrack row marked as Downloaded and checks whether the file still exists on disk.
    /// Missing files are reset to TrackStatus.Missing so the auto-download queue can re-acquire them.
    /// Returns (reset count, total checked).
    /// </summary>
    Task<(int Reset, int Checked, int Relinked)> ReconcileLibraryAsync();
}

/// <summary>
/// Optional fast path for screens that only need playlist headers. The full job loader also
/// materializes every track in every playlist, which is unnecessary for recent-import cards.
/// </summary>
public interface IPlaylistHeaderReader
{
    Task<List<PlaylistJob>> LoadPlaylistHeadersAsync();
}

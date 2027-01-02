using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SLSKDONET.Models;
using SLSKDONET.Models.Musical;
using SLSKDONET.Data.Entities;
using SLSKDONET.Database.Enums;

namespace SLSKDONET.Data;

/// <summary>
/// Status of the audio analysis process for a track.
/// </summary>
public enum AnalysisStatus
{
    None = 0,
    Pending = 1,
    Processing = 2,
    Completed = 3,
    Failed = 4,
    Skipped = 5
}

/// <summary>
/// Database entity for a track in the persisted queue.
/// </summary>
public class TrackEntity
{
    [Key]
    public string GlobalId { get; set; } = string.Empty; // TrackUniqueHash

    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string State { get; set; } = "Pending";
    public TrackAvailabilityState AvailabilityState { get; set; } = TrackAvailabilityState.Ghost;
    public string? SpotifyPlaylistId { get; set; }
    public string? SpotifyUri { get; set; }
    public string Filename { get; set; } = string.Empty;
    public string SoulseekUsername { get; set; } = string.Empty;
    public long Size { get; set; }
    public int Bitrate { get; set; } // Added for UpgradeScout
    
    // State Tracking Properties for Curation Workstation
    public bool IsLocalFile { get; set; }
    public string? LocalFilePath { get; set; }
    public SLSKDONET.Database.Enums.DownloadState Status { get; set; } = SLSKDONET.Database.Enums.DownloadState.Pending;
    
    // Metadata Analysis Payload Block
    public string? SpectralForensicsData { get; set; } 
    public string? CommentsPayload { get; set; } // Holds Energy, Mood, Confidence

    // Metadata for re-hydration
    public DateTime AddedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? ErrorMessage { get; set; }
    public string? CoverArtUrl { get; set; } // Added for Album Art

    // Spotify Metadata (Phase 0: Metadata Gravity Well)
    public string? SpotifyTrackId { get; set; }
    public string? ISRC { get; set; }
    public string? MusicBrainzId { get; set; }
    public string? SpotifyAlbumId { get; set; }
    public string? SpotifyArtistId { get; set; }
    public string? AlbumArtUrl { get; set; }
    public string? ArtistImageUrl { get; set; }
    public string? Genres { get; set; }
    public int? Popularity { get; set; }
    public int? CanonicalDuration { get; set; }
    public DateTime? ReleaseDate { get; set; }
    public string? Label { get; set; }
    public string? Comments { get; set; }

    /// <summary>Track-level colour tag (hex, e.g. "#FF0000"), independent of any cue colours.</summary>
    public string? ColorTag { get; set; }

    // Phase 0.1: Musical Intelligence & Antigravity
    public string? MusicalKey { get; set; } // e.g. "8A"
    public double? BPM { get; set; } // e.g. 128.0
    public double? Energy { get; set; } // 0.0 - 1.0 (Spotify)
    public double? Valence { get; set; } // 0.0 - 1.0 (Spotify)
    public double? Danceability { get; set; } // 0.0 - 1.0 (Spotify)
    public string? CuePointsJson { get; set; } // Rekordbox/DJ cue points blob
    public string? AudioFingerprint { get; set; } // Chromaprint/SoundFingerprinting hash
    public int? BitrateScore { get; set; } // Quality score for replacement
    public double? AnalysisOffset { get; set; } // Silence offset for time alignment
    
    // Phase 3A: Dual-Truth Metadata
    public double? SpotifyBPM { get; set; }
    public string? SpotifyKey { get; set; }
    public double? ManualBPM { get; set; }
    public string? ManualKey { get; set; }
    /// <summary>BPM read from the file's own embedded tag (TagLib BeatsPerMinute) at import —
    /// trusted over Essentia analysis for genres (breakbeat/DNB) where the DSP beat tracker has a
    /// known quantization bias. See SyncDenormalizedFeaturesAsync's ManualBPM/TagBPM guard.</summary>
    public double? TagBPM { get; set; }

    // Phase 8: Sonic Integrity & Spectral Analysis
    public IntegrityLevel Integrity { get; set; } = IntegrityLevel.None; // Phase 3B: Dual-Truth Verification
    public string? SpectralHash { get; set; } // Headless frequency histogram hash
    public double? QualityConfidence { get; set; } // 0.0 - 1.0 confidence score
    public int? FrequencyCutoff { get; set; } // Detected frequency limit in Hz
    public bool? IsTrustworthy { get; set; } // False if flagged as upscaled/fake
    public string? QualityDetails { get; set; } // Analysis details
    
    // New Flag
    public bool IsEnriched { get; set; } = false;
    
    // Phase 5: Self-Healing Library - Upgrade Tracking
    public DateTime? LastUpgradeScanAt { get; set; }
    public DateTime? LastUpgradeAt { get; set; }
    public DateTime? NextRetryTime { get; set; } // Phase 5: Ghost File Deferral
    public string? UpgradeSource { get; set; } // "Auto" or "Manual"
    public string? PreviousBitrate { get; set; } // e.g., "128kbps MP3" before upgrade

    // Phase 3C: Advanced Queue Orchestration
    public int Priority { get; set; } = 1;
    public Guid? SourcePlaylistId { get; set; }
    public string? SourcePlaylistName { get; set; }

    // Phase 13: Per-Track Filter Overrides
    public string? PreferredFormats { get; set; }
    public int? MinBitrateOverride { get; set; }

    // Phase 12.7: Style Classification
    public string? MoodTag { get; set; }
    public string? DetectedSubGenre { get; set; } // Phase 12.7
    public float? SubGenreConfidence { get; set; } // Phase 12.7
    public string? PrimaryGenre { get; set; } // Phase 10
    public double? InstrumentalProbability { get; set; } // Phase 18.2

    // Phase 5: Ultimate Track View
    public double? DropTimestamp { get; set; }
    public int? ManualEnergy { get; set; }
    public string? SourceProvenance { get; set; }
    public string? StalledReason { get; set; } // [NEW] Overhaul Phase

    // Phase 5: Ultimate Track View
    public int Rating { get; set; } = 0;
    public bool IsLiked { get; set; } = false;
    public int PlayCount { get; set; } = 0;
    public DateTime? LastPlayedAt { get; set; }

    // Phase 21: Failure Escalation
    public int SearchRetryCount { get; set; } = 0;
    public int NotFoundRestartCount { get; set; } = 0;

    public int SortOrder { get; set; }
    
    // Navigation Property for Lazy Loading
    public TrackTechnicalEntity? TechnicalDetails { get; set; }

    public double? Arousal { get; set; }
    public bool IsDjTool { get; set; }

    // Spectral Forensics — extended data from AudioIntegrityService
    public int? SpectralSampleRateHz { get; set; }   // Confirmed sample rate from decoded audio
    public int? SpectralBitDepth { get; set; }        // Bit depth from file metadata
    public double? SpectralRolloffSteepness { get; set; } // dB/kHz at the cutoff — steep = lossy
    public double? SpectralMidBandEnergy { get; set; }   // Average energy 1–15 kHz in dBFS
    public double? SpectralHighBandEnergy { get; set; }  // Average energy 15–20 kHz in dBFS
    public double? SpectralRmsDbfs { get; set; }      // Overall RMS level (perceived loudness)
    public double? SpectralCrestFactorDb { get; set; } // Peak-to-RMS ratio (dynamic range indicator)
    public double? SpectralNoiseFloorDbfs { get; set; } // Estimated noise floor from quietest segment
    
    // Phase 17: Technical Audio Analysis
    public double? Loudness { get; set; }
    public double? TruePeak { get; set; }
    public double? DynamicRange { get; set; }
    
    public bool IsUserPaused { get; set; } = false; // Phase 13 Hardening
    public bool IsClearedFromDownloadCenter { get; set; } = false; // Soft Clear
    public bool IsPrepared { get; set; } = false; // Phase 10
    
    public AnalysisStatus AnalysisStatus { get; set; } = AnalysisStatus.None;
    
    // Phase 21: Smart Enrichment Retry System
    public int EnrichmentAttempts { get; set; } = 0;
    public string? LastEnrichmentAttempt { get; set; }

    // Configured in AppDbContext via Fluent API
    public virtual AudioFeaturesEntity? AudioFeatures { get; set; }

    // Phase 3.5: Vocal Intelligence
    public VocalType VocalType { get; set; } = VocalType.Instrumental;
    public double? VocalIntensity { get; set; }
    public double? VocalStartSeconds { get; set; }
    public double? VocalEndSeconds { get; set; }

    public PlaylistJobEntity? Job { get; set; }
}

/// <summary>
/// Database entity for a playlist/import job header.
/// </summary>
public class PlaylistJobEntity
{
    [Key]
    public Guid Id { get; set; }

    public string SourceTitle { get; set; } = string.Empty;
    public string SourceType { get; set; } = string.Empty; // "Spotify", "CSV", etc.
    public string DestinationFolder { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    
    // Counts for quick access
    public int TotalTracks { get; set; }
    public int SuccessfulCount { get; set; }
    public int FailedCount { get; set; }
    public int MissingCount { get; set; }

    // Phase 20: Smart Playlists 2.0
    public bool IsSmartPlaylist { get; set; } = false;
    public string? SmartCriteriaJson { get; set; }

    public bool IsDeleted { get; set; } = false;
    public DateTime? DeletedAt { get; set; }

    // Download Recovery & Hydration
    public bool IsUserPaused { get; set; } = false;         // User manually paused (don't auto-resume)
    public DateTime? DateStarted { get; set; }              // When first track started downloading
    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;  // Last orchestrator touch

    /// <summary>
    /// URL for the playlist/album cover art.
    /// </summary>
    public string? AlbumArtUrl { get; set; }

    public string? SourceUrl { get; set; }

    // Playlist-level scheduling priority (maps to PlaylistPriority enum; 2 = Normal default)
    public int JobPriority { get; set; } = 2;
    // Focus Mode: temporarily overrides priority to Critical (0) without changing base JobPriority
    public bool IsFocused { get; set; } = false;
    // Manual drag-drop sort order; tiebreaker within the same JobPriority tier (lower = higher)
    public int ManualSortOrder { get; set; } = 0;

    // Playlist Folders: which folder this playlist lives in (null = root level)
    public Guid? FolderId { get; set; }

    [InverseProperty(nameof(PlaylistTrackEntity.Job))]
    public ICollection<PlaylistTrackEntity> Tracks { get; set; } = new List<PlaylistTrackEntity>();
}

/// <summary>
/// Database entity for a playlist folder, used to organize playlists into a nested tree.
/// </summary>
public class PlaylistFolderEntity
{
    [Key]
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    // Self-referencing parent for nested folders (null = root level)
    public Guid? ParentFolderId { get; set; }

    // Manual drag-drop sort order among siblings (lower = higher)
    public int SortOrder { get; set; } = 0;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Database entity for a track within a playlist.
/// </summary>
public class PlaylistTrackEntity
{
    [Key]
    public Guid Id { get; set; }

    [ForeignKey(nameof(Job))]
    public Guid PlaylistId { get; set; }
    
    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string TrackUniqueHash { get; set; } = string.Empty;
    public TrackStatus Status { get; set; } = TrackStatus.Missing;
    public string? ResolvedFilePath { get; set; }
    public TrackAvailabilityState AvailabilityState { get; set; } = TrackAvailabilityState.Ghost;
    public string? SpotifyPlaylistId { get; set; }
    public string? SpotifyUri { get; set; }
    public int TrackNumber { get; set; }
    public int Bitrate { get; set; } = 0;
    public string? Format { get; set; }

    // User engagement
    public int Rating { get; set; } = 0;
    public bool IsLiked { get; set; } = false;
    public int PlayCount { get; set; } = 0;
    public DateTime? LastPlayedAt { get; set; }

    public DateTime AddedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int SortOrder { get; set; }
    
    // Spotify Metadata
    public string? SpotifyTrackId { get; set; }
    public string? ISRC { get; set; }
    public string? MusicBrainzId { get; set; }
    public string? SpotifyAlbumId { get; set; }
    public string? SpotifyArtistId { get; set; }
    public string? AlbumArtUrl { get; set; }
    
    // Navigation Property for Lazy Loading
    public TrackTechnicalEntity? TechnicalDetails { get; set; }

    /// <summary>
    /// Number of rows in the real per-cue-point <c>CuePoints</c> table for this track's hash.
    /// Not a DB column — populated by a batched follow-up query in <c>TrackRepository</c>, since
    /// <c>CuePoints</c> links by <see cref="TrackUniqueHash"/> rather than a proper FK relationship.
    /// The legacy <see cref="TechnicalDetails"/>/<c>CuePointsJson</c> blob is no longer written by
    /// the current cue-generation pipeline, so eligibility checks must use this instead.
    /// </summary>
    [NotMapped]
    public int CuePointCount { get; set; }

    public string? ArtistImageUrl { get; set; }
    public string? Genres { get; set; }
    public int? Popularity { get; set; }
    public int? CanonicalDuration { get; set; }
    public int? ActualDurationSeconds { get; set; }
    public DateTime? ReleaseDate { get; set; }
    public string? Label { get; set; }
    public string? Comments { get; set; }

    /// <summary>
    /// Track-level colour tag (hex, e.g. "#FF0000"), independent of any cue colours.
    /// Written to the Rekordbox XML export's TRACK Colour attribute when set.
    /// </summary>
    public string? ColorTag { get; set; }

    // Musical Intelligence
    public string? MusicalKey { get; set; }
    public double? BPM { get; set; }
    public string? CuePointsJson { get; set; }
    public string? AudioFingerprint { get; set; }
    public int? BitrateScore { get; set; }
    public double? AnalysisOffset { get; set; }
    public double? Energy { get; set; }
    public double? Danceability { get; set; }
    public double? Valence { get; set; }
    public double? Arousal { get; set; }
    public bool IsDjTool { get; set; }
    
    // Dual-Truth Metadata
    public double? SpotifyBPM { get; set; }
    public string? SpotifyKey { get; set; }
    public double? ManualBPM { get; set; }
    public string? ManualKey { get; set; }
    /// <summary>BPM read from the file's own embedded tag (TagLib BeatsPerMinute) at import —
    /// trusted over Essentia analysis for genres (breakbeat/DNB) where the DSP beat tracker has a
    /// known quantization bias. See SyncDenormalizedFeaturesAsync's ManualBPM/TagBPM guard.</summary>
    public double? TagBPM { get; set; }

    // Sonic Integrity
    public string? SpectralHash { get; set; }
    public double? QualityConfidence { get; set; }
    public int? FrequencyCutoff { get; set; }
    public bool? IsTrustworthy { get; set; }
    public IntegrityLevel Integrity { get; set; } = IntegrityLevel.None; // NEW
    public string? QualityDetails { get; set; }

    // Spectral Forensics — extended data from AudioIntegrityService
    public int? SpectralSampleRateHz { get; set; }   // Confirmed sample rate from decoded audio
    public int? SpectralBitDepth { get; set; }        // Bit depth from file metadata
    public double? SpectralRolloffSteepness { get; set; } // dB/kHz at the cutoff — steep = lossy
    public double? SpectralMidBandEnergy { get; set; }   // Average energy 1–15 kHz in dBFS
    public double? SpectralHighBandEnergy { get; set; }  // Average energy 15–20 kHz in dBFS
    public double? SpectralRmsDbfs { get; set; }      // Overall RMS level (perceived loudness)
    public double? SpectralCrestFactorDb { get; set; } // Peak-to-RMS ratio (dynamic range indicator)
    public double? SpectralNoiseFloorDbfs { get; set; } // Estimated noise floor from quietest segment
    
    // Phase 17: Technical Audio Analysis
    public double? Loudness { get; set; }
    public double? TruePeak { get; set; }
    public double? DynamicRange { get; set; }
    
    // Queue Orchestration
    public int Priority { get; set; } = 1;
    public Guid? SourcePlaylistId { get; set; }
    public string? SourcePlaylistName { get; set; }
    
    public bool IsEnriched { get; set; } = false;
    public bool IsUserPaused { get; set; } = false; // Phase 13 Hardening
    public string? StalledReason { get; set; } // [NEW] Overhaul Phase
    public bool IsClearedFromDownloadCenter { get; set; } = false; // Soft Clear
    public bool IsPrepared { get; set; } = false; // Phase 10
    
    public AnalysisStatus AnalysisStatus { get; set; } = AnalysisStatus.None;
    public string? MoodTag { get; set; }

    // Phase 15
    public string? DetectedSubGenre { get; set; }
    public float? SubGenreConfidence { get; set; } // Phase 12.7
    public string? PrimaryGenre { get; set; } // Phase 10

    // Filter Overrides
    public string? PreferredFormats { get; set; }
    public int? MinBitrateOverride { get; set; }
    
    public double? InstrumentalProbability { get; set; } // Phase 18.2
    
    // Phase 21: Smart Enrichment Retry System
    public int EnrichmentAttempts { get; set; } = 0;
    public string? LastEnrichmentAttempt { get; set; }

    // Phase 5: Ultimate Track View
    public double? DropTimestamp { get; set; }
    public int? ManualEnergy { get; set; }
    public string? SourceProvenance { get; set; }

    // Phase 21: Failure Escalation
    public int SearchRetryCount { get; set; } = 0;
    public int NotFoundRestartCount { get; set; } = 0; // searches in a row without a match

    /// <summary>UTC time before which no automatic search runs for this track (SearchRetrySchedule).</summary>
    public DateTime? NextSearchAt { get; set; }

    // Configured in AppDbContext via Fluent API
    public virtual AudioFeaturesEntity? AudioFeatures { get; set; }

    // Phase 3.5: Vocal Intelligence
    public VocalType VocalType { get; set; } = VocalType.Instrumental;
    public double? VocalIntensity { get; set; }
    public double? VocalStartSeconds { get; set; }
    public double? VocalEndSeconds { get; set; }

    public PlaylistJobEntity? Job { get; set; }
}

/// <summary>
/// Database entity for a unique, downloaded file in the global library.
/// </summary>
public class LibraryEntryEntity
{
    [Key]
    public string UniqueHash { get; set; } = string.Empty;
    
    /// <summary>
    /// Guid identifier for service compatibility (HarmonicMatchService expects this).
    /// UniqueHash remains the primary key.
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string? OriginalFilePath { get; set; }
    public TrackAvailabilityState AvailabilityState { get; set; } = TrackAvailabilityState.Ghost;
    public string? SpotifyPlaylistId { get; set; }
    public string? SpotifyUri { get; set; }

    // Audio metadata
    public int Bitrate { get; set; }
    public int? DurationSeconds { get; set; }
    public string Format { get; set; } = string.Empty;

    // Timestamps
    public DateTime AddedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public DateTime? FilePathUpdatedAt { get; set; }

    // LF4: path protection (#346).
    /// <summary>When the path was locked (manually, or automatically on first Rekordbox/USB export).</summary>
    public DateTime? PathLockedAt { get; set; }
    /// <summary>How the file entered the library: Downloaded, LinkedFolder or Imported.</summary>
    public string? FileOrigin { get; set; }

    // Spotify Metadata
    public string? SpotifyTrackId { get; set; }
    public string? ISRC { get; set; }
    public string? MusicBrainzId { get; set; }
    public string? SpotifyAlbumId { get; set; }
    public string? SpotifyArtistId { get; set; }
    public string? AlbumArtUrl { get; set; }
    public byte[]? WaveformData { get; set; }
    public byte[]? RmsData { get; set; }
    public byte[]? LowData { get; set; }
    public byte[]? MidData { get; set; }
    public byte[]? HighData { get; set; }
    public string? ArtistImageUrl { get; set; }
    public string? Genres { get; set; }
    public int? Popularity { get; set; }
    public int? CanonicalDuration { get; set; }
    public DateTime? ReleaseDate { get; set; }
    public string? Label { get; set; }
    public string? Comments { get; set; }

    /// <summary>Tag-independent audio payload hash for exact-duplicate detection (issue #235).</summary>
    public string? AudioContentHash { get; set; }

    /// <summary>Track-level colour tag (hex, e.g. "#FF0000"), independent of any cue colours.</summary>
    public string? ColorTag { get; set; }

    // Musical Intelligence
    public string? MusicalKey { get; set; }
    public string? Key => MusicalKey; // Alias for HarmonicMatchService
    public double? BPM { get; set; }
    public double? Bpm => BPM; // Alias for HarmonicMatchService (PascalCase)
    
    // Dual-Truth Metadata
    public double? SpotifyBPM { get; set; }
    public string? SpotifyKey { get; set; }
    public double? ManualBPM { get; set; }
    public string? ManualKey { get; set; }
    /// <summary>BPM read from the file's own embedded tag (TagLib BeatsPerMinute) at import —
    /// trusted over Essentia analysis for genres (breakbeat/DNB) where the DSP beat tracker has a
    /// known quantization bias. See SyncDenormalizedFeaturesAsync's ManualBPM/TagBPM guard.</summary>
    public double? TagBPM { get; set; }

    public double? Energy { get; set; }
    public double? EnergyRatio { get; set; }
    public double? Valence { get; set; }
    public double? Danceability { get; set; }
    public string? AudioFingerprint { get; set; }
    
    // Dual-Truth Verification
    public IntegrityLevel Integrity { get; set; } = IntegrityLevel.None;
    
    // Phase 17: Technical Audio Analysis
    public double? Loudness { get; set; }
    public double? TruePeak { get; set; }
    public double? DynamicRange { get; set; }
    
    public bool IsEnriched { get; set; } = false;
    public bool IsPrepared { get; set; } = false; // Phase 10
    public AnalysisStatus AnalysisStatus { get; set; } = AnalysisStatus.None;
    public string? PrimaryGenre { get; set; } // Phase 10
    public string? CuePointsJson { get; set; } // Phase 10

    /// <summary>Not a DB column — see <see cref="PlaylistTrackEntity.CuePointCount"/>.</summary>
    [NotMapped]
    public int CuePointCount { get; set; }

    public string? MoodTag { get; set; }

    // Phase 12.7: Style Classification
    public string? DetectedSubGenre { get; set; }
    public float? SubGenreConfidence { get; set; }

    public double? InstrumentalProbability { get; set; } // Phase 18.2
    public double? Arousal { get; set; }
    public bool IsDjTool { get; set; }
    public string? SpectralHash { get; set; }
    public string? QualityDetails { get; set; }
    
    // Phase 21: Smart Enrichment Retry System
    public int EnrichmentAttempts { get; set; } = 0;
    public string? LastEnrichmentAttempt { get; set; }

    // Phase 5: Ultimate Track View
    public double? DropTimestamp { get; set; }
    public int? ManualEnergy { get; set; }
    public string? SourceProvenance { get; set; }
    public int Rating { get; set; } = 0;
    public bool IsLiked { get; set; } = false;
    public int PlayCount { get; set; } = 0;
    public DateTime? LastPlayedAt { get; set; }

    // Phase 3.5: Vocal Intelligence
    public VocalType VocalType { get; set; } = VocalType.Instrumental;
    public double? VocalIntensity { get; set; }
    public double? VocalStartSeconds { get; set; }
    public double? VocalEndSeconds { get; set; }

    // Phase 10: Spectral Forensics - Removed for core stability
    public bool? IsTranscoded { get; set; }

    // Configured in AppDbContext via Fluent API
    public virtual AudioFeaturesEntity? AudioFeatures { get; set; }
}

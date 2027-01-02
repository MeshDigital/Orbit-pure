using SLSKDONET.Models;

namespace SLSKDONET.Configuration;


/// <summary>
/// Application configuration settings.
/// </summary>
public class AppConfig
{
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool RememberPassword { get; set; }
    public bool AutoConnectEnabled { get; set; }
    public int ListenPort { get; set; } = 49998;
    public bool UseUPnP { get; set; } = false;
    public int ConnectTimeout { get; set; } = 60000; // ms
    public int SearchTimeout { get; set; } = 6000; // ms of quiet before a search ends. Measured 2026-12-21: 20 s found no extra tracks and doubled the time per list; the right file came within 2.5 s for every track found. Matches ConfigManager's fallback.
    public int SearchAccumulatorWindowSeconds { get; set; } = 15; // was 30 — cap desperate-lane accumulation; accumulatorShortCircuit handles early exits for normal lanes
    public int MaxConcurrentSearches { get; set; } = 3; // Throttling to prevent bans + socket exhaustion (was 5)
    public int MaxDiscoveryLanes { get; set; } = 5; // Concurrent discovery jobs for seeker pipeline
    public int MaxSearchVariations { get; set; } = 3; // Cap cascade fan-out to avoid flooding (3 = Strict/Standard/Desperate)
    public int StrictSearchSufficientResultCount { get; set; } = 5; // Strict-first: skip relaxed variations when enough strict hits were found
    public bool EnableStrictHighConfidenceShortCircuit { get; set; } = true; // Skip relaxed variations when strict lane yields a high-confidence winner
    public bool EnableStrictSufficientResultShortCircuit { get; set; } = true; // Stop after strict variation when enough good results found
    public bool EnableFastClearanceEarlyExit { get; set; } = true; // Fast-clearance yields first idle-peer winner immediately
    public int SearchThrottleDelayMs { get; set; } = 200; // Protocol pacing to prevent flood protection
    public bool EnableSearchLoadShedding { get; set; } = true;
    // Elevated: fires when enough parallel searches are running that we risk Soulseek throttling.
    // With MaxDiscoveryLanes=5 and typical multi-track batches, keep this above the lane count.
    public int ElevatedSearchPressureActiveSearches { get; set; } = 6;   // was 3 — too low, triggered on any modest batch
    public int CriticalSearchPressureActiveSearches { get; set; } = 10;  // was 5 — caused variationCap=1 lockout with only 5 searches
    public int ElevatedSearchResponseLimitPercent { get; set; } = 85;    // was 75
    public int CriticalSearchResponseLimitPercent { get; set; } = 65;    // was 50
    public int ElevatedSearchFileLimitPercent { get; set; } = 85;        // was 75
    public int CriticalSearchFileLimitPercent { get; set; } = 65;        // was 50
    public int ElevatedSearchExtraDelayMs { get; set; } = 75;
    public int CriticalSearchExtraDelayMs { get; set; } = 200;
    public int SearchTokenBucketCapacity { get; set; } = 1;
    // Sustained rate = 1 search per refill interval (capacity=1, no bursting).
    // Was 3500/4000/5000ms (~68/4min at baseline) — well above Soulseek's observed
    // ~25-30 searches per 4-minute-window ban threshold. Widened to keep the sustained
    // rate inside that safe band.
    public int SearchTokenBucketRefillMs { get; set; } = 9000;
    /// <summary>The pace while Soulseek seems to hold our searches back (see SearchLoadSheddingPolicy.PaceMs).</summary>
    public int ThrottledSearchTokenBucketRefillMs { get; set; } = 12000;
    // Outgoing private/room chat messages had no rate limiting at all (unlike search above),
    // despite Soulseek's own ban notice explicitly naming "flood chat rooms or private chat with
    // many messages" as a ban trigger. Capacity allows a small natural burst (e.g. the gate-bot
    // auto-responder replying to several already-queued peers back-to-back); refill caps the
    // sustained rate to roughly 1 message/second, well under anything a real conversation needs.
    public int MessageTokenBucketCapacity { get; set; } = 5;
    public int MessageTokenBucketRefillMs { get; set; } = 900;
    // Live feed of every outbound network call (Soulseek + HTTP + raw sockets/DNS), surfaced in
    // Settings → Advanced → Network Activity. Local-only, default on since it's the tool used to
    // diagnose ban-causing traffic patterns; overhead is connection/request-level only.
    public bool EnableNetworkActivityMonitor { get; set; } = true;
    /// <summary>Windows Mica behind the top bar and navigation (Settings → Appearance).</summary>
    public bool GlassEnabled { get; set; } = true;
    /// <summary>Light, dark or as Windows (Settings → Appearance).</summary>
    public AppThemeChoice Theme { get; set; } = AppThemeChoice.Dark;
    /// <summary>No animations (Settings → Appearance). Off still follows Windows' own switch.</summary>
    public bool ReduceMotion { get; set; }
    /// <summary>The deck draws a mix as two lanes instead of overlapping waveforms.</summary>
    public bool PlayerDeckLanes { get; set; }
    // Epic #517 (#536): Labs features (Sets, Workstation, Edit Lab, and background knowledge agents).
    // Off by default on fresh installs; auto-enabled once for existing users with saved Sets data (#537).
    public bool LabsEnabled { get; set; } = false;
    public bool LabsMigrationNoteShown { get; set; } = false;
    // Background knowledge agents (KnowledgeSwarmHost: transition-candidate scan after each analysis).
    // Only runs when LabsEnabled is also true (#536).
    public bool EnableKnowledgeAgents { get; set; } = true;

    /// <summary>Opt-in: write ORBIT's cues straight into Rekordbox's library (master.db). Off by
    /// default; Pioneer doesn't support third-party writes. See RekordboxDbWriteService.</summary>
    public bool EnableRekordboxDbWrite { get; set; } = false;

    /// <summary>Opt-in (#678): when a quality upgrade replaces a file, also re-point it (and shift
    /// cues by the measured decoder offset) in Rekordbox's master.db. Off by default.</summary>
    public bool RekordboxRepointOnUpgrade { get; set; } = false;

    /// <summary>CF1 (#603): Run CUE-DETR AI cue verification during Prep for Mix for tracks without
    /// cached CueDetrJson (~10 s/track on CPU). Switchable in Settings → Library → Analysis.</summary>
    public bool PrepForMixRunCueDetr { get; set; } = false;

    /// <summary>Opt-in: also create a memory-cue copy of every hot-cue pad when exporting/writing
    /// to Rekordbox. Off by default so hot-cue pads and memory cues don't clutter each other.</summary>
    public bool RekordboxDuplicateHotCuesAsMemory { get; set; } = false;
    public int SearchResponseLimit { get; set; } = 200; // was 100 — at Critical (65%) this gives ~130, enough for meaningful ranking
    public int SearchFileLimit { get; set; } = 200; // was 100
    public int SearchHardResultCap { get; set; } = 10000; // Absolute per-search circuit breaker for accepted candidates
    public int SearchHardFileCap { get; set; } = 50000; // Absolute per-search circuit breaker for inbound files (0 disables)
    public int MaxPeerQueueLength { get; set; } = 50; // Ignore peers with no free slot and more files queued than this (PeerAvailability)
    /// <summary>A peer with a free upload slot is accepted whatever its queue length. Temporary off switch
    /// for one release (ini only), in case the measured gain doesn't hold for everyone.</summary>
    public bool FreeSlotIgnoresQueueLimit { get; set; } = true;
    public int MinSearchDurationSeconds { get; set; } = 5; // matches ConfigManager's fallback; Brain buffer floor (halved in DownloadDiscoveryService, clamped 6-15s): gives distant/slower peers real time to answer before a speculative silver-match accept short-circuits the wait
    public int MinLosslessSearchDurationSeconds { get; set; } = 10; // was 20 — accumulator short-circuit handles fast exits; 10s is the fallback for scarce tracks
    public bool EnableSpeculativeEarlyAccept { get; set; } = true; // Accept silver match after minSearchDuration window; avoids waiting full buffer for good-enough results
    public bool EnableAutoAcquireOnImport { get; set; } = false; // Auto-acquire imported Spotify Ghost tracks
    // GhostAcquisitionOrchestrator's background sweep only starts when DownloadManager.IsQueueIdle
    // (nothing pending/searching/downloading) — avoids competing with the user's own active
    // searches for search bandwidth. Default on since idle-gating is strictly safer than the old
    // always-on behavior; this is a safety valve to restore the old behavior if needed.
    public bool EnableIdleGhostAcquisition { get; set; } = true;
    public bool EnableGoldenEarlyExit { get; set; } = true; // Golden FLAC hit (score≥85, >700kbps, queue=0) cancels the lane immediately
    public bool EnableFastLaneEarlyExit { get; set; } = true; // Idle peer winner cancels the lane immediately; avoids waiting for the rest of the stream
    public bool EnableQuickStrikeEarlyExit { get; set; } = true; // Score>95 exits the tier immediately without waiting for full buffer
    public bool EnableAccumulatorPerfectMatchShortCircuit { get; set; } = true; // Breaks collection loop when a perfect candidate arrives; most impactful speed-up
    public bool EnableHedgedDownloadFailover { get; set; } = false; // Disabled — use single best match only
    public bool IsSoulseekSupporter { get; set; } = false;
    public int SupporterSearchLaneMultiplier { get; set; } = 2;
    public string? DownloadDirectory { get; set; }
    public string? SharedFolderPath { get; set; }
    public bool EnableLibrarySharing { get; set; } = true; // Reciprocal sharing improves reputation
    /// <summary>How many people ORBIT uploads to at once (1–20). Each person gets one upload at a time.</summary>
    public int UploadSlots { get; set; } = 10;
    /// <summary>How many files one person may have waiting or uploading; past it ORBIT answers "Too many files".</summary>
    public int UploadFilesPerPerson { get; set; } = 100;
    /// <summary>Total upload speed limit in KB/s (kibibytes); 0 is no limit.</summary>
    public int UploadSpeedLimitKiBps { get; set; } = 0;
    /// <summary>
    /// Ask for a word in chat before someone downloads: their files wait until they reply, and a reply
    /// lets them through for 7 days. Off by default. Saved as [Library] DownloadGate.
    /// </summary>
    public bool DownloadGateEnabled { get; set; } = false;
    /// <summary>
    /// The user's own chat message with the word; empty for the standard one. {word} becomes the word,
    /// {days} the days an unlock lasts. Saved as [Library] DownloadGateMessage.
    /// </summary>
    public string DownloadGateMessage { get; set; } = string.Empty;
    /// <summary>People who skip the download word check. Saved as [Library] TrustedUsers.</summary>
    public List<string> TrustedUsers { get; set; } = new();
    public int MaxConcurrentDownloads { get; set; } = 3; // Lowered from 5 to reduce peer-socket churn (WSAENOBUFS)
    public string? NameFormat { get; set; } = "{artist|filename} - {title}";
    public bool CheckForDuplicates { get; set; } = true;
    public bool AutoSolveDownloadVerificationChallenges { get; set; } = true; // Auto-reply to peer "reply with this word to unlock downloads" gate-bots, only when there's a recent download attempt with that peer

    // Playback (persisted so crossfade/pitch survive an app restart)
    public bool PlaybackCrossfadeEnabled { get; set; } = false;
    public double PlaybackCrossfadeSeconds { get; set; } = 3.0;
    /// <summary>When false (default), Auto-Mix exits the outgoing track cleanly on the incoming track's first drop. When true, allows classic DJ double-drop overlap 8–16 bars past the drop.</summary>
    public bool AutoMixAllowDoubleDrop { get; set; } = false;
    /// <summary>What Mix does when another order has fewer big tempo jumps.</summary>
    public MixStartOrder MixStartOrder { get; set; } = MixStartOrder.Ask;
    /// <summary>Plays every track within 6% of <see cref="MixTargetBpm"/> at that tempo (half/double
    /// time counts), so a set of 174s runs at 175. Off by default. Varispeed: pitch moves with it.</summary>
    public bool MixTargetTempoEnabled { get; set; } = false;
    public double MixTargetBpm { get; set; } = 174.0;
    public double PlaybackPitch { get; set; } = 1.0;
    /// <summary>The player's Sync button: hold one tempo from track to track and start mixes on the beat.</summary>
    public bool PlaybackSyncEnabled { get; set; }
    public bool ListeningEqEnabled { get; set; }
    public double ListeningEqLowDb { get; set; }
    public double ListeningEqMidDb { get; set; }
    public double ListeningEqHighDb { get; set; }

    /// <summary>Full-screen player: change the visual by itself. Off / EveryTrack / Every16Bars /
    /// Every32Bars (see ViewModels.VisualAutoChange, #846). Off by default.</summary>
    public string VisualAutoChange { get; set; } = "Off";

    /// <summary>One of WaveOut / WasapiShared / WasapiExclusive / Asio — see <see cref="Services.Audio.AudioOutputMode"/>. Stored as a string so Configuration doesn't need a compile-time dependency on the Services.Audio enum.</summary>
    public string AudioOutputMode { get; set; } = "WasapiShared";
    /// <summary>Friendly device/driver name for the selected output mode; null = system default output device.</summary>
    public string? AudioOutputDeviceName { get; set; }
    /// <summary>Playback delay per output device, as <c>device=ms|device=ms</c> (Bluetooth headphones
    /// play late; the playhead is shown that much later). See <see cref="Services.Audio.OutputDelaySettings"/>.</summary>
    public string OutputDelays { get; set; } = string.Empty;
    /// <summary>Normalizes playback loudness using each track's already-analyzed integrated loudness (LUFS), the same technique as ReplayGain — off by default since it changes perceived volume relative to unnormalized playback.</summary>
    public bool LoudnessNormalizationEnabled { get; set; } = false;
    /// <summary>Target integrated loudness in LUFS that normalization aims for. -14 LUFS matches Spotify/YouTube's streaming target.</summary>
    public double LoudnessNormalizationTargetLufs { get; set; } = -14.0;
    public List<string> ImportWebShortcuts { get; set; } = new()
    {
        "1001Tracklists|https://www.1001tracklists.com/",
        "Beatport|https://www.beatport.com/",
        "SoundCloud|https://soundcloud.com/"
    };

    // Soulseek Network Settings (matches Soulseek.NET library defaults)
    public string SoulseekServer { get; set; } = "server.slsknet.org"; 
    public int SoulseekPort { get; set; } = 2242;
    /// <summary>
    /// Unique Soulseek client minor version required by Soulseek.NET 10.0+ Section 7(c) Additional Terms.
    /// Constant so saved configs (including legacy 2026 values) cannot override it into another client's reserved range (slskd reserves 760–7,699,999).
    /// </summary>
    public const int SoulseekMinorVersion = 7702026;
    
    // File preference conditions
    public List<string>? PreferredFormats { get; set; } = new() { "aiff", "aif", "flac", "wav" };
    public int PreferredMinBitrate { get; set; } = Services.SearchQualityProfiles.MaxLossyBitrateKbps; // lossy files only; lossless has its own floor
    public int PreferredMaxBitrate { get; set; } = 0; // 0 = no limit
    public int PreferredMaxSampleRate { get; set; } = 48000; // Hz
    public string? PreferredLengthTolerance { get; set; } = "3"; // seconds
    
    // Spotify integration
    public string? SpotifyClientId { get; set; }
    public string? SpotifyClientSecret { get; set; }
    public bool SpotifyUseApi { get; set; } = true; // Circuit Breaker handles 429s gracefully
    
    // Spotify OAuth settings
    public string SpotifyRedirectUri { get; set; } = "http://127.0.0.1:5000/callback";
    public int SpotifyCallbackPort { get; set; } = 5000;
    public bool SpotifyRememberAuth { get; set; } = true; // Store refresh token by default
        public bool ClearSpotifyOnExit { get; set; } = false; // Diagnostic: Clear cached tokens on app close
    
    // Search and download preferences
    public int SearchLengthToleranceSeconds { get; set; } = 3; // Allow +/- 3 seconds duration mismatch
    public bool FuzzyMatchEnabled { get; set; } = true; // Enable fuzzy matching for search results
    public int MaxSearchAttempts { get; set; } = 3; // Max progressive search attempts per track
    public bool AutoRetryFailedDownloads { get; set; } = true;
    public int MaxDownloadRetries { get; set; } = 2;
    public int PeerConnectFailFastSeconds { get; set; } = 10;
    public int TransferStallTimeoutSeconds { get; set; } = 60;
    /// <summary>
    /// The longest a track waits in a peer's queue (plan decision 2). Six hours: a waiting track no longer
    /// holds an active place (plan S9), and the longest successful wait in the 2026-12-21 test was 113 minutes.
    /// Replaces MaxQueueWaitTimeMinutes (30), set when waiting blocked a place.
    /// </summary>
    public int LongestPeerWaitMinutes { get; set; } = 360;
    // Brain 2.0 & Quality Guard
    public SearchPolicy SearchPolicy { get; set; } = SearchPolicy.QualityFirst(); // [NEW] The "Biggers App" Search Policy

    public bool EnableFuzzyNormalization { get; set; } = true; // Strip special chars, normalize feat.
    public bool EnableRelaxationStrategy { get; set; } = false; // Disabled by default — causes delays and fuzzy fallback
    public bool EnableVbrFraudDetection { get; set; } = true; // Upscale protection
    public int RelaxationTimeoutSeconds { get; set; } = 8; // Quality-first default: wait longer before relaxing strict lossless criteria
    public bool IsAutoEnrichEnabled { get; set; } = true; // Phase 8: Auto-Enrich on completion
    
    // Phase 10: Profile Persistence
    public string? RankingProfile { get; set; } = "Balanced"; // Persists "Quality First", "DJ Mode", etc.

    [Obsolete("Use SearchPolicy instead. Kept for migration stability.")]
    public ScoringWeights CustomWeights { get; set; } = ScoringWeights.Balanced; // DEPRECATED
    
    // Window state persistence
    public double WindowWidth { get; set; } = 1400;
    public double WindowHeight { get; set; } = 900;
    public double WindowX { get; set; } = double.NaN; // NaN means center
    public double WindowY { get; set; } = double.NaN;
    public bool WindowMaximized { get; set; } = false;

    /// <summary>The mini player's place in screen pixels; NaN = never opened, so it starts in the bottom right corner.</summary>
    public double MiniPlayerX { get; set; } = double.NaN;
    public double MiniPlayerY { get; set; } = double.NaN;
    /// <summary>The mini player was last used as one line.</summary>
    public bool MiniPlayerShade { get; set; }

    /// <summary>
    /// Close button (X / Alt+F4) hides ORBIT to the tray so downloads keep running; only the tray's
    /// "Quit ORBIT" exits. Off: the close button quits. Stored as [Window] CloseToTray.
    /// </summary>
    public bool CloseToTray { get; set; } = true;

    // Dashboard layout persistence (three-column shell state)
    public double DashboardRightPanelWidth { get; set; } = 320; // Width of the right panel in pixels
    public bool DashboardIsNavigationCollapsed { get; set; } = false; // Whether the left navigation is collapsed
    public bool DashboardIsRightPanelOpen { get; set; } = true; // Whether the right panel is visible

    // Workstation overlay persistence
    public string WorkstationOverlaySizeMode { get; set; } = "Auto"; // Auto | Compact | Comfort | Full | Manual
    public double WorkstationOverlayManualWidth { get; set; } = 0;
    public double WorkstationOverlayManualHeight { get; set; } = 0;
    public bool WorkstationOverlayIsOpen { get; set; } = false;
    public int WorkstationDrawerTabIndex { get; set; } = 0;
    public string? WorkstationActivePlaylistId { get; set; }
    public string WorkstationDensityMode { get; set; } = "Auto"; // Auto | Compact | Normal | Touch

    // Flow Builder persistence
    public string? FlowBuilderSelectedPlaylistId { get; set; }
    public bool FlowBuilderRestoreContentOnStartup { get; set; } = true;

    /// <summary>Countdown cues placed automatically before a Drop cue when one is set or moved:
    /// "Off", "Auto" (by genre family: breakbeat/DnB 32,16,8 bars; four-on-the-floor 32,16), or a
    /// fixed comma-separated bar list such as "32,16,8". See Engine.Cueing.DropCountdownCues.</summary>
    public string DropCountdownMode { get; set; } = "Auto";

    /// <summary>Bars before the drop for the "Custom" cue template, e.g. "32,16,8".</summary>
    public string CustomCountdownBars { get; set; } = "32,16,8";

    /// <summary>Countdown cues ([IN -16] …) become memory cues instead of hot cues, leaving pads A B D E
    /// free; the drops keep C and F. [Cues] CountdownsAsMemoryCues.</summary>
    public bool CountdownsAsMemoryCues { get; set; }

    /// <summary>Bars after the last drop where [OUT] is placed (default 32). [Cues] DropOutBarsAfterLastDrop.</summary>
    public int DropOutBarsAfterLastDrop { get; set; } = 32;

    /// <summary>Optional comma-separated bar offsets after each drop placed as memory cues
    /// (e.g. "16,32" → [D1 +16], [D1 +32]). Empty = off. [Cues] DropPostBars.</summary>
    public string DropPostBars { get; set; } = "";

    /// <summary>Your drop rules per genre, used while <see cref="DropCountdownMode"/> is Auto; see
    /// Engine.Cueing.GenreDropRules for the format. [Cues] GenreDropRules.</summary>
    public string GenreDropRules { get; set; } = "";

    /// <summary>Playlist Discover panel sources (public Beatport pages / Deezer API).</summary>
    public bool DiscoverUseBeatport { get; set; } = true;

    /// <summary>Width of the right-hand context panel (pixels), resizable by dragging its edge.
    /// 0 = never dragged: it follows the window (see MainViewModel.FitContextPanelWidth).</summary>
    public int ContextPanelWidth { get; set; }

    /// <summary>Width of the menu on the left (pixels): 72 is the rail, 140 and up the wide menu.</summary>
    public int NavMenuWidth { get; set; } = 72;
    public bool DiscoverUseDeezer { get; set; } = true;
    public bool EnableFlowBuilderSuggestedFlowTelemetry { get; set; } = true;

    // Library metadata enrichment (Services/Enrichment). API keys are NOT here: they live in the
    // DPAPI-encrypted MetadataCredentialStore.
    /// <summary>Enrich new imports/downloads automatically in the background.</summary>
    public bool EnrichmentAutoRun { get; set; } = true;
    /// <summary>Provider order, cheapest/most trusted first (comma-separated provider names).</summary>
    public string EnrichmentProviderOrder { get; set; } = "tags,deezer,musicbrainz,discogs,acoustid,spotify,beatport";
    /// <summary>Enabled providers. Beatport is off by default (scraped pages, easily rate-limited).</summary>
    public string EnrichmentEnabledProviders { get; set; } = "tags,deezer,musicbrainz,discogs,acoustid,spotify";

    // Frequent Sources (privacy-first, local-only, opt-in)
    public bool EnableFrequentSources { get; set; } = false;
    public string FrequentSourcesStagingPath { get; set; } = string.Empty;

    // Library Management
    public List<string> LibraryRootPaths { get; set; } = new(); // Root directories to scan for music files
    public bool EnableFilePathResolution { get; set; } = true; // Enable automatic resolution of moved files
    public double FuzzyMatchThreshold { get; set; } = 0.70; // Minimum similarity score (0.0-1.0) for fuzzy matching
    
    // Gatekeeper
    /// <summary>
    /// Blocked people: ORBIT doesn't download from them, and they get no search replies, no browsing and
    /// no downloads from this library. Saved as [Library] BlockedUsers.
    /// </summary>
    public List<string> BlacklistedUsers { get; set; } = new();

    /// <summary>Whether a Soulseek name is on the trusted list, which skips the download word check.</summary>
    public bool IsUserTrusted(string? username)
        => !string.IsNullOrWhiteSpace(username)
           && TrustedUsers.Any(t => string.Equals(t?.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a Soulseek name is on the block list (names compare without case).</summary>
    public bool IsUserBlocked(string? username)
        => !string.IsNullOrWhiteSpace(username)
           && BlacklistedUsers.Any(b => string.Equals(b?.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase));
    
    // Library UI - Column Order Persistence
    public string LibraryColumnOrder { get; set; } = ""; // Comma-separated column IDs (empty = use default)
    public bool LibraryNavigationCollapsed { get; set; } = false; // Default expanded until user manually collapses
    public bool LibraryGenresSectionCollapsed { get; set; } = false; // Epic #561 / #564 GV3: GENRES tree section collapsed state
    public bool LibraryNavigationAutoHideEnabled { get; set; } = false; // Disabled by default: explicit user control only
    public int LibraryNavigationAutoHideActivationToggleCount { get; set; } = 3; // Require repeated manual collapses before hover behavior arms
    public bool UseNewPlaylistSurface { get; set; } = false; // Gate 1 rollout flag for ItemsRepeater library surface
    /// <summary>What the Library shows when it first opens (Settings → Playlist panel).</summary>
    public LibraryStartView LibraryStartView { get; set; } = LibraryStartView.AllTracks;
    /// <summary>The playlist open when ORBIT last closed, for <see cref="LibraryStartView.LastOpened"/>; Guid.Empty = All tracks.</summary>
    public Guid? LibraryLastOpenedPlaylistId { get; set; }

    // Phase 8: Upgrade Scout (Self-Healing Library)
    public bool UpgradeScoutEnabled { get; set; } = false; // Background upgrading

    /// <summary>Learn a personal genre head from the user's genre corrections and tags (GA11 #256). Default on; it is
    /// only blended in when cross-validation shows it beats the audio model on the user's own tracks.</summary>
    public bool LearnFromGenreCorrections { get; set; } = true;
    public int UpgradeMinBitrateThreshold { get; set; } = 320; // Upgrade everything below this
    public int UpgradeMinGainKbps { get; set; } = 128; // Only upgrade if gain is significant
    public bool UpgradeAutoQueueEnabled { get; set; } = false; // Auto-queue vs just notify

    // Phase 8: Dependency Management
    public bool IsFfmpegAvailable { get; set; } = false; // Updated on startup and manual checks
    public string FfmpegVersion { get; set; } = ""; // Detected version (e.g., "6.0.1")

    // Audio Analysis Parallelism
    public int MaxConcurrentAnalyses { get; set; } = 0; // 0 = auto-detect based on CPU/RAM, 1 = sequential, >1 = parallel
    /// <summary>Queue every finished download for analysis (BPM, key, cues, loudness). [Analysis] AnalyzeNewDownloads.</summary>
    public bool AnalyzeNewDownloads { get; set; } = true;

    /// <summary>Audio analysis backend (kept for config backward-compatibility; always "InProcess" since #700).</summary>
    public string AnalysisAudioEngine { get; set; } = "InProcess";

    // Edit Lab: where rendered edits are written. Empty = <download folder>/ORBIT Edits. [EditLab] OutputDirectory.
    public string? EditLabOutputDirectory { get; set; }

    // Hyper-Drive: Adaptive lane autotuning
    public bool EnableAdaptiveLanes { get; set; } = true;
    public int MinAdaptiveDownloadLanes { get; set; } = 2;
    public int MaxAdaptiveDownloadLanes { get; set; } = 6;
    public int MinAdaptiveSearchLanes { get; set; } = 3;
    public int MaxAdaptiveSearchLanes { get; set; } = 8;
    public int MinThroughputFloorKbps { get; set; } = 20;
    // StallTimeoutSeconds: how long the heartbeat waits before declaring a DOWNLOADING (not Queued) transfer stalled.
    // 10s was far too aggressive — Soulseek peers often take 15-30s from accepting a slot to first byte.
    // 45s gives enough runway for the peer to start the stream while still catching genuine dead transfers.
    public int StallTimeoutSeconds { get; set; } = 45; // was 10

    // Automatic Downloads Strict Mode (Investigation & Hardening)
    // Opt-in, local-only hardening layer for exact-first, filtered-fallback automatic downloads
    public bool EnableAutoDownloadStrictMode { get; set; } = false; // Disabled by default
    public int AutoDownloadInitialWaitMs { get; set; } = 4000; // Fast window: wait for fast peers (default 3-5s)
    public int AutoDownloadExtendedWaitMs { get; set; } = 20000; // Extended window: fallback search (default 20-30s)

    // LF3 (#345): where a verified download lands — "Direct" (straight to the template path) or
    // "Inbox" (Inbox/ for review). Re-file re-resolves the template path once analysis-derived
    // tokens ({key}/{bpm}/{bpm_bracket}) are known.
    public string DownloadCommitMode { get; set; } = "Direct";
    public bool RefileAfterAnalysis { get; set; } = true;

    /// <summary>#424: Optional YouTube Data API v3 key for paginated playlist imports (>100 videos). Public playlists work without one.</summary>
    public string? YouTubeApiKey { get; set; }

    public List<string>? AutoDownloadAllowedExtensions { get; set; } = new() { "flac", "wav", "aiff", "aif", "ape", "alac" }; // Conservative defaults
    public long AutoDownloadMinFileSizeBytes { get; set; } = 1024 * 500; // 500 KB minimum (anti-stub)
    // Implied-bitrate plausibility (issue #234): catches previews/truncated files that pass a flat floor.
    public int AutoDownloadLosslessMinImpliedKbps { get; set; } = 400;
    public int AutoDownloadLossyMinImpliedKbps { get; set; } = 96;
    public double AutoDownloadLossyDeclaredBitrateRatio { get; set; } = 0.6;
    public int AutoDownloadMinBitrateKbps { get; set; } = 320; // Conservative for fallback tier
    public int AutoDownloadMinMatchScore { get; set; } = 75; // Minimum score required to accept a candidate
    public bool AutoDownloadExactFirstOnly { get; set; } = false; // When true, reject all fuzzy/template matches
    public bool AutoDownloadAllowFuzzyFallback { get; set; } = false; // When false, strict misses do not fall back to legacy fuzzy discovery
    public int AutoDownloadDurationToleranceSeconds { get; set; } = 3; // Duration proximity tolerance for strict candidate filtering/scoring
    public int AutoDownloadMaxCandidatesToScore { get; set; } = 50; // Cap scoring to top 50 for determinism
    public string? AutoDownloadExcludedPhrases { get; set; } = "remix,cover,live,acoustic"; // Comma-separated phrases to exclude
    public bool AutoDownloadDiagnosticsEnabled { get; set; } = false; // Local-only diagnostic logging to PlaylistActivityLogEntity

    // Update check — one unauthenticated GET to the public GitHub Releases list at most once
    // per CheckInterval, comparing the newest stable and pre-release tags against this build's own
    // version. No telemetry, no account/PII involved; opt-out toggle provided for consistency with
    // this app's other network-touching features.
    public bool EnableUpdateCheck { get; set; } = true;

    /// <summary>Look up lyrics on lrclib.net while the lyrics panel is open (#676). Off until the user turns it on.</summary>
    public bool LyricsEnabled { get; set; }
    public DateTime? LastUpdateCheckUtc { get; set; }
    public string? LastSeenUpdateVersion { get; set; } // Suppresses re-notifying for a build/state already shown

    // Waveform appearance — the RGB tri-band renderer/overlays already existed but had zero
    // user-facing settings (colors/overlays were compiled-in constants).
    public string WaveformPalette { get; set; } = "NeonRgb"; // "NeonRgb" or "ClassicRgb"
    public bool WaveformShowEnergyCurve { get; set; } = false;
    public bool WaveformShowOnsetDensity { get; set; } = false;
    public bool WaveformShowVocalGhost { get; set; } = false;
    public bool WaveformShowPhraseSections { get; set; } = false;
    public bool WaveformShowBeatGrid { get; set; } = true;
    public bool WaveformShowLyrics { get; set; } = false;
    public bool WaveformShowVocals { get; set; } = true; // Cue Forge's vocal lane
    public bool WaveformShowCueSpots { get; set; } = true; // Cue Forge's lane with good places for a cue
    public float WaveformGain { get; set; } = 1.0f;

    // Library smart insert (segment-aware playlist intelligence)
    // Confidence threshold: 0.80 strict, 0.72 normal, 0.65 loose/experimental
    public double LibrarySmartInsertMinConfidence { get; set; } = 0.72;
    // Structure sensitivity slider (0..100): higher values prioritize intro/drop/breakdown/outro continuity
    public int LibrarySmartInsertStructureSensitivity { get; set; } = 55;

    /// <summary>The transition preview starts shortly before the bass swap instead of at the lead-in.</summary>
    public bool MixPreviewStartsNearSwap { get; set; } = true;

    // Cue Forge last session
    public string? CueForgeLastTrackHash { get; set; }
    public string? CueForgeLastTrackTitle { get; set; }
    public string? CueForgeLastTrackArtist { get; set; }
    /// <summary>Height of Cue Forge's bottom dock (pads, cue list, side panel), as you last dragged it.
    /// 0 until you drag it: the dock then sizes itself to the window.</summary>
    public int CueForgeDockHeight { get; set; }
    /// <summary>The new Cue Forge (one page for a track and its mixes). Off: the classic one.</summary>
    public bool CueForgeV2 { get; set; }
    /// <summary>Cue Forge's track list on the left is open, as you left it.</summary>
    public bool CueForgeTracksOpen { get; set; }
    /// <summary>The new Cue Forge shows only the open track, with all its tools side by side.</summary>
    public bool CueForgeOneTrack { get; set; }
    /// <summary>Height of those tools as you last dragged it; 0 until then.</summary>
    public int CueForgeBoardHeight { get; set; }

    /// <summary>Selected Cue Lab generation profile id (see Engine.Cueing.CueGenerationProfiles).
    /// Sticky across tracks and saved with the rest of the config.</summary>
    public string CueGenerationProfile { get; set; } = "balanced";

    public override string ToString()
    {
        return $"AppConfig(User={Username}, Port={ListenPort}, Downloads={DownloadDirectory})";
    }

    // ── Automix Configuration (Task 3.4 / #77) ───────────────────────────
    public double AutomixMinBpm { get; set; } = 100;
    public double AutomixMaxBpm { get; set; } = 160;
    public bool   AutomixMatchKey { get; set; } = true;
    public int    AutomixMaxEnergyJump { get; set; } = 3;
    public int    AutomixMaxTracks { get; set; } = 20;
    /// <summary>"None" | "Rising" | "Wave" | "Peak"</summary>
    public string AutomixEnergyCurve { get; set; } = "Wave";
    public double AutomixHarmonicWeight { get; set; } = 3.0;
    public double AutomixTempoWeight    { get; set; } = 1.0;
    public double AutomixEnergyWeight   { get; set; } = 0.5;

    // ── Privacy / Telemetry (Task 19 / Epic #119) ─────────────────────────
    /// <summary>
    /// When true, keyboard action usage is counted locally in LiteDB.
    /// No data is ever sent externally. Default off (opt-in).
    /// </summary>
    public bool EnableKeyboardTelemetry { get; set; } = false;

    // ── [Setup] first-run wizard and quick tour ──────────────────────────────────────────
    /// <summary>The first-run setup wizard was finished or skipped (or an existing install was detected).</summary>
    public bool SetupCompleted { get; set; }
    /// <summary>Wizard version that set <see cref="SetupCompleted"/>; lets a future wizard ask about new steps only.</summary>
    public int SetupVersion { get; set; }
    /// <summary>The quick tour was finished or skipped at least once.</summary>
    public bool TourCompleted { get; set; }

    /// <summary>Download folder used when config.ini has none (also what the first-run check treats as "not chosen yet").</summary>
    public static string FallbackDownloadDirectory =>
        System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "Downloads", "SLSKDONET");

}

/// <summary>The app's colours. The numbers are the order of the choices in Settings.</summary>
public enum AppThemeChoice
{
    System = 0,
    Dark = 1,
    Light = 2,
}

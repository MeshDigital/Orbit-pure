using Microsoft.EntityFrameworkCore;
using System.IO;
using SLSKDONET.Models;
using Microsoft.Data.Sqlite; // Phase 1B
using SLSKDONET.Data.Entities; // Added for TrackTechnicalEntity

namespace SLSKDONET.Data;

public class AppDbContext : DbContext
{
    // Reusing one static interceptor preserves EF Core's internal IServiceProvider cache across
    // every new AppDbContext() / CreateDbContextAsync() call instead of compiling a new 55-entity
    // IModel + DI container per context.
    private static readonly SLSKDONET.Database.Interceptors.WalModeInterceptor SharedWalModeInterceptor = new();

    public AppDbContext()
    {
    }

    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<TrackTechnicalEntity> TechnicalDetails { get; set; }
    public DbSet<TrackEntity> Tracks { get; set; }
    public DbSet<LibraryEntryEntity> LibraryEntries { get; set; }
    public DbSet<PlaylistJobEntity> Projects { get; set; }
    public DbSet<PlaylistFolderEntity> PlaylistFolders { get; set; }
    public DbSet<PlaylistTrackEntity> PlaylistTracks { get; set; }
    public DbSet<PlaylistActivityLogEntity> ActivityLogs { get; set; }
    public DbSet<QueueItemEntity> QueueItems { get; set; }
    public DbSet<Entities.SpotifyMetadataCacheEntity> SpotifyMetadataCache { get; set; }
    public DbSet<LibraryHealthEntity> LibraryHealth { get; set; }
    public DbSet<Entities.PendingOrchestrationEntity> PendingOrchestrations { get; set; }
    public DbSet<Entities.EnrichmentTaskEntity> EnrichmentTasks { get; set; }
    public DbSet<Entities.AudioAnalysisEntity> AudioAnalysis { get; set; }
    public DbSet<Entities.AudioFeaturesEntity> AudioFeatures { get; set; }
    public DbSet<Entities.AnalysisRunEntity> AnalysisRuns { get; set; } // Phase 21: Analysis Run Tracking
    public DbSet<Entities.StyleDefinitionEntity> StyleDefinitions { get; set; } // Phase 15: Style Lab
    public DbSet<Entities.LibraryActionLogEntity> LibraryActionLogs { get; set; } // Phase 16.1: Ledger
    public DbSet<Entities.LibraryFolderEntity> LibraryFolders { get; set; } // Library Folder Scanner
    public DbSet<Entities.TrackPhraseEntity> TrackPhrases { get; set; } // Phase 17: Cue Generation
    public DbSet<Entities.SmartCrateDefinitionEntity> SmartCrateDefinitions { get; set; } // Phase 23: Smart Crates
    public DbSet<Entities.SetListEntity> SetLists { get; set; } // Phase 3: Set-Prep Intelligence
    public DbSet<Entities.SetTrackEntity> SetTracks { get; set; } // Phase 3: Set-Prep Intelligence
    public DbSet<Entities.StemPreferenceEntity> StemPreferences { get; set; } // Phase 5: Engagement
    public DbSet<Entities.PeerReliabilityEntity> PeerReliability { get; set; } // Phase 9: Hedged Resilience
    public DbSet<Entities.DownloadHistoryEntity> DownloadHistory { get; set; } // Download intelligence log
    public DbSet<Entities.CuePointEntity> CuePoints { get; set; } // Phase 17+: Auto-generated structural cue points
    public DbSet<Entities.CueSetProtectionEntity> CueSetProtections { get; set; } // Track-level lock for a prepared cue set
    public DbSet<Entities.CueCheckEntity> CueChecks { get; set; } // Cue Forge: tracks whose cues you checked
    public DbSet<Entities.EngineDiagnosticEventEntity> EngineDiagnosticEvents { get; set; } // Engine Diagnostics: import/search audit trail
    public DbSet<FrequentSource> FrequentSources { get; set; }
    public DbSet<PrefetchQueueItem> PrefetchQueueItems { get; set; }
    public DbSet<Entities.PrivateMessageEntity> PrivateMessages { get; set; } // Social: 1:1 Soulseek chat
    public DbSet<Entities.UploadHistoryEntity> UploadHistory { get; set; } // Sharing: files people got from this library
    public DbSet<Entities.RoomMessageEntity> RoomMessages { get; set; } // Social: Soulseek chat rooms
    public DbSet<Entities.RekordboxExportCueSyncEntity> RekordboxExportCueSync { get; set; } // Rekordbox export: three-way cue merge tracking
    public DbSet<Entities.MetadataLookupCacheEntity> MetadataLookupCache { get; set; } // Enrichment: cached provider lookups
    public DbSet<Entities.MetadataProvenanceEntity> MetadataProvenance { get; set; } // Enrichment: per-field source of stored metadata
    public DbSet<Entities.MaintenanceRunEntity> MaintenanceRuns { get; set; } // Library Maintenance: one undoable run
    public DbSet<Entities.TagChangeLogEntity> TagChangeLog { get; set; } // Library Maintenance: per-field change journal
    public DbSet<Entities.MaintenancePlaylistLogEntity> MaintenancePlaylistLog { get; set; } // Library Maintenance: per-run playlist changes
    public DbSet<Entities.IntakeSessionEntity> IntakeSessions { get; set; } // Intake (#632): one drive/folder being checked before it joins the library
    public DbSet<Entities.IntakeItemEntity> IntakeItems { get; set; } // Intake (#632): one file's checks, lane and action
    public DbSet<Entities.TransitionKnowledgeEntity> TransitionKnowledge { get; set; } // Phase 2: knowledge lifecycle edge (aggregate)
    public DbSet<Entities.TransitionCandidateEntity> TransitionCandidates { get; set; } // Phase 2: auto-discovered transition hypotheses
    public DbSet<Entities.TransitionEvidenceEntity> TransitionEvidence { get; set; } // Phase 2: atomic evidence behind each knowledge edge
    public DbSet<Entities.DjFingerprintEntity> DjFingerprints { get; set; } // Phase 2: per-DJ preference profile
    public DbSet<Entities.PerformanceSessionEntity> PerformanceSessions { get; set; } // Phase 2: played-set reality for plan-vs-reality diff
    public DbSet<Entities.PerformanceSessionTrackEntity> PerformanceSessionTracks { get; set; } // Phase 2: tracks within a performance session
    public DbSet<Entities.TransitionTemplateEntity> TransitionTemplates { get; set; } // Phase 1: reusable "how to mix" recipes
    public DbSet<Entities.SetStoryEdgeEntity> SetStoryEdges { get; set; } // Phase 1: Story Graph branching edges
    public DbSet<Entities.SetSlotAlternateEntity> SetSlotAlternates { get; set; } // Sets page: "Plan B" tracks per slot
    public DbSet<Entities.TransitionEntity> Transitions { get; set; } // Epic #517 / FO1a: unified transition store
    public DbSet<Entities.TrackLyricsEntity> TrackLyrics { get; set; } // #676: looked-up lyrics
    public DbSet<Entities.MixNudgeEntity> MixNudges { get; set; } // corrections by ear, for each pair of tracks
    public DbSet<Entities.TransitionPlayEntity> TransitionPlays { get; set; } // Epic #517 / FO3f (#534): passive play log
    public DbSet<Entities.MixRecipeEntity> MixRecipes { get; set; } // Phase 1: reusable branching patterns
    public DbSet<Entities.EventProfileEntity> EventProfiles { get; set; } // Phase 1: event context for a set
    public DbSet<Entities.TrackCrowdProfileEntity> TrackCrowdProfiles { get; set; } // Phase 1: persisted CrowdProfileVector

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (!optionsBuilder.IsConfigured)
        {
            var appData = SLSKDONET.Data.OrbitPaths.RoamingRoot;
            var dbPath = SLSKDONET.Data.OrbitPaths.LibraryDbPath;
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            // Phase 1B/0: Enable WAL Mode and Busy Timeout for better concurrency
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                DefaultTimeout = 10000 // 10 seconds busy timeout
            }.ToString();

            optionsBuilder.UseSqlite(connectionString, options =>
            {
                options.CommandTimeout(30); // 30 second timeout for long operations
                // EF Core 10 changed collection .Contains() translation from a single JSON parameter
                // (json_each) to padded scalar parameters IN (@p0..@pN), which regresses large
                // hashFilter queries (e.g. 9k genre hashes) ~26x; keep the single-parameter path.
                options.UseParameterizedCollectionMode(ParameterTranslationMode.Parameter);
            })
            // Issue #45: apply WAL mode + PRAGMAs before any EF Core operation runs
            .AddInterceptors(SharedWalModeInterceptor)
            .ConfigureWarnings(warnings =>
            {
                // Suppress this warning since we use runtime schema patching via SchemaMigratorService
                // instead of code-first migrations for flexibility
                warnings.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning);
            });
        }
    }

    /// <summary>
    /// Phase 1B: Configures SQLite connection with WAL mode and optimal settings.
    /// Called by DatabaseService.InitAsync during startup.
    /// </summary>
    public void ConfigureSqliteOptimizations(System.Data.Common.DbConnection connection)
    {
        if (connection is not SqliteConnection sqliteConnection) return;

        if (sqliteConnection.State != System.Data.ConnectionState.Open)
            sqliteConnection.Open();

        using var command = connection.CreateCommand();

        // Phase 1B: Enable Write-Ahead Logging
        command.CommandText = "PRAGMA journal_mode=WAL;";
        var result = command.ExecuteScalar()?.ToString();
        Serilog.Log.Information("[Phase 1B] Journal mode set to: {Mode}", result);

        // Set synchronous mode to NORMAL (safe with WAL, much faster than FULL)
        command.CommandText = "PRAGMA synchronous=NORMAL;";
        command.ExecuteNonQuery();

        // Sprint 5C Hardening: Explicit busy timeout
        command.CommandText = "PRAGMA busy_timeout = 5000;";
        command.ExecuteNonQuery();

        // Increase cache size to 10MB (default is ~2MB)
        command.CommandText = "PRAGMA cache_size=-10000;"; // Negative = KB
        command.ExecuteNonQuery();

        // Auto-checkpoint at 1000 pages (~4MB)
        command.CommandText = "PRAGMA wal_autocheckpoint=1000;";
        command.ExecuteNonQuery();

        Serilog.Log.Information("[Phase 1B] SQLite WAL mode enabled successfully");
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Phase 0B: Map PlaylistJobEntity to "Projects" table (terminology unification)
        modelBuilder.Entity<PlaylistJobEntity>().ToTable("Projects");

        // Configure PlaylistJob -> PlaylistTrack relationship. Optional so soft-delete query
        // filter on PlaylistJobEntity does not suppress tracks on ignored-filter queries.
        modelBuilder.Entity<PlaylistJobEntity>()
            .HasMany(j => j.Tracks)
            .WithOne(t => t.Job)
            .HasForeignKey(t => t.PlaylistId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Cascade);

        // Phase 0: Composite Indexing for Library Performance
        // Searching by Artist + Title is the #1 query.
        modelBuilder.Entity<TrackEntity>()
            .HasIndex(t => new { t.Artist, t.Title })
            .HasDatabaseName("IX_Tracks_Artist_Title");

        // Navigation properties on TrackEntity are not used via context.Tracks queries.
        // Ignoring them prevents EF Core from generating shadow FK columns that don't
        // exist in the legacy Tracks table.
        modelBuilder.Entity<TrackEntity>()
            .Ignore(t => t.AudioFeatures)
            .Ignore(t => t.TechnicalDetails)
            .Ignore(t => t.Job);

        // Phase 0: Fast Lookup Index for Orchestration
        modelBuilder.Entity<TrackEntity>()
            .HasIndex(t => t.GlobalId)
            .IsUnique();

        // Phase 1A: Add Query Indexes
        modelBuilder.Entity<PlaylistTrackEntity>()
            .HasIndex(t => t.PlaylistId)
            .HasDatabaseName("IX_PlaylistTrack_PlaylistId");

        modelBuilder.Entity<PlaylistTrackEntity>()
            .HasIndex(t => t.Status)
            .HasDatabaseName("IX_PlaylistTrack_Status");

        // Data Integrity: Add index for sync checks
        modelBuilder.Entity<PlaylistTrackEntity>()
            .HasIndex(t => t.TrackUniqueHash);

        modelBuilder.Entity<PlaylistJobEntity>()
            .HasIndex(j => j.CreatedAt)
            .HasDatabaseName("IX_PlaylistJob_CreatedAt");

        // PF1 (#607): Default "All Tracks" sort is AddedAt DESC; without this index every
        // GetPagedAllTracksAsync call performs a full table scan + temp B-tree sort.
        modelBuilder.Entity<LibraryEntryEntity>()
            .HasIndex(e => e.AddedAt)
            .IsDescending()
            .HasDatabaseName("IX_LibraryEntries_AddedAt");

        modelBuilder.Entity<Entities.MetadataLookupCacheEntity>()
            .HasKey(e => new { e.Provider, e.CacheKey });
        modelBuilder.Entity<Entities.MetadataProvenanceEntity>()
            .HasKey(e => new { e.TrackUniqueHash, e.Field });

        modelBuilder.Entity<Entities.RekordboxExportCueSyncEntity>()
            .HasIndex(e => new { e.TargetPath, e.TrackUniqueHash })
            .IsUnique()
            .HasDatabaseName("IX_RekordboxExportCueSync_TargetPath_Hash");

        // Intake (#632): enums stored as text so the raw-SQL patch and the model agree.
        modelBuilder.Entity<Entities.IntakeSessionEntity>().Property(e => e.Status).HasConversion<string>();
        modelBuilder.Entity<Entities.IntakeItemEntity>().Property(e => e.Status).HasConversion<string>();
        modelBuilder.Entity<Entities.IntakeItemEntity>().Property(e => e.Lane).HasConversion<string>();
        modelBuilder.Entity<Entities.IntakeItemEntity>().Property(e => e.Action).HasConversion<string>();
        modelBuilder.Entity<Entities.IntakeItemEntity>().Property(e => e.MatchKind).HasConversion<string>();
        modelBuilder.Entity<Entities.IntakeItemEntity>()
            .HasIndex(e => new { e.SessionId, e.SourcePath })
            .IsUnique()
            .HasDatabaseName("IX_IntakeItems_SessionId_SourcePath");

        // Playlist Folders: nested tree, self-referencing parent
        modelBuilder.Entity<PlaylistFolderEntity>()
            .HasOne<PlaylistFolderEntity>()
            .WithMany()
            .HasForeignKey(f => f.ParentFolderId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PlaylistJobEntity>()
            .HasOne<PlaylistFolderEntity>()
            .WithMany()
            .HasForeignKey(j => j.FolderId)
            .OnDelete(DeleteBehavior.SetNull);

        // Phase 1B: Centralize Status Enum (using EF Core's built-in converter)
        modelBuilder
            .Entity<PlaylistTrackEntity>()
            .Property(e => e.Status)
            .HasConversion<string>();

        modelBuilder
            .Entity<TrackEntity>()
            .Property(e => e.AvailabilityState)
            .HasConversion<string>();

        modelBuilder
            .Entity<PlaylistTrackEntity>()
            .Property(e => e.AvailabilityState)
            .HasConversion<string>();

        modelBuilder
            .Entity<LibraryEntryEntity>()
            .Property(e => e.AvailabilityState)
            .HasConversion<string>();

        // Phase 1C: Implement Global Query Filter for Soft Deletes
        modelBuilder.Entity<PlaylistJobEntity>().HasQueryFilter(j => !j.IsDeleted);
        // Playlist Activity Logs (optional navigation to match PlaylistJobEntity global query filter)
        modelBuilder.Entity<PlaylistJobEntity>()
            .HasMany<PlaylistActivityLogEntity>()
            .WithOne(l => l.Job)
            .HasForeignKey(l => l.PlaylistId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Cascade);

        // Phase 1: Enrichment Task Indexes
        modelBuilder.Entity<Entities.EnrichmentTaskEntity>()
            .HasIndex(e => e.Status)
            .HasDatabaseName("IX_EnrichmentTasks_Status");

        modelBuilder.Entity<Entities.EnrichmentTaskEntity>()
            .HasIndex(e => new { e.Status, e.CreatedAt })
            .HasDatabaseName("IX_EnrichmentTasks_Status_CreatedAt");

        // Phase 1: Track Technical Details 1:1 Relationship
        modelBuilder.Entity<Entities.TrackTechnicalEntity>()
            .HasOne(t => t.PlaylistTrack)
            .WithOne(p => p.TechnicalDetails)
            .HasForeignKey<Entities.TrackTechnicalEntity>(t => t.PlaylistTrackId)
            .OnDelete(DeleteBehavior.Cascade);

        // AI Brain Relationships

        // 1. Valid Join Target: AudioFeatures must have Unique Hash
        modelBuilder.Entity<AudioFeaturesEntity>()
            .HasIndex(af => af.TrackUniqueHash)
            .IsUnique();

        modelBuilder.Entity<AudioFeaturesEntity>()
            .HasAlternateKey(af => af.TrackUniqueHash);

        // 2. LibraryEntry -> AudioFeatures (1:1)
        modelBuilder.Entity<LibraryEntryEntity>()
            .HasOne(e => e.AudioFeatures)
            .WithOne()
            .HasForeignKey<AudioFeaturesEntity>(af => af.TrackUniqueHash)
            .HasPrincipalKey<LibraryEntryEntity>(le => le.UniqueHash)
            .OnDelete(DeleteBehavior.Cascade);

        // 2b. LibraryEntry alternate key for Guid-based references
        modelBuilder.Entity<LibraryEntryEntity>()
            .HasAlternateKey(e => e.Id);

        // 3. PlaylistTrack -> AudioFeatures (Many:1 Lookup)
        modelBuilder.Entity<PlaylistTrackEntity>()
            .HasOne(pt => pt.AudioFeatures)
            .WithMany()
            .HasForeignKey(pt => pt.TrackUniqueHash)
            .HasPrincipalKey(af => af.TrackUniqueHash)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.NoAction);

        // 4. SetList -> SetTrack (1:Many)
        modelBuilder.Entity<Entities.SetListEntity>()
            .HasMany(s => s.Tracks)
            .WithOne(t => t.SetList)
            .HasForeignKey(t => t.SetListId)
            .OnDelete(DeleteBehavior.Cascade);

        // 4b. SetTrack -> LibraryEntry (optional, via LibraryId Guid)
        modelBuilder.Entity<Entities.SetTrackEntity>()
            .HasOne(t => t.Library)
            .WithMany()
            .HasForeignKey(t => t.LibraryId)
            .HasPrincipalKey(e => e.Id)
            .IsRequired(false);

        modelBuilder.Entity<Entities.SetTrackEntity>()
            .Property(e => e.TransitionType)
            .HasConversion<string>();

        // Phase 5: Stem Preferences (1:1 with LibraryEntry)
        modelBuilder.Entity<Entities.StemPreferenceEntity>()
            .HasOne(p => p.LibraryEntry)
            .WithOne()
            .HasForeignKey<Entities.StemPreferenceEntity>(p => p.TrackUniqueHash)
            .HasPrincipalKey<LibraryEntryEntity>(e => e.UniqueHash)
            .OnDelete(DeleteBehavior.Cascade);
        // Phase 17+: CuePoint index for fast track lookups
        modelBuilder.Entity<Entities.CuePointEntity>()
            .HasIndex(c => c.TrackUniqueHash)
            .HasDatabaseName("IX_CuePoints_TrackUniqueHash");

        modelBuilder.Entity<Entities.CuePointEntity>()
            .HasIndex(c => new { c.TrackUniqueHash, c.IsAutoGenerated })
            .HasDatabaseName("IX_CuePoints_TrackHash_AutoGenerated");

        modelBuilder.Entity<Entities.CueSetProtectionEntity>()
            .HasKey(p => p.TrackUniqueHash);

        modelBuilder.Entity<FrequentSource>()
            .HasKey(f => new { f.SourceUsername, f.FolderPath });

        modelBuilder.Entity<FrequentSource>()
            .HasIndex(f => new { f.IsPinned, f.IsFriend, f.DownloadCount, f.LastDownloadedAtUtc })
            .HasDatabaseName("IX_FrequentSources_Rank");

        modelBuilder.Entity<PrefetchQueueItem>()
            .HasIndex(p => new { p.SourceUsername, p.Status })
            .HasDatabaseName("IX_PrefetchQueue_Source_Status");

        modelBuilder.Entity<PrefetchQueueItem>()
            .HasIndex(p => p.EnqueuedAtUtc)
            .HasDatabaseName("IX_PrefetchQueue_EnqueuedAt");

        // ── Phase 2: Knowledge Lifecycle ──────────────────────────────────
        // TransitionKnowledge: hot lookup paths for the Transition Agent's scans and the
        // Bridge Finder's 1-2 hop traversal.
        modelBuilder.Entity<Entities.TransitionKnowledgeEntity>()
            .HasIndex(e => e.SourceTrackId)
            .HasDatabaseName("IX_TransitionKnowledge_SourceTrackId");
        modelBuilder.Entity<Entities.TransitionKnowledgeEntity>()
            .HasIndex(e => e.TargetTrackId)
            .HasDatabaseName("IX_TransitionKnowledge_TargetTrackId");
        modelBuilder.Entity<Entities.TransitionKnowledgeEntity>()
            .HasIndex(e => new { e.SourceTrackId, e.TargetTrackId, e.SourceCueId, e.TargetCueId, e.TransitionType })
            .IsUnique()
            .HasDatabaseName("IX_TransitionKnowledge_Edge");

        // TransitionEvidence -> TransitionKnowledge (cascade: evidence dies with its edge).
        modelBuilder.Entity<Entities.TransitionEvidenceEntity>()
            .HasOne<Entities.TransitionKnowledgeEntity>()
            .WithMany()
            .HasForeignKey(e => e.TransitionKnowledgeId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Entities.TransitionEvidenceEntity>()
            .HasIndex(e => e.TransitionKnowledgeId)
            .HasDatabaseName("IX_TransitionEvidence_KnowledgeId");

        modelBuilder.Entity<Entities.TransitionCandidateEntity>()
            .HasIndex(e => new { e.SourceTrackId, e.TargetTrackId })
            .HasDatabaseName("IX_TransitionCandidates_Source_Target");
        modelBuilder.Entity<Entities.TransitionCandidateEntity>()
            .HasIndex(e => e.IdempotencyKey)
            .IsUnique()
            .HasDatabaseName("IX_TransitionCandidates_IdempotencyKey");

        // PerformanceSession -> PerformanceSessionTrack (cascade).
        modelBuilder.Entity<Entities.PerformanceSessionEntity>()
            .HasMany(s => s.Tracks)
            .WithOne()
            .HasForeignKey(t => t.SessionId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Entities.PerformanceSessionTrackEntity>()
            .HasIndex(e => new { e.SessionId, e.SequenceOrder })
            .HasDatabaseName("IX_PerformanceSessionTracks_Session_Sequence");

        // ── Phase 1: UI data model ───────────────────────────────────────
        modelBuilder.Entity<Entities.TransitionTemplateEntity>()
            .HasIndex(t => t.Name)
            .HasDatabaseName("IX_TransitionTemplates_Name");

        modelBuilder.Entity<Entities.SetStoryEdgeEntity>()
            .HasOne<Entities.SetListEntity>()
            .WithMany()
            .HasForeignKey(e => e.SetProjectId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Entities.SetStoryEdgeEntity>()
            .HasIndex(e => new { e.SetProjectId, e.FromSlotId, e.ToSlotId })
            .HasDatabaseName("IX_SetStoryEdges_Set_From_To");

        // Sets page: Plan B alternates belong to a slot (raw-SQL patch in SchemaMigratorService).
        modelBuilder.Entity<Entities.SetSlotAlternateEntity>()
            .HasOne<Entities.SetTrackEntity>()
            .WithMany()
            .HasForeignKey(a => a.SlotId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Entities.SetSlotAlternateEntity>()
            .HasIndex(a => a.SlotId)
            .HasDatabaseName("IX_SetSlotAlternates_SlotId");

        // Epic #517 / FO1a (#518): unified transition store (playlist + set scopes + track-pair fallback).
        modelBuilder.Entity<Entities.TransitionEntity>(e =>
        {
            e.HasIndex(t => new { t.ScopeKind, t.ScopeId, t.OutgoingItemId, t.IncomingItemId })
                .IsUnique()
                .HasDatabaseName("IX_Transitions_ScopePair");
            e.HasIndex(t => new { t.OutgoingTrackHash, t.IncomingTrackHash, t.UpdatedAtUtc })
                .HasDatabaseName("IX_Transitions_TrackPair");
            e.HasIndex(t => t.ScopeId)
                .HasDatabaseName("IX_Transitions_ScopeId");
        });

        // Epic #517 / FO3f (#534): passive log of mixed pairs (separate from Transitions).
        modelBuilder.Entity<Entities.TransitionPlayEntity>(e =>
        {
            e.HasIndex(p => new { p.OutgoingTrackHash, p.IncomingTrackHash, p.PlayedAtUtc })
                .HasDatabaseName("IX_TransitionPlays_PairTime");
        });

        modelBuilder.Entity<Entities.EventProfileEntity>()
            .HasIndex(e => e.Name)
            .HasDatabaseName("IX_EventProfiles_Name");
    }
}

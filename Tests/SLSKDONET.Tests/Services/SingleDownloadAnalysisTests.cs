using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Cueing;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.AutoDownload;
using SLSKDONET.Services.Diagnostics;
using SLSKDONET.Services.Embeddings;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Models;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Services;

public class SingleDownloadAnalysisTests
{
    private sealed class TestDbContextFactory : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new();
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDbContext());
    }

    [Fact]
    public async Task SingleDownloadCompleted_IndexesBeforeRequestingAnalysis_AndAnalyzesTrack()
    {
        var hash = $"single-{Guid.NewGuid():N}";
        var tempFile = Path.GetTempFileName();
        var order = new ConcurrentQueue<string>();
        var completed = new TaskCompletionSource<TrackAnalysisCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var eventBus = new EventBusService();
            var dbFactory = new TestDbContextFactory();
            var config = new AppConfig { AnalyzeNewDownloads = true };
            var databaseService = CreateDatabaseService();

            var libraryMock = new Mock<ILibraryService>();
            libraryMock
                .Setup(l => l.AddTrackToLibraryIndexAsync(It.IsAny<PlaylistTrack>(), It.IsAny<string>()))
                .Returns(async (PlaylistTrack track, string path) =>
                {
                    order.Enqueue("index");
                    await using var db = new AppDbContext();
                    db.LibraryEntries.Add(new LibraryEntryEntity
                    {
                        Id = Guid.NewGuid(),
                        UniqueHash = track.TrackUniqueHash,
                        Artist = track.Artist,
                        Title = track.Title,
                        Album = track.Album,
                        FilePath = path,
                        Format = "mp3",
                        AddedAt = DateTime.UtcNow,
                    });
                    await db.SaveChangesAsync();
                });

            var audioAnalysisMock = new Mock<IAudioAnalysisService>();
            audioAnalysisMock
                .Setup(a => a.AnalyzeFileAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<IProgress<(int Percent, string Step)>>(),
                    It.IsAny<string?>(),
                    It.IsAny<AnalysisEngine>(),
                    It.IsAny<AnalysisAudioEngine>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (string path, string trackHash, IProgress<(int Percent, string Step)>? _, string? __, AnalysisEngine ___, AnalysisAudioEngine ____, CancellationToken _____) =>
                {
                    await using var db = new AppDbContext();
                    var entry = await db.LibraryEntries.FirstOrDefaultAsync(e => e.UniqueHash == trackHash);
                    if (entry != null)
                    {
                        entry.BPM = 128.0;
                        entry.MusicalKey = "8A";
                        await db.SaveChangesAsync();
                    }
                    return new AudioAnalysisEntity
                    {
                        Id = Guid.NewGuid(),
                        TrackUniqueHash = trackHash,
                        AnalyzedAt = DateTime.UtcNow,
                    };
                });

            var structureJob = new AnalyzeTrackStructureJob(
                databaseService,
                CreateUninitialized<CueGenerationService>(),
                Mock.Of<IPhraseAlignmentService>(),
                Mock.Of<IEmbeddingExtractionService>(),
                CreateUninitialized<EnergyAnalysisService>(),
                eventBus,
                NullLogger<AnalyzeTrackStructureJob>.Instance);

            using var analysisQueue = new AnalysisQueueService(
                eventBus,
                NullLogger<AnalysisQueueService>.Instance,
                dbFactory,
                audioAnalysisMock.Object,
                structureJob,
                corruptionScanner: null,
                config: config);

            using var subReq = eventBus.GetEvent<TrackAnalysisRequestedEvent>()
                .Subscribe(e => { if (e.TrackGlobalId == hash) order.Enqueue("request"); });
            using var subDone = eventBus.GetEvent<TrackAnalysisCompletedEvent>()
                .Subscribe(e => { if (e.TrackGlobalId == hash) completed.TrySetResult(e); });

            var manager = CreateDownloadManager(eventBus, config, databaseService, libraryMock.Object);
            var track = new PlaylistTrack
            {
                Id = Guid.NewGuid(),
                PlaylistId = Guid.Empty,
                Artist = "Bicep",
                Title = "Glue",
                TrackUniqueHash = hash,
                ResolvedFilePath = tempFile,
                Status = TrackStatus.Missing,
                AvailabilityState = TrackAvailabilityState.Downloading,
            };
            var ctx = new DownloadContext(track);

            await manager.UpdateStateAsync(ctx, PlaylistTrackState.Completed);
            var evt = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(new[] { "index", "request" }, order.ToArray());
            Assert.True(evt.Success, evt.ErrorMessage);
            audioAnalysisMock.Verify(a => a.AnalyzeFileAsync(
                tempFile, hash,
                It.IsAny<IProgress<(int Percent, string Step)>>(),
                It.IsAny<string?>(),
                It.IsAny<AnalysisEngine>(),
                It.IsAny<AnalysisAudioEngine>(),
                It.IsAny<CancellationToken>()), Times.Once);

            await using var verifyDb = new AppDbContext();
            var saved = await verifyDb.LibraryEntries.FirstOrDefaultAsync(e => e.UniqueHash == hash);
            Assert.NotNull(saved);
            Assert.Equal(128.0, saved!.BPM);
            Assert.Equal("8A", saved.MusicalKey);
        }
        finally
        {
            File.Delete(tempFile);
            await using var cleanupDb = new AppDbContext();
            await cleanupDb.LibraryEntries.Where(e => e.UniqueHash == hash).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task SingleDownloadCompleted_WhenAnalyzeNewDownloadsIsOff_IndexesWithoutRequestingAnalysis()
    {
        var hash = $"single-off-{Guid.NewGuid():N}";
        var tempFile = Path.GetTempFileName();
        var requested = false;

        try
        {
            var eventBus = new EventBusService();
            var config = new AppConfig { AnalyzeNewDownloads = false };
            var libraryMock = new Mock<ILibraryService>();
            libraryMock
                .Setup(l => l.AddTrackToLibraryIndexAsync(It.IsAny<PlaylistTrack>(), It.IsAny<string>()))
                .Returns(Task.CompletedTask);

            using var subReq = eventBus.GetEvent<TrackAnalysisRequestedEvent>()
                .Subscribe(e => { if (e.TrackGlobalId == hash) requested = true; });

            var manager = CreateDownloadManager(eventBus, config, CreateDatabaseService(), libraryMock.Object);
            var ctx = new DownloadContext(new PlaylistTrack
            {
                Id = Guid.NewGuid(),
                PlaylistId = Guid.Empty,
                Artist = "Bicep",
                Title = "Apricots",
                TrackUniqueHash = hash,
                ResolvedFilePath = tempFile,
                Status = TrackStatus.Missing,
                AvailabilityState = TrackAvailabilityState.Downloading,
            });

            await manager.UpdateStateAsync(ctx, PlaylistTrackState.Completed);

            libraryMock.Verify(l => l.AddTrackToLibraryIndexAsync(It.IsAny<PlaylistTrack>(), tempFile), Times.Once);
            Assert.False(requested);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task AnalysisQueue_RetriesOnceAfterFileIngestionCompleted_WhenTrackNotYetIndexed()
    {
        var hash = $"retry-{Guid.NewGuid():N}";
        var tempFile = Path.GetTempFileName();
        var completed = new TaskCompletionSource<TrackAnalysisCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var eventBus = new EventBusService();
            var dbFactory = new TestDbContextFactory();
            var config = new AppConfig();
            var databaseService = CreateDatabaseService();
            var audioAnalysisMock = CreateAudioAnalysisMock();
            var structureJob = CreateStructureJob(databaseService, eventBus);

            using var analysisQueue = new AnalysisQueueService(
                eventBus,
                NullLogger<AnalysisQueueService>.Instance,
                dbFactory,
                audioAnalysisMock.Object,
                structureJob,
                corruptionScanner: null,
                config: config)
            {
                // Long enough that a slow CI runner can't time the wait out; only the ingestion
                // event below may end it.
                IndexRetryTimeout = TimeSpan.FromSeconds(30),
            };

            // Index the track only once the queue has really missed it and started waiting, so the
            // test always goes down the retry path (a fixed sleep raced on slow runners).
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            analysisQueue.WaitingForIndexForTest = h => { if (h == hash) waiting.TrySetResult(); };

            using var subDone = eventBus.GetEvent<TrackAnalysisCompletedEvent>()
                .Subscribe(e => { if (e.TrackGlobalId == hash) completed.TrySetResult(e); });

            eventBus.Publish(new TrackAnalysisRequestedEvent(hash, AnalysisTier.Tier1, IsHighPriority: true));

            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await using (var db = new AppDbContext())
            {
                db.LibraryEntries.Add(new LibraryEntryEntity
                {
                    Id = Guid.NewGuid(),
                    UniqueHash = hash,
                    Artist = "Artist",
                    Title = "Delayed Index",
                    FilePath = tempFile,
                    Format = "mp3",
                    AddedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }
            eventBus.Publish(new FileIngestionCompletedEvent(hash, Guid.NewGuid(), tempFile, DateTime.UtcNow));

            var evt = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(evt.Success, evt.ErrorMessage);
            audioAnalysisMock.Verify(a => a.AnalyzeFileAsync(
                tempFile, hash,
                It.IsAny<IProgress<(int Percent, string Step)>>(),
                It.IsAny<string?>(),
                It.IsAny<AnalysisEngine>(),
                It.IsAny<AnalysisAudioEngine>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            File.Delete(tempFile);
            await using var cleanupDb = new AppDbContext();
            await cleanupDb.LibraryEntries.Where(e => e.UniqueHash == hash).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task AnalysisQueue_UsesEventFilePathFallback_WhenDbHasNoEntryYet()
    {
        var hash = $"fallback-{Guid.NewGuid():N}";
        var tempFile = Path.GetTempFileName();
        var completed = new TaskCompletionSource<TrackAnalysisCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var eventBus = new EventBusService();
            var dbFactory = new TestDbContextFactory();
            var config = new AppConfig();
            var databaseService = CreateDatabaseService();
            var audioAnalysisMock = CreateAudioAnalysisMock();
            var structureJob = CreateStructureJob(databaseService, eventBus);

            using var analysisQueue = new AnalysisQueueService(
                eventBus,
                NullLogger<AnalysisQueueService>.Instance,
                dbFactory,
                audioAnalysisMock.Object,
                structureJob,
                corruptionScanner: null,
                config: config);

            using var subDone = eventBus.GetEvent<TrackAnalysisCompletedEvent>()
                .Subscribe(e => { if (e.TrackGlobalId == hash) completed.TrySetResult(e); });

            eventBus.Publish(new TrackAnalysisRequestedEvent(hash, AnalysisTier.Tier1, IsHighPriority: true, FilePath: tempFile));

            var evt = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(evt.Success, evt.ErrorMessage);
            audioAnalysisMock.Verify(a => a.AnalyzeFileAsync(
                tempFile, hash,
                It.IsAny<IProgress<(int Percent, string Step)>>(),
                It.IsAny<string?>(),
                It.IsAny<AnalysisEngine>(),
                It.IsAny<AnalysisAudioEngine>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task AnalysisQueue_UnresolvableTrack_SurfacesWarningToastAndFailureEvents()
    {
        var hash = $"missing-{Guid.NewGuid():N}";
        var eventBus = new EventBusService();
        var dbFactory = new TestDbContextFactory();
        var completed = new TaskCompletionSource<TrackAnalysisCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource<TrackAnalysisFailedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toast = new TaskCompletionSource<ToastRequestedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var analysisQueue = new AnalysisQueueService(
            eventBus,
            NullLogger<AnalysisQueueService>.Instance,
            dbFactory,
            CreateAudioAnalysisMock().Object,
            CreateStructureJob(CreateDatabaseService(), eventBus),
            corruptionScanner: null,
            config: new AppConfig())
        {
            IndexRetryTimeout = TimeSpan.FromMilliseconds(40)
        };

        using var subFailed = eventBus.GetEvent<TrackAnalysisFailedEvent>()
            .Subscribe(e => { if (e.TrackGlobalId == hash) failed.TrySetResult(e); });
        using var subDone = eventBus.GetEvent<TrackAnalysisCompletedEvent>()
            .Subscribe(e => { if (e.TrackGlobalId == hash) completed.TrySetResult(e); });
        using var subToast = eventBus.GetEvent<ToastRequestedEvent>()
            .Subscribe(e => { if (e.Type == SLSKDONET.Views.NotificationType.Warning && e.Title.Contains("Analysis skipped", StringComparison.Ordinal)) toast.TrySetResult(e); });

        eventBus.Publish(new TrackAnalysisRequestedEvent(hash));

        var doneEvt = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var failedEvt = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var toastEvt = await toast.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(doneEvt.Success);
        Assert.Contains("Track file not found", failedEvt.Error);
        Assert.Equal(SLSKDONET.Views.NotificationType.Warning, toastEvt.Type);
    }

    private static Mock<IAudioAnalysisService> CreateAudioAnalysisMock()
    {
        var mock = new Mock<IAudioAnalysisService>();
        mock.Setup(a => a.AnalyzeFileAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<IProgress<(int Percent, string Step)>>(),
                It.IsAny<string?>(),
                It.IsAny<AnalysisEngine>(),
                It.IsAny<AnalysisAudioEngine>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string trackHash, IProgress<(int Percent, string Step)>? _, string? __, AnalysisEngine ___, AnalysisAudioEngine ____, CancellationToken _____) =>
                new AudioAnalysisEntity
                {
                    Id = Guid.NewGuid(),
                    TrackUniqueHash = trackHash,
                    AnalyzedAt = DateTime.UtcNow,
                });
        return mock;
    }

    private static AnalyzeTrackStructureJob CreateStructureJob(DatabaseService databaseService, IEventBus eventBus) =>
        new(
            databaseService,
            CreateUninitialized<CueGenerationService>(),
            Mock.Of<IPhraseAlignmentService>(),
            Mock.Of<IEmbeddingExtractionService>(),
            CreateUninitialized<EnergyAnalysisService>(),
            eventBus,
            NullLogger<AnalyzeTrackStructureJob>.Instance);

    private static DownloadManager CreateDownloadManager(
        EventBusService eventBus,
        AppConfig config,
        DatabaseService databaseService,
        ILibraryService libraryService)
    {
        var configManager = new ConfigManager();
        var formatter = new FileNameFormatter();
        var fileWrite = new Mock<IFileWriteService>();
        var soulseek = new Mock<ISoulseekAdapter>();
        var networkHealth = new Mock<INetworkHealthService>();
        var prefetchVerifier = new PrefetchVerifier(
            NullLogger<PrefetchVerifier>.Instance,
            config,
            databaseService);
        var pathProvider = new PathProviderService(config, formatter, NullLogger<PathProviderService>.Instance);
        var crashJournal = new CrashRecoveryJournal(NullLogger<CrashRecoveryJournal>.Instance);
        var peerReliability = new PeerReliabilityService(databaseService);

        return new DownloadManager(
            NullLogger<DownloadManager>.Instance,
            config,
            configManager,
            soulseek.Object,
            formatter,
            databaseService,
            libraryService,
            eventBus,
            CreateUninitialized<DownloadDiscoveryService>(),
            CreateUninitialized<AutoSearchService>(),
            pathProvider,
            fileWrite.Object,
            prefetchVerifier,
            crashJournal,
            peerReliability,
            networkHealth.Object,
            new Mock<ITrackAuditLogger>().Object);
    }

    private static DatabaseService CreateDatabaseService()
    {
        var schemaMigrator = new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance);
        var trackRepository = new TrackRepository(NullLogger<TrackRepository>.Instance);
        var fileWrite = new Mock<IFileWriteService>();

        return new DatabaseService(
            NullLogger<DatabaseService>.Instance,
            schemaMigrator,
            trackRepository,
            fileWrite.Object);
    }

    private static T CreateUninitialized<T>() where T : class
        => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}

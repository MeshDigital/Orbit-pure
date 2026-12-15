using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Library;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// The whole-library loads that view models start from their constructors must not run their
/// database work on the calling (UI) thread: together they kept ORBIT's window away for seconds.
/// </summary>
[Collection(NonParallelCollection.Name)]
public sealed class StartupLoadThreadTests
{
    [Fact]
    public async Task WholeLibraryLoads_DoNotQueryOnTheCallingThread()
    {
        using var scope = new FreshDatabaseScope();
        await using (var db = new AppDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            var playlist = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "Set", SourceType = "Test", DestinationFolder = "x" };
            db.Projects.Add(playlist);
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "gone1", Artist = "A", Title = "1", FilePath = "/no/such/1.flac", Genres = "Techno" });
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "gone2", Artist = "B", Title = "2", FilePath = "/no/such/2.flac", Genres = "House" });
            await db.SaveChangesAsync();
        }

        var database = new DatabaseService(
            NullLogger<DatabaseService>.Instance,
            new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance),
            new TrackRepository(NullLogger<TrackRepository>.Instance),
            new Mock<IFileWriteService>().Object);
        var library = new LibraryService(
            NullLogger<LibraryService>.Instance, database, new AppConfig(), new EventBusService(), new LibraryCacheService());
        using var genres = new LibraryGenreIndex(new ContextFactory(), eventBus: null, NullLogger<LibraryGenreIndex>.Instance);

        Task<List<PlaylistJob>>? playlists = null;
        Task<LifecycleSnapshot>? snapshot = null;
        Task? index = null;
        var queryThreads = new ConcurrentBag<int>();
        var caller = new Thread(() =>
        {
            playlists = library.LoadAllPlaylistJobsAsync();
            snapshot = new LifecycleProjectionService(library).ComputeSnapshotAsync();
            index = genres.BuildAsync();
        });

        using (new QueryThreadRecorder(queryThreads))
        {
            caller.Start();
            caller.Join();
            await Task.WhenAll(playlists!, snapshot!, index!);
        }

        Assert.NotEmpty(queryThreads);
        Assert.DoesNotContain(caller.ManagedThreadId, queryThreads);
        Assert.Single(await playlists!);
        Assert.Equal(2, (await snapshot!).Metrics.StaleIndexed);
        Assert.True(genres.IsReady);

        // Missing files are still logged, now in one transaction.
        await using var check = new AppDbContext();
        Assert.Equal(2, await check.ActivityLogs.CountAsync(l => l.Action == "ingestion_missing_detected"));
    }

    [Fact]
    public async Task GenreIndex_SecondCaller_WaitsForTheRunningBuild()
    {
        // The dashboard asks for the index while the Library page is already building it; it used to
        // get "done" back at once and read an empty tree.
        using var scope = new FreshDatabaseScope();
        await using (var db = new AppDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "h", Artist = "A", Title = "1", FilePath = "/1.flac", Genres = "Techno" });
            await db.SaveChangesAsync();
        }
        using var gate = new ManualResetEventSlim();
        using var index = new LibraryGenreIndex(new ContextFactory(gate), eventBus: null, NullLogger<LibraryGenreIndex>.Instance);

        var first = Task.Run(() => index.BuildAsync());
        Assert.True(SpinWait.SpinUntil(() => index.IsBuilding, TimeSpan.FromSeconds(30)));
        var second = index.BuildAsync();

        Assert.False(second.IsCompleted);
        gate.Set();
        await second;
        Assert.Single(index.GetTree());
        await first;
    }

    private sealed class ContextFactory(ManualResetEventSlim? gate = null) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext()
        {
            gate?.Wait();
            return new AppDbContext();
        }
    }

    /// <summary>Records the thread of every EF Core command while it is alive.</summary>
    private sealed class QueryThreadRecorder : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly ConcurrentBag<int> _threads;
        private readonly List<IDisposable> _subscriptions = new();

        public QueryThreadRecorder(ConcurrentBag<int> threads)
        {
            _threads = threads;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == DbLoggerCategory.Name)
                lock (_subscriptions) _subscriptions.Add(listener.Subscribe(this));
        }

        public void OnNext(KeyValuePair<string, object?> e)
        {
            if (e.Key == Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuting.Name)
                _threads.Add(Environment.CurrentManagedThreadId);
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose()
        {
            lock (_subscriptions) _subscriptions.ForEach(s => s.Dispose());
        }
    }
}

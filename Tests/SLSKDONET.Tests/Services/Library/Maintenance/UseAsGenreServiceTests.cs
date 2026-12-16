using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Tests.Helpers;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.Services.Library.Maintenance;

[Collection(NonParallelCollection.Name)]
public sealed class UseAsGenreServiceTests : IDisposable
{
    private readonly FreshDatabaseScope _dbScope = new();
    private readonly string? _prevProfileDir;
    private readonly ServiceProvider _provider;

    public UseAsGenreServiceTests()
    {
        _prevProfileDir = Environment.GetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable);
        Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _dbScope.Directory);

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        _provider = services.BuildServiceProvider();

        using var db = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
        db.Database.EnsureCreated();

        _provider.GetRequiredService<CrashRecoveryJournal>().InitAsync().GetAwaiter().GetResult();
        SLSKDONET.App.ActivatePostDbEventListeners(_provider);
    }

    public void Dispose()
    {
        _provider.Dispose();
        Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _prevProfileDir);
        _dbScope.Dispose();
    }

    private async Task<ToastRequestedEvent> PublishAndWaitToastAsync(string trackHash)
    {
        var bus = _provider.GetRequiredService<IEventBus>();
        var tcs = new TaskCompletionSource<ToastRequestedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = bus.GetEvent<ToastRequestedEvent>().Subscribe(t => tcs.TrySetResult(t));

        bus.Publish(new UseAsGenreRequestedEvent(trackHash));

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(completed == tcs.Task, "Timed out waiting for ToastRequestedEvent from UseAsGenreService.");
        return await tcs.Task;
    }

    [Fact]
    public async Task UseAsGenre_WithRealServiceRegistration_UpdatesDbAndFileAndShowsToast()
    {
        var hash = "use-as-genre-" + Guid.NewGuid().ToString("N");
        var audioPath = Path.Combine(_dbScope.Directory, "track.aiff");
        AiffTestFiles.WriteAiff(audioPath, bits: 16, sampleRate: 44100, seconds: 1.5,
            new AiffTestFiles.Tags("Track Title", "Track Artist"));

        var dbFactory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.LibraryEntries.Add(new LibraryEntryEntity
            {
                UniqueHash = hash,
                Artist = "Track Artist",
                Title = "Track Title",
                FilePath = audioPath,
            });
            db.AudioFeatures.Add(new AudioFeaturesEntity
            {
                TrackUniqueHash = hash,
                TopStyle = "Electronic---Drum n Bass",
            });
            await db.SaveChangesAsync();
        }

        var toast = await PublishAndWaitToastAsync(hash);

        Assert.True(toast.Type == NotificationType.Success, $"Expected Success toast, got {toast.Type}: '{toast.Title}' - '{toast.Message}'");
        Assert.Equal("Genre set", toast.Title);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var entry = await db.LibraryEntries.AsNoTracking().FirstAsync(x => x.UniqueHash == hash);
            Assert.Equal("Drum n Bass", entry.PrimaryGenre);
            Assert.Contains("Drum n Bass", entry.Genres);
        }

        using var tagged = TagLib.File.Create(audioPath);
        Assert.Contains("Drum n Bass", tagged.Tag.Genres);
    }

    [Fact]
    public async Task UseAsGenre_WhenNoAiStyle_PublishesWarningToast()
    {
        var hash = "use-as-genre-nostyle-" + Guid.NewGuid().ToString("N");
        var audioPath = Path.Combine(_dbScope.Directory, "nostyle.aiff");
        AiffTestFiles.WriteAiff(audioPath, bits: 16, sampleRate: 44100, seconds: 0.2);

        var dbFactory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.LibraryEntries.Add(new LibraryEntryEntity
            {
                UniqueHash = hash,
                Artist = "Artist",
                Title = "No Style",
                FilePath = audioPath,
            });
            await db.SaveChangesAsync();
        }

        var toast = await PublishAndWaitToastAsync(hash);

        Assert.Equal(NotificationType.Warning, toast.Type);
        Assert.Contains("style", toast.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UseAsGenre_WhenNoLibraryEntry_PublishesWarningToast()
    {
        var hash = "use-as-genre-missing-" + Guid.NewGuid().ToString("N");

        var dbFactory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.AudioFeatures.Add(new AudioFeaturesEntity
            {
                TrackUniqueHash = hash,
                TopStyle = "Electronic---Techno",
            });
            await db.SaveChangesAsync();
        }

        var toast = await PublishAndWaitToastAsync(hash);

        Assert.Equal(NotificationType.Warning, toast.Type);
        Assert.Contains("library", toast.Message, StringComparison.OrdinalIgnoreCase);
    }
}

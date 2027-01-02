using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Downloads;
using SLSKDONET.Services.Models;
using Xunit;

namespace SLSKDONET.Tests.Services.Downloads;

/// <summary>A real DownloadManager on an isolated profile and database, with a mocked Soulseek client.</summary>
internal sealed class DownloadTestEnv : IDisposable
{
    private readonly string? _prevProfileDir = Environment.GetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable);
    private readonly string? _prevDbPath = Environment.GetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"orbit-places-{Guid.NewGuid():N}");
    private readonly ServiceProvider _provider;

    public Mock<ISoulseekAdapter> Soulseek { get; } = new();
    public DownloadManager Manager { get; }
    public AppConfig Config { get; }
    public IEventBus Bus => _provider.GetRequiredService<IEventBus>();

    public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

    /// <summary>The peer reliability record the download manager writes to.</summary>
    public PeerReliabilityService Peers => _provider.GetRequiredService<PeerReliabilityService>();

    public DownloadTestEnv()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _dir);
        Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, Path.Combine(_dir, "library.db"));

        Soulseek.SetupGet(s => s.IsConnected).Returns(true);
        Soulseek.SetupGet(s => s.IsLoggedIn).Returns(true);
        Soulseek.Setup(s => s.RefreshShareStateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Soulseek.Setup(s => s.StreamResultsAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<(int?, int?)>(), It.IsAny<DownloadMode>(),
                It.IsAny<SearchExecutionProfile?>(), It.IsAny<CancellationToken>(), It.IsAny<SearchScopeKind>()))
            .Returns((string _, IEnumerable<string>? formats, (int?, int?) _, DownloadMode _, SearchExecutionProfile? profile, CancellationToken ct, SearchScopeKind _) =>
                Results(Search?.Invoke(formats?.ToList() ?? new List<string>(), profile) ?? SearchResults, ct));

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        services.Replace(ServiceDescriptor.Singleton(Soulseek.Object));
        _provider = services.BuildServiceProvider();
        _provider.GetRequiredService<DatabaseService>().InitAsync().GetAwaiter().GetResult();
        _provider.GetRequiredService<CrashRecoveryJournal>().InitAsync().GetAwaiter().GetResult();

        var config = Config = _provider.GetRequiredService<AppConfig>();
        config.DownloadDirectory = Path.Combine(_dir, "Downloads");
        config.MaxConcurrentDownloads = 1;
        config.StallTimeoutSeconds = 1; // the heartbeat that gives the place back ticks every second
        config.CheckForDuplicates = false;
        config.AnalyzeNewDownloads = false;
        config.EnableHedgedDownloadFailover = false;
        config.PreferredFormats = new List<string> { "flac" };
        config.MinSearchDurationSeconds = 0;

        Manager = _provider.GetRequiredService<DownloadManager>();
        Manager.SamePeerRetryDelay = TimeSpan.Zero;
        Manager.GivePlaceBackAfter = TimeSpan.FromMilliseconds(100);
    }

    /// <summary>When set, what a search with these formats finds; it may report its replies to the profile like the adapter does.</summary>
    public Func<List<string>, SearchExecutionProfile?, List<Track>>? Search { get; set; }

    /// <summary>What every search finds.</summary>
    public List<Track> SearchResults { get; } = new();

    private static async IAsyncEnumerable<Track> Results(List<Track> tracks, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        foreach (var track in tracks.ToList())
        {
            ct.ThrowIfCancellationRequested();
            yield return track;
        }
    }

    public Task QueueAsync(string peer, bool withSource = true) => Manager.QueueTracksAsync(new List<PlaylistTrack>
    {
        new()
        {
            Id = Guid.NewGuid(),
            TrackUniqueHash = $"{peer}-{Guid.NewGuid():N}",
            Artist = "Artist",
            Title = $"Title from {peer}",
            Status = TrackStatus.Missing,
            Priority = 0, // asked for by the user, not a background import
            ChosenSource = !withSource ? null : new Track
            {
                Artist = "Artist", Title = $"Title from {peer}", Username = peer, Filename = $@"@@music\{peer}.flac",
                Size = 30_000_000, Bitrate = 1000, Format = "flac", Length = 240, HasFreeUploadSlot = peer != "slow",
            },
        },
    });

    public void Dispose()
    {
        try
        {
            Manager.StopAsync().GetAwaiter().GetResult();
            _provider.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        finally
        {
            Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _prevProfileDir);
            Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, _prevDbPath);
            try { Directory.Delete(_dir, recursive: true); }
            catch (IOException) { /* a file still held by SQLite; the temp folder is cleaned by the OS */ }
        }
    }
}

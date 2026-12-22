using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Embeddings;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Library;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;

/// <summary>
/// SNAP_ONLY=churn: how much the UI thread works while analysis runs with the Library open. A
/// library about the size of a real one (46 playlists, one of 335 tracks, ~6,300 embeddings), the
/// big playlist open with a track selected, then every 3 s what finishing one track does: its
/// embedding is synced through the real EmbeddingExtractionService and its file is re-filed
/// ("library files relocated"). Prints the time spent running UI-thread work, the longest single
/// run, and how often the Library reloaded. Nothing goes online.
/// </summary>
static partial class AppSnapshots
{
    public static void Churn(string temp, int width, int height, Action pump)
    {
        var profile = Path.Combine(temp, "churn-profile");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));

        var counts = new ConcurrentDictionary<string, int>();
        Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(new CountingSink(counts)).CreateLogger();

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        var provider = services.BuildServiceProvider();
        typeof(SLSKDONET.App).GetProperty(nameof(SLSKDONET.App.Services))!.SetValue(Application.Current, provider);

        Wait(Task.Run(() => provider.GetRequiredService<DatabaseService>().InitAsync()), pump);
        Seed(profile);
        var (big, churnHashes) = SeedScale(profile);

        var config = provider.GetRequiredService<AppConfig>();
        (config.WindowWidth, config.WindowHeight) = (width, height);
        var main = provider.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = main, Width = width, Height = height };
        window.Show();
        main.IsInitializing = false;
        WorkstationSnapshots.Settle(pump, 500);
        main.ConnectionViewModel.IsLoginOverlayVisible = false;
        WorkstationSnapshots.Settle(pump, 2500);

        provider.GetRequiredService<INavigationService>().NavigateTo("Library");
        WorkstationSnapshots.Settle(pump, 2500);
        var library = provider.GetRequiredService<LibraryViewModel>();
        library.Projects.SelectedProject = library.Projects.AllProjects.First(p => p.Id == big);
        WorkstationSnapshots.Settle(pump, 4000);
        var first = (PlaylistTrackViewModel)library.Tracks.FilteredTracks[0]!;
        first.IsSelected = true;
        if (!library.Tracks.SelectedTracks.Contains(first)) library.Tracks.SelectedTracks.Add(first);
        WorkstationSnapshots.Settle(pump, 4000);
        // CHURN_MIX=1: Mix mode on, as DJs prepping a set run it; its transition badges ask the
        // similarity index for every track's embedding.
        if (Environment.GetEnvironmentVariable("CHURN_MIX") == "1")
        {
            library.Tracks.IsMixModeEnabled = true;
            WorkstationSnapshots.Settle(pump, 4000);
        }

        var embeddings = provider.GetRequiredService<IEmbeddingExtractionService>();
        var bus = provider.GetRequiredService<IEventBus>();
        counts.Clear();

        // 10 tracks "finish analysis", 3 s apart, while the UI thread is pumped and timed.
        var busy = TimeSpan.Zero;
        var longest = TimeSpan.Zero;
        var rendering = TimeSpan.Zero;
        var runs = 0;
        var clock = Stopwatch.StartNew();
        var next = TimeSpan.Zero;
        var finished = 0;
        while (clock.Elapsed < TimeSpan.FromSeconds(33))
        {
            if (finished < churnHashes.Length && clock.Elapsed >= next)
            {
                var hash = churnHashes[finished++];
                _ = Task.Run(async () =>
                {
                    await embeddings.SyncEmbeddingAsync(hash);
                    bus.Publish(new SLSKDONET.Events.LibraryUpdatedEvent("library files relocated"));
                });
                next += TimeSpan.FromSeconds(3);
            }

            // App work and the headless renderer are timed apart: drawing a frame in software on
            // every pump is the test's cost, not the app's.
            var run = Stopwatch.StartNew();
            Dispatcher.UIThread.RunJobs();
            run.Stop();
            busy += run.Elapsed;
            if (run.Elapsed > longest) longest = run.Elapsed;
            runs++;
            var render = Stopwatch.StartNew();
            AvaloniaHeadlessPlatformTick();
            rendering += render.Elapsed;
            Thread.Sleep(10);
        }

        Console.WriteLine($"CHURN tracks finished: {finished} in {clock.Elapsed.TotalSeconds:F0} s");
        Console.WriteLine($"CHURN UI thread busy: {busy.TotalMilliseconds:F0} ms, longest single run: {longest.TotalMilliseconds:F0} ms ({runs} pumps)");
        Console.WriteLine($"CHURN headless rendering (not counted above): {rendering.TotalMilliseconds:F0} ms");
        foreach (var (what, n) in counts.OrderBy(kv => kv.Key))
            Console.WriteLine($"CHURN {what}: {n}");
        window.Close();
    }

    private static void AvaloniaHeadlessPlatformTick() => Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();

    /// <summary>Grows the seed to about the size of a real library; returns the big playlist and the tracks that "finish analysis".</summary>
    private static (Guid Big, string[] Churn) SeedScale(string profile)
    {
        var folder = Path.Combine(profile, "Music");
        var rng = new Random(7);
        float[] Vector(int dim) => Enumerable.Range(0, dim).Select(_ => (float)rng.NextDouble()).ToArray();

        using var db = new AppDbContext();
        var big = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "Wob wob n Bass 2026", SourceType = "Manual", TotalTracks = 335, CreatedAt = DateTime.UtcNow.AddDays(-2) };
        db.Projects.Add(big);
        for (int p = 0; p < 41; p++)
            db.Projects.Add(new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = $"Crate {p:00}", SourceType = "Manual", TotalTracks = 0, CreatedAt = DateTime.UtcNow.AddDays(-30 - p) });

        // ~6,300 embeddings in the sizes a real library mixes: 1280-D (older), 512-D (CLAP), 8-D (synthesised).
        var churn = new string[10];
        for (int i = 0; i < 6300; i++)
        {
            var hash = $"x{i}";
            var dim = i < 3900 ? 1280 : i < 4600 ? 512 : 8;
            var path = Path.Combine(folder, $"x{i}.flac");
            db.LibraryEntries.Add(new LibraryEntryEntity
            {
                UniqueHash = hash, Artist = $"Artist {i % 400}", Title = $"Track {i}", FilePath = path, Format = "flac", Bitrate = 987,
                DurationSeconds = 300, CanonicalDuration = 300_000, BPM = 170 + i % 10, MusicalKey = "8A", AvailabilityState = TrackAvailabilityState.Ready,
                AnalysisStatus = AnalysisStatus.Completed, AddedAt = DateTime.UtcNow.AddHours(-i),
            });
            db.AudioAnalysis.Add(new AudioAnalysisEntity { TrackUniqueHash = hash, VectorEmbeddingJson = JsonSerializer.Serialize(Vector(dim)) });
            if (i < 335)
                db.PlaylistTracks.Add(new PlaylistTrackEntity
                {
                    Id = Guid.NewGuid(), PlaylistId = big.Id, TrackUniqueHash = hash, Artist = $"Artist {i % 400}", Title = $"Track {i}", SortOrder = i,
                    BPM = 170 + i % 10, MusicalKey = "8A", ResolvedFilePath = path, Format = "flac", Bitrate = 987, Status = TrackStatus.Downloaded,
                    AvailabilityState = TrackAvailabilityState.Ready, CanonicalDuration = 300_000, AddedAt = DateTime.UtcNow.AddDays(-1), CompletedAt = DateTime.UtcNow.AddDays(-1),
                });
            // The tracks that "finish analysis" during the run get a fresh 512-D CLAP embedding to sync.
            if (i >= 6000 && i < 6010)
            {
                churn[i - 6000] = hash;
                db.AudioFeatures.Add(new AudioFeaturesEntity { TrackUniqueHash = hash, Embedding = Vector(512), Bpm = 174, TrackDuration = 300 });
            }
        }
        big.SuccessfulCount = 335;
        db.SaveChanges();
        return (big.Id, churn);
    }

    /// <summary>Counts the log lines that show the Library reloading or the similarity index rebuilding.</summary>
    private sealed class CountingSink : Serilog.Core.ILogEventSink
    {
        private static readonly string[] Watched =
        {
            "Loading projects from database",
            "OnProjectSelected: Switching to project",
            "Loading tracks for project",
            "Building in-memory embedding index",
        };

        private readonly ConcurrentDictionary<string, int> _counts;

        public CountingSink(ConcurrentDictionary<string, int> counts) => _counts = counts;

        public void Emit(Serilog.Events.LogEvent e)
        {
            var text = e.MessageTemplate.Text;
            foreach (var w in Watched)
                if (text.Contains(w, StringComparison.Ordinal))
                    _counts.AddOrUpdate(w, 1, (_, n) => n + 1);
        }
    }
}

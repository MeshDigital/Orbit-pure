using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SLSKDONET.Configuration;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;

/// <summary>
/// A real search and download on Soulseek, in ORBIT's real main window and services, on a throwaway
/// profile and download folder. It logs in with the account given (Soulseek creates a new account on
/// its first login), searches, downloads the best result with the same command as the row's Download
/// button, waits for the file to be filed and analysed, and photographs each step. Sharing is off, so
/// nothing is uploaded. The profile, downloads and a log stay in SNAP_LIVE_DIR for inspection.
/// Opt-in: SNAP_ONLY=live SNAP_LIVE_DIR=... SNAP_SLSK_USER=... SNAP_SLSK_PASS=... [SNAP_QUERY=...]
/// Never point SNAP_LIVE_DIR at a real profile.
/// </summary>
static class LiveSnapshots
{
    public static void Run(string output, int width, int height, Action<Window, string> save, Action pump)
    {
        var root = Required("SNAP_LIVE_DIR");
        var user = Required("SNAP_SLSK_USER");
        var password = Required("SNAP_SLSK_PASS");
        var query = Environment.GetEnvironmentVariable("SNAP_QUERY") ?? "Basstripper In the City";

        var profile = Path.Combine(root, "profile");
        var downloads = Path.Combine(root, "downloads");
        if (Directory.Exists(profile) && Directory.EnumerateFileSystemEntries(profile).Any())
            throw new InvalidOperationException($"{profile} is not empty: use a new SNAP_LIVE_DIR.");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(downloads);
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));

        Log.Logger = new LoggerConfiguration().MinimumLevel.Information()
            .WriteTo.File(Path.Combine(root, "live.log"))
            .CreateLogger();

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        var provider = services.BuildServiceProvider();
        typeof(SLSKDONET.App).GetProperty(nameof(SLSKDONET.App.Services))!.SetValue(Application.Current, provider);
        WaitFor(Task.Run(() => provider.GetRequiredService<DatabaseService>().InitAsync()), pump, TimeSpan.FromMinutes(2), "database");

        var config = provider.GetRequiredService<AppConfig>();
        config.DownloadDirectory = downloads;
        config.EnableLibrarySharing = false; // nothing is offered to other users
        config.RememberPassword = false;     // the password is never written to the profile
        config.AutoConnectEnabled = false;
        (config.WindowWidth, config.WindowHeight) = (width, height);

        var main = provider.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = main, Width = width, Height = height };
        window.Show();
        main.IsInitializing = false;
        main.StatusText = "Ready";
        WorkstationSnapshots.Settle(pump, 500);

        // What the app starts once its window is up: the download engine, filing, analysis.
        var start = (Task)typeof(SLSKDONET.App).GetMethod("StartPostDatabaseServicesAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { provider })!;
        WaitFor(Task.Run(() => start), pump, TimeSpan.FromMinutes(3), "start-up services");

        var n = 0;
        void Shoot(string name, int settleMs = 1500)
        {
            WorkstationSnapshots.Settle(pump, settleMs);
            var path = Path.Combine(output, $"live-{++n:00}-{name}.png");
            save(window, path);
            Say($"photo {Path.GetFileName(path)}");
        }

        // Log in the way the login screen does.
        var connection = main.ConnectionViewModel;
        connection.Username = user;
        var login = connection.LoginAsync(password);
        WaitFor(login, pump, TimeSpan.FromSeconds(60), "login");
        if (!Until(() => connection.IsConnected, pump, TimeSpan.FromSeconds(60)))
            throw new InvalidOperationException($"Not connected to Soulseek after 60 s: {connection.StatusText}");
        connection.IsLoginOverlayVisible = false;
        Say("connected to Soulseek");

        // Search.
        var navigation = provider.GetRequiredService<INavigationService>();
        var search = provider.GetRequiredService<SearchViewModel>();
        navigation.NavigateTo("Search");
        search.SearchQuery = query;
        WorkstationSnapshots.Settle(pump, 500);
        search.UnifiedSearchCommand.Execute(null);
        Until(() => search.SearchResults.Count >= 3, pump, TimeSpan.FromSeconds(20));
        Shoot("search-running");
        Until(() => !search.IsSearching, pump, TimeSpan.FromSeconds(120));
        Shoot("search-results", 2500);
        Say($"results shown: {search.SearchResults.Count}");
        if (search.SearchResults.Count == 0)
            throw new InvalidOperationException("The search found nothing to download.");

        // The pick a user would make: the top row as the grid sorts it (by match), preferring one that
        // is lossless, real and has a free slot. SearchResults itself is in arrival order.
        var ranked = search.SearchResults.OrderByDescending(r => r.MatchConfidence).ToList();
        var pick = ranked.FirstOrDefault(r => r.IsLossless && !r.IsFake && r.SlotFree)
                   ?? ranked.FirstOrDefault(r => !r.IsFake && r.SlotFree)
                   ?? ranked[0];
        Say($"picked: {pick.Filename} | {pick.FormatLabel} {pick.BitrateDisplay} kbps | {pick.DisplaySize} | {pick.PeerSlotText} | match {pick.MatchScoreText}");

        var bus = provider.GetRequiredService<IEventBus>();
        PlaylistTrackState? state = null;
        string? failure = null;
        var analysed = false;
        using var states = bus.GetEvent<TrackStateChangedEvent>().Subscribe(e =>
        {
            state = e.State;
            if (e.Error != null || e.FailureReason != DownloadFailureReason.None) failure = $"{e.FailureReason} {e.Error}";
            Log.Information("LIVE state {State} {Reason} {Error}", e.State, e.FailureReason, e.Error);
        });
        using var analyses = bus.GetEvent<TrackAnalysisCompletedEvent>().Subscribe(e =>
        {
            analysed = true;
            Log.Information("LIVE analysis {Success} {Error}", e.Success, e.ErrorMessage);
        });

        search.DownloadSelectedCommand.Execute(pick).Subscribe(_ => { }, ex => Say($"download command failed: {ex.Message}"));
        WorkstationSnapshots.Settle(pump, 1500);
        navigation.NavigateTo("Projects");
        Shoot("downloads-started");

        var clock = Stopwatch.StartNew();
        var lastPhoto = TimeSpan.Zero;
        PlaylistTrackState? lastState = null;
        while (clock.Elapsed < TimeSpan.FromMinutes(15)
               && state is not (PlaylistTrackState.Completed or PlaylistTrackState.Failed or PlaylistTrackState.Cancelled))
        {
            pump();
            Thread.Sleep(100);
            if (state != lastState) { Say($"state {state} after {clock.Elapsed:mm\\:ss}"); lastState = state; }
            if (clock.Elapsed - lastPhoto > TimeSpan.FromSeconds(20) && n < 8)
            {
                lastPhoto = clock.Elapsed;
                Shoot("downloads-progress", 300);
            }
        }
        Say($"download ended: {state} after {clock.Elapsed:mm\\:ss} {failure}");
        Shoot("downloads-finished", 2500);
        if (state != PlaylistTrackState.Completed) { window.Close(); return; }

        // Filing and analysis run in the background after the download.
        Until(() => analysed, pump, TimeSpan.FromMinutes(6));
        Say(analysed ? "analysis finished" : "analysis did not finish within 6 minutes");
        Shoot("downloads-analysed", 2500);

        var library = provider.GetRequiredService<ILibraryService>();
        var entries = WaitFor(Task.Run(() => library.LoadAllLibraryEntriesAsync()), pump, TimeSpan.FromSeconds(30), "library");
        foreach (var e in entries)
            Say($"library: {e.Artist} - {e.Title} | {e.Format} {e.Bitrate} | BPM {e.BPM} | key {e.MusicalKey} | {e.FilePath}");
        foreach (var file in Directory.EnumerateFiles(downloads, "*", SearchOption.AllDirectories))
            Say($"file: {Path.GetFileName(file)} ({new FileInfo(file).Length / 1048576.0:0.0} MB)");

        navigation.NavigateTo("Library");
        var libraryVm = provider.GetRequiredService<SLSKDONET.ViewModels.LibraryViewModel>();
        libraryVm.Projects.LoadAllTracksCommand.Execute(null);
        Shoot("library", 3000);
        if (entries.FirstOrDefault() is { } track)
        {
            navigation.NavigateTo("CueForge");
            _ = provider.GetRequiredService<CueForgeViewModel>().LoadTrackAsync(track.UniqueHash, track.Title, track.Artist, autoMeasureVocals: false);
            Shoot("cueforge", 6000);
        }

        WaitFor(Task.Run(() => provider.GetRequiredService<ISoulseekAdapter>().DisconnectAsync()), pump, TimeSpan.FromSeconds(20), "disconnect");
        window.Close();
        Log.CloseAndFlush();
    }

    private static string Required(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{name} is required for SNAP_ONLY=live.");

    private static void Say(string text) => Console.WriteLine($"LIVE {DateTime.Now:HH:mm:ss} {text}");

    private static bool Until(Func<bool> condition, Action pump, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > limit) return false;
            pump();
            Thread.Sleep(50);
        }
        return true;
    }

    private static void WaitFor(Task task, Action pump, TimeSpan limit, string what)
    {
        if (!Until(() => task.IsCompleted, pump, limit)) throw new TimeoutException($"{what} took longer than {limit}.");
        task.GetAwaiter().GetResult();
    }

    private static T WaitFor<T>(Task<T> task, Action pump, TimeSpan limit, string what)
    {
        WaitFor((Task)task, pump, limit, what);
        return task.Result;
    }
}

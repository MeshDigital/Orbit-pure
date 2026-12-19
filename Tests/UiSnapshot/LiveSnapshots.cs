using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless;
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
/// SNAP_QUERY takes several searches separated by ';', each searched and downloaded in turn. The log
/// lines "LIVE engine" and "LIVE row" put the engine's state next to what each Downloads row shows.
/// SNAP_RESULTS_DIR=... saves each search's results as a ranking fixture (peers renamed, paths cut to
/// their last three segments); with SNAP_SEARCH_ONLY=1 nothing is downloaded.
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

        var navigation = provider.GetRequiredService<INavigationService>();
        var search = provider.GetRequiredService<SearchViewModel>();
        var bus = provider.GetRequiredService<IEventBus>();
        var downloadCenter = provider.GetRequiredService<SLSKDONET.ViewModels.Downloads.DownloadCenterViewModel>();
        var knownIds = new HashSet<string>();
        var rowStates = new Dictionary<string, string>();
        var analysedCount = 0;
        using var analyses = bus.GetEvent<TrackAnalysisCompletedEvent>().Subscribe(e =>
        {
            Interlocked.Increment(ref analysedCount);
            Log.Information("LIVE analysis {Success} {Error}", e.Success, e.ErrorMessage);
        });

        // One search and download per query (SNAP_QUERY is ';'-separated). The first is photographed
        // step by step; the rest only at their results and the last at its end.
        var queries = query.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var downloaded = 0;
        for (int q = 0; q < queries.Length; q++)
        {
            var first = q == 0;
            var tag = first ? "" : $"-{q + 1}";
            navigation.NavigateTo("Search");
            search.SearchQuery = queries[q];
            WorkstationSnapshots.Settle(pump, 500);
            var searchClock = Stopwatch.StartNew();
            search.UnifiedSearchCommand.Execute(null);
            Until(() => search.SearchResults.Count >= 1, pump, TimeSpan.FromSeconds(30));
            Say($"[{queries[q]}] first result after {searchClock.Elapsed.TotalSeconds:0.0} s");
            if (first) Shoot("search-running");
            // After 5 s without a reply the page says it only listens for late ones (#870).
            if (Until(() => !search.IsSearching || search.StatusText.Contains("listening for late replies"), pump, TimeSpan.FromSeconds(60))
                && search.IsSearching)
            {
                Say($"[{queries[q]}] after {searchClock.Elapsed.TotalSeconds:0.0} s: \"{search.StatusText}\"");
                if (first) Shoot("search-late-replies", 300);
            }
            Until(() => !search.IsSearching, pump, TimeSpan.FromSeconds(120));
            Say($"[{queries[q]}] search done after {searchClock.Elapsed.TotalSeconds:0.0} s: {search.SearchResults.Count} results");
            Shoot($"search-results{tag}", 2500);
            Say($"[{queries[q]}] status: \"{search.StatusText}\"");
            if (first && search.SearchResults.Count > 1) ShootRankingWeights(search, window, pump, output, Shoot);
            var resultsDir = Environment.GetEnvironmentVariable("SNAP_RESULTS_DIR");
            if (!string.IsNullOrWhiteSpace(resultsDir)) SaveResults(resultsDir, queries[q], search);
            if (Environment.GetEnvironmentVariable("SNAP_SEARCH_ONLY") == "1") continue;
            if (search.SearchResults.Count == 0) { Say($"[{queries[q]}] nothing to download"); continue; }

            // The pick a user would make: the top row as the grid sorts it (by match), preferring one that
            // is lossless, real and has a free slot. SearchResults itself is in arrival order.
            var ranked = search.SearchResults.OrderByDescending(r => r.MatchConfidence).ToList();
            var pick = ranked.FirstOrDefault(r => r.IsLossless && !r.IsFake && r.SlotFree)
                       ?? ranked.FirstOrDefault(r => !r.IsFake && r.SlotFree)
                       ?? ranked[0];
            Say($"[{queries[q]}] picked: {pick.DisplayName} | {pick.Filename} | {pick.FormatLabel} {pick.BitrateDisplay} kbps | {pick.DisplaySize} | {pick.PeerSlotText} | match {pick.MatchScoreText}");

            PlaylistTrackState? state = null;
            string? failure = null;
            var analysedBefore = analysedCount;
            // Only this query's download: the first track id the engine reports that no earlier query used.
            string? trackId = null;
            using var states = bus.GetEvent<TrackStateChangedEvent>().Subscribe(e =>
            {
                Log.Information("LIVE engine {Id} {State} {Reason} {Error}", e.TrackGlobalId, e.State, e.FailureReason, e.Error);
                if (trackId == null && knownIds.Add(e.TrackGlobalId)) trackId = e.TrackGlobalId;
                if (e.TrackGlobalId != trackId) return;
                state = e.State;
                if (e.FailureReason != DownloadFailureReason.None) failure = $"{e.FailureReason} {e.Error}";
            });

            search.DownloadSelectedCommand.Execute(pick).Subscribe(_ => { }, ex => Say($"download command failed: {ex.Message}"));
            WorkstationSnapshots.Settle(pump, 1500);
            navigation.NavigateTo("Projects");
            if (first) Shoot("downloads-started");

            var clock = Stopwatch.StartNew();
            var lastPhoto = TimeSpan.Zero;
            PlaylistTrackState? lastState = null;
            while (clock.Elapsed < TimeSpan.FromMinutes(10)
                   && state is not (PlaylistTrackState.Completed or PlaylistTrackState.Failed or PlaylistTrackState.Cancelled))
            {
                pump();
                Thread.Sleep(100);
                LogRowStates(downloadCenter, rowStates);
                if (state != lastState) { Say($"[{queries[q]}] state {state} after {clock.Elapsed:mm\\:ss}"); lastState = state; }
                if (first && clock.Elapsed - lastPhoto > TimeSpan.FromSeconds(20) && n < 8)
                {
                    lastPhoto = clock.Elapsed;
                    Shoot("downloads-progress", 300);
                }
            }
            Say($"[{queries[q]}] download ended: {state} after {clock.Elapsed:mm\\:ss} {failure}");
            if (state != PlaylistTrackState.Completed) { Shoot($"downloads-failed{tag}", 1500); continue; }
            downloaded++;
            var analysisClock = Stopwatch.StartNew();
            var analysed = Until(() => analysedCount > analysedBefore, pump, TimeSpan.FromMinutes(6));
            Say($"[{queries[q]}] analysis {(analysed ? "finished" : "not finished")} after {analysisClock.Elapsed.TotalSeconds:0.0} s");
            if (first || q == queries.Length - 1) Shoot($"downloads-analysed{tag}", 2500);
        }
        if (downloaded == 0) { window.Close(); return; }

        var library = provider.GetRequiredService<ILibraryService>();
        var entries = WaitFor(Task.Run(() => library.LoadAllLibraryEntriesAsync()), pump, TimeSpan.FromSeconds(30), "library");
        foreach (var e in entries)
            Say($"library: {e.Artist} - {e.Title} | {e.Format} {e.Bitrate} | BPM {e.BPM} | key {e.MusicalKey} | {Path.GetFileName(e.FilePath)}");

        // A playlist of everything downloaded, the way "Add to playlist" makes one.
        var playlist = WaitFor(Task.Run(() => library.CreateEmptyPlaylistAsync("Live session")), pump, TimeSpan.FromSeconds(30), "create playlist");
        var playlistTracks = entries.Select(e => new PlaylistTrack
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, Artist = e.Artist, Title = e.Title, Album = e.Album ?? string.Empty, TrackUniqueHash = e.UniqueHash,
            ResolvedFilePath = e.FilePath, Status = TrackStatus.Downloaded, Format = e.Format, Bitrate = e.Bitrate, BPM = e.BPM, MusicalKey = e.MusicalKey,
        }).ToList();
        WaitFor(Task.Run(() => library.AddTracksToProjectAsync(playlistTracks, playlist.Id)), pump, TimeSpan.FromSeconds(30), "add to playlist");
        Say($"playlist 'Live session' with {playlistTracks.Count} tracks");

        void Step(string name, Action open, int settleMs = 2500)
        {
            var clock = Stopwatch.StartNew();
            try { open(); }
            catch (Exception ex) { Say($"step {name} threw {ex.GetType().Name}: {ex.Message}"); }
            Shoot(name, settleMs);
            Say($"step {name} took {clock.Elapsed.TotalSeconds:0.0} s (incl. settle)");
        }

        var libraryVm = provider.GetRequiredService<SLSKDONET.ViewModels.LibraryViewModel>();
        Step("home", () => navigation.NavigateTo("Home"), 4000);
        Step("library-all", () => { navigation.NavigateTo("Library"); libraryVm.Projects.LoadAllTracksCommand.Execute(null); }, 3000);
        Step("library-playlist", () =>
        {
            Until(() => libraryVm.Projects.AllProjects.Any(p => p.Id == playlist.Id), pump, TimeSpan.FromSeconds(10));
            libraryVm.Projects.SelectedProject = libraryVm.Projects.AllProjects.First(p => p.Id == playlist.Id);
        }, 3000);
        Step("library-track", () =>
        {
            var row = (PlaylistTrackViewModel)libraryVm.Tracks.FilteredTracks[0]!;
            row.IsSelected = true;
            if (!libraryVm.Tracks.SelectedTracks.Contains(row)) libraryVm.Tracks.SelectedTracks.Add(row);
        }, 3000);
        Step("analysis", () => navigation.NavigateTo("Analysis"), 3000);

        var cueForge = provider.GetRequiredService<CueForgeViewModel>();
        var firstEntry = entries.First();
        Step("cueforge", () =>
        {
            navigation.NavigateTo("CueForge");
            WaitFor(cueForge.LoadTrackAsync(firstEntry.UniqueHash, firstEntry.Title, firstEntry.Artist, autoMeasureVocals: false), pump, TimeSpan.FromSeconds(60), "Cue Forge load");
        }, 4000);
        Step("cueforge-generated", () => cueForge.AutoGenerateCuesCommand.Execute().Subscribe(_ => { }, ex => Say($"generate cues failed: {ex.Message}")), 5000);

        var mix = provider.GetRequiredService<FlowBuilderViewModel>();
        Step("automix-playlist", () =>
        {
            navigation.NavigateTo("FlowBuilder");
            Until(() => mix.Playlists.Any(p => p.Id == playlist.Id), pump, TimeSpan.FromSeconds(15));
            mix.PickedPlaylist = mix.Playlists.First(p => p.Id == playlist.Id);
        }, 5000);
        Step("automix-transition", () => mix.OpenFirstTransitionCommand.Execute().Subscribe(_ => { }, ex => Say($"open transition failed: {ex.Message}")), 5000);
        Step("users", () => navigation.NavigateTo("Users"), 3000);
        Step("import", () => navigation.NavigateTo("Import"), 2000);

        WaitFor(Task.Run(() => provider.GetRequiredService<ISoulseekAdapter>().DisconnectAsync()), pump, TimeSpan.FromSeconds(20), "disconnect");
        window.Close();
        Log.CloseAndFlush();
    }

    /// <summary>
    /// The Ranking flyout's weights (#884): Quality up and Reliability down must reorder the rows.
    /// Logs the top rows before and after, photographs the page and, if it renders, the flyout.
    /// The weights go back to 1 / 1 / 1 afterwards so the download pick is the usual one.
    /// </summary>
    private static void ShootRankingWeights(SearchViewModel search, Window window, Action pump, string output, Action<string, int> shoot)
    {
        string Top() => string.Join(" | ", search.SearchResultsView.Take(6).Select((r, i) =>
            $"{i + 1}. {r.MatchConfidence:0.0} {r.FormatLabel} {r.BitrateDisplay}k {r.PeerSlotText}"));
        Say($"ranking 1/1/1: {Top()}");

        search.ReliabilityWeight = 0;
        search.BitrateWeight = 3;
        WorkstationSnapshots.Settle(pump, 1500);
        Say($"ranking quality 3, reliability 0: {Top()}");
        shoot("search-ranking-quality", 1000);

        var button = window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => ToolTip.GetTip(b) as string == "Ranking: how results are ordered by Match");
        if (button?.Flyout is Flyout flyout)
        {
            flyout.ShowAt(button);
            WorkstationSnapshots.Settle(pump, 800);
            if (flyout.Content is Control content && TopLevel.GetTopLevel(content) is TopLevel popup && popup != window)
            {
                using var frame = popup.CaptureRenderedFrame();
                if (frame != null)
                {
                    var path = Path.Combine(output, "live-ranking-flyout.png");
                    frame.Save(path);
                    Say($"photo {Path.GetFileName(path)}");
                }
            }
            else Say("ranking flyout did not open in a capturable popup");
            flyout.Hide();
        }
        else Say("ranking button not found");

        search.ReliabilityWeight = 0.5;
        search.BitrateWeight = 0.5;
        search.MatchWeight = 3;
        WorkstationSnapshots.Settle(pump, 1500);
        Say($"ranking match 3, quality 0.5, reliability 0.5: {Top()}");

        search.BitrateWeight = 1;
        search.ReliabilityWeight = 1;
        search.MatchWeight = 1;
        WorkstationSnapshots.Settle(pump, 1500);
        Say($"ranking back to 1/1/1: {Top()}");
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

    /// <summary>
    /// Saves one query's results as a ranking fixture (#868): the raw fields the ranking reads, in the
    /// order the app showed them. Paths keep their last three segments (all the parser reads) and
    /// peers are renamed peer1, peer2, ..., so no share layout or username is written.
    /// </summary>
    private static void SaveResults(string dir, string query, SearchViewModel search)
    {
        Directory.CreateDirectory(dir);
        var peers = new Dictionary<string, string>(StringComparer.Ordinal);
        var shown = search.SearchResults.OrderByDescending(r => r.MatchConfidence).ToList();
        var rows = shown.Select(r =>
        {
            var m = r.RawResult.Model;
            var user = m.Username ?? "";
            if (!peers.TryGetValue(user, out var peer)) peers[user] = peer = $"peer{peers.Count + 1}";
            var segments = (m.Filename ?? "").Split('\\', '/');
            var tail = string.Join('\\', segments.Skip(Math.Max(0, segments.Length - 3)));
            return new
            {
                // A share root ("@@abcde") identifies the peer's client; keep only that it was one.
                path = System.Text.RegularExpressions.Regex.Replace(tail, "^@@[A-Za-z0-9]+", "@@share"),
                peer,
                m.Size, m.Format, m.Length, m.Bitrate, m.SampleRate, m.BitDepth,
                m.HasFreeUploadSlot, m.QueueLength, m.UploadSpeed, m.IsFlagged,
                shownMatch = Math.Round(r.MatchConfidence, 1),
                shownArtist = m.Artist?.StartsWith("@@") == true ? "@@share" : m.Artist, shownTitle = m.Title,
            };
        }).ToList();
        var file = Path.Combine(dir, string.Concat(query.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')) + ".json");
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { query, results = rows },
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Say($"[{query}] saved {rows.Count} results to {file}");
    }

    /// <summary>Logs each Downloads row whose shown state changed, next to the engine's own events.</summary>
    private static void LogRowStates(SLSKDONET.ViewModels.Downloads.DownloadCenterViewModel center, Dictionary<string, string> last)
    {
        foreach (var row in center.HubActiveRows.Concat(center.HubQueuedRows).Concat(center.HubAttentionRows).Concat(center.HubCompletedRows))
        {
            var shown = $"{row.Track.State} | {row.Track.StalledReason} | {(int)(row.Track.Progress / 10) * 10}% | {row.Track.SpeedDisplay}";
            if (last.TryGetValue(row.Track.GlobalId, out var before) && before == shown) continue;
            last[row.Track.GlobalId] = shown;
            Log.Information("LIVE row {Id} {Title}: {Shown}", row.Track.GlobalId, row.Track.Model.Title, shown);
        }
    }
}

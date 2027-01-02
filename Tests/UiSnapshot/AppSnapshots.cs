using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Models.Musical;
using SLSKDONET.Services;
using SLSKDONET.Services.Diagnostics;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Rekordbox;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using SLSKDONET.ViewModels.Diagnostics;
using SLSKDONET.ViewModels.Library;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using SLSKDONET.Views.Avalonia.Dialogs;

/// <summary>
/// ORBIT's real main window, services and navigation on a throwaway profile with a library of 72
/// made-up tracks, opening each page the way the sidebar does. Nothing is played or sent online, and
/// the background services the app starts after its window are left alone.
/// Prints warnings and binding errors per page. Opt-in: SNAP_ONLY=app (SNAP_PAGES=Library,Home to pick,
/// SNAP_THEME=Light for the light theme).
/// </summary>
static partial class AppSnapshots
{
    private const double Duration = 300;

    public static void Run(string output, string temp, int width, int height, Action<Window, string> save, Action pump)
    {
        var profile = Path.Combine(temp, "app-profile");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));

        var problems = new Problems();
        Logger.Sink = problems;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Warning().WriteTo.Sink(problems).CreateLogger();

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        var provider = services.BuildServiceProvider();
        typeof(SLSKDONET.App).GetProperty(nameof(SLSKDONET.App.Services))!.SetValue(Application.Current, provider);

        Wait(Task.Run(() => provider.GetRequiredService<DatabaseService>().InitAsync()), pump);
        var playlist = Seed(profile);

        // Made-up drives: the pictures must not show what is plugged into this computer.
        provider.GetRequiredService<SLSKDONET.Services.IO.ConnectedDrives>().Source = () => new SLSKDONET.Services.IO.ConnectedDrive[]
        {
            new(@"Q:\", "Samsung T7 (Q:)", 1_240_000_000_000, 2_000_000_000_000),
            new(@"R:\", "GIG STICK (R:)", 41_000_000_000, 128_000_000_000),
        };
        provider.GetRequiredService<RecentSearchStore>().Save(new[] { "Netsky Rio", "Calibre Even If", "Sub Focus Solar System" });
        var config = provider.GetRequiredService<AppConfig>();
        config.LabsEnabled = true;
        if (Enum.TryParse<AppThemeChoice>(Environment.GetEnvironmentVariable("SNAP_THEME"), out var theme)) config.Theme = theme;
        SLSKDONET.Views.Avalonia.AppTheme.Apply(config.Theme);
        (config.WindowWidth, config.WindowHeight) = (width, height); // the window restores these after it opens
        var main = provider.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = main, Width = width, Height = height };
        window.Show();
        main.IsInitializing = false;
        main.StatusText = "Ready";
        WorkstationSnapshots.Settle(pump, 500);
        main.ConnectionViewModel.IsLoginOverlayVisible = false; // "Maybe later"
        WorkstationSnapshots.Settle(pump, 2500);
        problems.Report("start");

        var pages = (Environment.GetEnvironmentVariable("SNAP_PAGES")
            ?? "Home,Search,Import,Projects,Users,Library,CueForge,Analysis,Statistics,Intake,Vault,Player,FlowBuilder,Sets,EditLab,Settings,SignIn,Dialogs,Setup,Playing,Deck").Split(',');
        var navigation = provider.GetRequiredService<INavigationService>();
        var n = 0;
        // SNAP_STEPS=playlist,track: of the deeper steps, only these.
        var steps = Environment.GetEnvironmentVariable("SNAP_STEPS")?.Split(',');
        void Shoot(string name, Window? other = null)
        {
            WorkstationSnapshots.Settle(pump, other is null ? 2500 : 1000);
            save(other ?? window, Path.Combine(output, $"app-{++n:00}-{name.ToLowerInvariant()}.png"));
            problems.Report(name);
            foreach (var text in ClippedText.Find(other ?? window, pump)) Console.WriteLine($"TEXT {name} {text}");
        }

        provider.GetRequiredService<MissionControlService>().Start(); // feeds the dashboard's figures
        foreach (var page in pages)
        {
            main.Maintenance?.Duplicates?.Close(); // the Library's last picture leaves it open
            if (page == "SignIn")
            {
                var splash = new SplashScreen();
                splash.Show();
                splash.UpdateStatus("Loading core services…", 35);
                Shoot("Splash", splash);
                splash.Close();
                var connection = main.ConnectionViewModel;
                connection.IsLoginOverlayVisible = true;
                Shoot("SignIn");
                connection.Username = "night_shift";
                provider.GetRequiredService<IEventBus>().Publish(new ConnectionLifecycleStateChangedEvent("LoggingIn", "Disconnected", "login rejected: INVALIDPASS"));
                window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "PasswordBox").Text = "secret"; // made up
                Shoot("SignIn-failed");
                (connection.IsLoginOverlayVisible, connection.StatusText) = (false, "Disconnected");
                continue;
            }
            if (page == "Dialogs")
            {
                foreach (var (name, dialog) in Dialogs(provider, playlist))
                {
                    if (steps != null && !steps.Contains(name)) continue;
                    dialog.Show();
                    if (dialog.DataContext is RekordboxSendViewModel send) ShowDemoPlan(send);
                    Shoot($"Dialog-{name}", dialog);
                    dialog.Close();
                }
                continue;
            }
            if (page is "Setup" or "Playing" or "Deck")
            {
                foreach (var (name, open) in page == "Setup" ? Setup(main, window)
                    : page == "Deck" ? Deck(provider, main, playlist, window) : Playing(provider, main, playlist, window))
                {
                    open();
                    if (_mini is { } mini) Shoot($"{page}-{name}", mini);
                    else Shoot($"{page}-{name}");
                }
                continue;
            }
            navigation.NavigateTo(page);
            Shoot(page);
            foreach (var (name, open) in Deeper(page, provider, window, playlist))
            {
                if (steps != null && !steps.Contains(name)) continue;
                open();
                Shoot($"{page}-{name}");
            }
        }
        window.Close();
    }

    /// <summary>
    /// The same made-up library as a profile the real app can open: setup and tour done, no account, nothing
    /// online. For checks a headless photo can't make (Mica, focus, real rendering).
    /// </summary>
    public static void DemoProfile(string profile, Action pump)
    {
        if (Directory.EnumerateFileSystemEntries(profile).Any())
            throw new InvalidOperationException($"{profile} is not empty; a demo profile needs its own new folder.");
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", null);

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        var provider = services.BuildServiceProvider();
        Wait(Task.Run(() => provider.GetRequiredService<DatabaseService>().InitAsync()), pump);
        Seed(profile);

        var config = provider.GetRequiredService<AppConfig>();
        config.SetupCompleted = config.TourCompleted = config.LabsEnabled = true;
        config.SetupVersion = SLSKDONET.Services.Setup.FirstRunDetector.CurrentSetupVersion;
        config.AutoConnectEnabled = config.EnableUpdateCheck = false;
        provider.GetRequiredService<ConfigManager>().Save(config);
        Console.WriteLine($"Demo profile ready. Start it with: ORBIT.exe --profile \"{profile}\"");
    }

    /// <summary>What a user opens next on a page.</summary>
    private static IEnumerable<(string Name, Action Open)> Deeper(string page, IServiceProvider provider, Window window, Guid playlist)
    {
        var library = provider.GetRequiredService<LibraryViewModel>();
        switch (page)
        {
            case "EditLab":
                var lab = provider.GetRequiredService<SLSKDONET.ViewModels.EditLab.EditLabViewModel>();
                (string, string?, string?, string?) Track(int i)
                {
                    using var db = new AppDbContext();
                    var entry = db.LibraryEntries.First(e => e.UniqueHash == $"t{i}");
                    return (entry.UniqueHash, entry.Title, entry.Artist, entry.FilePath);
                }
                yield return ("blend", () => _ = lab.OpenBlendAsync(Track(0), Track(1)));
                yield return ("blend-stems", () =>
                {
                    // Shown as if both tracks were separated; the files are stand-ins.
                    foreach (var source in lab.Editor.Project.Sources.ToList())
                        lab.Editor.SetStemPaths(source.TrackHash, Enum.GetValues<SLSKDONET.Models.EditLab.EditStem>().ToDictionary(s => s, _ => source.FilePath));
                    lab.BlendUseStems = true;
                    lab.SetBlendMove(SLSKDONET.Models.EditLab.BlendLayer.Vocals, new(0.25, 0.625, 0.5, 1));
                    lab.PixelsPerBar = 24;
                    lab.SeekToBar(lab.Project!.LoopStartBar!.Value + 6);
                });
                break;
            case "Library":
                yield return ("playlist", () => library.Projects.SelectedProject = library.Projects.AllProjects.First(p => p.Id == playlist));
                yield return ("dividers", () =>
                {
                    foreach (var item in window.GetVisualDescendants().OfType<TreeViewItem>().Where(i => i.DataContext is PlaylistTreeFolderNodeViewModel).ToList()) item.IsExpanded = true;
                });
                yield return ("track", () => Select(1));
                yield return ("tracks", () => Select(3));
                yield return ("mix", () => library.Tracks.IsMixModeEnabled = true);
                yield return ("all", () => { library.Tracks.IsMixModeEnabled = false; library.Projects.LoadAllTracksCommand.Execute(null); });
                yield return ("liked", () => library.ShowLikedTracksCommand.Execute(null));
                yield return ("most-played", () => library.SmartPlaylists.SmartPlaylists.First(l => l.Name == "Most played").OpenCommand!.Execute(null));
                yield return ("smart", () => library.SmartPlaylists.SmartPlaylists.First(l => l.Name == "Fast and loud").OpenCommand!.Execute(null));
                yield return ("folders", () => library.OpenSourcesCommand.Execute(null));
                yield return ("health", () => { library.IsSourcesOpen = false; library.OpenLibraryHealthCommand.Execute(null); });
                yield return ("imports", () => { library.CloseLibraryHealthCommand.Execute(null); library.ViewHistoryCommand.Execute(null); });
                yield return ("deleted", () => { library.CloseImportHistoryCommand.Execute(null); library.LoadDeletedProjectsCommand.Execute(null); });
                yield return ("orphans", () => { library.CloseRemovalHistoryCommand.Execute(null); library.SyncPhysicalLibraryCommand.Execute(null); });
                yield return ("maintenance", () => { library.CloseOrphanedTracksCommand.Execute(null); library.OpenLibraryMaintenanceCommand.Execute(null); });
                yield return ("duplicates", () => library.FindExactDuplicatesCommand.Execute(null));
                void Select(int count)
                {
                    library.Tracks.SelectedTracks.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        var track = (PlaylistTrackViewModel)library.Tracks.FilteredTracks[i]!;
                        track.IsSelected = true; // the list follows this, as after a click
                        if (!library.Tracks.SelectedTracks.Contains(track)) library.Tracks.SelectedTracks.Add(track);
                    }
                }
                break;
            case "Search":
                // Results from users with and without a free upload slot (#848: said in words).
                var search = provider.GetRequiredService<SearchViewModel>();
                yield return ("results", () =>
                {
                    search.SearchQuery = "Sub Focus Solar System";
                    // As ranked results arrive: a mix of formats, versions, speeds and queues.
                    var rows = new[]
                    {
                        ("dnb_vault", "Solar System", "flac", 950, 42_000_000L, 300, true, 0, 2_412_000, 94.0),
                        ("liquid_lab", "Solar System", "flac", 1012, 44_600_000L, 300, true, 3, 1_153_434, 91.0),
                        ("night_shift", "Solar System", "wav", 1411, 52_900_000L, 300, false, 12, 812_000, 86.0),
                        ("vinyl_rips", "Solar System (Extended Mix)", "flac", 987, 51_300_000L, 372, true, 0, 3_904_000, 82.0),
                        ("bassline_archive", "Solar System", "mp3", 320, 12_000_000L, 300, true, 1, 640_000, 77.0),
                        ("slowpoke", "Solar System", "flac", 930, 41_100_000L, 300, false, 148, 96_000, 69.0),
                    };
                    foreach (var (user, title, format, bitrate, size, length, free, queue, speed, rank) in rows)
                        search.AddSearchResultForTest(new Track
                        {
                            Artist = "Sub Focus", Title = title, Album = "Evolve",
                            Filename = $@"@@{user}\music\Sub Focus - {title}.{format}", Format = format,
                            Username = user, Bitrate = bitrate, Size = size, Length = length,
                            HasFreeUploadSlot = free, QueueLength = queue, UploadSpeed = speed, CurrentRank = rank,
                        });
                });
                break;
            case "Users":
                // People downloading from you, and one person's Uploads tab (demo names, throwaway profile).
                var usersPage = window.GetVisualDescendants().OfType<UsersPage>().First();
                var users = (UsersViewModel)usersPage.DataContext!;
                yield return ("uploads", () =>
                {
                    var db = provider.GetRequiredService<DatabaseService>();
                    var now = DateTime.UtcNow;
                    foreach (var (who, file, outcome, minutes) in new[]
                    {
                        ("dnb_vault", @"Music\Sub Focus - Solar System.flac", UploadHistoryEntity.Completed, 5),
                        ("dnb_vault", @"Music\Sub Focus - Rock It.flac", UploadHistoryEntity.Completed, 9),
                        ("dnb_vault", @"Music\Netsky - Rio.flac", UploadHistoryEntity.Dropped, 14),
                        ("liquid_lab", @"Music\Calibre - Even If.flac", UploadHistoryEntity.Failed, 300),
                    })
                        db.RecordUploadAsync(new UploadHistoryEntity
                        {
                            PeerUsername = who, Filename = file, SizeBytes = 41_000_000, Outcome = outcome,
                            RequestedAtUtc = now.AddMinutes(-minutes - 1), FinishedAtUtc = now.AddMinutes(-minutes),
                        }).GetAwaiter().GetResult();
                    users.IsUploadersListActive = true;
                    _ = users.RefreshUploadersAsync();
                });
                yield return ("uploads-person", () => users.OpenProfileCommand.Execute("dnb_vault").Subscribe());
                yield return ("uploads-drawer", () => users.SelectedProfile!.ToggleInfoPanelCommand.Execute().Subscribe());
                yield return ("uploads-tab", () => usersPage.GetVisualDescendants().OfType<TabControl>()
                    .First(t => t.Items.OfType<TabItem>().Any(i => i.Header as string == "Uploads"))
                    .SelectedIndex = 3);
                break;
            case "CueForge":
                yield return ("loaded", () => _ = provider.GetRequiredService<CueForgeViewModel>().LoadTrackAsync("t0", "Solar System", "Sub Focus", autoMeasureVocals: false));
                var forge = provider.GetRequiredService<CueForgeViewModel>();
                // V2: this playlist's second track with the mix after it, closed, opening, open on every tool tab, and before it.
                yield return ("v2", () =>
                {
                    forge.SetPlaylistContext(new PlaylistJob { Id = playlist, SourceTitle = "Friday DnB warm-up" });
                    forge.IsBrowserOpen = false;
                    forge.Stage!.IsEnabled = true;
                    WorkstationSnapshots.Settle(() => Dispatcher.UIThread.RunJobs(), 1500);
                    var second = forge.BrowserTracks[1];
                    _ = forge.LoadTrackAsync(second.GlobalId, second.Title, second.Artist, autoMeasureVocals: false);
                });
                yield return ("v2-open", () => forge.Stage!.Open());
                foreach (var tool in Enum.GetValues<CueForgeTool>().Skip(1)) yield return ($"v2-{tool}", () => forge.Stage!.Tool = tool);
                yield return ("v2-one", () => { forge.Stage!.ShowsOutgoingOnly = true; forge.Session.SelectedCue = forge.Session.Cues.FirstOrDefault(); });
                yield return ("v2-close", () =>
                {
                    if (forge.Session.Cues.FirstOrDefault(c => c.Name.Contains("Drop")) is not { } drop) return;
                    forge.Session.SelectedCue = drop;
                    forge.WaveformZoom = 24;
                    forge.WaveformScroll = drop.Timestamp / forge.TrackDuration - 0.5 / 24;
                });
                yield return ("v2-one-tracks", () => forge.IsBrowserOpen = true);
                yield return ("v2-good", () =>
                {
                    void Good() { forge.GoodNextTrackCommand.Execute().Subscribe(); WorkstationSnapshots.Settle(() => Dispatcher.UIThread.RunJobs(), 1500); }
                    forge.Stage!.ShowsBoth = true;
                    Good();
                    Good();
                    if (forge.Session.Cues.FirstOrDefault(c => c.Name.Contains("Drop")) is not { } drop) return;
                    drop.Confidence = 0.5; // a drop it barely found
                    Good();
                });
                // Every pad and a row of cues without one; the cue list and the rules open; no cues at all.
                yield return ("v2-full", () =>
                {
                    forge.IsBrowserOpen = false;
                    (forge.Stage!.ShowsBoth, forge.Stage.Tool) = (true, CueForgeTool.Cues);
                    for (var i = 0; i < 9; i++)
                        forge.Session.Cues.Add(new OrbitCue { Name = i % 3 == 0 ? "[VOX IN] a rather long memory cue name" : $"Memory {i}", Timestamp = 20 + i * 25, SlotIndex = -1, Color = "#46DC82" });
                    for (var i = 4; i < 8; i++)
                        forge.Session.Cues.Add(new OrbitCue { Name = $"A long hot cue name {i}", Timestamp = 200 + i * 9, SlotIndex = i, Color = "#46DC82" });
                    forge.Session.SelectedCue = forge.Session.Cues.Last(c => c.SlotIndex < 0);
                });
                yield return ("v2-list", () => Fly("AllCuesButton", true));
                yield return ("v2-rules", () => { Fly("AllCuesButton", false); Fly("RulesButton", true); });
                yield return ("v2-empty", () => { Fly("RulesButton", false); forge.Stage!.ShowsOutgoingOnly = true; forge.ClearCuesCommand.Execute().Subscribe(); });
                void Fly(string name, bool open)
                {
                    var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == name && b.IsEffectivelyVisible);
                    if (open) button.Flyout!.ShowAt(button); else button.Flyout!.Hide();
                }
                yield return ("v2-one-second", () => { forge.IsBrowserOpen = false; forge.Stage!.ShowsIncomingOnly = true; });
                yield return ("v2-back", () => { forge.Stage!.ShowsOutgoingOnly = true; WorkstationSnapshots.Settle(() => Dispatcher.UIThread.RunJobs(), 1500); forge.Stage.ShowsBoth = true; });
                yield return ("v2-before", () => { forge.Stage!.Tool = CueForgeTool.Mix; forge.Stage.MixBeforeCommand.Execute().Subscribe(); });
                yield return ("v2-details", () => forge.Stage!.ShowsCueDetails = true);
                // Each movement between the views, held a third of the way and two thirds.
                foreach (var (name, from, to) in new (string, Action<CueForgeStageViewModel>, Action<CueForgeStageViewModel>)[]
                {
                    ("open", s => s.ShowsOverlap = true, s => s.ShowsBoth = true), ("close", s => s.ShowsBoth = true, s => s.ShowsOverlap = true),
                    ("first", s => s.ShowsBoth = true, s => s.ShowsOutgoingOnly = true), ("second", s => s.ShowsOutgoingOnly = true, s => s.ShowsIncomingOnly = true),
                })
                    foreach (int percent in new[] { 33, 67 })
                        yield return ($"v2-move-{name}-{percent}", () =>
                        {
                            var stage = window.GetVisualDescendants().OfType<FoldingStage>().Single();
                            stage.Transitions = null;
                            from(forge.Stage!);
                            WorkstationSnapshots.Settle(() => Dispatcher.UIThread.RunJobs(), 1500);
                            // A transition that takes an hour stands still; the held step is set by hand.
                            stage.Transitions = new Avalonia.Animation.Transitions { new Avalonia.Animation.DoubleTransition { Property = FoldingStage.StepProperty, Duration = TimeSpan.FromHours(1) } };
                            to(forge.Stage!);
                            stage.HoldAt(percent / 100.0);
                        });
                break;
            case "Analysis":
                var analysis = provider.GetRequiredService<AnalysisPageViewModel>();
                yield return ("todo", () => analysis.ActiveTab = AnalysisTab.ToDo);
                yield return ("queue", () => analysis.ActiveTab = AnalysisTab.Queue);
                yield return ("tracks", () => analysis.ActiveTab = AnalysisTab.Tracks);
                yield return ("insights", () => analysis.ActiveTab = AnalysisTab.Insights);
                break;
            case "FlowBuilder":
                var mix = provider.GetRequiredService<FlowBuilderViewModel>();
                yield return ("playlist", () => mix.PickedPlaylist = mix.Playlists.First(p => p.Id == playlist));
                yield return ("editor", () => mix.OpenFirstTransitionCommand.Execute().Subscribe());
                break;
            case "Home":
                var home = provider.GetRequiredService<HomeViewModel>();
                foreach (var tab in new[] { "Downloaded", "Liked", "Surprise" })
                    yield return (tab, () => home.SelectDiscoverTabCommand.Execute(tab));
                yield return ("continue", () =>
                {
                    home.SelectDiscoverTabCommand.Execute("RecentlyAdded");
                    home.Player.CurrentTrack = new PlaylistTrackViewModel(home.RecentDownloads[1].Model, null, null, provider.GetRequiredService<ArtworkCacheService>());
                });
                home.Player.CurrentTrack = null;
                yield return ("lower", () => window.GetVisualDescendants().OfType<HomePage>().First()
                    .GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd());
                break;
            case "Statistics":
                yield return ("database", () => window.GetVisualDescendants().OfType<StatisticsPage>().First()
                    .GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd());
                break;
            case "Settings":
                var settingsPage = window.GetVisualDescendants().OfType<SettingsPage>().First();
                var tabs = settingsPage.GetVisualDescendants().OfType<TabControl>().First();
                for (int i = 1; i < tabs.ItemCount; i++)
                {
                    var index = i;
                    yield return ($"tab{index}", () => tabs.SelectedIndex = index);
                }
                // Library → Sharing with the download word check on, which shows the trusted list.
                yield return ("sharing-gate", () =>
                {
                    tabs.SelectedIndex = 3;
                    ((SettingsViewModel)settingsPage.DataContext!).DownloadGateEnabled = true;
                    Dispatcher.UIThread.Post(() => settingsPage.GetVisualDescendants().OfType<TextBlock>()
                        .First(t => t.Text == "Trusted people").BringIntoView());
                });
                // Library → Playlist panel: how the Library first opens.
                yield return ("library-start-view", () =>
                {
                    tabs.SelectedIndex = 3;
                    Dispatcher.UIThread.Post(() => settingsPage.GetVisualDescendants().OfType<TextBlock>()
                        .First(t => t.Text == "Open the Library on").BringIntoView());
                });
                break;
        }
    }

    /// <summary>Every step of both wizards and of the tour. Steps are shown, never committed.</summary>
    private static IEnumerable<(string Name, Action Open)> Setup(MainViewModel main, Window window)
    {
        var shell = main.Setup!;
        // MoveTo, not CurrentIndex: it also fills in the last step's summary.
        var moveTo = typeof(SLSKDONET.ViewModels.Setup.SetupWizardViewModel).GetMethod("MoveTo", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        foreach (var mode in new[] { SLSKDONET.ViewModels.Setup.SetupWizardMode.FirstRun, SLSKDONET.ViewModels.Setup.SetupWizardMode.Upgrade })
        {
            shell.OpenWizard(mode);
            var wizard = shell.Wizard!;
            for (int i = 0; i < wizard.Steps.Count; i++)
            {
                var step = i;
                yield return ($"{mode}-{step + 1}", () => moveTo.Invoke(wizard, new object[] { step }));
            }
            typeof(SLSKDONET.ViewModels.Setup.SetupShellViewModel).GetProperty("Wizard")!.SetValue(shell, null);
        }
        yield return ("tour-1", shell.StartTour);
        for (int i = 2; i <= shell.Tour.Count; i++) yield return ($"tour-{i}", shell.Tour.Next);
        shell.Tour.Close(completed: false);
    }

    /// <summary>A track on the player without sound: the player bar, Now Playing and the full-screen player.</summary>
    private static IEnumerable<(string Name, Action Open)> Playing(IServiceProvider provider, MainViewModel main, Guid playlist, Window window)
    {
        var library = provider.GetRequiredService<LibraryViewModel>();
        var navigation = provider.GetRequiredService<INavigationService>();
        var player = main.PlayerViewModel;
        yield return ("library", () => navigation.NavigateTo("Library"));
        yield return ("playlist", () => library.Projects.SelectedProject = library.Projects.AllProjects.First(p => p.Id == playlist));
        yield return ("bar", () =>
        {
            foreach (var track in library.Tracks.FilteredTracks.Cast<PlaylistTrackViewModel>().Take(8)) player.Queue.Add(track);
            player.CurrentTrack = player.Queue[0];
            (player.TrackTitle, player.TrackArtist) = (player.Queue[0].Title, player.Queue[0].Artist); // set on play, which needs a real file
        });
        yield return ("page", () => navigation.NavigateTo("Player"));
        yield return ("expanded", () => player.IsExpandedPlayerOpen = true);
        // The controls and Up next fade out after a few idle seconds while playing (#845: a dark
        // strip stayed where Up next had been). No transition, so the photo shows the end state.
        var fadeables = window.GetVisualDescendants().OfType<ExpandedPlayerView>().First()
            .GetVisualDescendants().OfType<Panel>().Where(p => p.Classes.Contains("fadeable")).ToList();
        yield return ("expanded-idle", () =>
        {
            foreach (var panel in fadeables) { panel.Transitions = null; panel.Classes.Add("idle"); }
        });
        foreach (var panel in fadeables) panel.Classes.Remove("idle");
        yield return ("expanded-no-queue", () => player.IsExpandedQueueVisible = false);
        player.IsExpandedQueueVisible = true;
        player.IsExpandedPlayerOpen = false;
        if (player.IsAmbientMode) player.ToggleAmbientModeCommand.Execute(null); // the idle timer turns it on
    }

    /// <summary>The new player deck through a mix: coming up, starting, at the bass swap, as lanes, narrow.
    /// The engine is not running, so the numbers it would report are set by hand.</summary>
    /// <summary>Set while the photo is of the mini player instead of the main window.</summary>
    private static MiniPlayerWindow? _mini;

    private static IEnumerable<(string Name, Action Open)> Deck(IServiceProvider provider, MainViewModel main, Guid playlist, Window window)
    {
        var library = provider.GetRequiredService<LibraryViewModel>();
        var events = provider.GetRequiredService<IEventBus>();
        var player = main.PlayerViewModel;
        void Set(string name, object? value) => typeof(PlayerViewModel).GetProperty(name)!.SetValue(player, value);
        void SetField(string name, object? value) => typeof(PlayerViewModel)
            .GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(player, value);
        void At(double seconds)
        {
            SetField("_preloadedQueueIndex", (int?)1);
            SetField("_liveMixName", "Drop Handover");
            Set(nameof(PlayerViewModel.DeckNextTrack), player.Queue[1]);
            Set(nameof(PlayerViewModel.LiveMixPositionSeconds), seconds);
            player.Position = (float)((player.LiveMix!.SourceTrigger + seconds) / Duration);
            typeof(PlayerViewModel).GetMethod("UpdateDeck", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(player, null);
        }
        yield return ("library", () => provider.GetRequiredService<INavigationService>().NavigateTo("Library"));
        yield return ("playlist", () => library.Projects.SelectedProject = library.Projects.AllProjects.First(p => p.Id == playlist));
        yield return ("coming-up", () =>
        {
            events.Publish(new PlayerDeckChangedEvent(false));
            player.ClearQueueCommand.Execute(null);
            foreach (var track in library.Tracks.FilteredTracks.Cast<PlaylistTrackViewModel>().Take(8)) player.Queue.Add(track);
            player.CurrentTrack = player.Queue[0];
            (player.TrackTitle, player.TrackArtist) = (player.Queue[0].Title, player.Queue[0].Artist);
            player.IsPlayerVisible = true;
            Set(nameof(PlayerViewModel.IsTrackOpen), true);
            var bar = 4 * 60 / 174.0;
            Set(nameof(PlayerViewModel.LiveMix), new TransitionOverlayModel
            {
                ProjectBpm = 174, OutgoingBpm = 174, IncomingBpm = 174, SourceTrigger = 80 * bar, TargetTrigger = 16 * bar, WindowSeconds = 32 * bar,
                PreSeconds = 20 * bar, PostSeconds = 20 * bar, OutgoingDuration = Duration, IncomingDuration = Duration,
                OutgoingGain = new[] { 1f, 1f, 1f, 0.6f, 0f }, IncomingGain = new[] { 0f, 0.5f, 1f, 1f, 1f },
                Markers = new[] { new OverlayMarker(16 * bar, "Bass swap"), new OverlayMarker(24 * bar, "Drop in") },
            });
            // The engine's side of it, for the nudge buttons.
            var engine = provider.GetRequiredService<IAudioPlayerService>();
            engine.GetType().GetProperty(nameof(IAudioPlayerService.LiveMix))!.SetValue(engine, new SLSKDONET.Services.Audio.LiveMixPlan
            {
                IncomingFilePath = player.Queue[1].Model.ResolvedFilePath ?? "", NudgeMilliseconds = -20, Shape = null!,
            });
            typeof(PlayerViewModel).GetMethod("RaiseNudge", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(player, null);
            At(-40);
        });
        yield return ("starting", () => At(-6));
        yield return ("mixing", () => At(16));
        // As under the mouse: the two waveforms apart.
        yield return ("mixing-split", () => Overlay().Split = 1);
        // The two big views of the same mix, then the lyrics everywhere they show.
        yield return ("mixing-page", () => { Overlay().ClearValue(SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl.SplitProperty); provider.GetRequiredService<INavigationService>().NavigateTo("Player"); });
        yield return ("mixing-full", () => player.IsExpandedPlayerOpen = true);
        var lyrics = player.Lyrics!;
        yield return ("lyrics-full-ask", () => lyrics.IsOpen = true);
        yield return ("lyrics-full", () =>
        {
            At(-40);
            provider.GetRequiredService<AppConfig>().LyricsEnabled = true;
            string[] words = { "City lights are rolling by", "Every window holds a spark", "Take the long way home until the morning comes around", "", "Take me where the night begins", "Hold on" };
            var show = typeof(LyricsViewModel).GetMethod("Show", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            lyrics.IsOpen = false;
            typeof(LyricsViewModel).GetField("_shownHash", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(lyrics, player.CurrentTrack!.Model.TrackUniqueHash);
            lyrics.SetTrack(player.CurrentTrack.Model);
            lyrics.IsOpen = true;
            show.Invoke(lyrics, new object[] { Enumerable.Range(0, 40).Select(i => new LyricLineViewModel(new SLSKDONET.Services.Lyrics.LyricLine(i * 4, words[i % words.Length]), true, _ => { })).ToList(), "" });
            for (int i = 0; i < 20; i++) lyrics.SetPosition(i * 4 + 1);
        });
        yield return ("lyrics-full-narrow", () => window.Width = 900);
        yield return ("lyrics-page", () => { window.Width = 1440; player.IsExpandedPlayerOpen = false; });
        yield return ("lyrics-strip", () => provider.GetRequiredService<INavigationService>().NavigateTo("Library"));
        lyrics.IsOpen = false;
        yield return ("swapped", () => { Overlay().ClearValue(SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl.SplitProperty); At(30); });
        SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl Overlay() => window.GetVisualDescendants().OfType<PlayerDeck>().First()
            .GetVisualDescendants().OfType<SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl>().First();
        yield return ("mini-mixing", () => { At(16); _mini = new MiniPlayerWindow { DataContext = player }; _mini.Show(); });
        yield return ("mini-shade-mixing", () => _mini!.IsShade = true);
        yield return ("mini-shade", () => At(-40));
        yield return ("mini", () => _mini!.IsShade = false);
        _mini?.Close();
        _mini = null;
        yield return ("lanes", () => { At(16); events.Publish(new PlayerDeckChangedEvent(true)); });
        var width = window.Width;
        yield return ("narrow", () => window.Width = 900);
        window.Width = width;
        yield return ("settings", () => provider.GetRequiredService<INavigationService>().NavigateTo("Settings"));
        events.Publish(new PlayerDeckChangedEvent(false));
    }

    /// <summary>The windows DialogService opens, with the same view models.</summary>
    private static IEnumerable<(string Name, Window Dialog)> Dialogs(IServiceProvider provider, Guid playlist)
    {
        var library = provider.GetRequiredService<LibraryViewModel>();
        var playlists = library.Projects.AllProjects.ToList();
        var tracks = Music.Select((m, i) => new PlaylistTrack
        {
            Artist = m.Artist, Title = m.Title, Album = m.Album, BPM = m.Bpm, MusicalKey = m.Key, PrimaryGenre = m.Genre,
            TrackUniqueHash = $"t{i}", ResolvedFilePath = Path.Combine(AppContext.BaseDirectory, $"{i:00}.flac"), Status = TrackStatus.Downloaded,
        }).ToList();
        yield return ("confirm", new ConfirmationDialog("Revert to saved", "This replaces every unsaved cue and loop edit for this track with the saved cues. Ctrl+Z brings them back. Continue?", "Revert", "Keep editing"));
        yield return ("confirm-list", new ConfirmationListDialog("Download again", "These 12 files are damaged. ORBIT downloads them again and keeps the old files until that works.", Music.Select(m => $"{m.Artist} – {m.Title}").ToList(), "Download again", "Cancel"));
        yield return ("remove-track", new RemoveTrackDialog("Sub Focus – Solar System", true, "Friday DnB warm-up"));
        yield return ("prompt", new PromptDialog("Rename playlist", "New name", "Friday DnB warm-up"));
        yield return ("project-picker", new ProjectPickerDialog(playlists, "Compare playlists", "Compare \"Friday DnB warm-up\" with:", "Compare"));
        yield return ("playlist-picker", new PlaylistPickerDialog(new PlaylistPickerViewModel(playlists)));
        yield return ("combine", new CombinePlaylistsDialog(new CombinePlaylistsViewModel(playlists, playlists.Take(2).ToList())));
        yield return ("tags-one", new BatchTagEditDialog(new BatchTagEditViewModel("00.flac", new BatchTagEditSeed { Artist = "Sub Focus", Title = "Solar System", Album = "Evolve", Genre = "Drum & Bass", Year = "2019", Bpm = "174", Key = "8A" })));
        yield return ("tags-many", new BatchTagEditDialog(new BatchTagEditViewModel()));
        yield return ("rename-files", new BulkRenameDialog(new BulkRenameViewModel(12, Music.Select(m => new BulkRenamePreviewTrack { Artist = m.Artist, Title = m.Title, Album = m.Album, Genre = m.Genre, Extension = ".flac" }).ToList())));
        yield return ("move-files", new BulkMoveOrCopyDialog(new BulkMoveOrCopyViewModel(12)));
        yield return ("export", new ExportPlaylistChoiceDialog("Friday DnB warm-up", tracks));
        yield return ("smart-playlist", new CreateSmartPlaylistDialog { DataContext = new CreateSmartPlaylistViewModel() });
        yield return ("smart-crate", new SmartCrateEditorDialog { DataContext = ActivatorUtilities.CreateInstance<SmartCrateEditorViewModel>(provider) });
        yield return ("feedback", new FeedbackDialog(new FeedbackDialogViewModel(provider.GetRequiredService<FeedbackReportService>(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, null, DemoErrors())));
        yield return ("export-mix", new SLSKDONET.Views.Avalonia.Workstation.ExportDialog { DataContext = ActivatorUtilities.CreateInstance<SLSKDONET.ViewModels.Workstation.ExportDialogViewModel>(provider) });
        provider.GetRequiredService<RekordboxLibraryService>().DatabasePathOverride = Path.Combine(AppContext.BaseDirectory, "no-rekordbox", "master.db"); // never this computer's own
        yield return ("rekordbox-send", new RekordboxSendDialog { DataContext = new RekordboxSendViewModel(provider.GetRequiredService<RekordboxSendService>(), "Friday DnB warm-up", tracks, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) });
        yield return ("rekordbox-send-folder", new RekordboxSendDialog { DataContext = new RekordboxSendViewModel(provider.GetRequiredService<RekordboxSendService>(), DemoFolder(tracks), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) });
        yield return ("errors", new ErrorStreamWindow(DemoErrors()));
        yield return ("errors-none", new ErrorStreamWindow(new ErrorLog()));
    }

    private static ErrorLog DemoErrors()
    {
        var log = new ErrorLog();
        void Add(Exception ex) { try { throw ex; } catch (Exception thrown) { log.Add(new AggregateException(thrown), "Unobserved Task Exception", out _); } }
        Add(new InvalidCastException("Specified cast is not valid."));
        for (int i = 0; i < 3; i++) Add(new System.Net.Sockets.SocketException(10055));
        return log;
    }

    private static RekordboxListNode DemoFolder(IReadOnlyList<PlaylistTrack> tracks) => RekordboxListNode.Folder("Summer sets", new[]
    {
        RekordboxListNode.Divider("House"), RekordboxListNode.Playlist("Sunset terrace", tracks.Take(5).ToList()), RekordboxListNode.Playlist("Late night", tracks.Skip(3).ToList()),
        RekordboxListNode.Divider(null), RekordboxListNode.Playlist("Closing", tracks.Take(2).ToList()),
    });

    /// <summary>The comparison as it looks with a Rekordbox library that already has some of the tracks (made up; nothing is read).</summary>
    private static void ShowDemoPlan(RekordboxSendViewModel send)
    {
        for (var i = 0; i < 500 && send.IsBusy; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        var cues = Enumerable.Range(1, 8).Select(n => new RekordboxPlannedCue(n, n * 20_000, 0, 0, null)).ToList();
        var theirs = cues.Take(3).Select(c => new RekordboxDbCue(c.Kind, c.InMsec + 900, 0, 0, null)).ToList();
        var known = new RekordboxCollectionTrack("1", "", null, null, null, null, null, null, null, null, null, null, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var items = Music.Take(8).Select((m, i) => new RekordboxSendItem
        {
            Track = new PlaylistTrack { Artist = m.Artist, Title = m.Title, TrackUniqueHash = $"t{i}", ResolvedFilePath = $"{i:00}.flac" },
            Label = $"{m.Artist} – {m.Title}", Known = i is 1 or 4 ? null : known, OurCues = cues,
            TheirCues = i == 5 ? cues.Select(c => new RekordboxDbCue(c.Kind, c.InMsec, 0, 0, null)).ToList() : i is 1 or 4 ? Array.Empty<RekordboxDbCue>() : theirs,
            Verdict = i == 0 ? GridVerdict.Orbit : i == 2 ? GridVerdict.Rekordbox : GridVerdict.Same,
            Grid = i == 0 ? RekordboxGridChoice.Orbit : i == 2 ? RekordboxGridChoice.Rekordbox : RekordboxGridChoice.Nothing,
        }).ToList();
        var hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(RekordboxSendViewModel).GetField("_plan", hidden)!.SetValue(send, new RekordboxSendPlan("Friday DnB warm-up", items.Select(i => i.Track).ToList(), items) { PlaylistExists = true, PlaylistDiffers = true, Folder = send.Heading.Contains("folder") ? DemoFolder(items.Select(i => i.Track).ToList()) : null,
            FolderChanges = new[] { ("Summer sets", RekordboxListKind.Folder, true), ("Sunset terrace", RekordboxListKind.Playlist, false), ("Late night", RekordboxListKind.Playlist, true), ("Closing", RekordboxListKind.Playlist, true) }
                .Select(c => new RekordboxListChange(c.Item2, c.Item1, "1", "root", c.Item2 == RekordboxListKind.Folder, c.Item3, !c.Item3, false, false, true, 0, 0, 0, Array.Empty<string>())).ToList() });
        var refresh = typeof(RekordboxSendViewModel).GetMethod("Refresh", hidden)!;
        send.Rows.Clear();
        foreach (var row in items.Select(i => new RekordboxSendRow(i, () => refresh.Invoke(send, null), () => send.ReplaceOwnCues)).OrderBy(r => r.Order)) send.Rows.Add(row);
        refresh.Invoke(send, null);
    }

    private static void Wait(Task task, Action pump)
    {
        while (!task.IsCompleted) pump();
        task.GetAwaiter().GetResult();
    }

    private static readonly (string Artist, string Title, string Album, double Bpm, string Key, string Genre, int Energy)[] Music =
    {
        ("Sub Focus", "Solar System", "Evolve", 174, "8A", "Drum & Bass", 8),
        ("Netsky", "Rio", "Second Nature", 174, "9A", "Liquid Drum & Bass", 7),
        ("Wilkinson", "Afterglow", "Lazers Not Included", 174, "10A", "Drum & Bass", 7),
        ("Camo & Krooked", "Ember", "Mosaik", 172, "9A", "Neurofunk", 8),
        ("Chase & Status", "Baddadan", "2 Ruff", 174, "5A", "Drum & Bass", 9),
        ("Bicep", "Glue", "Bicep", 130, "4A", "Breaks", 6),
        ("Overmono", "So U Kno", "Good Lies", 136, "2B", "UK Garage", 7),
        ("Four Tet", "Baby", "Sixteen Oceans", 124, "11B", "House", 5),
        ("Fred again.. & Swedish House Mafia", "Turn On The Lights again.. (feat. Future) [Extended Mix]", "USB", 128, "6A", "House", 8),
        ("Amelie Lens", "Hypnotized", "Hypnotized EP", 138, "1A", "Techno", 9),
        ("Boards of Canada", "Roygbiv", "Music Has the Right to Children", 84, "7B", "Ambient", 3),
        ("Röyksopp", "What Else Is There?", "The Understanding", 120, "3A", "Electronica", 5),
    };

    private static Guid Seed(string profile)
    {
        var colors = new[] { Colors.SteelBlue, Colors.IndianRed, Colors.DarkSeaGreen, Colors.SlateBlue, Colors.Peru, Colors.CadetBlue, Colors.DarkOrchid };
        var covers = colors.Select((c, i) => DownloadsSnapshots.Cover(Path.Combine(profile, $"cover-{i}.png"), c)).ToArray();
        var folder = Directory.CreateDirectory(Path.Combine(profile, "Music")).FullName;
        var versions = new[] { "", " (Extended Mix)", " (VIP)", " (Live)", " (Dub)", " (Remix)" };

        using var db = new AppDbContext();
        db.LibraryFolders.Add(new LibraryFolderEntity { FolderPath = folder });
        var lists = new[] { ("Friday DnB warm-up", 18), ("Summer Set 2026", 32), ("Late night", 9), ("Wishlist", 24) }
            .Select(l => new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = l.Item1, SourceType = "Manual", TotalTracks = l.Item2, CreatedAt = DateTime.UtcNow.AddDays(-9), AlbumArtUrl = null }).ToList();
        // A folder with lines between its playlists, as the sidebar and "Send to Rekordbox" show them.
        var sets = new PlaylistFolderEntity { Id = Guid.NewGuid(), Name = "Summer sets", CreatedAt = DateTime.UtcNow };
        db.Add(sets);
        var inFolder = new[] { ("House", PlaylistJob.DividerSourceType, 0), ("Sunset terrace", "Manual", 21), ("Late night", "Manual", 14), ("", PlaylistJob.DividerSourceType, 0), ("Closing", "Manual", 12) }
            .Select((l, i) => new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = l.Item1, SourceType = l.Item2, TotalTracks = l.Item3, FolderId = sets.Id, ManualSortOrder = i, CreatedAt = DateTime.UtcNow.AddDays(-12) }).ToList();
        db.Projects.AddRange(inFolder);
        db.Projects.AddRange(lists);
        db.Projects.Add(new PlaylistJobEntity
        {
            Id = Guid.NewGuid(), SourceTitle = "Fast and loud", SourceType = PlaylistJob.SmartSourceType, IsSmartPlaylist = true,
            SmartCriteriaJson = System.Text.Json.JsonSerializer.Serialize(new SmartPlaylistCriteria { MinBPM = 170, MinEnergy = 0.8 }),
        });

        for (int i = 0; i < Music.Length * versions.Length; i++)
        {
            var (artist, baseTitle, album, bpm, key, genre, energy) = Music[i % Music.Length];
            var title = baseTitle + versions[i / Music.Length];
            var flac = i % 4 != 2;
            var path = Path.Combine(folder, $"{i:00}.{(flac ? "flac" : "mp3")}");
            // SNAP_SOUND: the first tracks can really be heard, for the views that show the sound itself.
            if (i < 4 && Environment.GetEnvironmentVariable("SNAP_SOUND") != null) WriteDrums(path = Path.ChangeExtension(path, ".wav"), bpm);
            else File.WriteAllBytes(path, new byte[4096]);
            var analysed = i % 9 != 8;
            db.LibraryEntries.Add(new LibraryEntryEntity
            {
                UniqueHash = $"t{i}", Artist = artist, Title = title, Album = album, FilePath = path, Format = flac ? "flac" : "mp3", Bitrate = flac ? 987 : 320,
                DurationSeconds = (int)Duration - i * 3 % 90, CanonicalDuration = ((int)Duration - i * 3 % 90) * 1000, BPM = analysed ? bpm : null, MusicalKey = analysed ? key : null,
                Energy = analysed ? energy / 10.0 : null, PrimaryGenre = genre, Genres = genre, DetectedSubGenre = analysed ? genre : null, AlbumArtUrl = i % 8 == 7 ? null : covers[i % covers.Length],
                AvailabilityState = analysed ? TrackAvailabilityState.Ready : TrackAvailabilityState.LocalUnanalyzed, AnalysisStatus = analysed ? AnalysisStatus.Completed : AnalysisStatus.None,
                IsPrepared = analysed, Rating = i % 6, IsLiked = i % 7 == 0, PlayCount = i % 5 * 3, LastPlayedAt = i % 5 == 0 ? null : DateTime.UtcNow.AddDays(-i),
                AddedAt = DateTime.UtcNow.AddHours(-i * 11), Integrity = i % 13 == 4 ? IntegrityLevel.Suspicious : flac ? IntegrityLevel.Gold : IntegrityLevel.Verified,
                CuePointCount = analysed ? 5 : 0, ReleaseDate = new DateTime(2012 + i % 14, 5, 1),
            });
            // What earlier integrity scans found: two damaged files and three with glitches.
            if (i is 5 or 23 or 11 or 30 or 47)
                db.AudioAnalysis.Add(new AudioAnalysisEntity
                {
                    TrackUniqueHash = $"t{i}", CorruptionStatus = i is 5 or 23 ? CorruptionStatus.Fatal : CorruptionStatus.Warning,
                    CorruptionDetails = i is 5 or 23 ? "FFmpeg: Invalid data found when processing input (pervasive, 212 lines)" : "FFmpeg: [mp3float] overread, skip -7 enddists for 5",
                    LastIntegrityScanAt = DateTime.UtcNow.AddDays(-2),
                });
            if (!analysed) continue;
            db.AudioFeatures.Add(Features($"t{i}", bpm, key, genre, energy));
            var bar = 4 * 60 / bpm;
            foreach (var (bars, type, label, slot) in new[] { (0, CuePointType.Intro, "Intro", 0), (32, CuePointType.Build, "Build", 1), (48, CuePointType.Drop, "Drop 1", 2), (96, CuePointType.Drop, "Drop 2", 3), (112, CuePointType.Outro, "Outro", 4) })
                if (bars * bar < Duration) db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = $"t{i}", TimestampInSeconds = bars * bar, Type = type, Label = label, SlotIndex = slot, IsAutoGenerated = true,
                    Color = SLSKDONET.Services.Rekordbox.RekordboxCueColors.HexForRole(Enum.Parse<CueRole>(type.ToString())) }); // coloured, as Generate does
        }

        var offset = 0;
        foreach (var list in lists.Concat(inFolder.Where(l => l.TotalTracks > 0)))
        {
            for (int i = 0; i < list.TotalTracks; i++)
            {
                var missing = list.SourceTitle == "Wishlist" ? i > 3 : i % 7 == 6;
                var index = (offset + i) % 72;
                var (artist, title, album, bpm, key, genre, energy) = Music[index % Music.Length];
                db.PlaylistTracks.Add(new PlaylistTrackEntity
                {
                    Id = Guid.NewGuid(), PlaylistId = list.Id, TrackUniqueHash = missing ? $"{list.SourceTitle}-{i}" : $"t{index}", Artist = artist,
                    Title = missing ? $"{title} (Edit {i})" : title + versions[index / Music.Length], Album = album, SortOrder = i, BPM = missing ? null : bpm, MusicalKey = missing ? null : key,
                    Energy = missing ? null : energy / 10.0, PrimaryGenre = genre, ResolvedFilePath = missing ? "" : Path.Combine(folder, $"{index:00}.{(index < 4 && Environment.GetEnvironmentVariable("SNAP_SOUND") != null ? "wav" : index % 4 != 2 ? "flac" : "mp3")}"),
                    Format = index % 4 != 2 ? "flac" : "mp3", Bitrate = index % 4 != 2 ? 987 : 320, Status = missing ? TrackStatus.Missing : TrackStatus.Downloaded,
                    AvailabilityState = missing ? TrackAvailabilityState.Ghost : TrackAvailabilityState.Ready, AlbumArtUrl = covers[index % covers.Length],
                    CanonicalDuration = (int)Duration * 1000, AddedAt = DateTime.UtcNow.AddDays(-3), CompletedAt = missing ? null : DateTime.UtcNow.AddDays(-2), CuePointCount = missing ? 0 : 4,
                });
            }
            list.SuccessfulCount = db.PlaylistTracks.Local.Count(t => t.PlaylistId == list.Id && t.Status == TrackStatus.Downloaded);
            list.MissingCount = list.TotalTracks - list.SuccessfulCount;
            offset += 13;
        }
        db.SaveChanges();
        return lists[0].Id;
    }

    /// <summary>What analysis stores: a waveform with intro, build, drop, break, drop and outro, and the grid and energy that go with it.</summary>
    private static AudioFeaturesEntity Features(string hash, double bpm, string key, string genre, int energyScore)
    {
        const int n = 1800;
        var bar = 4 * 60 / bpm;
        var blob = new byte[n * 3];
        var rng = new Random(hash.GetHashCode(StringComparison.Ordinal));
        var energy = new List<float>();
        for (int i = 0; i < n; i++)
        {
            var b = i * Duration / n / bar;
            double level = b < 16 ? 0.35 : b < 32 ? 0.5 : b < 48 ? 0.5 + (b - 32) / 64 : b < 80 ? 0.95 : b < 96 ? 0.35 : b < 112 ? 0.95 : 0.45;
            var jitter = 0.8 + rng.NextDouble() * 0.2;
            blob[i] = (byte)(255 * level * jitter * (b is >= 80 and < 96 ? 0.3 : 1));
            blob[n + i] = (byte)(255 * level * 0.7 * jitter);
            blob[2 * n + i] = (byte)(255 * level * 0.45 * jitter);
            if (i % 18 == 0) energy.Add((float)level);
        }
        var beats = new List<float>();
        for (double t = 0.1; t < Duration; t += 60 / bpm) beats.Add((float)t);
        return new AudioFeaturesEntity
        {
            TrackUniqueHash = hash, TrackDuration = Duration, Bpm = (float)bpm, BpmConfidence = 0.94f, CamelotKey = key, Key = key, KeyConfidence = 0.81f,
            Energy = energyScore / 10f, EnergyScore = energyScore, Danceability = 0.78f, LoudnessLUFS = -8.2f, DetectedSubGenre = genre, ElectronicSubgenre = genre,
            ElectronicSubgenreConfidence = 0.83f, SubGenreConfidence = 0.83f, MoodTag = "Energetic", MoodConfidence = 0.7f, MoodParty = 0.7f, MoodAggressive = 0.4f, MoodHappy = 0.3f,
            GenreDistributionJson = JsonSerializer.Serialize(new Dictionary<string, float> { [genre] = 0.83f, ["Electronic"] = 0.11f }),
            WaveformBlob = blob, WaveformBlobSampleCount = n, AnalysisVersion = WaveformExtractionService.CurrentWaveformVersion, AnalyzedAt = DateTime.UtcNow.AddDays(-1),
            EnergyCurveJson = JsonSerializer.Serialize(energy), BeatGridJson = JsonSerializer.Serialize(beats), DownbeatOffsetSeconds = 0.1, GridConfidence = 0.9f,
            DropTimeSeconds = (float)(48 * bar), DetectedVocalType = VocalType.HookOnly, VocalSectionsJson = "[[30.0,75.0],[120.0,165.0]]",
        };
    }

    /// <summary>Collects what goes wrong while a page is open: Avalonia binding errors and ORBIT's own warnings.</summary>
    private sealed class Problems : ILogSink, Serilog.Core.ILogEventSink
    {
        private readonly ConcurrentDictionary<string, int> _seen = new();

        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Log(level, area, source, messageTemplate, Array.Empty<object?>());
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            var i = 0;
            var text = System.Text.RegularExpressions.Regex.Replace(messageTemplate, @"\{[^}]+\}", _ => i < propertyValues.Length ? propertyValues[i++]?.ToString() ?? "null" : "?");
            Add($"[{area}] {source?.GetType().Name}: {text}");
        }

        public void Emit(Serilog.Events.LogEvent e) => Add($"[{e.Level}] {e.RenderMessage()} {e.Exception?.GetType().Name}: {e.Exception?.Message}");

        // A value that is null until something is selected is normal; Avalonia then uses the fallback.
        private void Add(string text)
        {
            if (!text.EndsWith("Value is null.", StringComparison.Ordinal)) Count(text);
        }

        private void Count(string text) => _seen.AddOrUpdate(text.ReplaceLineEndings(" "), 1, (_, n) => n + 1);

        public void Report(string page)
        {
            foreach (var (text, count) in _seen.ToArray().OrderByDescending(p => p.Value))
                Console.WriteLine($"PROBLEM {page} x{count} {text[..Math.Min(text.Length, 400)]}");
            _seen.Clear();
        }
    }

    /// <summary>Five minutes of kick, bass and hats at this tempo, the first beat at 0.</summary>
    private static void WriteDrums(string path, double bpm)
    {
        const int Rate = 22050;
        var random = new Random(1);
        using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(Rate, 16, 1));
        for (int i = 0; i < 300 * Rate; i++)
        {
            double t = (double)i / Rate, beat = t * bpm / 60, inBeat = beat % 1 * 60 / bpm, inHalf = beat % 0.5 * 60 / bpm;
            double kick = Math.Sin(2 * Math.PI * (50 * inBeat + 6 * (1 - Math.Exp(-inBeat * 30)))) * Math.Exp(-inBeat * 14);
            double hat = (random.NextDouble() * 2 - 1) * Math.Exp(-inHalf * 60) * 0.25;
            double pad = Math.Sin(2 * Math.PI * 440 * t) * 0.08;
            writer.WriteSample((float)Math.Clamp(kick * 0.7 + hat + pad, -1, 1));
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;

/// <summary>
/// Test-drives the Transitions page (the editor for what Auto-Mix does between two tracks) in a
/// sandbox: real services on a throwaway profile, a 4-track playlist of generated tracks prepared
/// with ORBIT's own Prep for Mix, then the page's own commands. Nothing is played.
/// </summary>
static class TransitionsSnapshots
{
    public static void Run(string output, string temp, int width, int height, Action<Window, string> save, Action pump)
    {
        var profile = Path.Combine(temp, "profile-transitions");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));

        var music = Path.Combine(temp, "tr-music");
        Directory.CreateDirectory(music);
        var tracks = new[]
        {
            ("Sub Focus", "Ember", 174.0, "8A"),
            ("Netsky", "Rio", 174.0, "9A"),
            ("Camo & Krooked", "Ember VIP", 174.0, "9A"),
            ("Wilkinson", "Afterglow", 174.0, "10A"),
        };
        var files = tracks.Select((t, i) => WorkstationSnapshots.MakeTrack(Path.Combine(music, $"{i + 1:00} {t.Item1} - {t.Item2}.wav"), t.Item3, 50 + i * 6)).ToList();

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        var provider = services.BuildServiceProvider();

        Guid playlistId;
        using (var db = new AppDbContext())
        {
            db.Database.EnsureCreated();
            var playlist = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "Friday DnB warm-up", SourceType = "Manual", TotalTracks = tracks.Length, CreatedAt = DateTime.UtcNow };
            playlistId = playlist.Id;
            db.Projects.Add(playlist);
            for (int i = 0; i < tracks.Length; i++)
            {
                var (artist, title, bpm, key) = tracks[i];
                db.LibraryEntries.Add(new LibraryEntryEntity
                {
                    UniqueHash = $"tr-{i}", Artist = artist, Title = title, FilePath = files[i], Format = "wav", Bitrate = 1411,
                    DurationSeconds = 96, BPM = bpm, MusicalKey = key, AvailabilityState = TrackAvailabilityState.Ready,
                });
                db.PlaylistTracks.Add(new PlaylistTrackEntity
                {
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackUniqueHash = $"tr-{i}", Artist = artist, Title = title,
                    ResolvedFilePath = files[i], Status = TrackStatus.Downloaded, SortOrder = i, BPM = bpm, MusicalKey = key,
                });
            }
            db.SaveChanges();
        }

        // Prepare the playlist the way "Prep for Mix" does (analysis, grid, waveform), then give the
        // structure-less generated tracks the cues analysis would put on real music.
        var library = provider.GetRequiredService<ILibraryService>();
        var list = library.GetPagedPlaylistTracksAsync(playlistId, 0, 50).GetAwaiter().GetResult();
        var prep = provider.GetRequiredService<SLSKDONET.Services.AudioAnalysis.IPlaylistPrepService>();
        var prepTask = Task.Run(() => prep.PrepareTracksAsync(list));
        while (!prepTask.IsCompleted) WorkstationSnapshots.Settle(pump, 500);
        Console.WriteLine("Prep: " + prepTask.Result.Prepared + " prepared, " + prepTask.Result.Failed + " failed");
        using (var db = new AppDbContext())
        {
            for (int i = 0; i < tracks.Length; i++)
                if (!db.CuePoints.Any(c => c.TrackUniqueHash == $"tr-{i}"))
                    foreach (var (sec, type, label) in new[] { (0.0, CuePointType.Intro, "Intro"), (22.07, CuePointType.Build, "Build"), (44.14, CuePointType.Drop, "Drop"), (77.24, CuePointType.Outro, "Outro") })
                        db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = $"tr-{i}", TimestampInSeconds = sec, Type = type, Label = label });
            // A saved loop just after the first track's mix-out, for the overlay's loop band.
            db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = "tr-0", TimestampInSeconds = 58, Type = CuePointType.Build, Label = "2 bars", IsLoop = true, LoopEndSeconds = 62.8, SlotIndex = 3 });
            // Vocal sections as a measured track has them: two parts with a break.
            foreach (var f in db.AudioFeatures) f.VocalSectionsJson = "[[20.0,44.0],[60.0,80.0]]";
            db.SaveChanges();
        }

        var vm = provider.GetRequiredService<FlowBuilderViewModel>();
        var page = provider.GetRequiredService<FlowBuilderPage>();
        page.DataContext = vm; // the view looks itself up in App.Services, which only the real app sets
        var window = new Window { Width = width, Height = height, Content = page };
        window.Show();
        WorkstationSnapshots.Settle(pump, 800);
        save(window, Path.Combine(output, "transitions-1-start.png"));

        vm.LoadPlaylistsCommand.Execute().Subscribe();
        WorkstationSnapshots.Settle(pump, 1500);
        save(window, Path.Combine(output, "transitions-1b-nothing-chosen.png")); // first visit: no silent pick
        // Picking the playlist in the header loads it (the page used to open with a playlist shown as
        // chosen but not loaded, which needed a "Reload playlist" workaround here).
        vm.PickedPlaylist = vm.Playlists.First(p => p.Id == playlistId);
        WorkstationSnapshots.Settle(pump, 3000);
        save(window, Path.Combine(output, "transitions-2-playlist.png"));

        vm.OpenFirstTransitionCommand.Execute().Subscribe();
        WorkstationSnapshots.Settle(pump, 5000);
        save(window, Path.Combine(output, "transitions-3-editor.png"));

        // The same transition in the Library side panel (MixTransitionPanel), at the panel's width.
        var side = new Window { Width = 660, Height = height, Content = new MixTransitionPanel { DataContext = vm.MixTransitionVm } };
        side.Show();
        WorkstationSnapshots.Settle(pump, 1500);
        save(side, Path.Combine(output, "transitions-3b-side-panel.png"));
        var dropHandover = vm.MixTransitionVm.TechniqueOptions.FirstOrDefault(o => o.Key == "Drop Handover");
        if (dropHandover != null)
        {
            vm.MixTransitionVm.SelectedTechniqueOption = dropHandover;
            WorkstationSnapshots.Settle(pump, 1500);
            save(side, Path.Combine(output, "transitions-3c-side-panel-drop-handover.png"));
        }
        var waveforms = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(side).OfType<Expander>()
            .FirstOrDefault(e => e.Header as string == "Waveforms and cue editing");
        if (waveforms != null)
        {
            waveforms.IsExpanded = true;
            WorkstationSnapshots.Settle(pump, 1500);
            save(side, Path.Combine(output, "transitions-3d-side-panel-waveforms.png"));
        }
        side.Close();

        // Cue Forge on this playlist (#911): connectors between the tracks, then one clicked.
        var cueForge = provider.GetRequiredService<CueForgeViewModel>();
        var forgeWindow = new Window { Width = width, Height = height, Content = new CueForgePage(cueForge) };
        forgeWindow.Show();
        var firstTrack = library.GetPagedPlaylistTracksAsync(playlistId, 0, 1).GetAwaiter().GetResult().First();
        var loadForge = cueForge.LoadTrackAsync(firstTrack.TrackUniqueHash, firstTrack.Title, firstTrack.Artist);
        while (!loadForge.IsCompleted) WorkstationSnapshots.Settle(pump, 200);
        cueForge.SetPlaylistContext(new SLSKDONET.Models.PlaylistJob { Id = playlistId, SourceTitle = "Friday DnB warm-up" });
        WorkstationSnapshots.Settle(pump, 4000);
        Console.WriteLine("Connectors: " + string.Join(" | ", cueForge.BrowserTracks.Select(t => t.NextTransition?.Label ?? "-")));
        save(forgeWindow, Path.Combine(output, "transitions-6-cueforge-connectors.png"));
        if (cueForge.BrowserTracks.FirstOrDefault()?.NextTransition is { } connector)
        {
            connector.Open.Execute(null);
            WorkstationSnapshots.Settle(pump, 4000);
            save(forgeWindow, Path.Combine(output, "transitions-7-cueforge-mix.png"));
            cueForge.Transitions!.Inspector!.IsCueEditMode = true;
            WorkstationSnapshots.Settle(pump, 1000);
            save(forgeWindow, Path.Combine(output, "transitions-8-cueforge-mix-edit-cues.png"));
            cueForge.Transitions.Inspector.IsCueEditMode = false;
            (forgeWindow.Width, forgeWindow.Height) = (1000, 700);
            WorkstationSnapshots.Settle(pump, 1000);
            save(forgeWindow, Path.Combine(output, "transitions-9-cueforge-mix-small.png"));
        }
        forgeWindow.Close();
        var custom = vm.MixTransitionVm.TechniqueOptions.FirstOrDefault(o => o.Key == "Custom");
        if (custom != null)
        {
            vm.MixTransitionVm.SelectedTechniqueOption = custom;
            WorkstationSnapshots.Settle(pump, 1500);
            save(window, Path.Combine(output, "transitions-4-custom.png"));
        }

        vm.CloseTransitionEditorCommand.Execute().Subscribe();
        vm.SuggestFlowCommand.Execute().Subscribe();
        WorkstationSnapshots.Settle(pump, 3000);
        save(window, Path.Combine(output, "transitions-5-suggested-order.png"));

        window.Close();
        provider.Dispose();
    }
}
